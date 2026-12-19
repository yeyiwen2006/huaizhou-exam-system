namespace Exam.Infrastructure.HighAvailability;

public static class PostgresTimeline
{
    // A promotion can finish minutes before the first checkpoint on the new timeline.
    // Read the WAL writer's timeline on a primary. WAL filename functions are unavailable
    // in recovery, where the standby still uses its checkpoint and replay evidence.
    public const string CurrentIdSql = """
        CASE WHEN pg_is_in_recovery() THEN (SELECT timeline_id FROM pg_control_checkpoint())
             ELSE (pg_split_walfile_name(pg_walfile_name(pg_current_wal_flush_lsn()))).timeline_id::integer
        END
        """;
}
