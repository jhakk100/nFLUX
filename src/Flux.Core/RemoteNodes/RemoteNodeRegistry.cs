using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Flux.Core.Connections;
using Flux.Core.Rooms;

[assembly: InternalsVisibleTo("Flux.RemoteNodes.Tests")]

namespace Flux.Core.RemoteNodes;

public enum RemoteNodeState { Disabled, Unchecked, ApprovalRequired, Online, Offline, TimedOut, InvalidResponse }
public sealed record RemoteNodeInfo(Guid NodeId, string Name, string Endpoint, RemoteNodeState State,
    IReadOnlyList<string> Models, DateTimeOffset? LastChecked)
{
    public RemoteDeviceTelemetry? Telemetry { get; init; }
}
public sealed record RemoteDeviceTelemetry(string ModelId, int? ActiveRequests, int? QueuedRequests,
    DeviceMemorySnapshot Memory, DateTimeOffset CheckedAt);
public sealed record RemoteModelTarget(Guid NodeId, string ModelId);

/// <summary>One registry per app. No auto-discovery, persistent credentials or implicit fallback.</summary>
public sealed class RemoteNodeRegistry : IDisposable
{
    private sealed class Entry(Guid id, string name, Uri address, string pin)
    {
        internal readonly Guid Id = id;
        internal readonly string Name = name;
        internal readonly Uri Address = address;
        internal readonly string Pin = pin;
        internal Link? Active;
        internal bool Busy, TelemetryBusy;
        internal RemoteDeviceTelemetry? Telemetry;
        internal RemoteNodeState State;
        internal DateTimeOffset? Checked;
        internal string[] Models = [];
        internal RemoteNodeInfo Snapshot() => new(Id, Name, Address.AbsoluteUri, State,
            Array.AsReadOnly(Models), Checked) { Telemetry = Telemetry };
    }

    private sealed class Link(HttpClient http, X509Certificate2 certificate) : IDisposable
    {
        internal readonly HttpClient Http = http;
        internal X509Certificate2 Certificate => certificate;
        internal readonly string ClientHash = RemoteNodeTransport.Fingerprint(certificate);
        internal readonly CancellationTokenSource Stop = new();
        public void Dispose()
        {
            try { Stop.Cancel(); }
            catch (AggregateException) { }
            finally { Http.Dispose(); certificate.Dispose(); Stop.Dispose(); }
        }
    }

    private sealed record Route(Entry Node, Link Approval, string Model);
    private sealed class RoomProvider(RemoteNodeRegistry owner, Dictionary<Guid, Route> routes) : IChatRoomProvider
    {
        public string Name => "nflux · 원격 기기";
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RoomTurnContext.Validate(request);
            if (!routes.TryGetValue(request.Speaker.Id, out var target) || request.Speaker.Model != target.Model)
                throw new InvalidOperationException("이 참여자의 모델 실행 기기를 확인하세요.");
            return owner.ExchangeAsync(target.Node, target.Approval, request, cancellationToken);
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<Guid, Entry> _nodes = new();
    private readonly Func<Guid, string, HttpMessageHandler>? _mock;
    private readonly TimeSpan _statusTimeout = TimeSpan.FromSeconds(8);
    private readonly TimeSpan _inferenceTimeout = TimeSpan.FromMinutes(10);
    private bool _disposed;

    public RemoteNodeRegistry() { }
    // The transport seam is not available to the desktop. The fake receives no key material.
    internal RemoteNodeRegistry(Func<Guid, string, HttpMessageHandler> mock, TimeSpan timeout)
    {
        _mock = mock;
        _statusTimeout = _inferenceTimeout = timeout;
    }

