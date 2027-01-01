using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exam.Contracts.Common;
using Exam.Contracts.Submissions;
using Microsoft.Data.Sqlite;

namespace Exam.Admin.Services;

internal sealed record BackupCandidate(CollectionStudent Server, SignedCopy? Signed, StudentCopy? Direct,
    CollectionStudent? Previous = null)
{
    // A restored node can briefly report less progress. Keep the newer local copy without
    // treating its old receipt as confirmation from the current server.
    public CollectionStudent BestServerCopy => Previous ?? Server;
    public bool ServerConflict => Previous is { Answers: { } prior } && Server.Answers is { } next &&
        (Server.ReceiptId is not null || Previous.AnswerVersion == Server.AnswerVersion ||
         Previous.ReceiptId is not null && Server.AnswerVersion > Previous.AnswerVersion) &&
        !PersistedProgress.SameAnswerContent(prior, next);
    public bool ImportConflict { get; init; }
    public bool Conflict => ImportConflict || ServerConflict || Direct is { } copy && BestServerCopy.Answers is { } answers &&
        (BestServerCopy.ReceiptId is not null && (copy.SubmissionId is not null ||
            copy.Progress.AnswerVersion > BestServerCopy.AnswerVersion) ||
         copy.SubmissionId is not null && copy.Progress.AnswerVersion < BestServerCopy.AnswerVersion ||
         BestServerCopy.AnswerVersion == copy.Progress.AnswerVersion) &&
        !PersistedProgress.SameAnswerContent(answers, copy.Progress.Answers);
    public bool UseDirect => Server.ReceiptId is null && Direct is { } copy && !Conflict &&
        copy.Progress.PaperVersion >= BestServerCopy.PaperVersion &&
        (copy.SubmissionId is not null && copy.Progress.AnswerVersion >= BestServerCopy.AnswerVersion ||
         BestServerCopy.ReceiptId is null && copy.Progress.AnswerVersion > BestServerCopy.AnswerVersion);
    public bool NeedsForward => Signed is not null && Server.ReceiptId is null &&
        (UseDirect || Previous is { ReceiptId: null } && Direct is { } direct &&
         direct.Progress.AnswerVersion == Previous.AnswerVersion && direct.Progress.PaperVersion >= Previous.PaperVersion && !Conflict);
    public IReadOnlyDictionary<string,AnswerValue>? Answers => UseDirect ? Direct!.Progress.Answers : BestServerCopy.Answers;
    public DateTimeOffset? Saved => UseDirect ? Direct!.SavedAt : BestServerCopy.SavedAt;
    public bool HasAnswers => Answers is { Count: > 0 };
    public bool WaitingFinal => UseDirect && Direct!.SubmissionId is not null;
    public string Source => UseDirect ? "学生端直传" : HasAnswers ? "服务器同步" : "未备份";
    public string State => Conflict ? "答案不同，待核对" : Server.ReceiptId is not null ? "已交卷" :
        WaitingFinal ? "已锁定答卷，待补交" : Previous?.ReceiptId is not null ? "原回执待核对" :
        Server.Waiting ? "候考" : "作答中";
}

internal sealed record BackupExam(CollectionExam Info, string[] Participants);
internal sealed record AnswerBackup(BackupExam Exam, BackupCandidate[] Students, string ServerId = "");
internal sealed record DirectAnswer(SignedCopy Packet, TaskCompletionSource<CollectionReply> Reply);

