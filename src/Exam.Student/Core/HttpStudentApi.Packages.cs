using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Exam.Contracts.Commands;
using Exam.Contracts.Common;
using Exam.Contracts.Participation;
using Exam.Contracts.Resources;
using Exam.Contracts.Student;

namespace Exam.Student.Core;

public sealed partial class HttpStudentApi : IExamPackageApi
{
    public sealed class DownloadEndpointChangedException() : HttpRequestException("可信服务器已切换，重新下载同一版本题包。");
    public Task<ApiEnvelope<InstructionsDocument>> GetInstructionsAsync(
        string preparationId, string sessionId, CancellationToken ct = default) =>
        SendAsync<InstructionsDocument>(HttpMethod.Get,
            $"/api/v1/student/instructions?preparationId={Uri.EscapeDataString(preparationId)}&sessionId={Uri.EscapeDataString(sessionId)}",
            null, true, ct);

    public Task<ApiEnvelope<ParticipationResult>> ConfirmParticipationAsync(
        ConfirmParticipationRequest request, CancellationToken ct = default) =>
        SendAsync<ParticipationResult>(HttpMethod.Post, "/api/v1/participation/confirm", request, true, ct);

    public Task<ApiEnvelope<ParticipationResult>> WithdrawParticipationAsync(
        WithdrawParticipationRequest request, CancellationToken ct = default) =>
        SendAsync<ParticipationResult>(HttpMethod.Post, "/api/v1/participation/withdraw", request, true, ct);

    public Task<ApiEnvelope<PackageUnlockMaterial>> ResolveUnlockAsync(
        PackageUnlockRequest request, CancellationToken ct = default) =>
        SendAsync<PackageUnlockMaterial>(HttpMethod.Post, "/api/v1/resources/unlock", request, true, ct);

    public Task<ApiEnvelope<CommandAcknowledgement>> AcknowledgeCommandAsync(
        AcknowledgeCommandRequest request, CancellationToken ct = default) =>
        SendAsync<CommandAcknowledgement>(HttpMethod.Post, "/api/v1/commands/acknowledgements", request, true, ct);

