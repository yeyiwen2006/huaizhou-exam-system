using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Exam.Application.Submissions;
using Exam.Contracts.Commands;
using Exam.Contracts.Submissions;
using Exam.Infrastructure.Postgres.Administration;
using Exam.Server.Runtime;
using Microsoft.AspNetCore.Mvc;

namespace Exam.Server.Api;

public static class EmergencyCollectionEndpoints
{
    public static void MapEmergencyCollection(this RouteGroupBuilder api)
    {
        var stations = new ConcurrentDictionary<string,(CollectionStation Station, long Seen)>();
        StationDirectory Directory()
        {
            var now = Environment.TickCount64;
            foreach (var pair in stations)
                if (now - pair.Value.Seen > 30000) stations.TryRemove(pair);
            return new(stations.Values.Select(s => s.Station).ToArray());
        }

        api.MapPost("/collection/poll", async (CollectionPoll request, [FromServices] PostgresEmergencyCollection store,
            HttpContext ctx, IConfiguration config, CancellationToken ct) =>
        {
            _ = ExamApiAccessMiddleware.RequireAuthenticatedOperator(ctx);
            if (request.Station is { } station)
            {
                if (!Guid.TryParseExact(station.Id, "N", out _) || station.Certificate is not { Length: > 0 and <= 4096 } ||
                    station.Port is < 1024 or > 65535 || station.Addresses is not { Length: > 0 and <= 16 } ||
                    station.Addresses.Any(a => !IPAddress.TryParse(a, out var ip) ||
                        ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.Equals(IPAddress.Any)))
                    return ApiEndpointResults.Error(ctx, config, ctx.TraceIdentifier, "INVALID_INPUT", "考务端的收卷地址无效。", 400);
                if (stations.Count > 64) _ = Directory();
                stations[station.Id] = (station, Environment.TickCount64);
            }
            return ApiEndpointResults.Success(ctx,config,request.RequestId,
                await store.ReadAsync(request.Known,request.PendingExams ?? [],ct));
        }).WithMetadata(new ReadOnlyObservation());

        api.MapPost("/student/answer-key", async (RegisterAnswerKey request, [FromServices] PostgresEmergencyCollection store,
            HttpContext ctx, IConfiguration config, CancellationToken ct) =>
        {
            if (request.DeviceId != ExamApiAccessMiddleware.RequireAuthenticatedDeviceId(ctx) ||
                !ValidKey(request.PublicKey) || !await store.RegisterAsync(request, ct))
                return ApiEndpointResults.Error(ctx,config,ctx.TraceIdentifier,"KEY_REJECTED","应急答卷的设备授权不匹配。",403);
            return ApiEndpointResults.Success(ctx,config,ctx.TraceIdentifier,Directory());
        });

        api.MapGet("/student/collection-stations", (HttpContext ctx, IConfiguration config) =>
        {
            _ = ExamApiAccessMiddleware.RequireAuthenticatedDeviceId(ctx);
            return ApiEndpointResults.Success(ctx,config,ctx.TraceIdentifier,Directory());
        }).WithMetadata(new ReadOnlyObservation());

        api.MapPost("/collection/forward", async (ForwardCopy request, [FromServices] PostgresEmergencyCollection store,
            [FromServices] SubmissionService service, [FromServices] ServerNodeEnvelope server,
            HttpContext ctx, IConfiguration config, CancellationToken ct) =>
        {
            _ = ExamApiAccessMiddleware.RequireAuthenticatedOperator(ctx);
            if (request.Copy is not { ParticipationId.Length: > 0 } packet ||
                await store.ReadSignedAsync(packet,server.ServerId,ct) is not { } copy)
                return ApiEndpointResults.Error(ctx,config,ctx.TraceIdentifier,"COPY_REJECTED","原答卷签名或设备授权不匹配，副本已保留。",409);
            var p = copy.Progress;
            string? receipt = null;
            if (copy.SubmissionId is not null)
            {
                var result = await service.SubmitAsync(copy.FinalRequest(),ct);
                if (!result.IsSuccess) return ApiEndpointResults.FromSubmission(ctx,config,request.RequestId,result);
                if (result.Value?.SubmissionId != copy.SubmissionId || result.Value.MatchedAnswerVersion != p.AnswerVersion)
                    return ApiEndpointResults.Error(ctx,config,request.RequestId,"COPY_CONFLICT","已有另一份正式答卷，请核对。",409);
                receipt = result.Value.ReceiptId;
            }
            else
            {
                var result = await service.SyncProgressAsync(p,ct);
                if (!result.IsSuccess) return ApiEndpointResults.FromSubmission(ctx,config,request.RequestId,result);
                if (result.Value?.AnswerVersion != p.AnswerVersion || result.Value.ParticipationId != p.ParticipationId ||
                    !PersistedProgress.SameAnswerContent(p.Answers, result.Value.Answers))
                    return ApiEndpointResults.Error(ctx,config,request.RequestId,"COPY_CONFLICT","已有不同的作答进度，请核对。",409);
            }
            return ApiEndpointResults.Success(ctx,config,request.RequestId,new CopyReceipt(p.ParticipationId,p.AnswerVersion,receipt));
        });
    }

    private static bool ValidKey(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 and <= 256 }) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var length);
            return length == bytes.Length && key.KeySize == 256;
        }
        catch (CryptographicException) { return false; }
    }
}
