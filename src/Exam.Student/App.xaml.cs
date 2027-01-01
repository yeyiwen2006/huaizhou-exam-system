using System.IO;
using System.Net.Http;
using System.Windows;
using Exam.Contracts.Participation;
using Exam.Student.Core;

namespace Exam.Student;

/// <summary>
/// 登录进程显示普通窗口，考试进程接收已验证的会话并直接显示选考页。
/// </summary>
public partial class App : Application
{
    /// <summary>当前 Windows 用户的学生端数据目录。</summary>
    public static string AppDataDirectory { get; } = GetAppDataDirectory();

    private static string GetAppDataDirectory()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HuaizhouExam", "Student");
    }

    /// <summary>
    /// 部署配置（exe 旁 server.json）。null 且 ServerConfigError 为 null 表示文件未部署；
    /// ServerConfigError 非 null 表示文件存在但无效。任意时刻读取，线程安全只读。
    /// </summary>
    public static ServerEndpointConfig? ServerConfig { get; private set; }
    public static ServerEndpointConfig.LoadError? ServerConfigError { get; private set; }

    public static AppServices Services { get; } = new();

    internal StudentSessionResult? Login { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 启动即读取部署的服务器地址与信任配置；TLS 指纹 pin 在握手时生效。
        var (serverConfig, serverConfigError) = ServerEndpointConfig.Load(AppContext.BaseDirectory);
        ServerConfig = serverConfig;
        ServerConfigError = serverConfigError;
        ServerTrust.PublicEndpoints = serverConfig?.PublicEndpoints;
        if (serverConfig?.CertificateSha256 is { } thumbprint)
        {
            ServerTrust.Configure(thumbprint);
        }

        if (Login is { } session)
        {
            // 登录流程已保存最新设备登记，设备凭据无需通过进程间通道传递。
            var device = Services.DeviceStore.Load();
            if (device is null || device.DeviceId != session.DeviceId ||
                device.Status != Exam.Contracts.Activation.ActivationStatus.Active)
                throw new StudentIdentityException("设备登记与当前登录不一致，请重新登录。");
            Services.ConfigureDevice(device);
            Services.Session.OnLoggedIn(session);
            Services.StartClock();
            Services.StartPresence();
        }

        var shell = new MainWindow();
        if (Login is not null) shell.Loaded += OnShellLoaded;
        MainWindow = shell;
        shell.Show();
    }

    private static void OnShellLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is MainWindow shell) shell.Loaded -= OnShellLoaded;
        ExamDesktopSession.WindowReady();
    }

    private void OnDispatcherUnhandledException(object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        StudentCrashDiagnostics.TryWrite(AppDataDirectory, e.Exception);
        // 未知异常可能已破坏业务状态，关闭程序并保留本地恢复记录。
        if (MainWindow?.IsLoaded == true || Login is null)
            MessageBox.Show(
                "程序发生错误，即将关闭。已保存的作答内容不会丢失，请重新启动程序或联系监考人员。",
                "程序已停止当前操作",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services.StopClock();
        Services.CloseLocalState();
        if (Services.Api is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnExit(e);
    }
}

/// <summary>
/// 正式入口始终使用 HTTPS 客户端；启动优先恢复可信活动地址，首次填写默认使用 443 端口。
/// </summary>
public sealed class AppServices
{
    private CancellationTokenSource? _clockCancellation;
    private CancellationTokenSource? _presenceCancellation;
    private StudentPresenceReporter? _presence;
    private StudentExamRuntime? _presenceRuntime;
    private readonly System.Windows.Threading.DispatcherTimer _presenceTimer = new()
        { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _presenceEnabled;
    private bool _presenceBusy;
    private (string Session, string? Server, string Device, long Epoch)? _recoveryTarget;
    private CancellationTokenSource? _fixedRecovery;
    private DateTimeOffset _nextFixedRecovery;
    private string _page = "登录";
    private string? _pageExamId;
    private bool _focused = true;

    public IStudentApi Api { get; } = new HttpStudentApi();
    public StudentSession Session { get; } = new();
    public DeviceStore DeviceStore { get; } = new(App.AppDataDirectory);
    // 登录进程只需读取设备登记，答卷数据库由考试进程打开。
    private readonly Lazy<SqliteLocalStateStore> _localState =
        new(() => new(Path.Combine(App.AppDataDirectory, "state.db")));
    public SqliteLocalStateStore LocalState => _localState.Value;
    internal void CloseLocalState()
    {
        if (_localState.IsValueCreated) _localState.Value.Dispose();
    }
    public ActivationWorkflow Activation { get; }
    public ServerClock Clock { get; private set; } = new();
    public DeviceRecord? Device { get; private set; }

    public AppServices()
    {
        Activation = new ActivationWorkflow(DeviceStore, Api);
        _presenceTimer.Tick += (_, _) => RefreshPresence();
        Session.PropertyChanged += (_, _) => RefreshPresence();
        if (Api is HttpStudentApi transport)
        {
            transport.PersistTrustedConnection = record =>
            {
                // Merge transport state into the latest protected identity, never replace
                // newer activation, credential or pending-operation state with an old copy.
                var current = DeviceStore.Load(record.Host, record.Port)
                    ?? throw new DeviceStoreException("原设备登记缺失，不能切换主备连接。");
                if (current.DeviceId != record.DeviceId || current.Credential != record.Credential ||
                    current.ServerId != record.ServerId || current.Topology is null || record.Topology is null ||
                    !current.Topology.Equivalent(record.Topology) || record.ServerEpoch < current.ServerEpoch)
                    throw new DeviceStoreException("主备连接与受保护登记不一致，原记录已保留。");
                var updated = current with { ServerEpoch = record.ServerEpoch, ActiveNodeId = record.ActiveNodeId };
                DeviceStore.Save(updated);
                if (Device?.DeviceId == updated.DeviceId) Device = updated;
            };
            transport.TrustedEndpointChanged += (_, _) =>
            {
                if (_clockCancellation is { } source) _ = SynchronizeAfterTakeoverAsync(Clock, source.Token);
            };
        }
    }

    private async Task SynchronizeAfterTakeoverAsync(ServerClock clock, CancellationToken ct)
    {
        try { await clock.SynchronizeAsync(Api, ct); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException)
        { /* Keep the last trusted monotonic clock until the next successful synchronization. */ }
    }

    public void ConfigureDevice(DeviceRecord device)
    {
        var replacePresence = Device?.DeviceId != device.DeviceId || Device?.ServerId != device.ServerId ||
            Device?.Credential != device.Credential || _presenceCancellation?.IsCancellationRequested != false;
        Device = device;
        Api.ConfigureConnection(device);
        Session.OnActivationChanged(device);
        if (replacePresence)
        {
            _presenceCancellation?.Cancel();
            _presenceCancellation?.Dispose();
            _presenceCancellation = new();
            _presence = Api is IStudentPresenceApi presenceApi ? new(presenceApi) : null;
        }
        RefreshPresence();
    }

    public void StartPresence()
    {
        _presenceEnabled = true;
        _presenceTimer.Start();
        RefreshPresence();
    }

    public void SetPresencePage(string page, string? examId = null)
    {
        _page = page;
        _pageExamId = examId;
        RefreshPresence();
    }

    public void SetPresenceFocus(bool focused)
    {
        _focused = focused;
        RefreshPresence();
    }

    private void OnPresenceRuntimeChanged(object? sender, EventArgs e) => RefreshPresence();

    private StudentPresenceState ReadPresence()
    {
        var session = Session.LoginResult;
        var runtime = Session.ActiveExam;
        var examId = session is null ? null : _pageExamId ?? runtime?.Manager.ExamId;
        var page = session is null ? "登录" : _page == "登录" ? "选择考试" : _page;
        if (page == "正在答题" && runtime?.HasFixedSubmission == true) page = "回收中";
        if (!_focused && page == "正在答题") page = "正在答题（已切出）";
        if (runtime?.Answers?.Status is AnswerSessionStatus.WriteBlocked or AnswerSessionStatus.FixPending)
            page = "本地保存失败";
        var manager = runtime?.Manager;
        var download = manager?.LastError is not null ? "失败" :
            manager?.CurrentPhase == ExamPackageManager.Phase.Downloading ? "下载中" :
            runtime?.IsPaperUpdateInProgress == true ? "更新中" :
            manager?.CurrentPhase is ExamPackageManager.Phase.Downloaded or ExamPackageManager.Phase.ConfirmedWaiting or
                ExamPackageManager.Phase.Unlocked or ExamPackageManager.Phase.Ended ? "已下载" : "未下载";
        var version = runtime?.Answers?.PaperVersion ?? (download == "已下载" ? manager?.Descriptor?.PaperVersion : 0) ?? 0;
        return new(session?.SessionId, examId, page,
            examId is null ? null : runtime?.Answers?.CurrentQuestionId, examId is null ? 0 : version,
            examId is null ? "未下载" : download, runtime?.ConnectionError is not null);
    }

    private async void RefreshPresence()
    {
        ScheduleFixedRecovery();
        if (!_presenceEnabled || _presenceBusy || _presence is not { } reporter ||
            Device?.Status != Exam.Contracts.Activation.ActivationStatus.Active || _presenceCancellation is null) return;
        if (!ReferenceEquals(_presenceRuntime, Session.ActiveExam))
        {
            if (_presenceRuntime is not null) _presenceRuntime.StateChanged -= OnPresenceRuntimeChanged;
            _presenceRuntime = Session.ActiveExam;
            if (_presenceRuntime is not null) _presenceRuntime.StateChanged += OnPresenceRuntimeChanged;
        }
        _presenceBusy = true;
        var ct = _presenceCancellation.Token;
        try
        {
            await reporter.ReportAsync(ReadPresence(), ct);
            if (ReferenceEquals(reporter, _presence)) Session.PresenceStatus = reporter.Error ?? string.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { _presenceBusy = false; }
    }

    private void ScheduleFixedRecovery()
    {
        // Runtime state may be raised by a background worker. The existing UI timer also checks for login and takeover.
        if (Application.Current is { } app && !app.Dispatcher.CheckAccess()) return;
        if (!_presenceEnabled || Session.LoginResult is not { } session ||
            Device is not { Status: Exam.Contracts.Activation.ActivationStatus.Active } device || session.DeviceId != device.DeviceId)
        {
            _fixedRecovery?.Cancel();
            _recoveryTarget = null;
            return;
        }
        var target = (session.SessionId, device.ServerId, device.DeviceId, device.ServerEpoch);
        if (_recoveryTarget != target)
        {
            _fixedRecovery?.Cancel();
            _recoveryTarget = target;
            _nextFixedRecovery = DateTimeOffset.MinValue;
        }
        if (_fixedRecovery is not null || DateTimeOffset.UtcNow < _nextFixedRecovery) return;
        _fixedRecovery = new();
        _ = RecoverAsync(session, device, _fixedRecovery);
    }

    private async Task RecoverAsync(StudentSessionResult session, DeviceRecord device, CancellationTokenSource source)
    {
        try
        {
            var result = await SubmissionSyncService.RecoverFixedSubmissionsAsync(Api, LocalState, device, session, source.Token);
            if (source.IsCancellationRequested || !ReferenceEquals(Session.LoginResult, session) || Device?.ServerEpoch != device.ServerEpoch) return;
            _nextFixedRecovery = result.Retry ? DateTimeOffset.UtcNow.AddSeconds(30) : DateTimeOffset.MaxValue;
            foreach (var receipt in result.Receipts) Session.RecordSubmission(receipt);
            Session.SubmissionRecoveryStatus = result.Message;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            _fixedRecovery = null;
            source.Dispose();
        }
    }

    internal void ResumeFixedRecovery() => _nextFixedRecovery = DateTimeOffset.MinValue;

    public async Task StopPresenceAsync()
    {
        if (!_presenceEnabled) return;
        _presenceEnabled = false;
        _fixedRecovery?.Cancel();
        _recoveryTarget = null;
        _presenceTimer.Stop();
        if (_presenceRuntime is not null) _presenceRuntime.StateChanged -= OnPresenceRuntimeChanged;
        if (_presence is { } reporter && Device?.Status == Exam.Contracts.Activation.ActivationStatus.Active)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await reporter.ReportAsync(new(null, null, "已退出"), timeout.Token, disconnect: true); }
            catch (OperationCanceledException) { }
        }
        _presenceCancellation?.Cancel();
    }

    public async Task<DeviceRecord> EnsureTrustedTopologyAsync(DeviceRecord record, CancellationToken ct = default)
    {
        if (record.Status != Exam.Contracts.Activation.ActivationStatus.Active || record.Topology is not null) return record;
        if (Api is not HttpStudentApi transport) throw new StudentIdentityException("可信主备连接尚未配置。");
        var response = await transport.GetTrustedTopologyAsync(ct);
        var topology = response.IsSuccess && response.Result is not null ? response.Result
            : throw new StudentIdentityException("服务器尚未提供可核对的主备信任信息，原设备登记已保留。");
        record = record with
        {
            Topology = TrustedServerTopology.FromActivation(topology, record, response.ServerId, ServerTrust.PublicEndpoints, response.NodeId),
            ServerEpoch = response.ServerEpoch, ActiveNodeId = response.NodeId
        };
        await Task.Run(() => DeviceStore.Save(record), ct);
        return record;
    }

    public void StartClock()
    {
        StopClock();
        _clockCancellation = new CancellationTokenSource();
        _ = RunClockAsync(Clock, _clockCancellation.Token);
    }

    public void StopClock()
    {
        _clockCancellation?.Cancel();
        _clockCancellation?.Dispose();
        _clockCancellation = null;
        Clock = new ServerClock();
    }

    private async Task RunClockAsync(ServerClock clock, CancellationToken ct)
    {
        var firstInterval = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await clock.SynchronizeAsync(Api, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                // 保留最后一次可信时间；首次尚未校时的页面明确显示未同步，不采用本机墙钟。
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(firstInterval ? Random.Shared.Next(45, 61) : 60), ct);
                firstInterval = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
