using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;

namespace Flux.Core.RemoteNodes;

/// <summary>Inference-only application handler. Owns neither a listener nor the managed engine.</summary>
public sealed class RemoteInferenceHost : IAsyncDisposable, IRemoteHttpsHost
{
    private sealed record Share(string Alias, ManagedEngineInfo Engine);
    private sealed record Operation(string Client, CancellationTokenSource Source, bool Telemetry = false)
    {
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _gate = new();
    private readonly Guid _nodeId;
    private readonly IManagedEngineCommands _engine;
    private readonly Dictionary<string, HashSet<Guid>> _clients = new(StringComparer.Ordinal);
    private readonly TimeSpan _inferenceLimit;
    private Share? _share;
    private Operation? _pending, _telemetryPending;
    private bool _disposed;

    public RemoteInferenceHost(Guid nodeId, IManagedEngineCommands engine)
        : this(nodeId, engine, TimeSpan.FromMinutes(9)) { }

    internal RemoteInferenceHost(Guid nodeId, IManagedEngineCommands engine, TimeSpan inferenceLimit)
    {
        if (nodeId == Guid.Empty) throw new ArgumentException("기기 ID가 필요합니다.");
        _nodeId = nodeId;
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _inferenceLimit = inferenceLimit;
    }

    // The owner supplies the configuration it actually launched. Do not retain any paths.
    public void Enable(string alias, string expectedRoomModel, ManagedEngineConfig activeConfig, bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        ArgumentNullException.ThrowIfNull(activeConfig);
        if (!RemoteNodeProtocol.ValidAlias(alias) || activeConfig.MaxTokens != null)
            throw new ArgumentException("공개 별칭과 기본 출력 한도를 확인하세요.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = _engine.Status();
            if (_share != null || _pending != null || _telemetryPending != null || current == null || current.RoomModel != expectedRoomModel ||
                current.Kind != activeConfig.Kind || !ManagedLocalEngine.IsManagedModel(expectedRoomModel))
                throw new InvalidOperationException("공유할 현재 엔진을 확인하세요.");
            _share = new(alias, current);
        }
    }

    public void ApproveDevice(X509Certificate2 client, bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        ArgumentNullException.ThrowIfNull(client);
        if (client.NotBefore > DateTime.Now || client.NotAfter <= DateTime.Now)
            throw new ArgumentException("클라이언트 인증서 기간을 확인하세요.");
        var hash = RemoteNodeTransport.Fingerprint(client);
        lock (_gate)
        {
            if (_share == null || (_pending?.Client == hash || _telemetryPending?.Client == hash) || _clients.Count >= 16 || !_clients.TryAdd(hash, new HashSet<Guid>()))
                throw new InvalidOperationException("공유 상태와 기기 등록을 확인하세요.");
        }
    }

    public Task RevokeDeviceAsync(X509Certificate2 client)
    {
        var hash = RemoteNodeTransport.Fingerprint(client);
        Operation? active, telemetry;
        lock (_gate)
        {
            _clients.Remove(hash);
            active = _pending?.Client == hash ? _pending : null;
            telemetry = _telemetryPending?.Client == hash ? _telemetryPending : null;
        }
        return Task.WhenAll(CancelAndDrainAsync(active), CancelAndDrainAsync(telemetry));
    }

    public Task StopAsync()
    {
        Operation? active, telemetry;
        lock (_gate)
        {
            _share = null;
            _clients.Clear();
            active = _pending;
            telemetry = _telemetryPending;
        }
        return Task.WhenAll(CancelAndDrainAsync(active), CancelAndDrainAsync(telemetry));
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        return new ValueTask(StopAsync());
    }

