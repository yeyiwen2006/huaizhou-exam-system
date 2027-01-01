using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Exam.Contracts.Activation;
using Exam.Contracts.Commands;
using Exam.Contracts.Common;
using Exam.Contracts.Participation;
using Exam.Contracts.Student;
using Exam.Contracts.Submissions;

namespace Exam.Student.Core;

/// <summary>Authenticated HTTPS transport. TLS validation is never bypassed and redirects are disabled.</summary>
public sealed partial class HttpStudentApi : IStudentApi, IStudentPresenceApi, IServerTimeSampleApi, IDisposable
{
    private HttpClient _client;
    private readonly bool _usesDefaultTransport;
    private static readonly HttpRequestOptionsKey<long> RequestIdentity = new("Exam.IdentityGeneration");
    private readonly JsonSerializerOptions _json = JsonDefaults.Create();
    private DeviceRecord? _device;
    private Uri? _server;
    private string? _trustedServerId;
    private long _serverEpoch;
    private readonly object _connectionGate = new();
    private long _connectionGeneration;
    private long _identityGeneration;
    private string? _nodeId;
    private readonly SemaphoreSlim _failoverGate = new(1, 1);
    public Action<DeviceRecord>? PersistTrustedConnection { get; set; }
    public event EventHandler? TrustedEndpointChanged;

    /// <summary>
    /// 部署指纹校验失败（或证书链不受信任）时抛出；继承 HttpRequestException，
    /// 沿用各页面既有的网络异常处理路径，激活页对其给出更明确的提示。
    /// </summary>
    public sealed class UntrustedServerException : HttpRequestException
    {
        public UntrustedServerException(string message, Exception inner) : base(message, inner) { }
    }

    public HttpStudentApi() : this(null) { }

