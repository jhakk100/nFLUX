using Flux.Core;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;
using Flux.Desktop;

internal sealed class FakeDevices : IRemoteDevices
{
    internal static readonly string Client = string.Concat(Enumerable.Repeat("19AB23EF", 8));
    internal static readonly string SecondPin = string.Concat(Enumerable.Repeat("F123DE45", 8));
    internal const string Marker = "private-diagnostic-fixture-217";
    internal const string Alias = "shared";
    internal readonly Dictionary<Guid, RemoteNodeInfo> Nodes = new();
    internal readonly List<(Guid Device, string Identity, bool Approved)> Grants = new();
    internal readonly List<Guid> Checks = new();
    internal readonly List<Guid> UsageChecks = new();
    internal readonly List<Guid> AutoChecks = new();
    internal int AutoCancelled;
    internal bool BlockRefresh;
    internal SessionHandoff? OfferedSession;
    internal int SessionFetches;
    internal readonly List<Guid> Revoked = new();
    internal readonly List<(Guid Member, Guid Node, string Alias)> Turns = new();
    internal readonly List<Dictionary<Guid, RemoteModelTarget>> Routes = new();
    internal int Registrations, Removals, IdentityReads, Unauthorized, Disposals, Discoveries;
    internal bool FailIdentityRead;
    internal DiscoveredNode[]? DiscoveryHints;
    internal IChatRoomProvider? LastProvider;
    internal RemoteNodeState NextStatus = RemoteNodeState.Online;

    public RemoteNodeInfo Register(Guid nodeId, string name, string endpoint, string serverCertificateSha256)
    {
        Registrations++;
        using var validator = new RemoteNodeRegistry();
        var info = validator.Register(nodeId, name, endpoint, serverCertificateSha256);
        var expected = nodeId == RegistrationBoundary.Device ? RegistrationBoundary.Pin : SecondPin;
        if (serverCertificateSha256 != expected) throw new ArgumentException("Incorrect server pin");
        Nodes.Add(nodeId, info);
        return info;
    }

    // Match RemoteNodeRegistry snapshots rather than handing the UI the backing records.
    public RemoteNodeInfo[] List() => Nodes.Values
        .Select(n => n with { Models = Array.AsReadOnly(n.Models.ToArray()) }).ToArray();

    public Task<DiscoveredNode[]> DiscoverAsync(CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        Discoveries++;
        return Task.FromResult(DiscoveryHints ?? new[]{new DiscoveredNode(RegistrationBoundary.Device,System.Net.IPAddress.Parse("192.168.42.7"),9443,RegistrationBoundary.Pin)});
    }

    public RemoteIdentity[] ListCertificates()
    {
        IdentityReads++;
        if (FailIdentityRead) throw new InvalidOperationException(Marker);
        return new[] { new RemoteIdentity("Synthetic client", Client) };
    }

    public void Enable(Guid nodeId, string clientSha256, bool userApproved = false)
    {
        Grants.Add((nodeId, clientSha256, userApproved));
        if (!userApproved || clientSha256 != Client) throw new InvalidOperationException(Marker);
        Nodes[nodeId] = Nodes[nodeId] with { State = RemoteNodeState.Unchecked };
    }

    public Task<RemoteNodeInfo> CheckAsync(Guid nodeId, CancellationToken ct = default)
    {
        Checks.Add(nodeId);
        ct.ThrowIfCancellationRequested();
        if (Nodes[nodeId].State == RemoteNodeState.Disabled) throw new InvalidOperationException(Marker);
        return Task.FromResult(Nodes[nodeId] = Nodes[nodeId] with
        {
            State = NextStatus, LastChecked = DateTimeOffset.UtcNow,
            Models = NextStatus == RemoteNodeState.Online ? new[] { Alias } : Array.Empty<string>()
        });
    }

    public Task<RemoteNodeInfo> RefreshTelemetryAsync(Guid nodeId,bool userApproved=false,CancellationToken ct=default)
    {
        if (!userApproved) { Unauthorized++; throw new InvalidOperationException(Marker); }
        ct.ThrowIfCancellationRequested();
        UsageChecks.Add(nodeId);
        return Task.FromResult(Nodes[nodeId] = Nodes[nodeId] with
        {
            Telemetry = new(Alias,1,0,new(32L<<30,15L<<30,true,AvailableIsEstimate:true),DateTimeOffset.UtcNow)
        });
    }

    public async Task<RemoteNodeInfo> RefreshDeviceAsync(Guid nodeId, bool userApproved=false, CancellationToken ct=default)
    {
        if (!userApproved || Nodes[nodeId].State == RemoteNodeState.Disabled)
        { Unauthorized++; throw new InvalidOperationException(Marker); }
        ct.ThrowIfCancellationRequested();
        AutoChecks.Add(nodeId);
        try
        {
            if (BlockRefresh) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            ct.ThrowIfCancellationRequested();
            var state = NextStatus;
            var now = DateTimeOffset.UtcNow;
            return Nodes[nodeId] = Nodes[nodeId] with
            {
                State = state, LastChecked = now,
                Models = state == RemoteNodeState.Online ? new[] { Alias } : Array.Empty<string>(),
                Telemetry = state == RemoteNodeState.Online
                    ? new(Alias,1,0,new(32L<<30,15L<<30,true,AvailableIsEstimate:true),now) : null
            };
        }
        catch (OperationCanceledException) { AutoCancelled++; throw; }
    }

    public Task<SessionHandoff> FetchSessionAsync(Guid nodeId,Guid sessionId,string headSha256,bool userApproved=false,
        CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        if (!userApproved || Nodes[nodeId].State==RemoteNodeState.Disabled || OfferedSession is not { } value ||
            value.SessionId!=sessionId || value.HeadSha256!=headSha256) throw new InvalidOperationException(Marker);
        SessionFetches++;
        return Task.FromResult(value);
    }

    public void Disable(Guid nodeId)
    {
        Revoked.Add(nodeId);
        Nodes[nodeId] = Nodes[nodeId] with { State = RemoteNodeState.Disabled, Models = Array.Empty<string>(), Telemetry = null };
    }

    public void Remove(Guid nodeId)
    {
        Removals++;
        Nodes.Remove(nodeId);
    }

    public IChatRoomProvider CreateRoomProvider(IReadOnlyDictionary<Guid, RemoteModelTarget> targets,
        bool userApproved = false)
    {
        if (!userApproved) { Unauthorized++; throw new InvalidOperationException(Marker); }
        var routes = new Dictionary<Guid, RemoteModelTarget>(targets);
        Routes.Add(routes);
        if (routes.Values.Any(t => !Nodes[t.NodeId].Models.Contains(t.ModelId)))
            throw new InvalidOperationException(Marker);
        return LastProvider = new Provider(this, routes);
    }

    private sealed class Provider(FakeDevices owner, Dictionary<Guid, RemoteModelTarget> routes) : IChatRoomProvider
    {
        public string Name => "Offline test transport";
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = routes[request.Speaker.Id];
            owner.Turns.Add((request.Speaker.Id, target.NodeId, request.Speaker.Model));
            if (request.Speaker.Model != target.ModelId || owner.Nodes[target.NodeId].State != RemoteNodeState.Online)
                throw new InvalidOperationException(Marker);
            return Task.FromResult("fixture-response");
        }
    }

    public void Dispose() => Disposals++;
}