    public async IAsyncEnumerable<byte[]> DownloadPackageChunksAsync(
        ExamResourceDescriptor descriptor, string preparationId, string sessionId,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(preparationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (descriptor.PackageLength is <= 0 or > 1024L * 1024 * 1024 || descriptor.PaperVersion < 1)
        {
            throw new InvalidOperationException("试题包长度或版本无效。");
        }
        string path;
        long generation;
        long identityGeneration;
        lock (_connectionGate)
        {
            var resource = ResolveSameServer(descriptor.EncryptedPackageUri);
            if (!resource.AbsolutePath.StartsWith("/api/v1/resources/", StringComparison.Ordinal) ||
                resource.AbsolutePath["/api/v1/resources/".Length..].Contains('/') ||
                !string.IsNullOrEmpty(resource.Query))
            {
                throw new InvalidOperationException("题包地址不属于受支持的版本资源接口。");
            }
            path = resource.AbsoluteUri + $"?preparationId={Uri.EscapeDataString(preparationId)}&sessionId={Uri.EscapeDataString(sessionId)}";
            generation = _connectionGeneration;
            identityGeneration = _identityGeneration;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        using var response = await SendPackageWithBackoffAsync(path, identityGeneration, generation, deadline.Token, ct);
        if ((int)response.StatusCode >= 500 && await TryReconnectAsync(identityGeneration, generation, ct))
            throw new DownloadEndpointChangedException();
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict &&
            response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            await response.Content.LoadIntoBufferAsync(16384, deadline.Token);
            ApiEnvelope<object>? failure;
            try { failure = await response.Content.ReadFromJsonAsync<ApiEnvelope<object>>(_json, deadline.Token); }
            catch (System.Text.Json.JsonException error)
            { throw new HttpRequestException("题包服务器响应格式无效，请稍后重试。", error); }
            if (failure?.Error?.Code is ErrorCodes.NotActiveServer or ErrorCodes.ServiceRecovering or
                ErrorCodes.StaleServerEpoch or ErrorCodes.ReplicaUnavailable)
            {
                lock (_connectionGate)
                {
                    EnsureDownloadContext(identityGeneration, generation);
                    ValidateIdentity(failure.ServerId, failure.NodeId, failure.ServerEpoch, allowStaleStatus: true);
                }
                if (await TryReconnectAsync(identityGeneration, generation, ct)) throw new DownloadEndpointChangedException();
            }
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/vnd.huaizhou.exam-package" ||
            (response.Content.Headers.ContentLength is { } advertised && advertised != descriptor.PackageLength))
        {
            throw new HttpRequestException("试题获取失败！服务器未返回匹配的加密题包。");
        }
        var serverId = Header(response, "X-Exam-Server-Id");
        if (!long.TryParse(Header(response, "X-Exam-Server-Epoch"), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) ||
            !long.TryParse(Header(response, "X-Exam-Paper-Version"), NumberStyles.None, CultureInfo.InvariantCulture, out var version) ||
            version != descriptor.PaperVersion || string.IsNullOrWhiteSpace(Header(response, "X-Exam-Node-Id")))
        {
            throw new HttpRequestException("题包响应缺少有效的服务器身份或版本。");
        }
        bool epochChanged;
        lock (_connectionGate)
        {
            EnsureDownloadContext(identityGeneration, generation);
            ValidateIdentity(serverId, Header(response, "X-Exam-Node-Id"), epoch);
            ValidateServer(serverId, epoch);
            epochChanged = generation != _connectionGeneration;
            generation = _connectionGeneration;
        }
        if (epochChanged) TrustedEndpointChanged?.Invoke(this, EventArgs.Empty);
        // 五分钟限制用于排队。已经开始传输的题包按每次读取的空闲时间判断，避免慢链路在临近完成时中断。
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        await using var content = await response.Content.ReadAsStreamAsync(deadline.Token);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            int count;
            try { count = await content.ReadAsync(buffer, idle.Token); }
            catch (Exception error) when (error is IOException or HttpRequestException ||
                error is OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (await TryReconnectAsync(identityGeneration, generation, ct)) throw new DownloadEndpointChangedException();
                throw;
            }
            if (count == 0) { break; }
            total += count;
            if (total > descriptor.PackageLength) { throw new IOException("试题包长度超出准备记录。"); }
            lock (_connectionGate)
            {
                EnsureDownloadContext(identityGeneration, generation);
            }
            yield return buffer[..count];
        }
        lock (_connectionGate) { EnsureDownloadContext(identityGeneration, generation); }
        if (total != descriptor.PackageLength)
        {
            if (await TryReconnectAsync(identityGeneration, generation, ct)) throw new DownloadEndpointChangedException();
            throw new IOException("试题包未下载完整。");
        }
    }

    private async Task<HttpResponseMessage> SendPackageWithBackoffAsync(string path, long identityGeneration,
        long generation, CancellationToken deadline, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpRequestMessage message;
            lock (_connectionGate)
            {
                EnsureDownloadContext(identityGeneration, generation);
                message = CreateRequest(HttpMethod.Get, path, true);
            }
            using var request = message;
            HttpResponseMessage response;
            try { response = await SendTrustedAsync(request, deadline, HttpCompletionOption.ResponseHeadersRead); }
            catch (Exception error) when (error is HttpRequestException and not UntrustedServerException and not IdentityRejectedException ||
                error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                if (await TryReconnectAsync(identityGeneration, generation, cancellationToken))
                    throw new DownloadEndpointChangedException();
                throw;
            }
            // Admission returns 503 with Retry-After before the download begins. Keep the
            // same trusted node and spread competing devices across the next transfer slots.
            if (response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable ||
                response.Headers.RetryAfter is not { } retry) return response;
            response.Dispose();
            var requested = retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(1);
            var jitter = Random.Shared.Next(100, 250 << Math.Min(attempt, 4));
            var delay = TimeSpan.FromMilliseconds(Math.Clamp(requested.TotalMilliseconds, 0, 300_000) + jitter);
            try { await Task.Delay(delay, deadline); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException("题包下载排队超时，请重新获取。");
            }
        }
    }

    private void EnsureDownloadContext(long identityGeneration, long generation)
    {
        if (identityGeneration != _identityGeneration)
            throw new IdentityRejectedException("设备身份已切换，停止原题包请求；原文件已保留。");
        if (generation != _connectionGeneration) throw new DownloadEndpointChangedException();
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.SingleOrDefault() ?? string.Empty : string.Empty;
}