    public RemoteNodeInfo Register(Guid nodeId, string name, string endpoint, string serverCertificateSha256)
    {
        var address = RemoteNodeTransport.ValidateEndpoint(endpoint);
        if (nodeId == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl) ||
            serverCertificateSha256 is not { Length: 64 } || !serverCertificateSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("기기 ID, 이름과 서버 인증서 SHA256 지문을 확인하세요.");
        var node = new Entry(nodeId, name.Trim(), address, serverCertificateSha256.ToUpperInvariant());
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_nodes.Count >= 32 || _nodes.Values.Any(n => n.Id == nodeId || n.Address == address || n.Pin == node.Pin))
                throw new InvalidOperationException("기기 등록 한도 또는 중복 등록을 확인하세요.");
            _nodes.Add(nodeId, node);
            return node.Snapshot();
        }
    }

    public RemoteNodeInfo[] List()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _nodes.Values.Select(n => n.Snapshot()).ToArray();
        }
    }

    /// <summary>The caller supplies a client certificate with a private key handle; no export or storage.</summary>
    public void Enable(Guid nodeId, X509Certificate2 clientCertificate, bool userApproved = false)
    {
        if (!userApproved) throw new InvalidOperationException("기기별 사용 승인이 필요합니다.");
        ArgumentNullException.ThrowIfNull(clientCertificate);
        lock (_sync)
        {
            var node = Get(nodeId);
            if (node.Active != null || node.Busy || node.TelemetryBusy) throw new InvalidOperationException("이미 사용 중인 기기입니다.");
            if (!clientCertificate.HasPrivateKey || clientCertificate.NotBefore > DateTime.Now ||
                clientCertificate.NotAfter <= DateTime.Now || RemoteNodeTransport.Fingerprint(clientCertificate) == node.Pin)
                throw new ArgumentException("유효한 클라이언트 인증서를 선택하세요.");
            var copy = new X509Certificate2(clientCertificate);
            try
            {
                var handler = _mock is null ? RemoteNodeTransport.Create(copy, node.Pin)
                    : _mock(nodeId, RemoteNodeTransport.Fingerprint(copy));
                var http = new HttpClient(handler) { BaseAddress = node.Address, Timeout = Timeout.InfiniteTimeSpan };
                node.Active = new Link(http, copy);
                node.State = RemoteNodeState.Unchecked;
            }
            catch
            {
                copy.Dispose();
                throw new InvalidOperationException("기기 인증서를 준비할 수 없습니다.");
            }
        }
    }

    public async Task<RemoteNodeInfo> CheckAsync(Guid nodeId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Entry node;
        Link active;
        lock (_sync)
        {
            node = Get(nodeId);
            if (node.Active is null) return node.Snapshot();
            active = node.Active;
        }
        try { await ExchangeAsync(node, active, null, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is NodeFailure or TimeoutException) { /* Return sanitized state. */ }
        lock (_sync) return node.Snapshot();
    }

    /// <summary>Manual aggregate status sampling only, independently bounded from inference. No conversation is sent.</summary>
    public async Task<RemoteNodeInfo> RefreshTelemetryAsync(Guid id, bool userApproved = false, CancellationToken ct = default)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        Entry node;
        Link link;
        CancellationTokenSource linked;
        X509Certificate2 certificate;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            node = Get(id);
            if (node.Active is not { } active || node.State != RemoteNodeState.Online) return node.Snapshot();
            if (node.TelemetryBusy) return node.Snapshot();
            link = active;
            certificate = new X509Certificate2(link.Certificate);
            try { linked = CancellationTokenSource.CreateLinkedTokenSource(ct, link.Stop.Token); }
            catch { certificate.Dispose(); throw; }
            node.TelemetryBusy = true;
        }
        using (certificate)
        using (linked)
        {
            linked.CancelAfter(_statusTimeout);
            try
            {
                // Separate single-connection transport avoids queueing telemetry behind
                // the inference HTTP request. The existing inference link is untouched.
                using var handler = _mock is null ? RemoteNodeTransport.Create(certificate, node.Pin)
                    : _mock(node.Id, link.ClientHash);
                using var http = new HttpClient(handler, disposeHandler: false)
                    { BaseAddress = node.Address, Timeout = Timeout.InfiniteTimeSpan };
                var result = await RemoteNodeProtocol.TelemetryAsync(http, node.Id, link.ClientHash, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (node.Active == link && node.State == RemoteNodeState.Online &&
                        node.Models.Contains(result.ModelId, StringComparer.Ordinal))
                    {
                        // The authenticated aggregate reply also proves this host is reachable now.
                        node.Telemetry = result;
                        node.Checked = result.CheckedAt;
                    }
                    else if (node.Active == link) node.Telemetry = null;
                    return node.Snapshot();
                }
            }
            catch (Exception)
            {
                // Old host, unauthorized, malformed, timeout, or revoked: show unknown.
                // Never change inference routing state or silently retry.
                lock (_sync) { if (node.Active == link) node.Telemetry = null; }
                ct.ThrowIfCancellationRequested();
                lock (_sync) return node.Snapshot();
            }
            finally { lock (_sync) node.TelemetryBusy = false; }
        }
    }

    /// <summary>
    /// Refresh connectivity and aggregate usage for an already approved peer using
    /// an independent, bounded connection. Never queues behind or cancels inference,
    /// never grants trust, and never transmits a conversation.
    /// </summary>
    public async Task<RemoteNodeInfo> RefreshDeviceAsync(Guid id, bool userApproved = false, CancellationToken ct = default)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        Entry node;
        Link link;
        DateTimeOffset? priorCheck;
        string[] knownModels;
        CancellationTokenSource linked;
        X509Certificate2 certificate;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            node = Get(id);
            if (node.Active is not { } active || node.TelemetryBusy) return node.Snapshot();
            link = active;
            priorCheck = node.Checked;
            knownModels = node.State == RemoteNodeState.Online ? node.Models : [];
            certificate = new X509Certificate2(link.Certificate);
            try { linked = CancellationTokenSource.CreateLinkedTokenSource(ct, link.Stop.Token); }
            catch { certificate.Dispose(); throw; }
            node.TelemetryBusy = true;
        }
        using (certificate)
        using (linked)
        {
            // One budget for status and optional telemetry, including TLS setup.
            linked.CancelAfter(_statusTimeout);
            string[]? models = null;
            RemoteDeviceTelemetry? telemetry = null;
            DateTimeOffset checkedAt = DateTimeOffset.UtcNow;
            var state = RemoteNodeState.Online;
            bool busy = false;
            try
            {
                using var handler = _mock is null ? RemoteNodeTransport.Create(certificate, node.Pin)
                    : _mock(node.Id, link.ClientHash);
                using var http = new HttpClient(handler, disposeHandler: false)
                    { BaseAddress = node.Address, Timeout = Timeout.InfiniteTimeSpan };
                // Known online peers: usage itself is authenticated proof of connectivity.
                // Its independent host slot avoids the status/inference slot's HTTP 409.
                // For new/offline/older peers, fall back to a bounded status request.
                bool sampled = knownModels.Length != 0;
                if (sampled)
                {
                    try
                    {
                        var sample = await RemoteNodeProtocol.TelemetryAsync(http, node.Id, link.ClientHash, linked.Token).ConfigureAwait(false);
                        linked.Token.ThrowIfCancellationRequested();
                        if (knownModels.Contains(sample.ModelId, StringComparer.Ordinal))
                        {
                            telemetry = sample;
                            checkedAt = sample.CheckedAt;
                            models = knownModels;
                        }
                    }
                    // An invalid identity, transport failure or deadline invalidates the whole refresh.
                    catch (TelemetryUnavailable) { linked.Token.ThrowIfCancellationRequested(); }
                }
                if (models == null)
                {
                    models = await RemoteNodeProtocol.StatusAsync(http, node.Id, link.ClientHash, linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                    checkedAt = DateTimeOffset.UtcNow;
                    if (!sampled && models.Length != 0)
                    {
                        try
                        {
                            var sample = await RemoteNodeProtocol.TelemetryAsync(http, node.Id, link.ClientHash, linked.Token).ConfigureAwait(false);
                            linked.Token.ThrowIfCancellationRequested();
                            if (models.Contains(sample.ModelId, StringComparer.Ordinal))
                            {
                                telemetry = sample;
                                checkedAt = sample.CheckedAt;
                            }
                        }
                        catch (TelemetryUnavailable) { linked.Token.ThrowIfCancellationRequested(); }
                    }
                }
            }
            catch (NodeBusy)
            {
                // A legacy peer's status slot may be occupied by another client.
                // Do not invent a new verification time or invalidate a valid inference.
                busy = true;
            }
            catch (Exception ex)
            {
                models = null;
                telemetry = null;
                state = linked.IsCancellationRequested || ex is TimeoutException || ex.InnerException is TimeoutException
                    ? RemoteNodeState.TimedOut
                    : ex switch
                    {
                        NodeFailure failure => failure.State,
                        HttpRequestException or IOException or OperationCanceledException => RemoteNodeState.Offline,
                        _ => RemoteNodeState.InvalidResponse
                    };
                checkedAt = DateTimeOffset.UtcNow;
            }
            finally
            {
                lock (_sync)
                {
                    // A late result cannot restore a revoked grant or replace a newer
                    // independently authenticated inference or manual status result.
                    if (!busy && !ct.IsCancellationRequested && node.Active == link && node.Checked == priorCheck)
                    {
                        node.State = state;
                        node.Models = models ?? [];
                        node.Telemetry = telemetry;
                        node.Checked = checkedAt;
                    }
                    node.TelemetryBusy = false;
                }
            }
            ct.ThrowIfCancellationRequested();
            lock (_sync) return node.Snapshot();
        }
    }

    /// <summary>One reviewed session-only request on an independently pinned TLS connection.</summary>
    public async Task<SessionHandoff> FetchSessionAsync(Guid nodeId,Guid sessionId,string headSha256,
        bool userApproved=false,CancellationToken ct=default)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        Entry node; Link link; X509Certificate2 certificate; CancellationTokenSource linked;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            node=Get(nodeId);
            if (node.Active is not { } active) throw new UnauthorizedAccessException();
            link=active;
            certificate=new X509Certificate2(link.Certificate);
            try { linked=CancellationTokenSource.CreateLinkedTokenSource(ct,link.Stop.Token); }
            catch { certificate.Dispose(); throw; }
        }
        using (certificate)
        using (linked)
        {
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            using var handler=_mock is null ? RemoteNodeTransport.Create(certificate,node.Pin) : _mock(node.Id,link.ClientHash);
            using var http=new HttpClient(handler,disposeHandler:false) { BaseAddress=node.Address,Timeout=Timeout.InfiniteTimeSpan };
            var snapshot=await RemoteNodeProtocol.SessionAsync(http,node.Id,link.ClientHash,sessionId,headSha256,linked.Token)
                .ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (node.Active!=link) throw new OperationCanceledException();
                return snapshot;
            }
        }
    }

    public IChatRoomProvider CreateRoomProvider(IReadOnlyDictionary<Guid, RemoteModelTarget> targets, bool userApproved = false)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (!userApproved || targets.Count is < 1 or > 4)
            throw new InvalidOperationException("참여자별 기기와 전송 내용을 검토하고 승인하세요.");
        var routes = new Dictionary<Guid, Route>();
        lock (_sync)
        {
            foreach (var (memberId, target) in targets)
            {
                ArgumentNullException.ThrowIfNull(target);
                var node = Get(target.NodeId);
                if (memberId == Guid.Empty || node.Active is null || node.State != RemoteNodeState.Online ||
                    !node.Models.Contains(target.ModelId, StringComparer.Ordinal))
                    throw new InvalidOperationException("승인된 기기와 사용 가능한 모델을 다시 확인하세요.");
                routes.Add(memberId, new(node, node.Active, target.ModelId));
            }
        }
        return new RoomProvider(this, routes);
    }

    private async Task<string> ExchangeAsync(Entry node, Link link, RoomTurnRequest? turn, CancellationToken ct)
    {
        CancellationTokenSource linked;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            if (node.Active != link || _disposed) throw new InvalidOperationException("기기 사용 승인이 변경되었습니다.");
            if (node.Busy) throw new InvalidOperationException("이 기기에서 이전 요청을 처리 중입니다.");
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, link.Stop.Token);
            node.Busy = true;
        }
        using var lifetime = linked;
        using var status = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        status.CancelAfter(_statusTimeout);
        try
        {
            // Recheck the remote grant before transmitting any conversation, even after a manual check.
            var models = await RemoteNodeProtocol.StatusAsync(link.Http, node.Id, link.ClientHash, status.Token)
                .ConfigureAwait(false);
            status.Token.ThrowIfCancellationRequested();
            status.CancelAfter(Timeout.InfiniteTimeSpan);
            SetState(node, link, RemoteNodeState.Online, models);
            if (turn is null) return "";
            if (!models.Contains(turn.Speaker.Model, StringComparer.Ordinal))
                throw new NodeFailure(RemoteNodeState.ApprovalRequired);
            linked.CancelAfter(_inferenceTimeout);
            linked.Token.ThrowIfCancellationRequested();
            var text = await RemoteNodeProtocol.InferAsync(link.Http, node.Id, link.ClientHash, turn, linked.Token)
                .ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (node.Active != link) throw new OperationCanceledException();
                node.Checked = DateTimeOffset.UtcNow;
                return text;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || !Current(node, link))
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (status.IsCancellationRequested || linked.IsCancellationRequested ||
            ex is TimeoutException || ex.InnerException is TimeoutException)
        {
            SetState(node, link, RemoteNodeState.TimedOut);
            throw new TimeoutException("원격 기기 응답 시간이 초과되었습니다. 자동으로 재전송하지 않습니다.");
        }
        catch (ModelOutputException) { throw; }
        catch (Exception ex)
        {
            var state = ex switch
            {
                NodeFailure failure => failure.State,
                HttpRequestException or IOException or OperationCanceledException => RemoteNodeState.Offline,
                _ => RemoteNodeState.InvalidResponse
            };
            SetState(node, link, state);
            throw new NodeFailure(state);
        }
        finally { lock (_sync) node.Busy = false; }
    }

    private void SetState(Entry node, Link link, RemoteNodeState state, string[]? models = null)
    {
        lock (_sync)
        {
            if (node.Active != link) return;
            node.State = state;
            node.Models = models ?? [];
            if (state != RemoteNodeState.Online || node.Telemetry is { } prior && !node.Models.Contains(prior.ModelId, StringComparer.Ordinal)) node.Telemetry = null;
            node.Checked = DateTimeOffset.UtcNow;
        }
    }

    private bool Current(Entry node, Link link)
    {
        lock (_sync) return node.Active == link;
    }

    private Entry Get(Guid id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _nodes.TryGetValue(id, out var node) ? node : throw new ArgumentException("등록되지 않은 기기입니다.");
    }

    public void Disable(Guid nodeId)
    {
        Link? old;
        lock (_sync) old = Revoke(Get(nodeId));
        old?.Dispose();
    }

    public void Remove(Guid nodeId)
    {
        Link? old;
        lock (_sync)
        {
            var node = Get(nodeId);
            if (node.Busy || node.TelemetryBusy) throw new InvalidOperationException("기기를 비활성화한 뒤 요청이 끝나면 삭제하세요.");
            old = Revoke(node);
            _nodes.Remove(nodeId);
        }
        old?.Dispose();
    }

    private static Link? Revoke(Entry node)
    {
        var old = node.Active;
        node.Active = null;
        node.State = RemoteNodeState.Disabled;
        node.Models = [];
        node.Telemetry = null;
        node.Checked = null;
        return old;
    }

    public void Dispose()
    {
        Link?[] links;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            links = _nodes.Values.Select(Revoke).ToArray();
            _nodes.Clear();
        }
        foreach (var link in links) link?.Dispose();
    }
}
