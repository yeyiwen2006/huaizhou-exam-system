using Exam.Contracts.Common;
using Exam.Contracts.Versioning;
using Npgsql;

namespace Exam.Infrastructure.Postgres.Versioning;

public sealed partial class PostgresExamVersioningService
{
    internal static ParticipantVersionStatus FromPaperAcknowledgement(ParticipantVersionStatus status,
        string result, bool reviewed, bool hasChanges, string? failure)
    {
        if (result == "ResourceUpdateFailed")
            return status with { PaperUpdateState = PaperUpdateState.DownloadFailed, LastError = failure };
        return status with
        {
            InstalledPaperVersion = status.TargetPaperVersion,
            PaperUpdateState = reviewed || !hasChanges ? PaperUpdateState.Updated : PaperUpdateState.ReviewRequired,
            LastError = null
        };
    }

    // Normal desktop installations are acknowledged by the reliable command subsystem.
    // Confirm one student's row without rebuilding or serializing the whole roster under the exam lock.
    private VersioningResult<ExamVersionSnapshot>? ConfirmAcknowledgedInstallation(ConfirmPaperReviewRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId)) return InvalidRequest<ExamVersionSnapshot>();
        using var connection = _dataSource.OpenConnection();
        using var transaction = connection.BeginTransaction();
        AcquireRequestLock(connection, transaction, request.RequestId);
        if (FindIdempotent<ExamVersionSnapshot, ConfirmPaperReviewRequest>(
            connection, transaction, request.RequestId, ConfirmPaperReviewOperation, request) is { } replay)
            return replay;

        using var command = new NpgsqlCommand("""
            WITH authorized AS MATERIALIZED (
                SELECT p.participation_id,p.business_state FROM exam.participations p
                 WHERE p.exam_id=$1 AND p.participation_id=$2 AND p.authorized_device_id=$3
                   AND p.entry_version=$4 AND p.authorization_version=$5 AND p.current_paper_version=$6
                   AND p.business_state <> 'not_participating' FOR SHARE
            ), confirmed AS (
                UPDATE exam.command_events e SET paper_reviewed_at=coalesce(e.paper_reviewed_at,now())
                  FROM authorized p WHERE e.participation_id=p.participation_id AND e.exam_id=$1
                   AND e.event_type='PaperUpdated' AND e.target_device_id=$3 AND e.entry_version=$4
                   AND e.target_authorization_version=$5 AND e.resource_version=$6
                   AND e.acknowledgement_result='Applied' AND e.acknowledgement_paper_version=$6
                  RETURNING p.business_state
            )
            SELECT (s.snapshot || '{"participants":{}}'::jsonb)::text,c.business_state
              FROM exam.version_state s CROSS JOIN confirmed c WHERE s.exam_id=$1 LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue(request.ExamId);
        command.Parameters.AddWithValue(request.ParticipantId);
        command.Parameters.AddWithValue(request.DeviceId ?? "");
        command.Parameters.AddWithValue(request.EntryVersion);
        command.Parameters.AddWithValue(request.AuthorizationVersion);
        command.Parameters.AddWithValue(request.PaperVersion);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null; // Legacy explicit paper-transfer clients retain their original transaction.
        var snapshot = Deserialize<ExamVersionSnapshot>(reader.GetString(0));
        var status = new ParticipantVersionStatus(request.ParticipantId, ParseParticipationState(reader.GetString(1)),
            request.PaperVersion, request.PaperVersion, PaperUpdateState.Updated, null);
        reader.Close();
        var result = VersioningResult<ExamVersionSnapshot>.Success(snapshot with
        {
            Participants = new Dictionary<string, ParticipantVersionStatus> { [status.ParticipantId] = status }
        });
        SaveIdempotent(connection, transaction, request.RequestId, ConfirmPaperReviewOperation, request, result);
        transaction.Commit();
        return result;
    }
}