/// <summary>One protected record per authorization. The roster and its changed records commit together.
/// Only committed records become visible to the UI or acknowledged to the original device.</summary>
internal sealed class AnswerBackupStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = JsonDefaults.Create();
    private readonly SqliteConnection _db;
    private readonly string _serverId, _scope;
    private readonly byte[] _entropy;
    private readonly object _gate = new();
    private readonly object _writer = new();
    private readonly Dictionary<string,BackupExam> _exams = [];
    private readonly Dictionary<string,BackupCandidate> _people = [];
    private readonly Dictionary<string,TemporaryResult> _results = [];

    public AnswerBackupStore(string root, string serverId, string account)
    {
        _serverId = serverId;
        _scope = JsonSerializer.Serialize(new[] { serverId, account.ToUpperInvariant() });
        _entropy = Encoding.UTF8.GetBytes(_scope);
        Directory.CreateDirectory(root);
        _db = new(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root,"answers.db"), Pooling = false }.ToString());
        _db.Open();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS copies(
                scope TEXT NOT NULL, kind TEXT NOT NULL, id TEXT NOT NULL, payload BLOB NOT NULL,
                PRIMARY KEY(scope, kind, id));
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT kind,payload FROM copies WHERE scope=$scope AND kind IN ('exam','student','temporary')";
        cmd.Parameters.AddWithValue("$scope",_scope);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var data = ProtectedData.Unprotect((byte[])reader[1],_entropy,DataProtectionScope.CurrentUser);
            if (reader.GetString(0) == "exam")
            {
                var exam = JsonSerializer.Deserialize<BackupExam>(data,Json)!;
                _exams[exam.Info.ExamId] = exam;
            }
            else if (reader.GetString(0) == "temporary")
            {
                var result = JsonSerializer.Deserialize<TemporaryResult>(data,Json)!;
                _results[result.ExamId] = result;
            }
            else
            {
                var candidate = JsonSerializer.Deserialize<BackupCandidate>(data,Json)!;
                _people[candidate.Server.ParticipationId] = candidate;
            }
        }
    }

    private void Save<T>(SqliteTransaction transaction, string kind, string id, T data)
    {
        using var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO copies(scope,kind,id,payload) VALUES($scope,$kind,$id,$payload)
            ON CONFLICT(scope,kind,id) DO UPDATE SET payload=excluded.payload;
            """;
        command.Parameters.AddWithValue("$scope",_scope);
        command.Parameters.AddWithValue("$kind",kind);
        command.Parameters.AddWithValue("$id",id);
        command.Parameters.AddWithValue("$payload",ProtectedData.Protect(
            JsonSerializer.SerializeToUtf8Bytes(data,Json),_entropy,DataProtectionScope.CurrentUser));
        command.ExecuteNonQuery();
    }

    internal TemporaryResult? Result(string examId)
    {
        lock (_gate) return _results.GetValueOrDefault(examId);
    }

    internal void SaveResult(TemporaryResult result, TemporaryResult? expected = null)
    {
        lock (_writer)
        {
            if (expected is not null && !ReferenceEquals(_results.GetValueOrDefault(result.ExamId), expected)) return;
            using var tx = _db.BeginTransaction();
            Save(tx,"temporary",result.ExamId,result);
            tx.Commit();
            lock (_gate) _results[result.ExamId] = result;
        }
    }

    internal CollectionPoll Poll(CollectionStation? station)
    {
        // A long outage must not strand an unconfirmed final when an exam leaves the daily list.
        var known = new Dictionary<string,string>();
        var pending = new List<string>();
        lock (_gate)
        {
            foreach (var exam in _exams.Values)
            {
                if (exam.Participants.Any(id => _people[id].NeedsForward) ||
                    _results.GetValueOrDefault(exam.Info.ExamId) is { Comparison: null })
                    pending.Add(exam.Info.ExamId);
                else if (exam.Info.Ended && exam.Info.End < DateTimeOffset.UtcNow.AddDays(-1))
                    continue;
                foreach (var id in exam.Participants) known[id] = _people[id].Server.Stamp;
            }
        }
        return new(Guid.NewGuid().ToString("N"), station, known, pending.ToArray());
    }

    internal AnswerBackup? Read(string examId)
    {
        lock (_gate) return _exams.TryGetValue(examId,out var exam)
            ? new(exam,exam.Participants.Select(id => _people[id]).ToArray(), _serverId) : null;
    }

    internal BackupCandidate? Get(string participationId)
    {
        lock (_gate) return _people.GetValueOrDefault(participationId);
    }

    public void Merge(CollectionBatch batch)
    {
        lock (_writer)
        {
            var changed = new Dictionary<string,BackupCandidate>();
            var headers = new Dictionary<string,BackupExam>();
            foreach (var exam in batch.Exams)
            {
                var previous = _exams.GetValueOrDefault(exam.ExamId);
                if (previous is not null && (previous.Info.ScheduleVersion > exam.ScheduleVersion ||
                    previous.Info.PaperVersion > exam.PaperVersion || previous.Info.GradingVersion > exam.GradingVersion))
                    continue;
                var ids = exam.Students.Select(s => s.ParticipationId).ToArray();
                if (previous is null || !previous.Participants.SequenceEqual(ids) ||
                    previous.Info.ScheduleVersion != exam.ScheduleVersion || previous.Info.Ended != exam.Ended ||
                    previous.Info.GradingVersion != exam.GradingVersion || previous.Info.RuleSetId != exam.RuleSetId ||
                    previous.Info.ResultsReady != exam.ResultsReady || previous.Info.End != exam.End ||
                    previous.Info.Name != exam.Name || previous.Info.PaperVersion != exam.PaperVersion)
                {
                    headers[exam.ExamId] = new(exam with { Students = [] }, ids);
                }
                foreach (var row in exam.Students)
                {
                    var id = row.ParticipationId;
                    var old = _people.GetValueOrDefault(id);
                    if (old is not null && (old.Server.EntryVersion > row.EntryVersion ||
                        old.Server.EntryVersion == row.EntryVersion && old.Server.AuthorizationVersion > row.AuthorizationVersion))
                        continue;
                    var same = old is not null && old.Server.DeviceId == row.DeviceId &&
                        old.Server.CandidateId == row.CandidateId && old.Server.EntryVersion == row.EntryVersion &&
                        old.Server.AuthorizationVersion == row.AuthorizationVersion;
                    if (row.Answers is null && (!same || old!.Server.Stamp != row.Stamp))
                        throw new InvalidDataException("缺少对应的作答记录。");
                    var next = row.Answers is null ? row with { Answers = old!.Server.Answers } : row;
                    if (same && old!.Server.Stamp == row.Stamp && row.Answers is null &&
                        old.Server.Name == row.Name && old.Server.Admission == row.Admission && old.Server.ClassText == row.ClassText &&
                        old.Server.DeviceNumber == row.DeviceNumber && old.Server.Waiting == row.Waiting &&
                        (old.Server.PublicKey ?? []).AsSpan().SequenceEqual(row.PublicKey ?? [])) continue;
                    var previousCopy = same ? old!.BestServerCopy : null;
                    if (previousCopy is not null && next.PaperVersion >= previousCopy.PaperVersion &&
                        next.AnswerVersion >= previousCopy.AnswerVersion &&
                        (previousCopy.ReceiptId is null || next.ReceiptId is not null) &&
                        (next.AnswerVersion > previousCopy.AnswerVersion && previousCopy.ReceiptId is null ||
                         PersistedProgress.SameAnswerContent(previousCopy.Answers!,next.Answers!)))
                        previousCopy = null;
                    changed[id] = new(next, same ? old!.Signed : null, same ? old!.Direct : null, previousCopy);
                }
            }
            if (changed.Count == 0 && headers.Count == 0) return;
            using var tx = _db.BeginTransaction();
            foreach (var (id, record) in changed)
            {
                if (_people.TryGetValue(id, out var old) && (old.Server.AuthorizationVersion != record.Server.AuthorizationVersion ||
                    old.Server.EntryVersion != record.Server.EntryVersion || old.Server.DeviceId != record.Server.DeviceId))
                    Save(tx,"previous",JsonSerializer.Serialize(new { id, old.Server.EntryVersion, old.Server.AuthorizationVersion }),old);
                Save(tx,"student",id,record);
            }
            foreach (var (id, header) in headers) Save(tx,"exam",id,header);
            tx.Commit();
            lock (_gate)
            {
                foreach (var item in changed) _people[item.Key] = item.Value;
                foreach (var item in headers) _exams[item.Key] = item.Value;
            }
        }
    }

    public void Accept(IReadOnlyList<DirectAnswer> batch)
    {
        var accepted = new List<DirectAnswer>();
        var changed = new Dictionary<string,BackupCandidate>();
        lock (_writer)
        {
            foreach (var request in batch)
            {
                var id = request.Packet.ParticipationId;
                var current = changed.GetValueOrDefault(id) ?? _people.GetValueOrDefault(id);
                if (current?.Server is not { PublicKey: not null } row ||
                    request.Packet.Verify(row.PublicKey,_serverId) is not { } copy ||
                    copy.Progress is not { } p || p.CandidateId != row.CandidateId ||
                    p.DeviceId != row.DeviceId || p.EntryVersion != row.EntryVersion ||
                    p.AuthorizationVersion != row.AuthorizationVersion ||
                    !_exams.TryGetValue(p.ExamId,out var exam) || !exam.Participants.Contains(id) ||
                    exam.Info.Questions.Count != p.Answers.Count || !p.Answers.All(a =>
                        exam.Info.Questions.ContainsKey(a.Key) && (p.PaperVersion != exam.Info.PaperVersion ||
                            !exam.Info.Options.TryGetValue(a.Key, out var options) || a.Value.OptionIds.All(options.Contains))))
                {
                    request.Reply.TrySetResult(new(false));
                    continue;
                }
                var latest = current.BestServerCopy;
                if (p.AnswerVersion < latest.AnswerVersion || p.PaperVersion < latest.PaperVersion ||
                    (latest.ReceiptId is not null || p.AnswerVersion == latest.AnswerVersion) &&
                    latest.Answers is { } known && !PersistedProgress.SameAnswerContent(known, p.Answers))
                {
                    request.Reply.TrySetResult(new(false));
                    continue;
                }
                if (current.Direct is { } prior)
                {
                    if (p.PaperVersion < prior.Progress.PaperVersion)
                    {
                        request.Reply.TrySetResult(new(false));
                        continue;
                    }
                    if (prior.SubmissionId is not null || prior.Progress.AnswerVersion >= p.AnswerVersion)
                    {
                        if (prior.Progress.AnswerVersion != p.AnswerVersion ||
                            !PersistedProgress.SameAnswerContent(prior.Progress.Answers,p.Answers) ||
                            prior.SubmissionId is not null && prior.SubmissionId != copy.SubmissionId)
                        {
                            request.Reply.TrySetResult(new(false));
                            continue;
                        }
                        if (prior.SubmissionId == copy.SubmissionId) { accepted.Add(request); continue; }
                    }
                }
                changed[id] = current with { Signed = request.Packet, Direct = copy };
                accepted.Add(request);
            }
            if (changed.Count > 0)
            {
                using var tx = _db.BeginTransaction();
                foreach (var (id,row) in changed) Save(tx,"student",id,row);
                tx.Commit();
                lock (_gate)
                    foreach (var (id,row) in changed) _people[id] = row;
            }
            foreach (var item in accepted) item.Reply.TrySetResult(new(true));
        }
    }

    public void Dispose() { lock (_writer) _db.Dispose(); }
}
