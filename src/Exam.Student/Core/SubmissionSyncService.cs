using System.IO;
using System.Net.Http;
using Exam.Contracts.Common;
using Exam.Contracts.Participation;
using Exam.Contracts.Submissions;

namespace Exam.Student.Core;

public enum SubmissionSyncPhase
{
    Idle, Progressing, Uploading, WaitingRetry, Confirmed, Blocked,
}

public sealed record SubmissionSyncStatusChangedEventArgs(SubmissionSyncPhase Phase);

/// <summary>
/// 上传已在本地落盘的完整快照，重试及进程恢复始终使用其原请求标识。
/// 答案写入串行，失焦和复核记录单独补报。只有匹配且已在本机保留的服务器回执才能确认成功。
/// </summary>
public sealed class SubmissionSyncService(
    IStudentApi api, StudentExamRuntime runtime, DeviceRecord device, TimeProvider? timeProvider = null,
    ServerClock? clock = null, FocusTracker? focus = null) : IAsyncDisposable
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(20);
    private static readonly System.Text.Json.JsonSerializerOptions UploadJson = JsonDefaults.Create();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _roundGate = new(1, 1);
    private readonly SemaphoreSlim _uploadsGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _sync = new();
    private TaskCompletionSource _idle = CompletedSource();
    private Task? _disposeTask;
    private int _operations;
    private bool _runStarted;
    private bool _disposed;
    private SubmissionSyncPhase _phase;
    private string _statusText = "同步服务尚未启动。";
    private SubmissionReceipt? _confirmedReceipt;
    private SubmissionReceipt? _receiptToSave;
    private long _receiptToSaveEpoch;
    private bool _allowFixedAfterProgressBlock;
    private PendingSnapshot? _syncedSnapshot;
    private long? _progressChangedAt;
    private long _syncedAt;
    private int _uploadRetryCount;
    private volatile bool _finalUploadFailed;
    internal bool FinalUploadFailed => _finalUploadFailed && _phase != SubmissionSyncPhase.Blocked;
    private long _observedFocusRevision = -1;
    private (long Version, AnswerSessionStatus Status, bool Fixed, bool Ended, bool Revoked) _observedState;

    public event EventHandler<SubmissionSyncStatusChangedEventArgs>? StatusChanged;
    public SubmissionSyncPhase Phase => _phase;
    public string StatusText => _statusText;
    public SubmissionReceipt? ConfirmedReceipt => _confirmedReceipt;

    public Task RunAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runStarted) throw new InvalidOperationException("同步循环不能重复启动。");
            _runStarted = true;
            EnterOperation();
            return RunCoreAsync(ct);
        }
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var clockTask = SynchronizeClockAsync(linked.Token);
        var uploadsTask = RunUploadsAsync(linked.Token);
        runtime.SynchronizationStateChanged += OnRuntimeStateChanged;
        runtime.SubmissionRetryRequested += OnSubmissionRetryRequested;
        try
        {
            while (!linked.IsCancellationRequested)
            {
                var delay = await RoundAsync(linked.Token, combineEdits: true).ConfigureAwait(false);
                await _wake.WaitAsync(delay, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        finally
        {
            runtime.SynchronizationStateChanged -= OnRuntimeStateChanged;
            runtime.SubmissionRetryRequested -= OnSubmissionRetryRequested;
            linked.Cancel();
            try { await Task.WhenAll(clockTask, uploadsTask).ConfigureAwait(false); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            finally { ExitOperation(); }
        }
    }

    private async Task SynchronizeClockAsync(CancellationToken ct)
    {
        if (clock is null) return;
        using var timer = new PeriodicTimer(ProgressInterval);
        do
        {
            try { await clock.SynchronizeAsync(api, ct).ConfigureAwait(false); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is
                HttpRequestException or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                // 校时失败不产生开考/结束指令，也不能阻塞独立的交卷写入回合。
            }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    /// <summary>显式请求一个立即回合；自动循环仍按返回间隔退避。</summary>
    public Task KickAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnterOperation();
            return KickCoreAsync(ct);
        }
    }

    private async Task KickCoreAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try { await Task.WhenAll(RoundAsync(linked.Token), UploadRoundAsync(linked.Token)).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    private async Task<TimeSpan> RoundAsync(CancellationToken ct, bool combineEdits = false)
    {
        await _roundGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_phase == SubmissionSyncPhase.Confirmed || _phase == SubmissionSyncPhase.Blocked &&
                (!_allowFixedAfterProgressBlock || !runtime.HasFixedSubmission && runtime.Answers?.HasPendingSubmission != true))
                return Timeout.InfiniteTimeSpan;
            // 固定答卷不恢复编辑。保留原载荷，由服务器在同一事务中核对连续保留本设备的裁决。
            if (runtime.FixedSubmission is { } fixedRecord)
                return await SyncFixedAsync(fixedRecord, ct).ConfigureAwait(false);
            if (runtime.Manager.CurrentPhase == ExamPackageManager.Phase.Revoked ||
                runtime.Answers?.Status == AnswerSessionStatus.PermissionDenied)
                return await BlockAsync("当前设备或本地记录没有有效授权，已停止自动上传，请联系考务人员核对。");

            if (runtime.Answers?.HasPendingSubmission == true)
            {
                await runtime.RetryLocalSaveAsync(ct).ConfigureAwait(false);
                if (runtime.Answers.HasPendingSubmission)
                {
                    SetPhase(SubmissionSyncPhase.WaitingRetry, "答卷已经冻结，固定内容尚未落盘；保留原标识并重试本地保存。");
                    return TimeSpan.FromSeconds(5);
                }
            }
            if (runtime.FixedSubmission is { } record)
                return await SyncFixedAsync(record, ct).ConfigureAwait(false);
            return await SyncProgressAsync(ct, combineEdits).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or
            TimeoutException or OperationCanceledException or UnauthorizedAccessException or System.Data.Common.DbException or
            System.Text.Json.JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return ScheduleRetry("网络或本地存储尚未恢复，原记录已保留");
        }
        finally { _roundGate.Release(); }
    }

    private async Task RunUploadsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pending = await UploadRoundAsync(ct).ConfigureAwait(false);
            await Task.Delay(pending ? RetryInterval : ProgressInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> UploadRoundAsync(CancellationToken ct)
    {
        await _uploadsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (runtime.UploadStorage is not { } storage) return false;
            var uploads = await storage.Store.LoadUploadsAsync(storage.Key, 200, ct).ConfigureAwait(false);
            if (uploads.Count == 0) return false;
            if (runtime.Manager.Participation is not { } participant) return true;
            var context = new AnswerSessionContext(participant.ParticipationId, participant.EntryVersion,
                participant.AuthorizationVersion, runtime.Manager.Descriptor?.PaperVersion ?? 0, device.DeviceId);
            return await FlushUploadsAsync(api, storage.Store, storage.Key, context, uploads, ct,
                runtime.ReviewUploadFinished).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && IsUploadError(error))
        {
            // Keep the outbox for retry. Its network status cannot change an answer or receipt.
            return true;
        }
        finally { _uploadsGate.Release(); }
    }

    // The exam page closes as soon as a final receipt is saved. On the selection page,
    // retry its remaining records under the same server, candidate and device, including after a restart.
    public static async Task<bool> RetryConfirmedUploadsAsync(IStudentApi api, ILocalStateStore store,
        DeviceRecord device, StudentSessionResult session, CancellationToken ct)
    {
        if (device.ServerId is not { Length: > 0 } serverId || device.DeviceId != session.DeviceId) return false;
        var pending = false;
        foreach (var examId in session.ExamIds)
        {
            ct.ThrowIfCancellationRequested();
            var candidateId = session.CandidateIdsByExam?.GetValueOrDefault(examId) ?? session.Candidate.CandidateId;
            var key = new LocalStateKey(serverId, examId, candidateId);
            try
            {
                var uploads = await store.LoadUploadsAsync(key, 200, ct).ConfigureAwait(false);
                if (uploads.Count == 0) continue;
                var submission = await store.LoadFixedSubmissionAsync(key, ct).ConfigureAwait(false);
                if (submission?.Receipt is not { } receipt || receipt.ExamId != examId || receipt.CandidateId != candidateId ||
                    submission.DeviceId != device.DeviceId || receipt.ParticipationId != submission.ParticipationId) continue;
                var context = new AnswerSessionContext(receipt.ParticipationId, submission.EntryVersion,
                    submission.AuthorizationVersion, submission.PaperVersion, device.DeviceId);
                pending |= await FlushUploadsAsync(api, store, key, context, uploads, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && IsUploadError(error)) { pending = true; }
        }
        return pending;
    }

    private static bool IsUploadError(Exception error) => error is HttpRequestException or IOException or
        InvalidOperationException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or
        System.Data.Common.DbException or System.Text.Json.JsonException;

    public sealed record RecoveryResult(IReadOnlyList<SubmissionReceipt> Receipts, bool Retry, string Message);

    public static async Task<RecoveryResult> RecoverFixedSubmissionsAsync(IStudentApi api, ILocalStateStore store,
        DeviceRecord device, StudentSessionResult session, CancellationToken ct)
    {
        var receipts = new List<SubmissionReceipt>();
        if (device.ServerId is not { Length: > 0 } serverId || device.DeviceId != session.DeviceId ||
            store is not ISubmissionReceiptStore receiptStore) return new(receipts, false, string.Empty);
        var retry = false;
        var confirmed = 0;
        string? problem = null;
        foreach (var examId in session.ExamIds)
        {
            ct.ThrowIfCancellationRequested();
            var candidateId = session.CandidateIdsByExam is { } ids ? ids.GetValueOrDefault(examId) : session.Candidate.CandidateId;
            if (string.IsNullOrWhiteSpace(candidateId)) continue;
            var key = new LocalStateKey(serverId, examId, candidateId);
            try
            {
                var record = await store.LoadFixedSubmissionAsync(key, ct).ConfigureAwait(false);
                if (record is null || record.DeviceId != device.DeviceId) continue;
                if (record.Receipt is not null && record.ConfirmedServerEpoch > 0 && record.ConfirmedServerEpoch >= device.ServerEpoch)
                {
                    receipts.Add(record.ReceiptChanges.LastOrDefault()?.Receipt ?? record.Receipt);
                    continue;
                }
                // Sending the original immutable request lets the current primary both restore a missing
                // submission and compare the actual saved answers after checking the device's authorization.
                var response = await api.SubmitFinalAnswersAsync(FixedRequest(record, examId, candidateId, reconcile: true), ct)
                    .ConfigureAwait(false);
                if (response is not { IsSuccess: true, Result: { } receipt })
                {
                    var temporary = response?.Error is null or { Retryable: true } or { Code: ErrorCodes.NotFound or ErrorCodes.ServiceRecovering };
                    retry |= temporary;
                    problem ??= $"考试 {examId} 的固定答卷已保留。{response?.Error?.Message ?? "服务器暂不可用。"}" +
                        (temporary ? "系统将重试。" : "请联系考务人员核对。");
                    continue;
                }
                if (response.ServerId != serverId || response.ServerEpoch < Math.Max(1, device.ServerEpoch) ||
                    receipt.MatchedAnswerVersion != record.AnswerVersion ||
                    !SubmissionReceiptValidation.Matches(receipt, record, examId, candidateId))
                {
                    problem ??= $"考试 {examId} 的回执未能核对原答卷内容或服务器代次，原件已保留，请联系考务人员。";
                    continue;
                }
                var saved = await receiptStore.SaveSubmissionReceiptAsync(key, receipt, response.ServerEpoch, ct).ConfigureAwait(false);
                if (!saved.Succeeded)
                {
                    retry = true;
                    problem ??= $"考试 {examId} 的回执尚未保存在本机。{saved.Error}";
                    continue;
                }
                receipts.Add(receipt with { MatchedAnswerVersion = null });
                confirmed++;
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException)
            {
                problem ??= $"考试 {examId} 的本机恢复记录不完整或与原答卷不一致，请联系考务人员核对。";
            }
            catch (Exception error) when (!ct.IsCancellationRequested && IsUploadError(error))
            {
                retry = true;
                problem ??= $"考试 {examId} 的固定答卷尚未完成核对，系统将在网络或本机存储恢复后重试。";
            }
        }
        return new(receipts, retry, problem ?? (confirmed == 0 ? string.Empty : $"已在当前服务器核对并保存 {confirmed} 份交卷回执。"));
    }

    /// <summary>
    /// 发件箱补报：失焦事件批量上报（按事件幂等），复核确认逐版本上报（按版本幂等）。
    /// 明确的不可重试拒绝视为服务端终态：删除记录不再重发；临时失败保留待下轮。
    /// 返回是否仍有未确认记录。
    /// </summary>
    private static async Task<bool> FlushUploadsAsync(IStudentApi api, ILocalStateStore store, LocalStateKey key,
        AnswerSessionContext context, IReadOnlyList<PendingUploadRecord> uploads, CancellationToken ct,
        Action<long,string?>? reviewFinished = null)
    {
        async Task DeleteUploadQuietlyAsync(string id)
        {
            try { await store.DeleteUploadAsync(key, id, ct).ConfigureAwait(false); }
            catch (Exception error) when (!ct.IsCancellationRequested && IsUploadError(error)) { }
        }

        var focusPayloads = new List<StudentExamRuntime.PendingFocusEventPayload>();
        var focusIds = new List<string>();
        foreach (var item in uploads)
        {
            if (!string.Equals(item.Kind, "focus", StringComparison.Ordinal)) continue;
            try
            {
                var payload = System.Text.Json.JsonSerializer.Deserialize<StudentExamRuntime.PendingFocusEventPayload>(
                    item.Payload, UploadJson);
                if (payload is null || string.IsNullOrWhiteSpace(payload.EventId) ||
                    (payload.EventId != item.ItemId && item.ItemId != $"{payload.EventId}:{payload.DurationMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}") ||
                    payload.DurationMilliseconds < 0 ||
                    payload.RegainedAt < payload.LostAt)
                    throw new System.Text.Json.JsonException("载荷不完整。");
                focusPayloads.Add(payload);
                focusIds.Add(item.ItemId);
            }
            catch (System.Text.Json.JsonException)
            {
                // 损坏载荷无法被服务器接受，删除以免永久阻塞其余补报。
                await DeleteUploadQuietlyAsync(item.ItemId).ConfigureAwait(false);
            }
        }

        if (focusPayloads.Count > 0)
        {
            if (context.PaperVersion < 1) return true;
            var request = new ReportFocusEventsRequest(RequestIds.New(), key.ExamId, key.CandidateId,
                context.ParticipationId, context.EntryVersion, context.DeviceId!, context.AuthorizationVersion,
                context.PaperVersion, focusPayloads.GroupBy(payload => payload.EventId, StringComparer.Ordinal)
                    .Select(group => group.MaxBy(payload => payload.DurationMilliseconds)!)
                    .Select(payload => new ReportedFocusLossEvent(
                    payload.EventId, payload.LostAt, payload.RegainedAt, payload.DurationMilliseconds)).ToArray());
            var response = await api.ReportFocusEventsAsync(request, ct).ConfigureAwait(false);
            var receipt = response?.Result;
            var accepted = response is { IsSuccess: true } && receipt is not null &&
                receipt.ExamId == key.ExamId && receipt.CandidateId == key.CandidateId &&
                receipt.ParticipationId == context.ParticipationId && receipt.PaperVersion == context.PaperVersion &&
                receipt.AcceptedEventIds is not null &&
                new HashSet<string>(receipt.AcceptedEventIds, StringComparer.Ordinal)
                    .SetEquals(request.Events.Select(item => item.EventId));
            if (accepted || IsDefinitiveRejection(response?.Error))
            {
                foreach (var id in focusIds)
                    await DeleteUploadQuietlyAsync(id).ConfigureAwait(false);
            }
        }

        foreach (var item in uploads)
        {
            if (!string.Equals(item.Kind, "review", StringComparison.Ordinal)) continue;
            StudentExamRuntime.ReviewConfirmationPayload? payload;
            try
            {
                payload = System.Text.Json.JsonSerializer.Deserialize<StudentExamRuntime.ReviewConfirmationPayload>(
                    item.Payload, UploadJson);
                if (payload is null || payload.PaperVersion < 1 || string.IsNullOrWhiteSpace(payload.RequestId))
                    throw new System.Text.Json.JsonException("载荷不完整。");
            }
            catch (System.Text.Json.JsonException)
            {
                await DeleteUploadQuietlyAsync(item.ItemId).ConfigureAwait(false);
                continue;
            }
            var bindingChanged = payload.ParticipationId is not null &&
                (payload.ParticipationId != context.ParticipationId || payload.DeviceId != context.DeviceId ||
                 payload.EntryVersion != context.EntryVersion || payload.AuthorizationVersion != context.AuthorizationVersion);
            if (bindingChanged)
            {
                await FinishReviewAsync("参加考试的授权已变化，原设备的复核记录保留在本机。");
                continue;
            }
            var request = new Exam.Contracts.Versioning.ConfirmPaperReviewRequest(
                key.ExamId, context.ParticipationId, payload.PaperVersion, payload.RequestId,
                context.DeviceId!, context.EntryVersion, context.AuthorizationVersion);
            var response = await api.ConfirmPaperReviewAsync(
                key.ExamId, context.ParticipationId, request, ct).ConfigureAwait(false);
            if (response is { IsSuccess: true, Result: { } result } && result.ExamId == key.ExamId &&
                result.Participants is { } participants && participants.TryGetValue(context.ParticipationId, out var participant) &&
                participant is not null && participant.ParticipantId == context.ParticipationId &&
                participant.InstalledPaperVersion == payload.PaperVersion &&
                participant.PaperUpdateState == Exam.Contracts.Versioning.PaperUpdateState.Updated)
                await FinishReviewAsync(null);
            else if (IsDefinitiveRejection(response?.Error))
                await FinishReviewAsync(response!.Error!.Code);
            else
                return true;

            async Task FinishReviewAsync(string? error)
            {
                var saved = await store.FinishPaperReviewUploadAsync(key, item.ItemId, payload.PaperVersion, error, ct)
                    .ConfigureAwait(false);
                if (saved.Succeeded) reviewFinished?.Invoke(payload.PaperVersion, error);
            }
        }

        return await store.LoadUploadsAsync(key, 1, ct).ConfigureAwait(false) is { Count: > 0 };
    }

    private static bool IsDefinitiveRejection(ApiError? error) =>
        error is { Retryable: false } && error.Code != ErrorCodes.ServiceRecovering;

    private async Task<TimeSpan> SyncProgressAsync(CancellationToken ct, bool combineEdits)
    {
        var answers = runtime.Answers;
        if (runtime.IsPaperUpdateInProgress) return TimeSpan.FromSeconds(1);
        if (answers?.Status != AnswerSessionStatus.Active || runtime.Manager.ExamEnded ||
            runtime.Manager.CurrentPhase != ExamPackageManager.Phase.Unlocked)
        {
            SetPhase(SubmissionSyncPhase.Idle, "当前没有可上报的答题进度。");
            return RetryInterval;
        }
        lock (_sync)
        {
            if (combineEdits && _progressChangedAt is { } changed)
            {
                var remaining = TimeSpan.FromMilliseconds(400) - _time.GetElapsedTime(changed);
                if (remaining > TimeSpan.Zero) return remaining;
            }
            _progressChangedAt = null;
        }
        // 同一 SQLite 事务验证身份、版本、答案和导航；不用多个可能跨版本的属性读拼装载荷。
        var snapshot = _syncedSnapshot is { } previous && answers.PublicProgressVersion <= previous.AnswerVersion
            ? previous : await runtime.LoadPendingSnapshotAsync(ct).ConfigureAwait(false);
        if (answers.Status != AnswerSessionStatus.Active || runtime.HasFixedSubmission || runtime.Manager.ExamEnded)
            return TimeSpan.Zero;
        if (runtime.IsPaperUpdateInProgress ||
            (snapshot is not null && snapshot.PaperVersion != answers.PaperVersion))
            return TimeSpan.FromSeconds(1); // 读取快照期间恰好提交新版，重读而不是永久封锁同步。
        var participation = runtime.Manager.Participation;
        if (snapshot is null || participation is null || string.IsNullOrWhiteSpace(snapshot.RequestId) ||
            snapshot.ExamId != runtime.Manager.ExamId || snapshot.CandidateId != runtime.Manager.CandidateId ||
            snapshot.ParticipationId != participation.ParticipationId || snapshot.EntryVersion != participation.EntryVersion ||
            snapshot.DeviceId != device.DeviceId || snapshot.AuthorizationVersion != participation.AuthorizationVersion ||
            snapshot.PaperVersion != runtime.Manager.Descriptor?.PaperVersion)
            return await BlockAsync("可靠快照与当前参加考试、设备或版本不一致，原记录已保留，请核对后恢复。");

        // 复焦只触发原答案快照的幂等核对，不伪造同版本新写入，也不宣称已保存失焦事件。
        var focusRevision = focus?.Revision ?? 0;
        var focusChanged = focus is not null && focusRevision != _observedFocusRevision;
        if (_syncedSnapshot?.RequestId == snapshot.RequestId && !focusChanged)
        {
            var remaining = ProgressInterval - _time.GetElapsedTime(_syncedAt);
            if (remaining > TimeSpan.Zero) return remaining;
        }
        var request = new SyncProgressRequest(snapshot.RequestId, snapshot.ExamId, snapshot.CandidateId,
            snapshot.ParticipationId!, snapshot.EntryVersion, snapshot.DeviceId!, snapshot.AuthorizationVersion,
            snapshot.AnswerVersion, snapshot.PaperVersion, snapshot.Answers, snapshot.CurrentQuestionId);
        // 固定答卷落盘后只取消旧进度请求，立即让出串行写入位置给原交卷请求。
        using var progress = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.ProgressLifetime);
        ApiEnvelope<PersistedProgress> response;
        try { response = await api.SyncProgressAsync(request, progress.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (runtime.HasFixedSubmission && !ct.IsCancellationRequested)
        { return TimeSpan.Zero; }
        if (runtime.HasFixedSubmission) return TimeSpan.Zero;
        if (response is { IsSuccess: true, Result: { } saved })
        {
            if (saved.ExamId != request.ExamId || saved.CandidateId != request.CandidateId ||
                saved.ParticipationId != request.ParticipationId || saved.EntryVersion != request.EntryVersion ||
                saved.DeviceId != request.DeviceId || saved.AuthorizationVersion != request.AuthorizationVersion ||
                saved.PaperVersion != request.PaperVersion || saved.AnswerVersion != request.AnswerVersion ||
                saved.CurrentQuestionId != request.CurrentQuestionId || saved.LastSyncedAt == default ||
                saved.Answers is null || !SameAnswers(request.Answers, saved.Answers))
                return await BlockAsync("服务器返回的进度与本次可靠快照不一致，已停止自动写入并保留原记录。");
            _syncedSnapshot = snapshot;
            _syncedAt = _time.GetTimestamp();
            _observedFocusRevision = focusRevision; // 不把等待回执期间的新失焦算作已处理。
            SetPhase(SubmissionSyncPhase.Progressing,
                $"答题进度已由服务器确认（版本 {saved.AnswerVersion}）；每 60 秒重报原快照，新修改及时上报。");
            return ProgressInterval;
        }
        // A station can have relayed the next committed edit while this older request was in flight.
        // Retry only a newly saved snapshot. A conflict on the latest edit still needs attention.
        if (response?.Error?.Code == ErrorCodes.VersionConflict && answers.PublicProgressVersion > request.AnswerVersion)
            return TimeSpan.Zero;
        return await HandleErrorAsync(response?.Error, "进度尚未同步", progress: true).ConfigureAwait(false);
    }

    private async Task<TimeSpan> SyncFixedAsync(FixedSubmissionRecord record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.RequestId) || string.IsNullOrWhiteSpace(record.SubmissionId) ||
            string.IsNullOrWhiteSpace(record.ParticipationId) || record.EntryVersion < 1 || record.AuthorizationVersion < 1 ||
            record.PaperVersion < 1 || record.DeviceId != device.DeviceId)
            return await BlockAsync("原固定答卷的身份或请求标识不完整，不能生成替代身份上传，请联系考务人员。");
        if (_receiptToSave is { } pendingReceipt)
            return await AcceptReceiptAsync(pendingReceipt, _receiptToSaveEpoch, record, ct).ConfigureAwait(false);

        SetPhase(SubmissionSyncPhase.Uploading, "正在上传原固定答卷并等待服务器持久化回执……");
        var request = FixedRequest(record, runtime.Manager.ExamId, runtime.Manager.CandidateId);
        var response = await api.SubmitFinalAnswersAsync(request, ct).ConfigureAwait(false);
        if (response is { IsSuccess: true, Result: { } receipt })
            return await AcceptReceiptAsync(receipt, response.ServerEpoch, record, ct).ConfigureAwait(false);
        if (response?.Error?.Code == ErrorCodes.AlreadySubmitted)
        {
            SetPhase(SubmissionSyncPhase.Uploading, "正在查询并核对服务器原回执……");
            var found = await api.GetSubmissionReceiptAsync(record.ParticipationId, record.EntryVersion,
                record.DeviceId, record.AuthorizationVersion, ct).ConfigureAwait(false);
            if (found is { IsSuccess: true, Result: { } original })
                return await AcceptReceiptAsync(original, 0, record, ct).ConfigureAwait(false);
            // 临时查询失败不等于发现不同答卷，必须保留原请求继续退避。
            return await HandleErrorAsync(found?.Error, "尚未取得可核对的原回执").ConfigureAwait(false);
        }
        return await HandleErrorAsync(response?.Error, "尚未取得交卷回执").ConfigureAwait(false);
    }

    private static SubmitFinalAnswersRequest FixedRequest(FixedSubmissionRecord record, string examId, string candidateId,
        bool reconcile = false) => new(record.RequestId!, record.SubmissionId, examId, candidateId, record.ParticipationId!,
            record.EntryVersion, record.DeviceId!, record.AuthorizationVersion, record.PaperVersion, record.FrozenAnswers)
        { AnswerVersion = record.AnswerVersion, ReconcileReceipt = reconcile };

    private async Task<TimeSpan> AcceptReceiptAsync(SubmissionReceipt receipt, long epoch, FixedSubmissionRecord record, CancellationToken ct)
    {
        if (!SubmissionReceiptValidation.Matches(receipt, record, runtime.Manager.ExamId, runtime.Manager.CandidateId) ||
            receipt.MatchedAnswerVersion is { } version && version != record.AnswerVersion)
            return await BlockAsync("服务器回执与原考试、考生、参加考试、提交或试卷版本不一致，已停止自动重试；原答卷保留，请人工核对。");
        _finalUploadFailed = false;
        _receiptToSave = receipt;
        _receiptToSaveEpoch = epoch;
        var saved = await runtime.SaveSubmissionReceiptAsync(receipt, epoch, ct).ConfigureAwait(false);
        if (!saved.Succeeded) return ScheduleRetry("服务器已收卷，但原回执尚未可靠保存在本机；正在重试保存");
        _confirmedReceipt = receipt with { MatchedAnswerVersion = null };
        _receiptToSave = null;
        SetPhase(SubmissionSyncPhase.Confirmed, $"交卷成功：服务器回执 {receipt.ReceiptId} 已确认并保留。");
        return Timeout.InfiniteTimeSpan;
    }

    private async Task<TimeSpan> HandleErrorAsync(ApiError? error, string context, bool progress = false)
    {
        if (error?.Code == ErrorCodes.AuthorizationRevoked)
        {
            await runtime.RevokeSubmissionAuthorizationAsync().ConfigureAwait(false);
            return await BlockAsync("服务器已撤销当前设备授权，已停止作答和自动上传；原答卷保留，请联系考务人员。");
        }
        if (!progress && error?.Code == ErrorCodes.NotFound)
            return ScheduleRetry("服务器暂未找到原参加考试记录或回执，原固定答卷已保留。请联系考务人员，恢复后将继续补交");
        if (error is not null && !error.Retryable && error.Code != ErrorCodes.ServiceRecovering)
            return await BlockAsync($"{context}（{error.Message}）；原记录保留，请联系考务人员。",
                allowFixed: progress && error.Code is (ErrorCodes.VersionConflict or ErrorCodes.AlreadySubmitted or ErrorCodes.NotFound));
        return ScheduleRetry($"{context}（{error?.Message ?? "服务器暂不可用"}）");
    }

    private async Task<TimeSpan> BlockAsync(string message, bool allowFixed = false)
    {
        _allowFixedAfterProgressBlock = allowFixed;
        if (runtime.Answers is { } answers) await answers.SuspendAsync(message).ConfigureAwait(false);
        SetPhase(SubmissionSyncPhase.Blocked, message);
        return Timeout.InfiniteTimeSpan;
    }

    private TimeSpan ScheduleRetry(string message)
    {
        // 仅正式交卷请求的失败可开放应急退出。进度上报失败或本地回执保存失败均不算。
        if (_phase == SubmissionSyncPhase.Uploading && _receiptToSave is null) _finalUploadFailed = true;
        var delay = RetryInterval;
        if (runtime.HasFixedSubmission)
        {
            // After a school-wide outage, do not send every frozen paper again on the same second.
            var maximum = Math.Min(3 << _uploadRetryCount, 60);
            delay = TimeSpan.FromSeconds(maximum * (0.8 + 0.2 * Random.Shared.NextDouble()));
            _uploadRetryCount = Math.Min(_uploadRetryCount + 1, 5);
        }
        SetPhase(SubmissionSyncPhase.WaitingRetry, $"{message}；约 {Math.Ceiling(delay.TotalSeconds)} 秒后重试。");
        return delay;
    }

    private void OnRuntimeStateChanged(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            var state = (runtime.Answers?.PublicProgressVersion ?? 0, runtime.Answers?.Status ?? AnswerSessionStatus.NotStarted,
                runtime.HasFixedSubmission, runtime.Manager.ExamEnded,
                runtime.Manager.CurrentPhase == ExamPackageManager.Phase.Revoked);
            if (_disposed || state == _observedState) return;
            if (state.Item1 != _observedState.Version && state.Item2 == AnswerSessionStatus.Active && !state.Item3)
                _progressChangedAt ??= _time.GetTimestamp();
            _observedState = state;
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    private void OnSubmissionRetryRequested(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            if (!_disposed && _wake.CurrentCount == 0) _wake.Release();
        }
    }

    private void SetPhase(SubmissionSyncPhase phase, string text)
    {
        _phase = phase;
        _statusText = text;
        // This is a worker notification. UI subscribers dispatch through their own view,
        // rather than an unrelated or stopped Application.Current dispatcher.
        if (!_disposed) StatusChanged?.Invoke(this, new(phase));
    }

    private static bool SameAnswers(IReadOnlyDictionary<string, AnswerValue> expected, IReadOnlyDictionary<string, AnswerValue> actual) =>
        expected.Count == actual.Count && expected.All(pair => actual.TryGetValue(pair.Key, out var value) &&
            value is not null && value.Kind == pair.Value.Kind && value.OptionIds is not null &&
            pair.Value.OptionIds.SequenceEqual(value.OptionIds, StringComparer.Ordinal));

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    private void EnterOperation()
    {
        if (_operations++ == 0) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void ExitOperation()
    {
        lock (_sync) { if (--_operations == 0) _idle.TrySetResult(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                _lifetime.Cancel();
                _disposeTask = DisposeCoreAsync(_idle.Task);
            }
            return new(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(Task idle)
    {
        // 等所有循环和已接纳的 Kick（包括正在排队者）退出后才释放同步原语。
        await idle.ConfigureAwait(false);
        _roundGate.Dispose();
        _uploadsGate.Dispose();
        _wake.Dispose();
        _lifetime.Dispose();
    }
}
