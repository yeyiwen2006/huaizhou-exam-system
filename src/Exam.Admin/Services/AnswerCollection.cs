using System.Net;
using Exam.Contracts.Submissions;
using Exam.Domain.Reporting;

namespace Exam.Admin.Services;

/// <summary>Bound to a business login, independent of the selected page and of the foreground monitoring refresh.</summary>
internal sealed class AnswerCollection : IDisposable
{
    private readonly AdminApiClient _api;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _ct;
    private readonly Dictionary<string,(long Version,bool Final,long Since)> _pending = [];
    private readonly Dictionary<string,long> _retryAfter = [];
    private AnswerBackupStore? _store;
    private DateTimeOffset? _serverNow;
    private long _readAt;
    private bool _offline;
    private string? _problem, _recoveryNotice;
    private string _networkNotice = string.Empty;
    private bool _expired;

    public string Server { get; }
    public string Operator { get; }
    public long Generation { get; }
    public bool Interrupted => _offline || _expired;
    public string Status => _problem ?? (_offline ? "服务器暂时不可用" : _serverNow is null ? "正在连接服务器" : "服务器已连接") +
        $"　上次连接 {_serverNow?.ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss") ?? "—"}";
    public string Warning => (_networkNotice + _recoveryNotice).Trim();

    public AnswerCollection(AdminApiClient api)
    {
        _api = api;
        _ct = _lifetime.Token;
        Server = api.ServerId!;
        Operator = api.OperatorId;
        Generation = api.Generation;
        _ = RunAsync();
    }

    public AnswerBackup? Read(string id) => _expired || _ct.IsCancellationRequested ? null : _store?.Read(id);

    internal bool CanScore(CollectionExam exam) => !exam.ResultsReady && (exam.Ended ||
        _serverNow?.AddMilliseconds(Environment.TickCount64 - _readAt) >= exam.End);

    internal string? Comparison(CollectionExam exam) => !exam.ResultsReady || _store?.Result(exam.ExamId) is not { } result
        ? null : result.ComparedVersion == exam.GradingVersion ? result.Comparison : "正在核对最近一次临时成绩…";

    internal async Task<string> ExportScoresAsync(string examId, string rules, string[] copies, string path)
    {
        var data = Read(examId);
        if (data is null || !CanScore(data.Exam.Info))
            throw new InvalidDataException("考试尚未结束或已生成正式成绩。");
        var store = _store!;
        return await Task.Run(() =>
        {
            var result = TemporaryScores.Export(data,rules,copies,path,
                () => Read(examId)?.Exam.Info == data.Exam.Info);
            try { store.SaveResult(result); }
            catch (Exception) { return result.Summary + "未保存自动核对记录，请保留导出的表格。"; }
            return result.Summary + "正式成绩生成后将在本机自动核对。";
        },_ct);
    }

    private async Task RunAsync()
    {
        CollectionListener? listener = null;
        Task? receiving = null;
        Task recovery = Task.CompletedTask;
        Task comparison = Task.CompletedTask;
        long nextComparison = 0;
        try
        {
            _store = await Task.Run(() => new AnswerBackupStore(_api.AnswerBackupDirectory, Server, Operator), _ct);
            _ct.ThrowIfCancellationRequested();
            try
            {
                listener = await Task.Run(() => new CollectionListener(
                    Environment.GetEnvironmentVariable("EXAM_COLLECTION_ADDRESS")), _ct);
                receiving = Task.Run(() => listener.RunAsync(_store,_ct));
            }
            catch (Exception) when (!_ct.IsCancellationRequested)
            {
                _networkNotice = "当前无法直接接收来自学生端的答案，请检查本机地址和 TCP 19741 端口。";
            }
            while (!_ct.IsCancellationRequested && Generation == _api.Generation)
            {
                int interval = 1000;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var batch = await _api.PollCopiesAsync(_store.Poll(listener?.Station), timeout.Token);
                    _ct.ThrowIfCancellationRequested();
                    await Task.Run(() => _store.Merge(batch), _ct);
                    _serverNow = batch.AsOf;
                    _readAt = Environment.TickCount64;
                    _offline = false;
                    _problem = null;
                    if (batch.Exams.All(e => e.Students.Length == 0 || e.Ended && e.Students.All(r => r.ReceiptId is not null)))
                        interval = 5000;
                    // A slow upload must not delay station registration or the next roster update.
                    if (recovery.IsCompleted) recovery = ReconcileAsync(batch);
                    if (comparison.IsCompleted && Environment.TickCount64 >= nextComparison &&
                        batch.Exams.FirstOrDefault(e => e.ResultsReady && _store.Result(e.ExamId) is { } saved &&
                            saved.ComparedVersion != e.GradingVersion) is { } ready)
                    {
                        nextComparison = Environment.TickCount64 + 20000;
                        comparison = CompareAsync(ready);
                    }
                }
                catch (AdminApiException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    _problem = "收卷登录已失效，请重新登录。";
                    _expired = true;
                    break;
                }
                catch (Exception error) when (!_ct.IsCancellationRequested)
                {
                    if (error is Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
                        _problem = "本机备份写入失败，请检查磁盘和账户权限。";
                    else _offline = true;
                    interval = 3000;
                }
                await Task.Delay(interval,_ct);
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
        catch (Exception) { _problem = "未能打开本机备份，请检查当前 Windows 账户和存储空间。"; }
        finally
        {
            if (!_ct.IsCancellationRequested) _lifetime.Cancel();
            try { await recovery; } catch (OperationCanceledException) { }
            await comparison;
            if (receiving is not null) try { await receiving; } catch (Exception) { }
            listener?.Dispose();
            _store?.Dispose();
        }
    }

    private async Task CompareAsync(CollectionExam exam)
    {
        try
        {
            var store = _store!;
            var result = store.Result(exam.ExamId)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            var status = await _api.GetReportStatusAsync(exam.ExamId,timeout.Token);
            if (status.SnapshotId is null || status.GradingVersion != exam.GradingVersion) return;
            var official = await _api.GetReportAsync(exam.ExamId,status.SnapshotId,timeout.Token);
            await Task.Run(() => store.SaveResult(
                result.Compare(status.GradingVersion,ReportJson.Read(official).StudentTotals),result),_ct);
        }
        catch (Exception) { /* Keep the last export pending for the next successful connection. */ }
    }

    private async Task ReconcileAsync(CollectionBatch batch)
    {
        var queue = new List<BackupCandidate>();
        _recoveryNotice = null;
        foreach (var exam in batch.Exams)
        {
            if (Read(exam.ExamId) is not { } backup) continue;
            foreach (var student in backup.Students)
            {
                var id = student.Server.ParticipationId;
                if (!student.NeedsForward)
                {
                    _pending.Remove(id);
                    _retryAfter.Remove(id);
                    continue;
                }
                var version = student.Direct!.Progress.AnswerVersion;
                var final = student.WaitingFinal;
                if (!_pending.TryGetValue(id,out var pending) || pending.Version != version || pending.Final != final)
                {
                    _pending[id] = (version,final,Environment.TickCount64);
                    continue;
                }
                // Let the student's normal upload finish before forwarding a missing record.
                if (Environment.TickCount64 - pending.Since >= 4500 &&
                    _retryAfter.GetValueOrDefault(id) <= Environment.TickCount64) queue.Add(student);
            }
        }
        foreach (var student in queue.OrderByDescending(s => s.WaitingFinal).Take(12))
        {
            if (_ct.IsCancellationRequested || _offline) break;
            if (_store?.Get(student.Server.ParticipationId)?.Signed != student.Signed) continue;
            _retryAfter[student.Server.ParticipationId] = Environment.TickCount64 + 18000;
            try { await ForwardAsync(student); }
            catch (AdminApiException) { _recoveryNotice = "　有答卷待核对，已保留原件。"; }
            catch (Exception) when (!_ct.IsCancellationRequested)
            {
                _recoveryNotice = "　部分副本尚未补传，稍后重试。";
                break;
            }
        }
    }

    private async Task ForwardAsync(BackupCandidate record)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var receipt = await _api.ForwardCopyAsync(record.Signed!,timeout.Token);
        if (receipt.ParticipationId != record.Server.ParticipationId ||
            receipt.AnswerVersion != record.Direct!.Progress.AnswerVersion ||
            record.WaitingFinal != (receipt.ReceiptId is not null))
            throw new InvalidDataException("补传记录与原答卷不匹配。");
    }

    public async Task BeforeDeviceChangeAsync(string participation, string retained)
    {
        if (_store?.Get(participation) is not { } candidate || candidate.Server.DeviceId == retained) return;
        if (candidate.Previous is not null && !candidate.NeedsForward)
            throw new InvalidOperationException("这名考生的原备份比服务器上的记录更新，请核对后再换机。");
        if (candidate.Conflict)
            throw new InvalidOperationException("这名考生的同版本答案不一致，已保留两份记录，请核对后再换机。");
        if (!candidate.NeedsForward) return;
        try { await ForwardAsync(candidate); }
        catch (Exception e)
        {
            throw new InvalidOperationException("原机有较新的作答尚未确认，已保留副本。请刷新本人的进度后再换机。",e);
        }
        if (candidate.WaitingFinal)
            throw new InvalidOperationException("该生已锁定答卷并完成补交，请刷新收卷记录。");
    }

    public void Dispose() => _lifetime.Cancel();
}
