using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace Flux.Core.RemoteNodes;

// Internal bridge only for the existing optional TLS adapter. No HTTP-supplied identity.
internal interface IRemoteHttpsHost
{
    SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate);
    Task<HttpResponseMessage> HandleAuthenticatedAsync(string hash,HttpRequestMessage request,CancellationToken ct);
    Task StopAsync();
    bool AcceptsRoute(string? path);
}

/// <summary>One immutable, explicitly selected completed session and one approved client. No model or file service.</summary>
public sealed class RemoteSessionHost : IAsyncDisposable, IRemoteHttpsHost
{
    private static readonly JsonSerializerOptions WireJson = new() { Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object _gate = new();
    private readonly Guid _nodeId,_sessionId;
    private readonly string _head;
    private byte[]? _snapshot;
    private string? _client;
    private readonly HashSet<Guid> _seen = [];
    private readonly DateTimeOffset _expires;
    private bool _stopped;

    public RemoteSessionHost(Guid nodeId,SessionHandoff session,bool userApproved=false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        if (nodeId==Guid.Empty) throw new ArgumentException();
        _snapshot=SessionHandoffCodec.Encode(session);
        (_nodeId,_sessionId,_head)=(nodeId,session.SessionId,session.HeadSha256);
        _expires=DateTimeOffset.UtcNow.AddMinutes(10);
    }

    public void ApproveDevice(X509Certificate2 client,bool userApproved=false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        if (client.NotBefore>DateTime.Now || client.NotAfter<=DateTime.Now) throw new ArgumentException();
        lock (_gate)
        {
            if (_stopped || _client!=null || _expires<=DateTimeOffset.UtcNow) throw new InvalidOperationException("Session offer is unavailable.");
            _client=RemoteNodeTransport.Fingerprint(client);
        }
    }

    private bool Authorized(string hash) => !_stopped && _snapshot!=null && _client==hash && _expires>DateTimeOffset.UtcNow;
    public SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey) throw new ArgumentException();
        return new()
        {
            ServerCertificate=certificate,ClientCertificateRequired=true,
            EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,AllowRenegotiation=false,
            CertificateChainPolicy=new X509ChainPolicy { DisableCertificateDownloads=true,RevocationMode=X509RevocationMode.Offline },
            RemoteCertificateValidationCallback=(_,peer,_,errors)=>
            {
                if (peer==null || errors!=SslPolicyErrors.None) return false;
                lock (_gate) return Authorized(RemoteNodeTransport.Fingerprint(peer));
            }
        };
    }

    bool IRemoteHttpsHost.AcceptsRoute(string? path) => path is RemoteHostProtocol.Status or RemoteHostProtocol.Session;
    Task<HttpResponseMessage> IRemoteHttpsHost.HandleAuthenticatedAsync(string hash,HttpRequestMessage request,CancellationToken ct)
        => HandleAuthenticatedAsync(hash,request,ct);

    internal async Task<HttpResponseMessage> HandleAuthenticatedAsync(string hash,HttpRequestMessage request,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Method!=HttpMethod.Post || request.RequestUri is not { IsAbsoluteUri:true } uri ||
            uri.Scheme!="https" || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="" ||
            uri.AbsolutePath is not (RemoteHostProtocol.Status or RemoteHostProtocol.Session) ||
            !IPAddress.TryParse(uri.IdnHost,out var address) || !RemoteNodeTransport.IsPrivate(address))
            return new(HttpStatusCode.NotFound);
        if (request.Content is not { } content || content.Headers.ContentType?.MediaType!="application/json" ||
            content.Headers.ContentEncoding.Count!=0 || content.Headers.ContentLength>4096)
            return new(HttpStatusCode.BadRequest);
        lock (_gate) if (!Authorized(hash)) return new(HttpStatusCode.Forbidden);
        try
        {
            var bytes=await Flux.Core.Connections.NetworkGuard.ReadBoundedAsync(content,4096,ct).ConfigureAwait(false);
            if (content.Headers.ContentLength is long n && n!=bytes.Length) return new(HttpStatusCode.BadRequest);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions { MaxDepth=3 });
            var root=doc.RootElement;
            bool status=uri.AbsolutePath==RemoteHostProtocol.Status;
            if (status) RemoteHostProtocol.Fields(root,"nodeId","requestId");
            else RemoteHostProtocol.Fields(root,"nodeId","requestId","sessionId","headSha256");
            var requestId=root.GetProperty("requestId").GetGuid();
            if (root.GetProperty("nodeId").GetGuid()!=_nodeId || requestId==Guid.Empty)
                return new(HttpStatusCode.BadRequest);
            if (!status && (root.GetProperty("sessionId").GetGuid()!=_sessionId ||
                            root.GetProperty("headSha256").GetString()!=_head)) return new(HttpStatusCode.NotFound);
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!Authorized(hash)) return new(HttpStatusCode.Forbidden);
                if (_seen.Count>=64) return new(HttpStatusCode.TooManyRequests);
                if (!_seen.Add(requestId)) return new(HttpStatusCode.Conflict);
                // Status discloses no titles, session identifiers, or model alias.
                if (status) return RemoteHostProtocol.Reply(new { nodeId=_nodeId,requestId,clientSha256=hash,approved=true,models=Array.Empty<string>() });
                var output=JsonSerializer.SerializeToUtf8Bytes(new { nodeId=_nodeId,requestId,clientSha256=hash,approved=true,
                    snapshot=Convert.ToBase64String(_snapshot!) },WireJson);
                if (output.Length>RemoteNodeProtocol.SessionResponseLimit) return new(HttpStatusCode.BadGateway);
                var reply=new HttpResponseMessage(HttpStatusCode.OK) { Content=new ByteArrayContent(output) };
                reply.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
                reply.Headers.CacheControl=new CacheControlHeaderValue { NoStore=true };
                return reply;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException
            or KeyNotFoundException or Flux.Core.Connections.NetworkGuard.ResponseTooLargeException)
        { return new(HttpStatusCode.BadRequest); }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopped=true;
            _client=null;
            _snapshot=null;
            _seen.Clear();
        }
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync()=>new(StopAsync());
}
