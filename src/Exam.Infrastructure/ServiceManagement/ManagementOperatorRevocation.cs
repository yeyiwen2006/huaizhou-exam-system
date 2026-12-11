using Npgsql;

namespace Exam.Infrastructure.ServiceManagement;

public sealed partial class ManagementOperatorSessions
{
    public async Task WatchAccountChangesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await ObserveAccountChangesAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is NpgsqlException or TimeoutException or IOException or
                InvalidOperationException or ArgumentException or UnauthorizedAccessException) { }
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }

    private async Task ObserveAccountChangesAsync(CancellationToken token)
    {
        var selected = connectionString();
        if (string.IsNullOrWhiteSpace(selected)) return;
        var settings = new NpgsqlConnectionStringBuilder(selected)
            { Pooling = false, Timeout = 5, CommandTimeout = 5, ApplicationName = "Exam.Management.AccountChanges" };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using var marker = new NpgsqlCommand("SELECT pg_is_in_recovery(), revision FROM exam.operator_access_revision WHERE singleton", connection);
        async Task<(bool Standby, long Version)> ReadMarker()
        {
            await using var row = await marker.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) throw new InvalidDataException("缺少考务账号变更版本。");
            return (row.GetBoolean(0), row.GetInt64(1));
        }
        var (standby, version) = await ReadMarker();
        bool notified = false;
        if (!standby)
        {
            connection.Notification += (_, notice) => { if (notice.Channel == "exam_operator_status_changed") notified = true; };
            await using var listen = new NpgsqlCommand("LISTEN exam_operator_status_changed", connection);
            await listen.ExecuteNonQueryAsync(token);
        }
        bool refresh = true;
        do
        {
            if (refresh && (!_sessions.IsEmpty || File.Exists(cachePath) || Directory.Exists(cachePath + ".sessions")))
            {
                // The old writable cluster may still be reachable through the isolated
                // management network. A rebuilt streaming standby can observe the new primary.
                if (!standby && localBusinessSessionAllowed?.Invoke() == false) return;
                await _refreshGate.WaitAsync(token);
                try
                {
                    if (await RefreshFromDatabaseAsync(token) is null) return;
                }
                finally { _refreshGate.Release(); }
            }
            if (standby)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                var current = await ReadMarker();
                if (!current.Standby) return;
                refresh = current.Version != version;
                version = current.Version;
            }
            else
            {
                // A timeout only checks whether the server selection changed. No SQL or
                // account-list refresh is issued on an idle primary connection.
                await connection.WaitAsync(5000, token);
                refresh = notified;
                notified = false;
            }
        }
        while (selected == connectionString() && !token.IsCancellationRequested);
    }
}
