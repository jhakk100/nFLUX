using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Flux.Core.RemoteNodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Flux.RemoteHost.Tests")]
namespace Flux.RemoteHost;

/// <summary>Explicitly started optional inference-only Kestrel adapter. No automated discovery, firewall or certificate setup.</summary>
public sealed class RemoteHttpsListener : IAsyncDisposable
{
    private static readonly object LeaseGate = new();
    private static readonly ConditionalWeakTable<IRemoteHttpsHost, object> Leases = new();
    private readonly WebApplication _app;
    private readonly IRemoteHttpsHost _host;
    private readonly CancellationTokenSource _stopping;
    private readonly object _gate = new();
    private Task? _stop;
    public Uri Endpoint { get; }

    private RemoteHttpsListener(WebApplication app, IRemoteHttpsHost host, CancellationTokenSource stopping, Uri endpoint)
        => (_app, _host, _stopping, Endpoint) = (app, host, stopping, endpoint);

    public static Task<RemoteHttpsListener> StartAsync(RemoteInferenceHost host, IPAddress address,
        int port, X509Certificate2 certificate, bool userApproved = false, CancellationToken ct = default)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        ArgumentNullException.ThrowIfNull(address);
        if (!RemoteNodeTransport.IsPrivate(address) || port is < 1 or > 65535)
            throw new ArgumentException("Choose a specific private-interface IP and port.");
        return StartCoreAsync(host, address, port, certificate, null, ct);
    }

    public static Task<RemoteHttpsListener> StartSessionAsync(RemoteSessionHost host, IPAddress address,
        int port, X509Certificate2 certificate,bool userApproved=false,CancellationToken ct=default)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        ArgumentNullException.ThrowIfNull(address);
        if (!RemoteNodeTransport.IsPrivate(address) || port is < 1 or > 65535)
            throw new ArgumentException("Choose a specific private-interface IP and port.");
        return StartCoreAsync(host,address,port,certificate,null,ct);
    }

    internal static Task<RemoteHttpsListener> StartSessionLoopbackForTestsAsync(RemoteSessionHost host,
        X509Certificate2 certificate,X509Certificate2 root,CancellationToken ct=default)
        => StartCoreAsync(host,IPAddress.Loopback,0,certificate,root,ct);

    // Test only: use a throwaway CA and bind loopback, never a private LAN interface.
    internal static Task<RemoteHttpsListener> StartLoopbackForTestsAsync(RemoteInferenceHost host,
        X509Certificate2 certificate, X509Certificate2 root, CancellationToken ct = default)
        => StartCoreAsync(host, IPAddress.Loopback, 0, certificate, root, ct);

    private static async Task<RemoteHttpsListener> StartCoreAsync(IRemoteHttpsHost host,
        IPAddress address, int port, X509Certificate2 certificate, X509Certificate2? testRoot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(certificate);
        if (certificate.NotBefore > DateTime.Now || certificate.NotAfter <= DateTime.Now)
            throw new ArgumentException("Server certificate is not currently valid.");
        var ssl = host.ServerOptions(certificate);
        var policy = ssl.CertificateChainPolicy!;
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2")); // TLS client authentication only
        if (testRoot != null)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(testRoot);
            policy.RevocationMode = X509RevocationMode.NoCheck;
        }
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = RemoteHostProtocol.Limit;
            o.Limits.MaxRequestHeadersTotalSize = 8192;
            o.Limits.MaxRequestHeaderCount = 32;
            o.Limits.MaxConcurrentConnections = 8;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            o.Listen(address, port, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    SslProtocols = ssl.EnabledSslProtocols,
                    HandshakeTimeout = TimeSpan.FromSeconds(5),
                    ClientCertificateValidation = (peer, chain, errors) =>
                        ssl.RemoteCertificateValidationCallback!(host, peer, chain, errors),
                    OnAuthenticate = (_, options) =>
                    {
                        options.CertificateChainPolicy = policy.Clone();
                        options.AllowRenegotiation = false;
                    }
                });
            });
        });
        lock (LeaseGate)
        {
            if (Leases.TryGetValue(host, out _)) throw new InvalidOperationException("Host already has a listener.");
            Leases.Add(host, new object());
        }
        WebApplication? app = null;
        var stopping = new CancellationTokenSource();
        var protocolAddress = testRoot == null ? address : IPAddress.Parse("192.168.1.9");
        var protocolPort = port;
        try
        {
            app = builder.Build();
            app.Run(ctx => HandleAsync(ctx, host, address, protocolAddress, protocolPort, stopping.Token, testRoot != null));
            await app.StartAsync(ct).ConfigureAwait(false);
            var server = app.Services.GetRequiredService<IServer>();
            var bound = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            protocolPort = bound.Port;
            return new RemoteHttpsListener(app, host, stopping, bound);
        }
        catch
        {
            try
            {
                stopping.Cancel();
                if (app != null) await app.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                stopping.Dispose();
                lock (LeaseGate) Leases.Remove(host);
            }
            throw;
        }
    }

    private static async Task HandleAsync(HttpContext ctx, IRemoteHttpsHost host,
        IPAddress bind, IPAddress protocolAddress, int protocolPort, CancellationToken stop, bool testOnly)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Connection = "close";
        var peerIp = ctx.Connection.RemoteIpAddress;
        var peer = ctx.Connection.ClientCertificate;
        if (!ctx.Request.IsHttps || peer == null || peer.NotAfter <= DateTime.Now ||
            peer.NotBefore > DateTime.Now || peerIp == null ||
            !(testOnly ? IPAddress.IsLoopback(peerIp) : RemoteNodeTransport.IsPrivate(peerIp)) ||
            !bind.Equals(ctx.Connection.LocalIpAddress))
        {
            ctx.Response.StatusCode = 401;
            return;
        }
        var uri = new UriBuilder("https", protocolAddress.ToString(), protocolPort).Uri;
        var path = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (ctx.Request.Method != "POST" || !host.AcceptsRoute(path) ||
            !StringComparer.OrdinalIgnoreCase.Equals(ctx.Request.Host.Value, uri.Authority))
        {
            ctx.Response.StatusCode = 404;
            return;
        }
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type) ||
            type.MediaType != "application/json" || ctx.Request.Headers.ContainsKey("Content-Encoding"))
        {
            ctx.Response.StatusCode = 415;
            return;
        }
        if (ctx.Request.ContentLength is not long length || length < 0 ||
            ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            ctx.Response.StatusCode = 411;
            return;
        }
        if (length > RemoteHostProtocol.Limit)
        {
            ctx.Response.StatusCode = 413;
            return;
        }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stop);
        byte[] bytes = new byte[(int)length];
        try
        {
            using (var reading = CancellationTokenSource.CreateLinkedTokenSource(operation.Token))
            {
                reading.CancelAfter(TimeSpan.FromSeconds(6));
                await ctx.Request.Body.ReadExactlyAsync(bytes, reading.Token).ConfigureAwait(false);
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, path));
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await host.HandleAuthenticatedAsync(RemoteNodeTransport.Fingerprint(peer), request, operation.Token)
                .ConfigureAwait(false);
            ctx.Response.StatusCode = (int)response.StatusCode;
            var result = await response.Content.ReadAsByteArrayAsync(operation.Token).ConfigureAwait(false);
            ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            ctx.Response.ContentLength = result.Length;
            await ctx.Response.Body.WriteAsync(result, operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (operation.IsCancellationRequested || ctx.Response.HasStarted) ctx.Abort();
            else ctx.Response.StatusCode = 408;
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (!ctx.Response.HasStarted)
        { ctx.Response.StatusCode = ex.StatusCode; }
        catch (EndOfStreamException) when (!ctx.Response.HasStarted) { ctx.Response.StatusCode = 400; }
        catch (Exception)
        {
            if (ctx.Response.HasStarted) ctx.Abort();
            else ctx.Response.StatusCode = 503;
        }
    }

    public Task StopAsync()
    {
        lock (_gate) return _stop ??= StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        // Revoke grants before closing the listener, even if an engine ignores cancellation.
        var draining = _host.StopAsync();
        var cancellation = _stopping.CancelAsync();
        try
        {
            try { await _app.StopAsync().ConfigureAwait(false); }
            finally { await _app.DisposeAsync().ConfigureAwait(false); }
        }
        finally
        {
            // Do not permit a replacement listener until the old operation has drained.
            try { await Task.WhenAll(draining, cancellation).ConfigureAwait(false); }
            finally
            {
                _stopping.Dispose();
                lock (LeaseGate) Leases.Remove(_host);
            }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
