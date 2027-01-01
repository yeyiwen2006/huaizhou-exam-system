using Exam.Application.Activation;
using Exam.Application.Commands;
using Exam.Application.Participation;
using Exam.Application.ServiceManagement;
using Exam.Application.Scoring;
using Exam.Application.Submissions;
using Exam.Application.Versioning;
using Exam.Contracts.Commands;
using Exam.Contracts.Versioning;
using Exam.Domain.Commands;
using Exam.Domain.Scoring;
using Exam.Domain.Submissions;
using Exam.Infrastructure.Postgres;
using Exam.Infrastructure.Postgres.Activation;
using Exam.Infrastructure.Postgres.Commands;
using Exam.Infrastructure.Postgres.HighAvailability;
using Exam.Infrastructure.Postgres.Scoring;
using Exam.Infrastructure.Postgres.Participation;
using Exam.Infrastructure.Postgres.Resources;
using Exam.Infrastructure.Postgres.Submissions;
using Exam.Infrastructure.Postgres.Versioning;
using Exam.Infrastructure.Security;
using Exam.Infrastructure.ServiceManagement;
using Exam.Server.Realtime;
using Exam.Server.Capacity;
using Npgsql;

namespace Exam.Server.Runtime;

public static class PostgresRuntimeRegistration
{
    public static NpgsqlDataSource AddPostgresExamRuntime(
        this IServiceCollection services,
        IConfiguration configuration,
        ServerIdentityOptions identity,
        bool allowUninitializedFailoverState)
    {
        var connectionString = FileRecoveryDeploymentSelection.ResolveConnection(key => configuration[key],
            identity.ServerId, identity.NodeId, identity.ServerEpoch);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "缺少 ConnectionStrings:Exam。生产服务不会退回内存存储。请通过受保护的环境配置提供 PostgreSQL 连接。");
        }

        if (!identity.IsValid())
        {
            throw new InvalidOperationException("ExamServer 的 serverId、nodeId 和 serverEpoch 必须有效。");
        }

        // 考务身份来自数据库中的考务账号与登录会话（见 PostgresOperatorAccounts），不再配置共享口令。
        services.AddSingleton<Exam.Infrastructure.Postgres.Operators.PostgresOperatorAccounts>();
        services.AddSingleton<Exam.Application.Security.IOperatorAuthenticator>(provider =>
            provider.GetRequiredService<Exam.Infrastructure.Postgres.Operators.PostgresOperatorAccounts>());

        var timeout = configuration.GetValue("Database:CommandTimeoutSeconds", 30);
        var connectionOptions = new PostgresConnectionOptions(connectionString, timeout,
            MaximumPoolSize: configuration.GetValue<int?>("Database:MaximumPoolSize"),
            MinimumPoolSize: configuration.GetValue<int?>("Database:MinimumPoolSize"),
            ConnectionTimeoutSeconds: configuration.GetValue("Database:ConnectionTimeoutSeconds", 15));
        var capacity = DatabaseCapacityOptions.Read(configuration, connectionOptions.BuildConnectionSettings().MaxPoolSize,
            production: !allowUninitializedFailoverState);
        services.AddExamCapacity(configuration, capacity);
        var dataSource = connectionOptions.CreateDataSource();
        services.AddSingleton(dataSource);
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresCandidateRosterService>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresRoomService>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresDevicePresenceService>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresDeviceDirectory>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresMonitoringService>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresEmergencyCollection>();
        services.AddBusinessConfirmation(configuration, identity, allowUninitializedFailoverState);
        services.AddSingleton<PostgresMigrationRunner>();
        services.AddSingleton<PostgresReadinessProbe>();
        services.AddSingleton<BusinessRecoveryGuard>();
        services.AddSingleton<PostgresRecoveryReadinessProbe>();
        services.AddHostedService<BusinessRecoveryWorker>();
        services.AddSingleton(provider => new NodeAuthorityGuard(dataSource, configuration, identity,
            provider.GetRequiredService<HttpClient>(), provider.GetRequiredService<IHostApplicationLifetime>()));
        if (!allowUninitializedFailoverState)
            services.AddHostedService(provider => provider.GetRequiredService<NodeAuthorityGuard>());
        services.AddSingleton(provider => new ActiveNodeGuard(dataSource, identity, allowUninitializedFailoverState,
            allowUninitializedFailoverState ? null : provider.GetRequiredService<NodeAuthorityGuard>()));
        services.AddSingleton<PostgresFailoverStateStore>();

        services.AddSingleton<IActivationPersistence, PostgresActivationPersistence>();
        services.AddSingleton<IDeviceCredentialProtector>(_ =>
            new CachedDeviceCredentialProtector(new Pbkdf2DeviceCredentialProtector()));
        services.AddSingleton<ActivationService>();
        services.AddSingleton<IDeviceCredentialValidator>(provider =>
            provider.GetRequiredService<ActivationService>());

        services.AddSingleton<IParticipationPersistence, PostgresParticipationPersistence>();
        services.AddSingleton<ICandidateRosterDirectory, PostgresCandidateRosterDirectory>();
        services.AddSingleton<IExamEntryDirectory, PostgresExamEntryDirectory>();
        services.AddSingleton<ParticipationService>();

        services.AddSingleton(new ServerNodeEnvelope(
            identity.ServerId,
            identity.NodeId,
            identity.ServerEpoch));
        services.AddSingleton<ICommandEventStore, PostgresCommandEventStore>();
        services.AddSingleton<IParticipationAccessReader, PostgresParticipationAccessReader>();
        services.AddSingleton<ReliableCommandService>();

        services.AddSingleton<ISubmissionStore, PostgresSubmissionStore>();
        // 失焦留痕：学生端补报 + 考务端汇总共用同一事务存储。
        services.AddSingleton<IFocusEventStore, PostgresFocusEventStore>();
        services.AddSingleton<FocusEventService>();
        services.AddSingleton<IGradingTaskQueue, PostgresGradingTaskQueue>();
        // 评分处理 生产后台：持久计分任务的领取、结果与输入，重算范围、专用重算队列与已发布版本对账。
        // 计分适配器和后台任务共同处理已提交答卷，并在重启后继续未完成的计分。
        services.AddSingleton<IPublishedGradingDirectory, PostgresGradingPublicationDirectory>();
        services.AddSingleton(provider => new PostgresActiveNodeWriteGuard(
            provider.GetRequiredService<ServerNodeEnvelope>(), allowUninitializedFailoverState,
            () => !allowUninitializedFailoverState && provider.GetRequiredService<NodeAuthorityGuard>().IsRetired));
        // 生产写适配器显式要求事务内主节点校验，不能采用独立模块的无门禁构造路径。
        services.AddSingleton<IGradingTaskSource>(provider => new PostgresGradingTaskSource(
            provider.GetRequiredService<NpgsqlDataSource>(), provider.GetRequiredService<PostgresActiveNodeWriteGuard>()));
        services.AddSingleton<IGradingResultStore>(provider => new PostgresGradingResultStore(
            provider.GetRequiredService<NpgsqlDataSource>(), provider.GetRequiredService<PostgresActiveNodeWriteGuard>()));
        services.AddSingleton<IGradingInputs, PostgresGradingInputs>();
        services.AddSingleton<Exam.Application.Reporting.IReportSource, Exam.Infrastructure.Postgres.Reporting.PostgresReportSource>();
        services.AddSingleton<Exam.Application.Reporting.ReportPublicationService>();
        services.AddSingleton<Exam.Server.Api.ReportExportService>();
        services.AddSingleton<IGradingScope, PostgresGradingScope>();
        services.AddSingleton<IRecalculationQueue>(provider => new PostgresRecalculationQueue(
            provider.GetRequiredService<NpgsqlDataSource>(), provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<PostgresActiveNodeWriteGuard>()));
        var gradingOptions = GradingBackgroundOptions.FromConfiguration(configuration);
        services.AddSingleton(gradingOptions);
        services.AddSingleton(provider => new GradingCoordinator(
            provider.GetRequiredService<IGradingTaskSource>(),
            provider.GetRequiredService<IGradingResultStore>(),
            provider.GetRequiredService<IGradingInputs>(),
            gradingOptions.BatchSize,
            gradingOptions.Lease,
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RecalculationScheduler>();
        // 规则发布成功后及时安排一轮重算（发布本身已提交；失败由后台循环补偿）。
        services.AddSingleton<GradingRecalculationTrigger>();
        services.AddSingleton(provider => new GradingStatusService(
            provider.GetRequiredService<IGradingInputs>(),
            provider.GetRequiredService<IGradingScope>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<GradingProcessor>();
        services.AddSingleton<RecalculationProcessor>();
        services.AddSingleton<PostgresCollectionCompletionStore>();
        services.AddSingleton<ICollectionCompletionStore>(provider => provider.GetRequiredService<PostgresCollectionCompletionStore>());
        services.AddSingleton<IAuthoritativeCollectionCompletionStore>(provider => provider.GetRequiredService<PostgresCollectionCompletionStore>());
        var maxConcurrentWrites = configuration.GetValue("Database:MaxConcurrentWrites", 32);
        if (maxConcurrentWrites is < 1 or > 1024)
            throw new InvalidOperationException("Database:MaxConcurrentWrites 必须在 1 至 1024 之间。");
        services.AddSingleton(provider => new SubmissionService(
            provider.GetRequiredService<ISubmissionStore>(), provider.GetRequiredService<IGradingTaskQueue>(),
            maxConcurrentWrites, provider.GetRequiredService<TimeProvider>(),
            accessReader: provider.GetRequiredService<IParticipationAccessReader>(),
            asyncPaperReader: provider.GetRequiredService<PostgresExamVersioningService>().GetPaperStructureAsync));
        services.AddSingleton<CollectionCompletionService>();
        services.AddSingleton<CollectionCompletionWorker>();
        services.AddHostedService<RecoveryGatedWorker<CollectionCompletionWorker>>();
        services.AddSingleton<GradingWorker>();
        services.AddHostedService<RecoveryGatedWorker<GradingWorker>>();
        services.AddSingleton<RecalculationWorker>();
        services.AddHostedService<RecoveryGatedWorker<RecalculationWorker>>();
        services.AddSingleton<PostgresExamVersioningService>();
        services.AddSingleton<IExamVersioningService>(provider=>provider.GetRequiredService<PostgresExamVersioningService>());
        services.AddSingleton<Exam.Infrastructure.Postgres.Administration.PostgresBundlePublicationService>();
        // 试题修订 源材料归档：按 (考试, 试卷版本) 保存与取回；校验器在进入发布事务之前完成核对。
        services.AddSingleton<Exam.Infrastructure.Postgres.Resources.PostgresPaperMaterialStore>();
        services.AddSingleton<Exam.Infrastructure.Packaging.PaperMaterialsVerifier>();
        services.AddSingleton<PostgresScheduleProcessor>();
        services.AddSingleton<PostgresScheduleWorker>();
        services.AddHostedService<RecoveryGatedWorker<PostgresScheduleWorker>>();
        var requiredNodeIds = configuration.GetSection("HighAvailability:RequiredNodeIds").Get<string[]>()
            ?? [identity.NodeId];
        if (requiredNodeIds.Any(string.IsNullOrWhiteSpace) ||
            requiredNodeIds.Distinct(StringComparer.Ordinal).Count() != requiredNodeIds.Length ||
            requiredNodeIds.Length is < 1 or > 2 || !requiredNodeIds.Contains(identity.NodeId, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "HighAvailability:RequiredNodeIds 须包含本机，可配置一个节点或两个不同节点。");
        }

        var encryptionPolicy = new ManagedNodeEncryptionPolicy(
            requiredNodeIds.ToHashSet(StringComparer.Ordinal));
        services.AddSingleton(encryptionPolicy);
        services.AddSingleton<Exam.Server.Api.PublicationUploadGate>();
        var nodeCertificate = new ServerCertificateSource(configuration["PackageSecurity:CertificateThumbprint"],
            configuration["PackageSecurity:CertificatePath"], configuration["PackageSecurity:CertificatePassword"]);
        services.AddSingleton<IPublicationCertificateProvider>(new CertificateStorePublicationProvider(
            requiredNodeIds.ToDictionary(node => node, node =>
            {
                var thumbprint = configuration[$"PackageSecurity:RecipientCertificates:{node}"];
                var path = configuration[$"PackageSecurity:RecipientCertificatePaths:{node}"];
                return node == identity.NodeId && string.IsNullOrWhiteSpace(path)
                    ? nodeCertificate with { Thumbprint = string.IsNullOrWhiteSpace(thumbprint) ? nodeCertificate.Thumbprint : thumbprint }
                    : new ServerCertificateSource(thumbprint, path);
            }, StringComparer.Ordinal), encryptionPolicy));
        services.AddSingleton<PackageEncryptionService>();
        services.AddSingleton<PostgresVersionedResourceStore>();
        services.AddSingleton(new PackageUnlockIdentity(identity.ServerId, identity.NodeId, identity.ServerEpoch));
        services.AddSingleton<IPackageKeyUnwrapper>(_ => new CertificateStorePackageKeyUnwrapper(
            identity.NodeId, nodeCertificate));
        services.AddSingleton(provider => new PostgresPackageUnlockService(
            provider.GetRequiredService<NpgsqlDataSource>(), provider.GetRequiredService<PackageUnlockIdentity>(),
            provider.GetRequiredService<IPackageKeyUnwrapper>(), allowUninitializedFailoverState));
        services.AddSingleton<Exam.Infrastructure.Postgres.Student.PostgresStudentDirectory>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Student.PostgresStudentExamMetadataService>();
        services.AddSingleton<Exam.Infrastructure.Postgres.Exams.PostgresExamCatalog>();
        services.AddSingleton<Exam.Infrastructure.Archives.PortableExamResources>();
        services.AddSingleton<Exam.Infrastructure.Archives.PostgresExamArchiveService>();

        if (configuration.GetValue("Backup:Enabled", false))
        {
            var backupOptions = new PostgresBackupOptions(
                Required(configuration, "Backup:PostgresBinDirectory"),
                FileRecoveryDeploymentSelection.ResolveBackupConnection(key => configuration[key], identity.ServerId, identity.NodeId, identity.ServerEpoch),
                Required(configuration, "Backup:AllowedBackupRoot"),
                Required(configuration, "Backup:RestoreStagingRoot"),
                FileRecoveryDeploymentSelection.ResolveResources(key => configuration[key], identity.ServerId, identity.NodeId, identity.ServerEpoch)
                    ?? throw new InvalidOperationException("备份资源未配置。"),
                Required(configuration, "Backup:ProtectedConfigurationDirectory"),
                TimeSpan.FromMinutes(configuration.GetValue("Backup:ToolTimeoutMinutes", 60)));
            services.AddSingleton(backupOptions);
            services.AddSingleton<IExternalProcessRunner, ExternalProcessRunner>();
            services.AddSingleton<IBackupCoordinator>(provider => new PostgresBackupCoordinator(
                provider.GetRequiredService<PostgresBackupOptions>(),
                provider.GetRequiredService<IExternalProcessRunner>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<NpgsqlDataSource>()));
        }

        var maxConnections = configuration.GetValue("Realtime:MaxConnections", 1024);
        var maxConcurrentDispatches = configuration.GetValue("Realtime:MaxConcurrentDispatches", 32);
        if (maxConnections < 300 || maxConcurrentDispatches is < 1 or > 256)
        {
            throw new InvalidOperationException(
                "Realtime:MaxConnections 至少为 300，MaxConcurrentDispatches 必须在 1 至 256 之间。");
        }

        services.AddSingleton(new RealtimeDispatchOptions(maxConnections, maxConcurrentDispatches));
        services.AddSingleton<RealtimeDeviceAuthorizer>();
        services.AddSingleton<RealtimeConnectionRegistry>();
        services.AddSingleton<PostgresDispatchCandidates>();
        services.AddSingleton<ReliableCommandDispatcher>();
        services.AddHostedService<RecoveryGatedWorker<ReliableCommandDispatcher>>();
        return dataSource;
    }

    private static string Required(IConfiguration configuration, string key) =>
        string.IsNullOrWhiteSpace(configuration[key])
            ? throw new InvalidOperationException($"启用备份时必须配置 {key}。")
            : configuration[key]!;
}

public sealed class PostgresReadinessProbe(
    NpgsqlDataSource dataSource,
    PostgresMigrationRunner migrations,
    ActiveNodeGuard activeNode,
    DatabaseCapacityProbe? capacity = null)
{
    public async Task<(bool Ready, string? Reason)> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (capacity is not null && await capacity.CheckAsync(cancellationToken) is { } capacityFailure)
                return (false, capacityFailure);
            var applied = new HashSet<string>(StringComparer.Ordinal);
            // Return the migration connection to the pool before the active-node query.
            await using (var command = dataSource.CreateCommand("SELECT migration_name FROM exam.schema_migrations;"))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    applied.Add(reader.GetString(0));
                }
            }

            var missing = migrations.GetRequiredMigrationNames().Where(name => !applied.Contains(name)).ToArray();
            if (missing.Length != 0)
            {
                return (false, $"数据库迁移未完成：{string.Join(", ", missing)}");
            }

            var active = await activeNode.CheckAsync(cancellationToken);
            return active.Allowed ? (true, null) : (false, active.Reason);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            return (false, "PostgreSQL 不可用或连接等待超时，请检查数据库服务和受保护配置。");
        }
    }
}