    public HttpStudentApi(HttpMessageHandler? handler)
    {
        _usesDefaultTransport = handler is null;
        _client = CreateClient(handler ?? CreateDefaultHandler(null));
    }

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    // A pool belongs to one trust context. New device/trust contexts must perform a new TLS handshake.
    private static HttpClientHandler CreateDefaultHandler(TrustedServerTopology? topology) => new()
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
            request.RequestUri is { } endpoint && (topology is not null
                ? ServerTrust.ValidateNodeCertificate(topology, endpoint, certificate, errors)
                : ServerTrust.ValidateCertificate(request, certificate, chain, errors))
    };

    public void ConfigureConnection(DeviceRecord device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(device.Host) ||
            Uri.CheckHostName(device.Host) == UriHostNameType.Unknown)
            throw new ArgumentException("服务器地址或端口无效。");

        var server = new UriBuilder(Uri.UriSchemeHttps, device.Host, device.Port).Uri;
        device.Topology?.Validate();
        if (device.Topology is { } topology && (topology.ServerId != device.ServerId ||
            !topology.Nodes.Any(node => node.Address == server) ||
            device.ActiveNodeId is not null && !topology.Nodes.Any(node => node.NodeId == device.ActiveNodeId)))
            throw new InvalidOperationException("主备逻辑身份与设备登记不一致。");
        HttpClient? retired = null;
        lock (_connectionGate)
        {
            var identityChanged = _device?.Host != device.Host || _device?.Port != device.Port ||
                _device?.DeviceId != device.DeviceId || _device?.Credential != device.Credential;
            var topologyChanged = _device?.Topology is { } previousTopology
                ? device.Topology is null || !previousTopology.Equivalent(device.Topology)
                : device.Topology is not null;
            if (!identityChanged)
            {
                if (_trustedServerId is not null && device.ServerId is not null && _trustedServerId != device.ServerId)
                    throw new InvalidOperationException("服务器身份与已验证连接不一致。");
                if (_device?.Topology is { } existingTopology && topologyChanged &&
                    (device.Topology is null || !device.Topology.Extends(existingTopology)))
                {
                    if (device.Topology is null || ServerTrust.PublicEndpoints is not { } configuredRoutes ||
                        !configuredRoutes.RebindSavedRoutes(existingTopology).Equivalent(device.Topology))
                        throw new InvalidOperationException("主备信任配置不可由连接刷新替换。");
                }
            }
            var replacement = _usesDefaultTransport && (identityChanged || topologyChanged)
                ? CreateClient(CreateDefaultHandler(device.Topology)) : null;
            if (identityChanged)
            {
                Interlocked.Exchange(ref _nextFailedPeerProbe, 0);
                _identityGeneration++;
                _connectionGeneration++;
                _serverEpoch = device.ServerEpoch;
                _trustedServerId = device.ServerId;
                _server = device.Topology?.Nodes.SingleOrDefault(node => node.NodeId == device.ActiveNodeId)?.Address ?? server;
                _nodeId = device.Topology?.Nodes.SingleOrDefault(node => node.Address == _server)?.NodeId;
            }
            else
            {
                if (topologyChanged)
                {
                    _connectionGeneration++;
                    _server = device.Topology?.Nodes.SingleOrDefault(node => node.NodeId == _nodeId)?.Address ?? _server;
                }
                _serverEpoch = Math.Max(_serverEpoch, device.ServerEpoch);
                _trustedServerId ??= device.ServerId;
                _nodeId ??= device.Topology?.Nodes.SingleOrDefault(node => node.Address == _server)?.NodeId;
            }
            var confirmedNode = identityChanged || _device is null || device.ServerEpoch > _device.ServerEpoch
                ? device.ActiveNodeId : _device.ActiveNodeId ?? device.ActiveNodeId;
            _device = device with { ServerEpoch = _serverEpoch, ActiveNodeId = confirmedNode ?? _nodeId };
            if (replacement is not null) { retired = _client; _client = replacement; }
        }
        // Cancel the old pool outside the state lock; its responses are fenced by the generation checks.
        retired?.Dispose();
    }

    public void ConfigureLoginConnection(DeviceRecord device, string host, int port)
    {
        var endpoint = new UriBuilder(Uri.UriSchemeHttps, DeviceStore.NormalizeHost(host), port).Uri;
        var node = device.Topology?.Nodes.SingleOrDefault(item => item.Address == endpoint);
        if (device.Topology is not null && node is null)
            throw new StudentIdentityException("输入的地址不在本机保存的可信服务器列表中。");
        ConfigureConnection(device);
        lock (_connectionGate)
        {
            _server = endpoint;
            _nodeId = node?.NodeId;
            // A user-requested login retry is a new attempt, even with the same
            // saved identity. Do not retain a prior background probe's backoff.
            Interlocked.Exchange(ref _nextFailedPeerProbe, 0);
            // Preserve the last confirmed primary until the selected login endpoint proves
            // its role. It may be the old primary after a previous successful takeover.
            _connectionGeneration++;
        }
    }

    public Task<ApiEnvelope<ConnectedStudentSessionResult>> ConnectAndLoginAsync(
        LoginStudentRequest request, CancellationToken ct = default) =>
        SendAsync<ConnectedStudentSessionResult>(HttpMethod.Post, "/api/v1/student/login", request, false, ct);

    public Task<ApiEnvelope<ActivationRequestResult>> SubmitActivationAsync(
        SubmitActivationRequest request, CancellationToken ct = default) =>
        SendAsync<ActivationRequestResult>(HttpMethod.Post, "/api/v1/activation/requests", request, false, ct);

    public Task<ApiEnvelope<ActivationRequestResult>> GetActivationStatusAsync(
        GetActivationStatusRequest request, CancellationToken ct = default) =>
        SendAsync<ActivationRequestResult>(HttpMethod.Post, "/api/v1/activation/status", request, false, ct);

    public Task<ApiEnvelope<ActivationResult>> ReactivateAsync(
        ReactivateDeviceRequest request, CancellationToken ct = default) =>
        SendAsync<ActivationResult>(HttpMethod.Post, "/api/v1/activation/reactivate", request, false, ct);

    public Task<ApiEnvelope<ActivationResult>> CancelActivationAsync(
        CancelOwnActivationRequest request, CancellationToken ct = default) =>
        SendAsync<ActivationResult>(HttpMethod.Post, "/api/v1/activation/cancel-own", request, false, ct);

    public Task<ApiEnvelope<StudentSessionResult>> LoginAsync(
        LoginStudentRequest request, CancellationToken ct = default) =>
        SendAsync<StudentSessionResult>(HttpMethod.Post, "/api/v1/participation/login", request, false, ct);

    public Task<ApiEnvelope<EntryPreparationResult>> PrepareEntryAsync(
        PrepareExamEntryRequest request, CancellationToken ct = default) =>
        SendAsync<EntryPreparationResult>(HttpMethod.Post, "/api/v1/participation/prepare-entry", request, true, ct);

    public Task<ApiEnvelope<ServerTimeSnapshot>> GetServerTimeAsync(CancellationToken ct = default) =>
        SendAsync<ServerTimeSnapshot>(HttpMethod.Get, "/api/v1/commands/time", null, false, ct);

    public async Task<ServerTimeSample> GetServerTimeSampleAsync(TimeProvider time, CancellationToken ct)
    {
        TimeSpan elapsed = default; long received = 0;
        var result = await SendAsync<ServerTimeSnapshot>(HttpMethod.Get, "/api/v1/commands/time", null, false, ct,
            time, (duration, timestamp) => { elapsed = duration; received = timestamp; });
        return new(result, elapsed, received);
    }

    public Task<ApiEnvelope<Exam.Contracts.Administration.DevicePresenceLease>> OpenPresenceAsync(
        Exam.Contracts.Administration.OpenDevicePresenceRequest request, CancellationToken ct = default) =>
        SendAsync<Exam.Contracts.Administration.DevicePresenceLease>(HttpMethod.Post, "/api/v1/student/presence/open", request, true, ct);

    public Task<ApiEnvelope<Exam.Contracts.Administration.DevicePresenceReceipt>> ReportPresenceAsync(
        Exam.Contracts.Administration.UpdateDevicePresenceRequest request, CancellationToken ct = default) =>
        SendAsync<Exam.Contracts.Administration.DevicePresenceReceipt>(HttpMethod.Post, "/api/v1/student/presence", request, true, ct);

    internal async Task<StationDirectory> GetCollectionStationsAsync(RegisterAnswerKey? binding, CancellationToken ct) =>
        RequireResult(await SendAsync<StationDirectory>(binding is null ? HttpMethod.Get : HttpMethod.Post,
            binding is null ? "/api/v1/student/collection-stations" : "/api/v1/student/answer-key", binding, true, ct));

    public Task<ApiEnvelope<PersistedProgress>> SyncProgressAsync(
        SyncProgressRequest request, CancellationToken ct = default) =>
        SendAsync<PersistedProgress>(HttpMethod.Put, "/api/v1/submissions/progress", request, true, ct);

    public Task<ApiEnvelope<SubmissionReceipt>> SubmitFinalAnswersAsync(
        SubmitFinalAnswersRequest request, CancellationToken ct = default) =>
        SendAsync<SubmissionReceipt>(HttpMethod.Post, "/api/v1/submissions/final", request, true, ct);

    public Task<ApiEnvelope<FocusEventsReceipt>> ReportFocusEventsAsync(
        ReportFocusEventsRequest request, CancellationToken ct = default) =>
        SendAsync<FocusEventsReceipt>(HttpMethod.Post, "/api/v1/submissions/focus-events", request, true, ct);

    public Task<ApiEnvelope<Exam.Contracts.Versioning.ExamVersionSnapshot>> ConfirmPaperReviewAsync(
        string examId, string participantId,
        Exam.Contracts.Versioning.ConfirmPaperReviewRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(examId) || string.IsNullOrWhiteSpace(participantId))
            throw new ArgumentException("确认试卷复核需要完整的考试与参加考试标识。");
        return SendAsync<Exam.Contracts.Versioning.ExamVersionSnapshot>(
            HttpMethod.Post,
            $"/api/v1/versioning/exams/{Uri.EscapeDataString(examId)}" +
            $"/participants/{Uri.EscapeDataString(participantId)}/paper-review",
            request, true, ct);
    }

    public Task<ApiEnvelope<SubmissionReceipt>> GetSubmissionReceiptAsync(
        string participationId, long entryVersion, string deviceId, long authorizationVersion,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(participationId) || string.IsNullOrWhiteSpace(deviceId) ||
            entryVersion < 1 || authorizationVersion < 1)
        {
            throw new ArgumentException("查询最终提交需要完整的参加考试与设备授权信息。");
        }

        var query = $"participationId={Uri.EscapeDataString(participationId)}" +
            $"&entryVersion={entryVersion}&deviceId={Uri.EscapeDataString(deviceId)}" +
            $"&authorizationVersion={authorizationVersion}";
        return SendAsync<SubmissionReceipt>(HttpMethod.Get, $"/api/v1/submissions/receipts?{query}", null, true, ct);
    }

    public async Task<IReadOnlyList<ExamOverview>> GetExamOverviewsAsync(
        string sessionId, CancellationToken ct = default)
    {
        var envelope = await SendAsync<IReadOnlyList<StudentExamOverview>>(
            HttpMethod.Get, $"/api/v1/student/exams?sessionId={Uri.EscapeDataString(sessionId)}", null, true, ct);
        return RequireResult(envelope).Select(exam => new ExamOverview(
            exam.ExamId, exam.Name, exam.ScheduledStart, exam.ScheduledEnd,
            exam.Subjects, exam.Lifecycle)).ToArray();
    }

    internal Uri ResolveSameServer(string path)
    {
        var server = _server ?? throw new InvalidOperationException("请先配置并验证服务器地址。");
        if (!Uri.TryCreate(server, path, out var result) || result.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(result.UserInfo) ||
            !string.IsNullOrEmpty(result.Fragment))
        {
            throw new InvalidOperationException("服务器返回了不可信的资源地址。");
        }
        if (result.GetLeftPart(UriPartial.Authority) != server.GetLeftPart(UriPartial.Authority))
        {
            // An old package descriptor may still name the prior trusted node after takeover.
            if (_device?.Topology?.Nodes.Any(node => node.Address.GetLeftPart(UriPartial.Authority) == result.GetLeftPart(UriPartial.Authority) ||
                    node.OriginAddress?.GetLeftPart(UriPartial.Authority) == result.GetLeftPart(UriPartial.Authority)) != true)
                throw new InvalidOperationException("服务器返回了不可信的资源地址。");
            result = new Uri(server, result.PathAndQuery);
        }
        return result;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, bool authenticated)
    {
        var request = new HttpRequestMessage(method, ResolveSameServer(path));
        request.Options.Set(RequestIdentity, _identityGeneration);
        if (authenticated)
        {
            var device = _device ?? throw new InvalidOperationException("设备身份尚未配置。");
            request.Headers.Add("X-Exam-Device-Id", device.DeviceId);
            request.Headers.Add("X-Exam-Device-Credential", device.Credential);
        }
        return request;
    }

    /// <summary>发送请求；TLS 层不受信任（指纹不匹配或链校验失败）时转成 UntrustedServerException。</summary>
    private async Task<HttpResponseMessage> SendTrustedAsync(HttpRequestMessage request, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        try
        {
            Task<HttpResponseMessage> pending;
            lock (_connectionGate)
            {
                if (request.Options.TryGetValue(RequestIdentity, out var identity) && identity != _identityGeneration)
                    throw new IdentityRejectedException("设备身份已切换，停止原请求。");
                pending = _client.SendAsync(request, completion, ct);
            }
            return await pending;
        }
        catch (HttpRequestException error) when (ContainsAuthenticationError(error))
        {
            throw new UntrustedServerException("服务器证书校验失败，当前节点不受信任。", error);
        }
    }

    private static bool ContainsAuthenticationError(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is System.Security.Authentication.AuthenticationException)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<ApiEnvelope<T>> SendAsync<T>(
        HttpMethod method, string path, object? body, bool authenticated, CancellationToken ct,
        TimeProvider? time = null, Action<TimeSpan, long>? observeTime = null)
    {
        // Freeze bytes once: retries must not invent request IDs or rebuild final answers.
        var bytes = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), _json);
        long identityGeneration;
        long generation;
        lock (_connectionGate) { identityGeneration = _identityGeneration; generation = _connectionGeneration; }
        var queueFull = false;
        async Task<ApiEnvelope<T>> ObserveOnceAsync(CancellationToken attemptToken)
        {
            var started = time?.GetTimestamp() ?? 0;
            var (response, retryAfter) = await SendOnceAsync<T>(method, path, bytes, authenticated, identityGeneration, attemptToken);
            // Only admission control supplies Retry-After before executing the request.
            // Spread one retry across seats without changing the request ID or answer bytes.
            // Clock and presence already have their own periodic refresh.
            if (retryAfter is { } delay && delay >= TimeSpan.Zero && delay <= TimeSpan.FromSeconds(3) &&
                typeof(T) != typeof(ServerTimeSnapshot) && typeof(T) != typeof(StationDirectory) &&
                !path.StartsWith("/api/v1/student/presence", StringComparison.Ordinal))
            {
                await Task.Delay(delay + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 751)), attemptToken);
                (response, retryAfter) = await SendOnceAsync<T>(method, path, bytes, authenticated, identityGeneration, attemptToken);
            }
            queueFull = retryAfter.HasValue;
            if (time is not null)
            {
                var received = time.GetTimestamp();
                observeTime?.Invoke(time.GetElapsedTime(started, received), received);
            }
            return response;
        }
        async Task<ApiEnvelope<T>> AttemptAsync()
        {
            bool hasPeer;
            lock (_connectionGate) hasPeer = _device?.Topology?.Nodes.Any(node => node.Address != _server) == true;
            if (typeof(T) != typeof(ServerTimeSnapshot) || !hasPeer) return await ObserveOnceAsync(ct);
            // Keep a slow, valid clock read alive while one credential-free, single-flight
            // probe checks whether the known peer has become active at a newer epoch.
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var reading = ObserveOnceAsync(pending.Token);
            Task<bool>? probing = null;
            try
            {
                await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(2), pending.Token));
                if (reading.IsCompleted) return await reading;
                probing = TryReconnectAsync(identityGeneration, generation, pending.Token);
                await Task.WhenAny(reading, probing);
                // A refused old connection must not cancel the peer that may
                // already be confirming the new primary at another port.
                if (reading.IsCompletedSuccessfully && reading.Result.IsSuccess) pending.Cancel();
                bool changed;
                try { changed = await probing; }
                catch (OperationCanceledException) when (pending.IsCancellationRequested && !ct.IsCancellationRequested) { changed = false; }
                if (changed || !IsCurrentEndpoint(generation))
                {
                    pending.Cancel();
                    return await ObserveOnceAsync(ct);
                }
                return await reading;
            }
            finally
            {
                pending.Cancel();
                // Drain the canceled old read after a verified route change. Its late
                // response must not become an unobserved exception or a second result.
                try { await reading; } catch { }
                if (probing is not null) { try { await probing; } catch { } }
            }
        }
        ApiEnvelope<T> result;
        try
        {
            result = await AttemptAsync();
        }
        catch (Exception error) when (error is HttpRequestException and not UntrustedServerException and not IdentityRejectedException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (!await TryReconnectAsync(identityGeneration, generation, ct)) throw;
            return await AttemptAsync();
        }
        if (!queueFull && result.Error?.Code is (ErrorCodes.NotActiveServer or ErrorCodes.ServiceRecovering or ErrorCodes.StaleServerEpoch or ErrorCodes.ReplicaUnavailable) &&
            await TryReconnectAsync(identityGeneration, generation, ct))
            return await AttemptAsync();
        return result;
    }

    private async Task<(ApiEnvelope<T> Response, TimeSpan? RetryAfter)> SendOnceAsync<T>(
        HttpMethod method, string path, byte[]? body, bool authenticated, long identityGeneration, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A slow link retains a bounded read; the known peer can be checked sooner.
        if (typeof(T) == typeof(ServerTimeSnapshot))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
        }
        try { return await SendOnceCoreAsync<T>(method, path, body, authenticated, identityGeneration, deadline.Token); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new HttpRequestException("可信服务器探测超时，原登记和答卷已保留。", error); }
    }

    private async Task<(ApiEnvelope<T> Response, TimeSpan? RetryAfter)> SendOnceCoreAsync<T>(
        HttpMethod method, string path, byte[]? body, bool authenticated, long identityGeneration, CancellationToken ct)
    {
        HttpRequestMessage message;
        long generation;
        lock (_connectionGate)
        {
            if (identityGeneration != _identityGeneration) throw new IdentityRejectedException("设备身份已切换，停止原请求。");
            message = CreateRequest(method, path, authenticated);
            generation = _connectionGeneration;
        }
        using var request = message;
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
        }
        using var response = await SendTrustedAsync(request, ct);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            throw new HttpRequestException("服务器重定向被拒绝，请核对可信服务器地址。");
        }
        ApiEnvelope<T>? envelope;
        try { envelope = await response.Content.ReadFromJsonAsync<ApiEnvelope<T>>(_json, ct); }
        catch (JsonException) { throw new HttpRequestException("服务器响应格式无效，请联系考务人员。"); }
        if (envelope is null || (!response.IsSuccessStatusCode && envelope.Error is null))
        {
            throw new HttpRequestException("服务器未确认操作结果，请使用原请求重试。");
        }
        lock (_connectionGate)
        {
            if (generation != _connectionGeneration)
            {
                throw new HttpRequestException("连接已切换，已忽略旧连接的响应。");
            }
            var reconnectableError = !envelope.IsSuccess && envelope.Error?.Code is
                ErrorCodes.NotActiveServer or ErrorCodes.ServiceRecovering or ErrorCodes.StaleServerEpoch or ErrorCodes.ReplicaUnavailable;
            ValidateIdentity(envelope.ServerId, envelope.NodeId, envelope.ServerEpoch, reconnectableError);
            if (envelope.IsSuccess)
            {
                if (string.IsNullOrWhiteSpace(envelope.NodeId) || envelope.Result is null)
                {
                    throw new HttpRequestException("服务器没有返回有效业务结果。");
                }
                if (envelope.Result is ServerTimeSnapshot time &&
                    time.Server != new ServerNodeEnvelope(envelope.ServerId, envelope.NodeId, envelope.ServerEpoch))
                    throw new IdentityRejectedException("服务器时间与外层身份信息不一致。");
                ValidateServer(envelope.ServerId, envelope.ServerEpoch);
                _nodeId = envelope.NodeId;
            }
        }
        if (generation != _connectionGeneration) TrustedEndpointChanged?.Invoke(this, EventArgs.Empty);
        var retryAfter = response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable &&
            envelope.Error is { Code: ErrorCodes.ServiceRecovering, Retryable: true }
            ? response.Headers.RetryAfter?.Delta : null;
        return (envelope, retryAfter);
    }

    private void ValidateServer(string serverId, long epoch)
    {
        if (string.IsNullOrWhiteSpace(serverId) || epoch < 1 ||
            (_trustedServerId is not null && !string.Equals(_trustedServerId, serverId, StringComparison.Ordinal)) ||
            epoch < _serverEpoch)
        {
            throw new IdentityRejectedException("服务器身份或服务代次不匹配，已停止处理响应。");
        }
        if (epoch > _serverEpoch && _device?.Topology is not null)
        {
            var updated = _device with { ServerEpoch = epoch, ActiveNodeId = _nodeId };
            (PersistTrustedConnection ?? throw new InvalidOperationException("主备连接缺少受保护持久化入口。"))(updated);
            _device = updated;
            _connectionGeneration++;
        }
        _trustedServerId ??= serverId;
        _serverEpoch = epoch;
    }

    internal static T RequireResult<T>(ApiEnvelope<T> envelope) =>
        envelope.IsSuccess && envelope.Result is not null ? envelope.Result
            : throw new InvalidOperationException(envelope.Error?.Message ?? "服务器未确认操作结果。");

    public void Dispose() => _client.Dispose();
}
