using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using Exam.Contracts.Submissions;

namespace Exam.Student.Core;

/// <summary>Each station consumes the newest durable snapshot at its own pace. A slow seat,
/// a missing station or a lost business connection never blocks the normal submission queue.</summary>
internal sealed class StudentCollection(StudentExamRuntime runtime, HttpStudentApi api, DeviceRecord device, string folder)
{
    private volatile SignedCopy? _current;
    private volatile SignedCopy? _received;
    private volatile SignedCopy? _final;
    public bool FinalReceived => _final is not null && ReferenceEquals(_final, _received);
    private readonly Dictionary<string,(CollectionStation Station, CancellationTokenSource Lifetime)> _peers = [];

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var key = OpenKey(folder);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var directory = RefreshDirectoryAsync(key.ExportSubjectPublicKeyInfo(), lifetime.Token);
            try
            {
                long lastVersion = 0;
                string? lastFinal = null;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var answers = runtime.Answers;
                        var fixedRecord = lastFinal is null && runtime.HasFixedSubmission ? runtime.FixedSubmission : null;
                        if (answers?.Status == AnswerSessionStatus.PermissionDenied ||
                            runtime.Manager.CurrentPhase == ExamPackageManager.Phase.Revoked) return;
                        if (fixedRecord is not null && fixedRecord.SubmissionId != lastFinal &&
                            fixedRecord is { RequestId: not null, ParticipationId: not null, DeviceId: not null })
                        {
                            var p = new SyncProgressRequest(fixedRecord.RequestId, runtime.Manager.ExamId, runtime.Manager.CandidateId,
                                fixedRecord.ParticipationId, fixedRecord.EntryVersion, fixedRecord.DeviceId, fixedRecord.AuthorizationVersion,
                                fixedRecord.AnswerVersion, fixedRecord.PaperVersion, fixedRecord.FrozenAnswers, null);
                            _current = _final = SignedCopy.Sign(new(device.ServerId!, p, fixedRecord.CreatedAt, fixedRecord.SubmissionId), key);
                            lastFinal = fixedRecord.SubmissionId;
                        }
                        else if (lastFinal is null && answers is not null && answers.PublicProgressVersion > lastVersion &&
                                 await runtime.LoadPendingSnapshotAsync(ct) is { RequestId: not null, ParticipationId: not null, DeviceId: not null } s)
                        {
                            var p = new SyncProgressRequest(s.RequestId, s.ExamId, s.CandidateId, s.ParticipationId,
                                s.EntryVersion, s.DeviceId, s.AuthorizationVersion, s.AnswerVersion, s.PaperVersion,
                                s.Answers, s.CurrentQuestionId);
                            _current = SignedCopy.Sign(new(device.ServerId!, p, s.SavedAt, null), key);
                            lastVersion = s.AnswerVersion;
                        }
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { /* The primary local store reports write failures. */ }
                    await Task.Delay(450, ct);
                }
            }
            finally
            {
                lifetime.Cancel();
                await directory;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* The normal business path and local submission record remain independent. */ }
    }

    private async Task RefreshDirectoryAsync(byte[] publicKey, CancellationToken ct)
    {
        (string Id, long Entry, long Auth, long Epoch)? enrolled = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (runtime.Manager.Participation is { } p && p.AuthorizedDeviceId == device.DeviceId)
                    {
                        var identity = (p.ParticipationId, p.EntryVersion, p.AuthorizationVersion, runtime.Manager.Server?.ServerEpoch ?? 0);
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(6));
                        var directory = await api.GetCollectionStationsAsync(enrolled == identity ? null :
                            new(device.DeviceId, p.ParticipationId, p.EntryVersion, p.AuthorizationVersion, publicKey), deadline.Token);
                        enrolled = identity;
                        UpdateStations(directory.Stations, ct);
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A failed refresh must preserve the last authenticated address list.
                    enrolled = null;
                }
                await Task.Delay(Random.Shared.Next(9000, 14000), ct);
            }
        }
        finally
        {
            foreach (var peer in _peers.Values) { peer.Lifetime.Cancel(); peer.Lifetime.Dispose(); }
        }
    }

    private void UpdateStations(CollectionStation[] stations, CancellationToken ct)
    {
        foreach (var (id, peer) in _peers.ToArray())
        {
            if (stations.Any(s => s.Id == id && s.Port == peer.Station.Port &&
                s.Certificate.AsSpan().SequenceEqual(peer.Station.Certificate) && s.Addresses.SequenceEqual(peer.Station.Addresses))) continue;
            peer.Lifetime.Cancel();
            peer.Lifetime.Dispose();
            _peers.Remove(id);
        }
        foreach (var station in stations)
        {
            if (_peers.ContainsKey(station.Id)) continue;
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _peers.Add(station.Id, (station, stop));
            _ = FollowAsync(station, stop.Token);
        }
    }

    private async Task FollowAsync(CollectionStation station, CancellationToken ct)
    {
        var index = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                while (_current is null) await Task.Delay(400,ct);
                using var socket = new TcpClient { NoDelay = true };
                var endpoint = IPAddress.Parse(station.Addresses[index++ % station.Addresses.Length]);
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connect.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(endpoint, station.Port, connect.Token);
                using var stream = new SslStream(socket.GetStream(), false,
                    (_, cert, _, _) => cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(station.Certificate));
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "exam-collection" }, connect.Token);
                connect.CancelAfter(Timeout.InfiniteTimeSpan);
                SignedCopy? delivered = null;
                while (!ct.IsCancellationRequested)
                {
                    var packet = _current;
                    if (packet is not null && !ReferenceEquals(packet, delivered))
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(7));
                        await CollectionTransport.SendAsync(stream, packet, timeout.Token);
                        var reply = await CollectionTransport.ReadAsync<CollectionReply>(stream, timeout.Token);
                        if (reply.Saved)
                        {
                            delivered = packet;
                            if (ReferenceEquals(packet, _final)) _received = packet;
                        }
                        else { delivered = null; await Task.Delay(1400,ct); }
                    }
                    await Task.Delay(300,ct);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(Random.Shared.Next(1200,2600),ct); }
                catch (OperationCanceledException) { return; }
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
        }
    }

    private static ECDsa OpenKey(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "answer-signing.protected");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            if (File.Exists(path))
            {
                var decoded = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                try { key.ImportPkcs8PrivateKey(decoded, out _); }
                finally { CryptographicOperations.ZeroMemory(decoded); }
            }
            else
            {
                var bytes = key.ExportPkcs8PrivateKey();
                try
                {
                    var temp = path + "." + Guid.NewGuid().ToString("N");
                    File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
                    File.Move(temp, path);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            return key;
        }
        catch { key.Dispose(); throw; }
    }
}