    private static async Task CancelAndDrainAsync(Operation? active)
    {
        if (active == null) return;
        try { await active.Source.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        await active.Done.Task.ConfigureAwait(false);
    }

    /// <summary>For a future server adapter. The caller retains its server certificate.</summary>
    public SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey) throw new ArgumentException("서버 인증서가 필요합니다.");
        return new()
        {
            ServerCertificate = certificate, ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, AllowRenegotiation = false,
            CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.Offline
            },
            RemoteCertificateValidationCallback = (_, peer, _, errors) =>
            {
                if (peer == null || errors != SslPolicyErrors.None) return false;
                lock (_gate) return _share != null && _clients.ContainsKey(RemoteNodeTransport.Fingerprint(peer));
            }
        };
    }

    /// <summary>Pass the accepted socket's peer IP and its authenticated server stream. Never use HTTP identity headers.</summary>
    public Task<HttpResponseMessage> HandleAsync(SslStream stream, IPAddress peerIp, HttpRequestMessage request,
        CancellationToken ct = default)
    {
        if (!RemoteNodeTransport.IsPrivate(peerIp) || !stream.IsAuthenticated || !stream.IsServer ||
            !stream.IsEncrypted || !stream.IsSigned || !stream.IsMutuallyAuthenticated ||
            stream.RemoteCertificate is not { } peer)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        return HandleAuthenticatedAsync(RemoteNodeTransport.Fingerprint(peer), request, ct);
    }

    bool IRemoteHttpsHost.AcceptsRoute(string? path) => path is RemoteHostProtocol.Status or RemoteHostProtocol.Infer or RemoteHostProtocol.Telemetry;
    Task<HttpResponseMessage> IRemoteHttpsHost.HandleAuthenticatedAsync(string hash,HttpRequestMessage request,CancellationToken ct)
        => HandleAuthenticatedAsync(hash,request,ct);

    // Only the in-memory transport can bypass the public TLS entry point in tests.
    internal async Task<HttpResponseMessage> HandleAuthenticatedAsync(string hash, HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Post || request.RequestUri is not { IsAbsoluteUri: true } uri ||
            uri.Scheme != "https" || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
            uri.AbsolutePath is not (RemoteHostProtocol.Status or RemoteHostProtocol.Infer or RemoteHostProtocol.Telemetry) ||
            !IPAddress.TryParse(uri.IdnHost, out var host) || !RemoteNodeTransport.IsPrivate(host))
            return new(HttpStatusCode.NotFound);
        if (request.Content is not { } content || content.Headers.ContentType?.MediaType != "application/json" ||
            content.Headers.ContentEncoding.Count != 0) return new(HttpStatusCode.UnsupportedMediaType);
        if (content.Headers.ContentLength > RemoteHostProtocol.Limit) return new(HttpStatusCode.RequestEntityTooLarge);
        bool telemetry = uri.AbsolutePath == RemoteHostProtocol.Telemetry;
        Share share;
        Operation active;
        lock (_gate)
        {
            if (_share == null) return new(HttpStatusCode.ServiceUnavailable);
            if (!_clients.ContainsKey(hash)) return new(HttpStatusCode.Forbidden);
            if ((telemetry ? _telemetryPending : _pending) != null) return new(HttpStatusCode.Conflict);
            share = _share;
            active = new(hash, CancellationTokenSource.CreateLinkedTokenSource(ct), telemetry);
            if (telemetry) _telemetryPending = active; else _pending = active;
        }
        active.Source.CancelAfter(TimeSpan.FromSeconds(6));
        var token = active.Source.Token;
        var work = ProcessAsync(share, active, content, uri.AbsolutePath != RemoteHostProtocol.Infer, token);
        try
        {
            var result = await work.WaitAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested || !Current(share, active))
            {
                result.Dispose();
                ct.ThrowIfCancellationRequested();
                return new(Current(share, active) ? HttpStatusCode.GatewayTimeout : HttpStatusCode.Forbidden);
            }
            return result;
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception) when (!Current(share, active)) { return new(HttpStatusCode.Forbidden); }
        catch (Exception ex) when (token.IsCancellationRequested || ex is TimeoutException)
        { return new(HttpStatusCode.GatewayTimeout); }
        catch (NetworkGuard.ResponseTooLargeException) { return new(HttpStatusCode.RequestEntityTooLarge); }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException)
        { return new(HttpStatusCode.BadRequest); }
        catch (Exception) { return new(HttpStatusCode.ServiceUnavailable); }
        finally
        {
            if (work.IsCompleted) Finish(active);
            else _ = DrainAsync(work, active);
        }
    }

    private bool Current(Share share, Operation active)
    {
        lock (_gate) return _share == share && (active.Telemetry ? _telemetryPending : _pending) == active && _clients.ContainsKey(active.Client);
    }

    private async Task DrainAsync(Task<HttpResponseMessage> work, Operation active)
    {
        try { (await work.ConfigureAwait(false)).Dispose(); }
        catch (Exception) { }
        finally { Finish(active); }
    }

    private void Finish(Operation active)
    {
        lock (_gate) { if (active.Telemetry) _telemetryPending = null; else _pending = null; }
        active.Source.Dispose();
        active.Done.TrySetResult();
    }

    private async Task<HttpResponseMessage> ProcessAsync(Share share, Operation active, HttpContent content,
        bool status, CancellationToken ct)
    {
        using var doc = await RemoteHostProtocol.ReadAsync(content, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var clientSha256 = active.Client;
        Guid requestId;
        RoomTurnRequest? turn = null;
        try
        {
            if (status) RemoteHostProtocol.Fields(root, "nodeId", "requestId");
            else RemoteHostProtocol.Fields(root, "nodeId", "requestId", "model", "maxTokens", "goal", "round",
                "isModerator", "name", "role", "decisionMode", "history", "sessionContext");
            requestId = root.GetProperty("requestId").GetGuid();
            if (requestId == Guid.Empty || root.GetProperty("nodeId").GetGuid() != _nodeId) return new(HttpStatusCode.BadRequest);
            if (!status)
            {
                if (root.GetProperty("model").GetString() != share.Alias) return new(HttpStatusCode.Forbidden);
                turn = RemoteHostProtocol.Turn(root, share.Engine.RoomModel);
            }
        }
        catch (InvalidOperationException) { return new(HttpStatusCode.BadRequest); }

        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!Current(share, active)) return new(HttpStatusCode.Forbidden);
            if (_engine.Status() != share.Engine) return new(HttpStatusCode.ServiceUnavailable);
            var seen = _clients[clientSha256];
            if (seen.Count >= 4096) return new(HttpStatusCode.TooManyRequests);
            if (!seen.Add(requestId)) return new(HttpStatusCode.Conflict);
        }
        if (active.Telemetry)
        {
            // Only disclose aggregate counters to the already authenticated, approved client.
            // No model path, process list, session identity, prompt, or device name leaves the host.
            var memory = DeviceMemorySnapshot.Read();
            var usage = _engine.Usage();
            if (usage?.RoomModel != share.Engine.RoomModel) usage = null;
            ct.ThrowIfCancellationRequested();
            if (!Current(share, active) || _engine.Status() != share.Engine) return new(HttpStatusCode.ServiceUnavailable);
            return RemoteHostProtocol.Reply(new
            {
                nodeId = _nodeId, requestId, clientSha256, approved = true, model = share.Alias,
                activeRequests = usage?.ActiveRequests, queuedRequests = usage?.QueuedRequests,
                totalBytes = memory.TotalBytes, availableBytes = memory.AvailableBytes,
                unifiedMemory = memory.UnifiedMemory, availableIsEstimate = memory.AvailableIsEstimate,
                dedicatedGpuBytes = memory.DedicatedGpuBytes, availableDedicatedGpuBytes = memory.AvailableDedicatedGpuBytes
            });
        }
        if (turn == null) return RemoteHostProtocol.Reply(new
            { nodeId = _nodeId, requestId, clientSha256, approved = true, models = new[] { share.Alias } });

        active.Source.CancelAfter(_inferenceLimit);
        ct.ThrowIfCancellationRequested();
        string? answer;
        string finishReason = "stop";
        try { answer = await _engine.RunAsync(turn, approved: true, ct: ct).ConfigureAwait(false); }
        catch (ModelOutputException ex)
        {
            answer = null;
            if (ex.Reason == ModelOutputFailure.TokenLimit) finishReason = "length";
        }
        ct.ThrowIfCancellationRequested();
        if (!Current(share, active)) return new(HttpStatusCode.Forbidden);
        if (_engine.Status() != share.Engine) return new(HttpStatusCode.ServiceUnavailable);
        if (answer?.Length > (turn.IsModerator ? RoomService.MaxProposal : RoomService.MaxSpeech))
            return new(HttpStatusCode.BadGateway);
        return RemoteHostProtocol.Reply(new
            { nodeId = _nodeId, requestId, clientSha256, approved = true, model = share.Alias, finishReason, content = answer });
    }
}
