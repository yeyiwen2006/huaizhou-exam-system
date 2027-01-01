using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Exam.Contracts.Common;

namespace Exam.Contracts.Submissions;

// Addresses and public certificates are learned only through the authenticated business connection.
public sealed record CollectionStation(string Id, string[] Addresses, int Port, byte[] Certificate);
public sealed record StationDirectory(CollectionStation[] Stations);
public sealed record RegisterAnswerKey(string DeviceId, string ParticipationId, long EntryVersion,
    long AuthorizationVersion, byte[] PublicKey);
public sealed record CollectionPoll(string RequestId, CollectionStation? Station, Dictionary<string,string> Known,
    string[]? PendingExams = null);
public sealed record CollectionExam(string ExamId, string Name, DateTimeOffset Start, DateTimeOffset End,
    long ScheduleVersion, bool Ended, Dictionary<string,int> Questions, CollectionStudent[] Students)
{
    public Dictionary<string,string[]> Options { get; init; } = [];
    public long PaperVersion { get; init; }
    public long GradingVersion { get; init; }
    public string RuleSetId { get; init; } = "";
    public bool ResultsReady { get; init; }
}
public sealed record CollectionStudent(string ParticipationId, string CandidateId, string Name, string ClassText,
    string Admission, string DeviceId, string DeviceNumber, long EntryVersion, long AuthorizationVersion,
    long AnswerVersion, long PaperVersion, DateTimeOffset? SavedAt, string? ReceiptId, byte[]? PublicKey,
    string Stamp, Dictionary<string,AnswerValue>? Answers)
{
    public bool Waiting { get; init; }
}
public sealed record CollectionBatch(DateTimeOffset AsOf, CollectionExam[] Exams);
public sealed record StudentCopy(string ServerId, SyncProgressRequest Progress, DateTimeOffset SavedAt, string? SubmissionId)
{
    public SubmitFinalAnswersRequest FinalRequest() => new(Progress.RequestId, SubmissionId!, Progress.ExamId,
        Progress.CandidateId, Progress.ParticipationId, Progress.EntryVersion, Progress.DeviceId,
        Progress.AuthorizationVersion, Progress.PaperVersion, Progress.Answers) { AnswerVersion = Progress.AnswerVersion };
}

public sealed record ForwardCopy(string RequestId, SignedCopy Copy);
public sealed record CopyReceipt(string ParticipationId, long AnswerVersion, string? ReceiptId);
public sealed record CollectionReply(bool Saved);

// Forward exactly the student's bytes. Neither an operator nor an intermediate computer can alter the answers
// or turn a progress record into a final submission. The transport never includes device credentials.
public sealed record SignedCopy(string ParticipationId, byte[] Payload, byte[] Signature)
{
    private static readonly JsonSerializerOptions Json = JsonDefaults.Create();

    public static SignedCopy Sign(StudentCopy copy, ECDsa key)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(copy, Json);
        return new(copy.Progress.ParticipationId, bytes, key.SignData(bytes, HashAlgorithmName.SHA256));
    }

    public StudentCopy? Verify(byte[] publicKey, string serverId)
    {
        try
        {
            if (Payload is not { Length: > 0 and <= 700000 } || Signature is not { Length: 64 }) return null;
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var used);
            if (key.KeySize != 256 || used != publicKey.Length ||
                !key.VerifyData(Payload, Signature, HashAlgorithmName.SHA256)) return null;
            var copy = JsonSerializer.Deserialize<StudentCopy>(Payload, Json);
            return copy is { Progress: { Answers.Count: > 0, AnswerVersion: > 0, PaperVersion: > 0 } p } &&
                copy.ServerId == serverId && p.ParticipationId == ParticipationId && copy.SavedAt != default &&
                !string.IsNullOrWhiteSpace(p.RequestId) && (copy.SubmissionId is null || !string.IsNullOrWhiteSpace(copy.SubmissionId)) &&
                p.Answers.All(a => a.Value?.OptionIds is not null && Enum.IsDefined(a.Value.Kind) &&
                    (a.Value.Kind == AnswerKind.Selected) == (a.Value.OptionIds.Count > 0) &&
                    a.Value.OptionIds.All(o => !string.IsNullOrWhiteSpace(o))) ? copy : null;
        }
        catch (Exception error) when (error is JsonException or CryptographicException or ArgumentException)
        { return null; }
    }
}

public static class CollectionTransport
{
    private const int Limit = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = JsonDefaults.Create();

    public static async Task SendAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (data.Length > Limit) throw new InvalidDataException();
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, data.Length);
        await stream.WriteAsync(size, ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct) where T : class
    {
        var size = new byte[4];
        await stream.ReadExactlyAsync(size, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(size);
        if (length is < 1 or > Limit) throw new InvalidDataException();
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data, Json) ?? throw new InvalidDataException();
    }
}
