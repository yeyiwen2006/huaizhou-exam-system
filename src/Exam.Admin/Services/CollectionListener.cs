using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Exam.Contracts.Submissions;

namespace Exam.Admin.Services;

/// <summary>Exists only for the current logged-in desktop session. No HTTP.sys reservation,
/// firewall modification, certificate installation or independent service is required.</summary>
internal sealed class CollectionListener : IDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _cert;
    private readonly Channel<DirectAnswer> _queue = Channel.CreateBounded<DirectAnswer>(1024);
    private readonly SemaphoreSlim _capacity = new(768);
    public CollectionStation Station { get; }

    public CollectionListener(string? bindAddress = null, int port = 19741)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=exam-collection",key,HashAlgorithmName.SHA256);
        using var generated = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(7));
        _cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),null,
            X509KeyStorageFlags.UserKeySet);
        var addresses = bindAddress is not null ? [IPAddress.Parse(bindAddress)] :
            NetworkInterface.GetAllNetworkInterfaces().Where(item => item.OperationalStatus == OperationalStatus.Up)
            .SelectMany(item => item.GetIPProperties().UnicastAddresses).Select(item => item.Address)
            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) &&
                !ip.ToString().StartsWith("169.254.",StringComparison.Ordinal)).Distinct().Take(16).ToArray();
        _listener = new TcpListener(bindAddress is null ? IPAddress.Any : addresses.Single(),port);
        try { _listener.Start(512); }
        catch { _cert.Dispose(); throw; }
        Station = new(Guid.NewGuid().ToString("N"), addresses.Length == 0 ? ["127.0.0.1"] :
            addresses.Select(ip => ip.ToString()).ToArray(), ((IPEndPoint)_listener.LocalEndpoint).Port, _cert.RawData);
    }

    public async Task RunAsync(AnswerBackupStore store, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writer = PersistAsync(store, stop.Token);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!_capacity.Wait(0)) { client.Dispose(); continue; }
                _ = ReceiveAsync(client, stop.Token);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            _queue.Writer.TryComplete();
            try { await writer.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private async Task PersistAsync(AnswerBackupStore store,CancellationToken ct)
    {
        var batch = new List<DirectAnswer>();
        while (await _queue.Reader.WaitToReadAsync(ct))
        {
            await Task.Delay(45,ct);
            batch.Clear();
            while (batch.Count < 300 && _queue.Reader.TryRead(out var item)) batch.Add(item);
            try { store.Accept(batch); }
            catch (Exception)
            {
                foreach (var item in batch) item.Reply.TrySetResult(new(false));
            }
        }
    }

    private async Task ReceiveAsync(TcpClient client,CancellationToken ct)
    {
        using var socket = client;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            client.NoDelay = true;
            using var stream = new SslStream(client.GetStream(), false);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _cert },limit.Token);
            string? id = null;
            while (!ct.IsCancellationRequested)
            {
                limit.CancelAfter(TimeSpan.FromSeconds(id is null ? 15 : 600));
                var packet = await CollectionTransport.ReadAsync<SignedCopy>(stream,limit.Token);
                if (string.IsNullOrEmpty(packet.ParticipationId) || id is not null && packet.ParticipationId != id) return;
                var receipt = new TaskCompletionSource<CollectionReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                await _queue.Writer.WriteAsync(new(packet,receipt),limit.Token);
                var reply = await receipt.Task.WaitAsync(limit.Token);
                if (reply.Saved) id = packet.ParticipationId;
                await CollectionTransport.SendAsync(stream,reply,limit.Token);
            }
        }
        catch (Exception) { /* Disconnect only this device. No payload is logged. */ }
        finally { _capacity.Release(); }
    }

    public void Dispose()
    {
        _listener.Stop();
        _cert.Dispose();
    }
}
