using Exam.Application.Commands;
using Exam.Contracts.Common;
using Exam.Domain.Common;
using Microsoft.AspNetCore.SignalR;

namespace Exam.Server.Realtime;

/// <summary>
/// Pushes due persistent commands to connected devices. PostgreSQL acknowledgement state remains
/// the reliability boundary; SignalR is only the transport.
/// </summary>
public sealed class ReliableCommandDispatcher(
    RealtimeConnectionRegistry connections,
    ReliableCommandService commands,
    RealtimeDeviceAuthorizer authorizer,
    RealtimeDispatchOptions options,
    IHubContext<ExamEventHub> hub,
    ILogger<ReliableCommandDispatcher> logger,
    Exam.Application.HighAvailability.IBusinessConfirmation? confirmation = null,
    PostgresDispatchCandidates? candidates = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var connected = connections.Snapshot();
            if (candidates is not null)
            {
                try
                {
                    connected = await candidates.FindAsync(connected, commands.GetServerTime().ServerTime, stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(error, "读取待投递指令失败，将在下一轮重试。");
                    continue;
                }
            }
            await Parallel.ForEachAsync(
                connected,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.MaxConcurrentDispatches,
                    CancellationToken = stoppingToken
                },
                async (connection, cancellationToken) =>
                    await DispatchAsync(connection, cancellationToken));
        }
    }

    private async Task DispatchAsync(
        RealtimeDeviceConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            var identity = connection.Identity;
            if (!await authorizer.IsStillAuthorizedAsync(identity, cancellationToken))
            {
                connections.Remove(connection.ConnectionId);
                await hub.Clients.Client(connection.ConnectionId)
                    .SendAsync("AuthorizationRevoked", "设备激活或参加考试授权已失效。", cancellationToken);
                return;
            }

            var result = await commands.GetDueForDeviceAsync(
                identity.ParticipationId,
                identity.EntryVersion,
                identity.DeviceId,
                identity.AuthorizationVersion,
                identity.ServerId,
                identity.ServerEpoch,
                cancellationToken);
            if (!result.IsSuccess)
            {
                if (result.ErrorCode == Exam.Contracts.Commands.CommandErrorCode.AuthorizationRevoked)
                {
                    connections.Remove(connection.ConnectionId);
                    await hub.Clients.Client(connection.ConnectionId)
                        .SendAsync("AuthorizationRevoked", result.Message, cancellationToken);
                }

                return;
            }

            var deliveries = result.Value ?? [];
            if (deliveries.Count > 0 && confirmation is not null)
                await confirmation.ConfirmAsync(cancellationToken);
            foreach (var delivery in deliveries)
            {
                await hub.Clients.Client(connection.ConnectionId)
                    .SendAsync("Command", delivery, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (DomainRuleException error) when (error.Code is ErrorCodes.NotActiveServer or
            ErrorCodes.StaleServerEpoch or ErrorCodes.ServiceRecovering)
        {
            // Leave both the device authorization and connection registered. CatchUp
            // returns the role/storage error and lets the client reconnect to authority.
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "实时指令投递失败，事件将按持久退避状态重试。ConnectionId={ConnectionId}",
                connection.ConnectionId);
        }
    }
}
