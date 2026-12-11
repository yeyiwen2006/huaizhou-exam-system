using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using Exam.Application.Security;
using Exam.Contracts.Common;
using Exam.Contracts.Operators;
using Exam.Contracts.ServiceManagement;
using Exam.Infrastructure.HighAvailability;

namespace Exam.Management;

/// <summary>One bounded identity read from the configured peer; no database or exam-data probes.</summary>
public sealed class PeerBusinessSessionAuthenticator : IDisposable
{
    private readonly Func<string, string?> _configuration;
    private readonly string _serverId, _nodeId;
    private readonly Func<long> _epoch;
    private readonly HttpClient _http;

    public PeerBusinessSessionAuthenticator(Func<string, string?> configuration, string serverId, string nodeId,
        Func<long> epoch, HttpMessageHandler? transport = null)
    {
        _configuration = configuration; _serverId = serverId; _nodeId = nodeId; _epoch = epoch;
        _http = new(transport ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                request.RequestUri is { } uri && certificate is not null &&
                AcceptCertificate(uri, certificate.Thumbprint, errors)
        }) { Timeout = ManagementTimeouts.Read, MaxResponseContentBufferSize = 65536 };
    }

    private RetiredNodeEpoch? Retirement()
    {
        return NodeRetirementStore.ReadConfigured(_configuration, _nodeId);
    }

    public bool LocalBusinessSessionAllowed() => Retirement() is not { } retired || retired.ActiveEpoch < _epoch();

    private sealed record PeerNode(string NodeId, Uri Address);

    private bool AcceptCertificate(Uri uri, string thumbprint, SslPolicyErrors errors)
    {
        if (Peer() is not { } peer) return false;
        var management = uri.AbsolutePath == "/management/v1/identity";
        var expected = management ? ManagementAddress(peer) : peer.Address;
        if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), expected.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase)) return false;
        var prefix = $"HighAvailability:Nodes:{peer.NodeId}:";
        var pin = _configuration(prefix + (management ? "ManagementHttpsCertificateThumbprint" : "BusinessHttpsCertificateThumbprint"));
        if (!string.IsNullOrWhiteSpace(pin)) return string.Equals(thumbprint, pin, StringComparison.OrdinalIgnoreCase);
        // Previously a single pinned leaf could serve TLS and package decryption.
        // New deployments with separate certificates can use normal TLS chain and name validation.
        return errors == SslPolicyErrors.None || string.Equals(thumbprint, _configuration(prefix + "CertificateThumbprint"),
            StringComparison.OrdinalIgnoreCase);
    }

    private PeerNode? Peer()
    {
        var nodes = (_configuration("HighAvailability:RequiredNodeIds:0"), _configuration("HighAvailability:RequiredNodeIds:1"));
        var id = nodes.Item1 == _nodeId ? nodes.Item2 : nodes.Item2 == _nodeId ? nodes.Item1 : null;
        if (string.IsNullOrWhiteSpace(id) || !Uri.TryCreate(_configuration($"HighAvailability:Nodes:{id}:BusinessHttpsUrl"), UriKind.Absolute, out var address) ||
            address.Scheme != "https" || address.AbsolutePath != "/" || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            return null;
        return new(id, address);
    }

    public async Task<AuthenticatedOperator?> AuthenticateAsync(string credential, CancellationToken token)
    {
        if (Peer() is not { } peer) return null;
        var retirement = Retirement();
        if (retirement is not null && (retirement.ServerId != _serverId || retirement.NodeId != _nodeId || retirement.ActiveNodeId != peer.NodeId)) return null;
        var envelope = await ReadIdentityAsync<ApiEnvelope<OperatorAccount>>(new Uri(peer.Address, "api/v1/operators/me"), credential, token);
        return envelope is { Error: null, Result: { Status: OperatorStatus.Active } account } &&
            envelope.ServerId == _serverId && envelope.NodeId == peer.NodeId &&
            envelope.ServerEpoch >= Math.Max(_epoch(), retirement?.ActiveEpoch ?? 1)
            ? new(account.Username, account.IsAdministrator) : null;
    }

    public void Dispose() => _http.Dispose();

    private Uri ManagementAddress(PeerNode peer)
    {
        if (Uri.TryCreate(_configuration($"HighAvailability:Nodes:{peer.NodeId}:ManagementHttpsUrl"), UriKind.Absolute, out var configured) &&
            configured.Scheme == "https" && configured.AbsolutePath == "/" && configured.UserInfo.Length == 0 &&
            configured.Query.Length == 0 && configured.Fragment.Length == 0) return configured;
        return new UriBuilder(peer.Address) { Port = int.TryParse(_configuration("Management:HttpsPort"), out var port) ? port : 19443 }.Uri;
    }

    public async Task<AuthenticatedOperator?> AuthenticateManagementAsync(string sourceNodeId, string credential, CancellationToken token)
    {
        if (Peer() is not { } peer || peer.NodeId != sourceNodeId) return null;
        var envelope = await ReadIdentityAsync<ManagementEnvelope<AuthenticatedOperator>>(
            new Uri(ManagementAddress(peer), "management/v1/identity"), credential, token);
        return envelope is { Error: null, Result: { } account } && envelope.ServerId == _serverId && envelope.NodeId == sourceNodeId ? account : null;
    }

    private async Task<T?> ReadIdentityAsync<T>(Uri uri, string credential, CancellationToken token) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ManagementTimeouts.Read);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        try
        {
            using var response = await _http.SendAsync(request, deadline.Token);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) return null;
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(JsonDefaults.Create(), deadline.Token);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        { throw new TimeoutException("对端会话核验超时。", error); }
        catch (System.Text.Json.JsonException error)
        { throw new InvalidDataException("对端会话核验响应无效。", error); }
    }
}
