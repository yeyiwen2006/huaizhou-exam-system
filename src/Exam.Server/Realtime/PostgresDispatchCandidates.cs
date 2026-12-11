using Npgsql;

namespace Exam.Server.Realtime;

/// <summary>One read per tick finds connected devices needing a delivery or a revocation check.</summary>
public sealed class PostgresDispatchCandidates(NpgsqlDataSource dataSource)
{
    public async Task<IReadOnlyList<RealtimeDeviceConnection>> FindAsync(
        IReadOnlyList<RealtimeDeviceConnection> connected, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (connected.Count == 0) return connected;
        await using var command = dataSource.CreateCommand("""
            SELECT (c.ordinality - 1)::integer
            FROM unnest($1::text[], $2::bigint[], $3::text[], $4::bigint[]) WITH ORDINALITY
                AS c(participation_id, entry_version, device_id, authorization_version, ordinality)
            LEFT JOIN exam.activation_devices d ON d.device_id = c.device_id
            LEFT JOIN exam.participations p ON p.participation_id = c.participation_id
            WHERE d.activation_status IS DISTINCT FROM 'active'
               OR p.entry_version IS DISTINCT FROM c.entry_version
               OR p.authorized_device_id IS DISTINCT FROM c.device_id
               OR p.authorization_version IS DISTINCT FROM c.authorization_version
               OR EXISTS (
                    SELECT 1 FROM exam.command_events e
                    WHERE e.participation_id = c.participation_id AND e.entry_version = c.entry_version
                      AND e.target_device_id = c.device_id AND e.target_authorization_version = c.authorization_version
                      AND e.next_delivery_at <= $5
                      AND (e.acknowledgement_result IS NULL OR e.acknowledgement_result NOT IN ('Applied', 'RejectedAsStale')));
            """);
        command.Parameters.AddWithValue(connected.Select(c => c.Identity.ParticipationId).ToArray());
        command.Parameters.AddWithValue(connected.Select(c => c.Identity.EntryVersion).ToArray());
        command.Parameters.AddWithValue(connected.Select(c => c.Identity.DeviceId).ToArray());
        command.Parameters.AddWithValue(connected.Select(c => c.Identity.AuthorizationVersion).ToArray());
        command.Parameters.AddWithValue(now);
        var candidates = new List<RealtimeDeviceConnection>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            candidates.Add(connected[reader.GetInt32(0)]);
        return candidates;
    }
}
