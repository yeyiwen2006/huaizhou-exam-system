using System.Text.Json;
using Exam.Contracts.Common;
using Exam.Contracts.Submissions;
using Exam.Contracts.Versioning;
using Exam.Infrastructure.Postgres.HighAvailability;
using Npgsql;
using NpgsqlTypes;

namespace Exam.Infrastructure.Postgres.Administration;

public sealed class PostgresEmergencyCollection(NpgsqlDataSource source, PostgresActiveNodeWriteGuard guard)
{
    private static readonly JsonSerializerOptions Json = JsonDefaults.Create();

    public async Task<bool> RegisterAsync(RegisterAnswerKey binding, CancellationToken ct)
    {
        await using var db = await source.OpenConnectionAsync(ct);
        await using var transaction = await guard.BeginAsync(db, ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO exam.emergency_answer_keys(participation_id,entry_version,authorization_version,device_id,public_key)
            SELECT p.participation_id,p.entry_version,p.authorization_version,p.authorized_device_id,$5
              FROM exam.participations p
             WHERE p.participation_id=$1 AND p.entry_version=$2 AND p.authorization_version=$3
               AND p.authorized_device_id=$4 AND p.business_state IN ('waiting','answering')
            ON CONFLICT DO NOTHING RETURNING public_key
            """, db, transaction);
        cmd.Parameters.AddWithValue(binding.ParticipationId);
        cmd.Parameters.AddWithValue(binding.EntryVersion);
        cmd.Parameters.AddWithValue(binding.AuthorizationVersion);
        cmd.Parameters.AddWithValue(binding.DeviceId);
        cmd.Parameters.AddWithValue(binding.PublicKey);
        var stored = await cmd.ExecuteScalarAsync(ct) as byte[];
        if (stored is null)
        {
            cmd.Parameters.RemoveAt(4);
            cmd.CommandText = """
                SELECT k.public_key FROM exam.emergency_answer_keys k
                JOIN exam.participations p USING(participation_id,entry_version,authorization_version)
                WHERE k.participation_id=$1 AND k.entry_version=$2 AND k.authorization_version=$3
                  AND k.device_id=$4 AND p.authorized_device_id=$4
                """;
            stored = await cmd.ExecuteScalarAsync(ct) as byte[];
        }
        await transaction.CommitAsync(ct);
        return stored is not null && binding.PublicKey.AsSpan().SequenceEqual(stored);
    }

    public async Task<StudentCopy?> ReadSignedAsync(SignedCopy packet, string serverId, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT k.public_key,p.exam_id,p.candidate_id,p.entry_version,p.authorization_version,p.authorized_device_id
              FROM exam.participations p
              JOIN exam.emergency_answer_keys k USING(participation_id,entry_version,authorization_version)
             WHERE p.participation_id=$1 AND p.authorized_device_id=k.device_id
            """);
        cmd.Parameters.AddWithValue(packet.ParticipationId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var copy = packet.Verify(r.GetFieldValue<byte[]>(0), serverId);
        return copy?.Progress is { } p && p.ExamId == r.GetString(1) && p.CandidateId == r.GetString(2) &&
            p.EntryVersion == r.GetInt64(3) && p.AuthorizationVersion == r.GetInt64(4) &&
            p.DeviceId == r.GetString(5) ? copy : null;
    }

    // One SQL snapshot covers every running exam. Return the roster, but read large answer maps
    // only on first observation, changed progress, a new authorization or receipt.
    public async Task<CollectionBatch> ReadAsync(Dictionary<string,string> known, string[] pendingExams, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            WITH current_exams AS MATERIALIZED (
                SELECT e.exam_id,coalesce(c.exam_name,m.display_name,e.exam_id) AS title,
                       e.scheduled_start,e.scheduled_end,v.schedule_version,v.paper_version,e.lifecycle='ended' AS ended,
                       v.grading_version,coalesce(v.snapshot#>>'{grading,ruleSetId}','') AS rule_set_id,
                       coalesce(v.snapshot#>'{paper,structure,questions}','[]'::jsonb)::text AS questions
                  FROM exam.exam_entry_access e
                  JOIN exam.version_state v ON v.exam_id=e.exam_id
                  LEFT JOIN exam.exam_catalog c ON c.exam_id=e.exam_id
                  LEFT JOIN exam.student_exam_metadata m ON m.exam_id=e.exam_id
                 WHERE e.lifecycle='running' OR e.scheduled_end BETWEEN now()-interval '24 hours' AND now()+interval '1 day'
                    OR e.exam_id = ANY($2)
            )
            SELECT e.exam_id,e.title,e.scheduled_start,e.scheduled_end,e.schedule_version,e.ended,
                   CASE WHEN row_number() OVER (PARTITION BY e.exam_id ORDER BY p.participation_id)=1 THEN e.questions END,
                   p.participation_id,p.candidate_id,r.candidate_name,r.class_text,r.admission_no,
                   p.authorized_device_id,d.client_number,p.entry_version,p.authorization_version,
                   coalesce(f.answer_version,g.answer_version,0),coalesce(f.paper_version,g.paper_version,p.current_paper_version),
                   coalesce(f.received_at,g.last_synced_at),f.receipt_id,k.public_key,stamp.id,
                   CASE WHEN ($1::jsonb->>p.participation_id) IS DISTINCT FROM stamp.id
                        THEN coalesce(f.frozen_answers,g.answers,'{}'::jsonb)::text END,e.paper_version,p.business_state,
                   e.grading_version,e.rule_set_id,
                   bool_and(gr.submission_id IS NOT NULL) OVER (PARTITION BY e.exam_id)
              FROM current_exams e
              LEFT JOIN exam.participations p ON p.exam_id=e.exam_id AND p.business_state IN ('waiting','answering','submitted')
              LEFT JOIN exam.candidate_roster_entries r ON r.exam_id=p.exam_id AND r.candidate_id=p.candidate_id
              LEFT JOIN exam.activation_devices d ON d.device_id=p.authorized_device_id
              LEFT JOIN exam.participation_progress g ON g.participation_id=p.participation_id AND g.entry_version=p.entry_version
              LEFT JOIN exam.final_submissions f ON f.participation_id=p.participation_id
              LEFT JOIN exam.grading_results gr ON e.ended AND gr.submission_id=f.submission_id
                   AND gr.exam_id=e.exam_id AND gr.candidate_id=p.candidate_id AND gr.grading_version=e.grading_version
              LEFT JOIN exam.emergency_answer_keys k ON k.participation_id=p.participation_id AND k.entry_version=p.entry_version
                   AND k.authorization_version=p.authorization_version AND k.device_id=p.authorized_device_id
              CROSS JOIN LATERAL (SELECT concat_ws('/',p.entry_version,p.authorization_version,
                    coalesce(g.answer_version,0),coalesce(g.paper_version,0),f.receipt_id) AS id) stamp
             ORDER BY e.exam_id,p.participation_id
            """);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(known));
        cmd.Parameters.AddWithValue(pendingExams);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var exams = new List<CollectionExam>();
        var rows = new List<CollectionStudent>();
        CollectionExam? current = null;
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(6))
            {
                if (current is not null) exams.Add(current with { Students = rows.ToArray() });
                rows.Clear();
                var questions = JsonSerializer.Deserialize<PaperQuestionStructure[]>(reader.GetString(6), Json)!;
                current = new(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2),
                    reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt64(4), reader.GetBoolean(5),
                    questions.ToDictionary(q => q.QuestionId, q => q.QuestionNo), [])
                    { Options = questions.ToDictionary(q => q.QuestionId, q => q.OptionIds.ToArray()),
                      PaperVersion = reader.GetInt64(23), GradingVersion = reader.GetInt64(25),
                      RuleSetId = reader.GetString(26), ResultsReady = reader.GetBoolean(27) };
            }
            if (reader.IsDBNull(7)) continue;
            string Text(int i) => reader.IsDBNull(i) ? "" : reader.GetString(i);
            rows.Add(new(Text(7), Text(8), Text(9), Text(10), Text(11), Text(12), Text(13),
                reader.GetInt64(14), reader.GetInt64(15), reader.GetInt64(16), reader.GetInt64(17),
                reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18),
                reader.IsDBNull(19) ? null : Text(19), reader.IsDBNull(20) ? null : reader.GetFieldValue<byte[]>(20),
                Text(21), reader.IsDBNull(22) ? null :
                    JsonSerializer.Deserialize<Dictionary<string,AnswerValue>>(Text(22), Json)) { Waiting = Text(24) == "waiting" });
        }
        if (current is not null) exams.Add(current with { Students = rows.ToArray() });
        return new(now, exams.ToArray());
    }
}
