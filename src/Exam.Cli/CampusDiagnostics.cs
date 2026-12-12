using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Exam.Contracts.Common;
using Exam.Contracts.HighAvailability;
using Exam.Contracts.ServiceManagement;
using Exam.Infrastructure.ServiceManagement;

/// <summary>One snapshot from the operator's workstation. No service changes or raw response dumps.</summary>
internal static class CampusDiagnostics
{
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "..", "management-connection.json");
    internal sealed record Node(string ServerId, string NodeId, Uri Management, Uri? Business);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private static readonly JsonSerializerOptions Json = JsonDefaults.Create();

    public static Node[] ReadNodes(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 8192 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("请检查考务端旁的 management-connection.json。");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file.FullName));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != root.EnumerateObject().Count())
                throw new ArgumentException();
            string? Field(string name) => root.TryGetProperty(name, out var value) ? value.GetString()?.Trim() : null;
            string Id(string name) => Field(name) is { Length: > 0 and <= 200 } value && !value.Any(char.IsControl)
                ? value : throw new ArgumentException();
            Uri Address(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                uri.Scheme == "https" && uri.Host.Length > 0 && uri.Port > 0 && uri.UserInfo.Length == 0 &&
                uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : throw new ArgumentException();
            Node Read(string id, string address, string business) => new(Id("serverId"), Id(id), Address(Field(address)),
                Field(business) is { Length: > 0 } url ? Address(url) : null);
            var first = Read("nodeId", "address", "businessAddress");
            if (Field("peerNodeId") is null && Field("peerAddress") is null && Field("peerBusinessAddress") is null)
                return [first];
            var second = Read("peerNodeId", "peerAddress", "peerBusinessAddress");
            if (first.NodeId == second.NodeId || first.Management == second.Management ||
                first.Business is not null && first.Business == second.Business) throw new ArgumentException();
            return [first, second];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new ArgumentException("连接文件格式无效。"); }
    }

    public static async Task<int> RunAsync(string path, CancellationToken token)
    {
        Node[] nodes;
        try { nodes = ReadNodes(path); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("无法读取考务连接文件。请检查 management-connection.json 是否在 Exam.Admin.exe 旁，节点名称和 HTTPS 地址是否填全。");
            return 2;
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { MaxResponseContentBufferSize = 65536, Timeout = Limit };
        Console.WriteLine($"考务机检查时间 {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}　系统 {nodes[0].ServerId}");
        var reports = await Task.WhenAll(nodes.Select(async node =>
        {
            var business = InspectAsync(() => BusinessAsync(node, http, token), token);
            var management = InspectAsync(() => ManagementAsync(node, http, token), token);
            return (Node: node.NodeId, Business: await business, Management: await management);
        }));
        foreach (var report in reports)
            Console.WriteLine($"\n[{report.Node}]\n业务　{report.Business}\n管理　{report.Management}");
        Console.WriteLine("\n备机平时不接受答题。接管前请在服务器管理核实角色，并确认旧主已关机或已隔离所有业务网络。");
        return 0;
    }

    private static async Task<string> InspectAsync(Func<Task<string>> probe, CancellationToken token)
    {
        try { return await probe(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return "8 秒内没有收到完整响应。"; }
        catch (HttpRequestException e)
        {
            return e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "找不到主机名，请查校内 DNS 和连接文件。",
                HttpRequestError.SecureConnectionError => "HTTPS 握手失败，请查证书名称、有效期、信任链和电脑时间。",
                HttpRequestError.ConnectionError => "无法连接，请查对应的服务、端口和网段访问规则。",
                _ => "连接中断、超时或返回的服务身份不符。"
            };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or ArgumentException
            or UnauthorizedAccessException or KeyNotFoundException or FormatException)
        { return "无法读取本机登录记录或服务器返回的数据，请核对部署版本和连接文件。"; }
    }

    private static async Task<string> BusinessAsync(Node node, HttpClient http, CancellationToken token)
    {
        if (node.Business is null) return "连接文件未列业务地址。重新导出文件后可检查业务端口。";
        using var reply = await http.GetAsync(new Uri(node.Business, "health/ready"), token);
        if (reply.StatusCode == HttpStatusCode.ServiceUnavailable && reply.Headers.RetryAfter is not null)
            return "请求正在排队，稍后再查。";
        if (!reply.IsSuccessStatusCode && reply.StatusCode != HttpStatusCode.ServiceUnavailable)
            return $"就绪检查返回 HTTP {(int)reply.StatusCode}，请核对业务地址。";
        using var body = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(token));
        var root = body.RootElement;
        if (!reply.IsSuccessStatusCode)
        {
            var reason = root.GetProperty("reason").GetString();
            var details = root.TryGetProperty("failedChecks", out var failed)
                ? string.Join("、", failed.EnumerateArray().Select(c => c.GetString()).Where(IsCode)) : "";
            return reason switch
            {
                "当前 PostgreSQL 处于备库或只读状态。" => "端口可达，数据库为备库或只读。请对照管理端的角色。",
                "启动恢复核对尚未通过。" => "正在核对启动数据。" + (details.Length == 0 ? "" : $"未通过的项目有 {details}。"),
                _ when reason?.StartsWith("数据库迁移", StringComparison.Ordinal) == true => "数据库升级未完成，请核对程序和数据库版本。",
                _ => "端口可达，业务尚未就绪。请查数据库、连接容量和节点角色。"
            };
        }
        if (root.GetProperty("status").GetString() != "ready" || !Matches(root, node) ||
            !root.GetProperty("serverEpoch").TryGetInt64(out var epoch) || epoch < 1)
            return "响应与配置的系统或节点不符，请核对业务地址。";
        var summary = $"就绪，节点 {node.NodeId}，代次 {epoch}。";
        var session = CliSessionStore.Load(ExamCli.BusinessSessionKind, CliSessionStore.Scope(node.Business));
        if (string.IsNullOrEmpty(session)) return summary + " 登录业务 CLI 后可查看排队和数据库等待。";
        return summary + "\n负载　" + await InspectAsync(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(node.Business, "api/v1/diagnostics/runtime"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
            using var response = await http.SendAsync(request, token);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) return "请重新登录业务 CLI。";
            if (!response.IsSuccessStatusCode) return $"本次未取到数据，HTTP {(int)response.StatusCode}。";
            using var sample = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (!Matches(sample.RootElement, node) || sample.RootElement.GetProperty("serverEpoch").GetInt64() != epoch)
                return "节点或代次变化，请重新检查。";
            var data = sample.RootElement.GetProperty("result");
            var db = data.GetProperty("databaseActivity");
            var queues = data.GetProperty("requests").EnumerateArray().Select(q =>
                $"{q.GetProperty("workload").GetString() switch { "resource" => "下载", "critical" => "交卷和指令", _ => "普通请求" }}" +
                $"排队 {q.GetProperty("queued").GetInt64()}，累计拒绝 {q.GetProperty("rejected").GetInt64()}");
            return string.Join("。", queues) + (db.GetProperty("available").GetBoolean()
                ? $"。数据库连接 {db.GetProperty("clientConnections").GetInt32()}，可见锁等待 {db.GetProperty("lockWaitingConnections").GetInt32()}。"
                : "。数据库采样不可用。");
        }, token);
    }

    private static bool Matches(JsonElement root, Node node) => root.GetProperty("serverId").GetString() == node.ServerId &&
        root.GetProperty("nodeId").GetString() == node.NodeId;
    private static bool IsCode(string? value) => value is { Length: > 0 and <= 200 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    private static async Task<string> ManagementAsync(Node node, HttpClient http, CancellationToken token)
    {
        var session = CliSessionStore.Load(ExamCli.ManagementSessionKind, CliSessionStore.Scope(node.Management, node.ServerId, node.NodeId));
        if (string.IsNullOrEmpty(session))
        {
            using var response = await http.GetAsync(new Uri(node.Management, "management/v1/service/status"), token);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return $"管理地址返回 HTTP {(int)response.StatusCode}，请核对端口。";
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return Matches(body.RootElement, node) ? "管理服务可达。用该节点的 CLI 登录后可读角色、复制和日志。" : "管理地址对应的节点与文件不符。";
        }
        using var client = new LocalManagementClient(node.Management, node.ServerId, node.NodeId, () => session, requestTimeout: Limit);
        var service = InspectAsync(async () =>
        {
            var status = await client.GetStatusAsync(token);
            if (status.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return "请重新登录该节点的管理 CLI。";
            if (status.Envelope.Result is not { } result) return "未取得业务进程状态。";
            var process = result.ProcessStatus switch
            {
                BusinessServiceStatus.Running => "业务进程运行中", BusinessServiceStatus.Stopped => "业务进程已停止",
                BusinessServiceStatus.Faulted => "业务进程异常", _ => "业务进程正在切换状态"
            };
            var backup = result.AutomaticBackup;
            return process + "。" + (backup is null ? "" :
                $" 自动备份 {backup.BackupPhase}，警告 {backup.Warnings.Count} 条。" +
                (backup.AvailableBytes is { } bytes ? $" 最近记录的可用空间 {bytes / 1073741824.0:F1} GiB。" : ""));
        }, token);
        var role = InspectAsync(async () =>
        {
            var reply = await client.GetLocalHighAvailabilityAsync(token);
            if (reply.Envelope.Result is not { State: { } state } observation || !reply.Envelope.EpochVerified)
                return "尚未核实本机角色，请查登录状态和数据库。";
            var local = state.Nodes[node.NodeId];
            var name = local.Role switch
            {
                DeploymentNodeRole.Primary => "主机", DeploymentNodeRole.Standby => "备机",
                DeploymentNodeRole.Isolated => "隔离", _ => "重建中"
            };
            var failed = observation.Checks.Where(c => !c.Passed && IsCode(c.Name)).Select(c => c.Name).ToArray();
            var replication = local.ReplicationStreaming switch { true => "复制中", false => "复制已中断", _ => "未取得复制状态" };
            return $"本机记录为{name}，代次 {state.ServerEpoch}。" +
                (!local.Reachable ? "数据库不可达。" : local.DatabaseInRecovery ? $"备库，{replication}。" : "数据库未处于恢复模式。") +
                (failed.Length == 0 ? "" : "未通过 " + string.Join("、", failed));
        }, token);
        var logs = InspectAsync(async () =>
        {
            var reply = await client.GetRuntimeLogsAsync(5, token);
            if (reply.Envelope.Result is not { } entries) return "未取得运行记录。";
            if (entries.Count == 0) return "暂无警告或错误记录。";
            return string.Join("\n      ", entries.Select(e =>
                $"{e.Timestamp.ToLocalTime():MM-dd HH:mm:ss} {(IsCode(e.Category) ? e.Category : "事件")} #{e.EventId} " +
                $"{(IsCode(e.Cause) ? e.Cause : "")} {(IsCode(e.SqlState) ? e.SqlState : "")}"));
        }, token);
        return $"{await service}\n角色　{await role}\n日志　{await logs}";
    }
}
