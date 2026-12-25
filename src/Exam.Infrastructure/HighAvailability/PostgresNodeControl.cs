using Exam.Application.HighAvailability;
using System.Security.Cryptography;
using System.Text;
using Exam.Contracts.HighAvailability;
using Exam.Contracts.Common;
using Exam.Contracts.ServiceManagement;
using Exam.Domain.Common;
using Exam.Infrastructure.ServiceManagement;
using Npgsql;

namespace Exam.Infrastructure.HighAvailability;

public sealed record PostgresNodeConnection(string NodeId, string ConnectionString)
{
    public string? ReplicationConnectionString { get; init; }

    internal static NpgsqlConnectionStringBuilder ReplicationSettings(NpgsqlConnectionStringBuilder management, string? replication)
    {
        if (string.IsNullOrWhiteSpace(replication)) return management;
        var settings = new NpgsqlConnectionStringBuilder(replication);
        if (!string.Equals(settings.Host, management.Host, StringComparison.OrdinalIgnoreCase) ||
            settings.Port != management.Port || settings.SslMode != management.SslMode)
            throw new IOException("复制连接须与已核实的源数据库使用相同主机、端口和 TLS 模式。");
        return settings;
    }
}

public sealed class PostgresNodeHealthProbe(
    IReadOnlyDictionary<string, PostgresNodeConnection> nodes,
    TimeProvider? timeProvider = null) : IDisposable
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<NpgsqlDataSource>> _sources = new(StringComparer.Ordinal);

    public async Task<NodeState> ObserveAsync(
        string nodeId,
        DeploymentNodeRole role,
        bool keyMaterialReady,
        bool certificateReady,
        CancellationToken cancellationToken = default)
    {
        if (!nodes.TryGetValue(nodeId, out var node))
        {
            throw new KeyNotFoundException($"未配置节点：{nodeId}");
        }

        try
        {
            var source = _sources.GetOrAdd(nodeId, _ => new Lazy<NpgsqlDataSource>(() =>
            {
                var settings = new NpgsqlConnectionStringBuilder(node.ConnectionString)
                { CommandTimeout = 5, Pooling = true, MinPoolSize = 0, MaxPoolSize = 2, ApplicationName = "Exam.Management.Health" };
                settings.Timeout = ManagementProbeConnection.ConnectionTimeout(settings);
                settings.CommandTimeout = ManagementProbeConnection.CommandTimeout(settings, settings.CommandTimeout);
                return NpgsqlDataSource.Create(settings.ConnectionString);
            })).Value;
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            const string sql = """
                SELECT pg_is_in_recovery(),
                       CASE
                           WHEN pg_is_in_recovery() AND NOT pg_is_wal_replay_paused() AND
                                pg_last_wal_receive_lsn() IS NOT NULL AND
                                pg_last_wal_replay_lsn() IS NOT NULL THEN
                               GREATEST(0, pg_wal_lsn_diff(pg_last_wal_receive_lsn(), pg_last_wal_replay_lsn()))
                           WHEN pg_is_in_recovery() THEN 9223372036854775807
                           ELSE 0
                       END,
                       EXISTS (SELECT 1 FROM pg_stat_wal_receiver WHERE status='streaming');
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var inRecovery = reader.GetBoolean(0);
            var replayLag = decimal.ToInt64(reader.GetDecimal(1));
            return new NodeState(
                nodeId,
                role,
                Reachable: true,
                inRecovery,
                replayLag,
                keyMaterialReady,
                certificateReady,
                _timeProvider.GetUtcNow()) { ReplicationStreaming = inRecovery ? reader.GetBoolean(2) : null };
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            return new NodeState(
                nodeId,
                role,
                Reachable: false,
                DatabaseInRecovery: role != DeploymentNodeRole.Primary,
                ReplayLagBytes: long.MaxValue,
                keyMaterialReady,
                certificateReady,
                _timeProvider.GetUtcNow());
        }
    }

    public void Dispose()
    { foreach (var source in _sources.Values) if (source.IsValueCreated) source.Value.Dispose(); _sources.Clear(); }
}

public interface IPostgresNodeRebuilder
{
    Task PrepareRebuildAsync(
        string nodeId,
        string sourceNodeId,
        CancellationToken cancellationToken);
}

public sealed class PostgresFailoverPlatform(
    IReadOnlyDictionary<string, PostgresNodeConnection> nodes,
    IPostgresNodeRebuilder rebuilder) : IFailoverPlatform
{
    public async Task PromoteStandbyAsync(string nodeId, CancellationToken cancellationToken)
    {
        if (!nodes.TryGetValue(nodeId, out var node))
        {
            throw new KeyNotFoundException($"未配置节点：{nodeId}");
        }

        await using var connection = new NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var recoveryCommand = new NpgsqlCommand(
                         """
                         SELECT pg_is_in_recovery() AND
                                pg_last_wal_receive_lsn() IS NOT NULL AND
                                pg_last_wal_replay_lsn() IS NOT NULL AND
                                pg_last_wal_replay_lsn() >= pg_last_wal_receive_lsn() AND
                                EXISTS
                                (
                                    SELECT 1
                                      FROM pg_stat_wal_receiver
                                     WHERE status = 'streaming'
                                       AND last_msg_receipt_time >= clock_timestamp() - interval '10 seconds'
                                );
                         """,
                         connection))
        {
            if ((bool)(await recoveryCommand.ExecuteScalarAsync(cancellationToken) ?? false) is false)
            {
                throw new InvalidOperationException("目标 PostgreSQL 节点不是已连接且完成重放的可提升备用库。");
            }
        }

        await using (var promoteCommand = new NpgsqlCommand("SELECT pg_promote(true, 60);", connection) { CommandTimeout = 65 })
        {
            if ((bool)(await promoteCommand.ExecuteScalarAsync(cancellationToken) ?? false) is false)
            {
                throw new InvalidOperationException("PostgreSQL 备用库未能在限定时间内完成提升。");
            }
        }
    }

    public Task BeginRebuildAsync(
        string nodeId,
        string sourceNodeId,
        CancellationToken cancellationToken) =>
        rebuilder.PrepareRebuildAsync(nodeId, sourceNodeId, cancellationToken);
}

public sealed record StagedNodeRebuildOptions(
    string PostgresBinDirectory,
    string StagingRoot,
    IReadOnlyDictionary<string, PostgresNodeConnection> Nodes,
    TimeSpan Timeout)
{
    public string? PrecreatedReplicationSlot { get; init; }
}

public sealed class StagedPostgresNodeRebuilder(
    StagedNodeRebuildOptions options,
    IExternalProcessRunner processRunner) : IPostgresNodeRebuilder
{
    public async Task PrepareRebuildAsync(
        string nodeId,
        string sourceNodeId,
        CancellationToken cancellationToken)
    {
        if (!options.Nodes.TryGetValue(sourceNodeId, out var source))
        {
            throw new KeyNotFoundException($"未配置重建源节点：{sourceNodeId}");
        }

        var root = Path.GetFullPath(options.StagingRoot);
        Directory.CreateDirectory(root);
        var target = PathBoundary.ResolveWithinRoot(
            root,
            Path.Combine(root, nodeId),
            "备机重建暂存目录超出允许范围。");

        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new IOException("备机重建暂存目录必须不存在或为空，不会覆盖旧数据。");
        }

        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(target);
        // The slot survives pg_basebackup until the rebuilt standby is actually started.
        // A temporary stream slot leaves a WAL recycling gap during verification/resource copy.
        var replicationSlot = options.PrecreatedReplicationSlot ?? SlotName(nodeId, target);
        if (replicationSlot.Length is < 1 or > 63 || replicationSlot.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_'))
            throw new IOException("重建复制槽名称无效。");
        var managementConnection = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        var connection = PostgresNodeConnection.ReplicationSettings(managementConnection, source.ReplicationConnectionString);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PGHOST"] = connection.Host ?? throw new InvalidOperationException("重建源数据库主机不能为空。"),
            ["PGPORT"] = connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PGUSER"] = connection.Username ?? throw new InvalidOperationException("重建源数据库用户不能为空。"),
            ["PGPASSWORD"] = connection.Password ?? string.Empty,
            ["PGAPPNAME"] = nodeId,
            ["PGOPTIONS"] = $"-c wal_sender_timeout={(int)ManagementTimeouts.ReplicationInactivity.TotalMilliseconds} -c statement_timeout=0",
            ["PGCONNECT_TIMEOUT"] = ManagementProbeConnection.ConnectionTimeout(connection).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PGSSLMODE"] = connection.SslMode switch
            {
                SslMode.VerifyCA => "verify-ca",
                SslMode.VerifyFull => "verify-full",
                _ => connection.SslMode.ToString().ToLowerInvariant()
            },
            ["PGSSLROOTCERT"] = connection.RootCertificate ?? string.Empty,
            ["PGSSLCERT"] = connection.SslCertificate ?? string.Empty,
            ["PGSSLKEY"] = connection.SslKey ?? string.Empty
        };
        if (!string.IsNullOrWhiteSpace(connection.Passfile)) environment["PGPASSFILE"] = connection.Passfile;
        List<string> arguments = ["--pgdata", target, "--write-recovery-conf", "--wal-method=stream", "--checkpoint=fast",
            "--compress=server-gzip:level=1", "--slot=" + replicationSlot, "--no-password", "--no-clean"];
        if (options.PrecreatedReplicationSlot is null) arguments.Add("--create-slot");
        ExternalProcessResult result;
        try { result = await processRunner.RunAsync(
            Path.Combine(options.PostgresBinDirectory, OperatingSystem.IsWindows() ? "pg_basebackup.exe" : "pg_basebackup"),
            arguments,
            environment,
            options.Timeout,
            cancellationToken); }
        catch (TimeoutException)
        {
            await DurableJsonFile.WriteAsync(Path.Combine(root, "basebackup-failure.json"),
                new { stage = "database-copy", kind = "timeout", message = "数据库基础备份超过复制期限。" }, CancellationToken.None);
            throw new DomainRuleException(ErrorCodes.ReplicaUnavailable, "数据库复制超过允许时限，原库未替换。", true);
        }
        if (result.ExitCode != 0)
        {
            var detail = result.StandardError;
            foreach (var credential in new[] { connection.Password, managementConnection.Password })
                if (!string.IsNullOrEmpty(credential)) detail = detail.Replace(credential, "[redacted]", StringComparison.Ordinal);
            await DurableJsonFile.WriteAsync(Path.Combine(root, "basebackup-failure.json"),
                new { stage = "database-copy", exitCode = result.ExitCode, detail }, CancellationToken.None);
            if (result.StandardError.Contains("pg_hba.conf", StringComparison.OrdinalIgnoreCase))
                throw new DomainRuleException(ErrorCodes.ReplicaUnavailable,
                    "物理复制连接被 pg_hba.conf 规则拒绝，请核对复制账号及来源地址；原备库已保留。");
            var disconnected = new[] { "connection", "timeout", "could not receive", "could not send", "unexpected EOF", "SSL SYSCALL" }
                .Any(value => result.StandardError.Contains(value, StringComparison.OrdinalIgnoreCase));
            throw new DomainRuleException(ErrorCodes.ReplicaUnavailable, disconnected
                ? "数据库复制连接中断或超时，原库未替换；可在网络恢复后重新重建。"
                : $"数据库基础备份执行失败（退出码 {result.ExitCode}），原库未替换；具体原因已保存在本机重建诊断记录。", true);
        }
    }

    internal static string SlotName(string nodeId, string target) => "exam_rebuild_" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(nodeId + "\0" + target))).ToLowerInvariant()[..40];
}
