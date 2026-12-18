using System.Diagnostics;
using System.Threading.RateLimiting;
using Exam.Contracts.Commands;
using Exam.Contracts.Common;
using Exam.Server.Diagnostics;

namespace Exam.Server.Capacity;

// Count retained buffers by identity: many students can read the same encrypted paper.
internal sealed class ResponseBudget
{
    private readonly Dictionary<ReadOnlyMemory<byte>, int> _sending = new();
    private int _transferCount;
    private long _transferBytes;

    internal bool TryBeginTransfer(ReadOnlyMemory<byte> buffer)
    {
        lock (_sending)
        {
            if (_transferCount >= 300) return false;
            if (!_sending.TryGetValue(buffer, out var count))
            {
                if (_transferBytes + buffer.Length > 128L * 1024 * 1024) return false;
                _transferBytes += buffer.Length;
            }
            _sending[buffer] = count + 1;
            _transferCount++;
            return true;
        }
    }

    internal void EndTransfer(ReadOnlyMemory<byte> buffer)
    {
        lock (_sending)
        {
            if (--_sending[buffer] == 0)
            {
                _sending.Remove(buffer);
                _transferBytes -= buffer.Length;
            }
            _transferCount--;
        }
    }

}

public sealed class RequestAdmissionControl : IDisposable
{
    private readonly Dictionary<RequestWorkload, ConcurrencyLimiter> _limiters;
    internal ResponseBudget Packages { get; } = new();
    internal ResponseBudget Submissions { get; } = new();

    public RequestAdmissionControl(RequestCapacityOptions options)
    {
        ConcurrencyLimiter Create(int permits) => new(new ConcurrencyLimiterOptions
        {
            PermitLimit = permits, QueueLimit = options.QueueLimit, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
        _limiters = new()
        {
            [RequestWorkload.Critical] = Create(options.CriticalPermits),
            [RequestWorkload.Api] = Create(options.ApiPermits),
            [RequestWorkload.Resource] = Create(options.ResourcePermits)
        };
    }
    public ValueTask<RateLimitLease> AcquireAsync(RequestWorkload workload, CancellationToken token) =>
        _limiters[workload].AcquireAsync(1, token);
    public void Dispose() { foreach (var limiter in _limiters.Values) limiter.Dispose(); }
}

public sealed class RequestAdmissionMiddleware(RequestDelegate next)
{
    private sealed class RequestPermit(RequestWorkload workload, ResponseBudget budget, RateLimitLease lease, ExamRuntimeMetrics metrics)
    {
        private ReadOnlyMemory<byte>? _transfer;

        public void BeginTransfer(ReadOnlyMemory<byte> buffer)
        {
            if (_transfer.HasValue || !budget.TryBeginTransfer(buffer)) return;
            _transfer = buffer;
            metrics.Active(workload, -1);
            lease.Dispose();
        }

        public void Finish()
        {
            if (_transfer is { } buffer) budget.EndTransfer(buffer);
            else
            {
                metrics.Active(workload, -1);
                lease.Dispose();
            }
        }
    }

    public static void BeginResponseTransfer(HttpContext context, ReadOnlyMemory<byte> buffer) =>
        context.Features.Get<RequestPermit>()?.BeginTransfer(buffer);

    public async Task InvokeAsync(HttpContext context, RequestAdmissionControl admission, RequestCapacityOptions options,
        ExamRuntimeMetrics metrics, ServerNodeEnvelope server)
    {
        var workload = RequestWorkloadClassifier.Classify(context.Request);
        // Upgraded SignalR connections have their own lifetime and bounded registry. Do not hold an API permit for hours.
        if (workload == RequestWorkload.Unrestricted) { await next(context); return; }
        var started = Stopwatch.GetTimestamp();
        var outcome = "failure";
        try
        {
            RateLimitLease? lease = null;
            string? rejectionReason = null;
            var queued = Stopwatch.GetTimestamp();
            metrics.Queued(workload, 1);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(options.QueueTimeoutFor(context.Request));
                lease = await admission.AcquireAsync(workload, timeout.Token);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                outcome = "cancelled";
            }
            catch (OperationCanceledException)
            {
                rejectionReason = "queue_timeout";
            }
            finally
            {
                metrics.Queued(workload, -1);
                metrics.QueueDuration(workload, Stopwatch.GetElapsedTime(queued).TotalSeconds);
            }
            if (lease is null)
            {
                if (outcome == "cancelled") return;
                outcome = "rejected";
                await RejectAsync(context, metrics, server, workload, rejectionReason!);
                return;
            }
            if (!lease.IsAcquired)
            {
                lease.Dispose();
                outcome = "rejected";
                await RejectAsync(context, metrics, server, workload, "queue_full");
                return;
            }
            metrics.Active(workload, 1);
            var budget = workload == RequestWorkload.Resource ? admission.Packages : admission.Submissions;
            var permit = new RequestPermit(workload, budget, lease, metrics);
            context.Features.Set(permit);
            try
            {
                await next(context);
                outcome = context.RequestAborted.IsCancellationRequested ? "cancelled" :
                    context.Response.StatusCode < 400 ? "success" : "failure";
            }
            finally
            {
                context.Features.Set<RequestPermit>(null);
                permit.Finish();
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        { outcome = "cancelled"; }
        finally { metrics.Duration(workload, Stopwatch.GetElapsedTime(started).TotalSeconds, outcome); }
    }

    private static Task RejectAsync(HttpContext context, ExamRuntimeMetrics metrics, ServerNodeEnvelope server,
        RequestWorkload workload, string reason)
    {
        metrics.Rejected(workload, reason);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";
        return context.Response.WriteAsJsonAsync(new ApiEnvelope<object>(server.ServerId, server.NodeId, server.ServerEpoch,
            context.TraceIdentifier, null, new ApiError(ErrorCodes.ServiceRecovering,
                "服务器当前请求已达处理上限，本次尚未进入业务处理。请保留原请求标识与内容，稍后重试。", Retryable: true)),
            JsonDefaults.Create(), context.RequestAborted);
    }
}
