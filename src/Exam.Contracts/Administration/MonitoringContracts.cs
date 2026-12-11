using Exam.Contracts.Commands;
using Exam.Contracts.Common;
using Exam.Contracts.Submissions;
using Exam.Contracts.Versioning;

namespace Exam.Contracts.Administration;

public sealed record MonitoringCommand(string EventId,CommandEventType EventType,long StateVersion,
    string Confirmation,DateTimeOffset CreatedAt,DateTimeOffset? AcknowledgedAt,bool CanResend);
public sealed record MonitoringAnswerDetail(string ExamId, string ParticipationId, long EntryVersion,
    long AuthorizationVersion, DateTimeOffset AsOf, bool Submitted, IReadOnlyDictionary<string, AnswerValue> Answers,
    IReadOnlyList<PaperQuestionStructure> Questions);
public sealed record ConflictDevice(string DeviceId,string ClientNumber,string RoomGroupName,
    DeviceConnectionState ConnectionState,DateTimeOffset? LastCommunicationAt,bool IsAuthorized,
    long AnswerVersion,string Page)
{
    public DateTimeOffset? LastSyncedAt { get; init; }
    public int SavedAnswerCount { get; init; }
}
public sealed record MonitoringParticipant(string ParticipationId,string CandidateId,string Name,string ClassText,
    string AdmissionNo,string AuthorizedDeviceId,string ClientNumber,string? RoomGroupId,string RoomGroupName,
    ParticipationBusinessState BusinessState,DeviceConnectionState ConnectionState,string Page,string? CurrentQuestionId,
    DateTimeOffset? LastCommunicationAt,long EntryVersion,long AuthorizationVersion,long ParticipationVersion,
    long AnswerVersion,long InstalledPaperVersion,long TargetPaperVersion,string DownloadState,
    IReadOnlyDictionary<string,AnswerValue> Answers,string CollectionState,string? ReceiptId,DateTimeOffset? ReceivedAt,
    int FocusLossCount,long FocusLossMilliseconds,ParticipantVersionStatus? RevisionStatus,
    IReadOnlyList<MonitoringCommand> Commands,IReadOnlyList<ConflictDevice> ConflictDevices,
    int? CurrentQuestionNo = null)
{
    public IReadOnlyList<string>? CurrentOptionIds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? AnsweredCount { get; init; }
}
public sealed record MonitoringSnapshot(string ExamId,DateTimeOffset AsOf,VersionVector Versions,
    ExamLifecycle Lifecycle,long ActualRosterVersion,int ActualCount,int CollectedCount,
    IReadOnlyList<MonitoringParticipant> Participants,IReadOnlyList<MonitoringParticipant> Uncollected)
{
    // These students need a device decision before re-entry. They have no submission to collect.
    public IReadOnlyList<MonitoringParticipant> WithdrawnDeviceConflicts { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UncollectedParticipantIds { get; init; }
    public IEnumerable<MonitoringParticipant> OperatorRows() => Participants.Concat(WithdrawnDeviceConflicts);
}
