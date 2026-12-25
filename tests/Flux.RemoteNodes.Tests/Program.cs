using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using System.Text.Json;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;

internal static class Program
{
    private static readonly Guid First = Guid.NewGuid(), Second = Guid.NewGuid();
    private static readonly string PinA = new('A', 64), PinB = new('B', 64);
    private const string A = "https://192.168.1.7:9443", B = "https://100.64.2.3:9443";
    private static readonly RoomMember Member = new(Guid.NewGuid(), "worker", "small", "comment");
    private static readonly RoomMember Moderator = new(Guid.NewGuid(), "moderator", "large", "summarize");
    private static Dictionary<Guid, RemoteModelTarget> Targets() => new()
    {
        [Member.Id] = new(First, Member.Model), [Moderator.Id] = new(Second, Moderator.Model)
    };
    private static RoomTurnRequest Turn => new("goal", Member, [], false, 1, RoomDecisionMode.UserApproval);

    private static async Task Main()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=mock-only", key, HashAlgorithmName.SHA256);
        using var client = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        CheckTransportPolicy(client);
        DiscoveryProtocol();
        await Enrollment(client).WaitAsync(TimeSpan.FromSeconds(10));
        await AggregateUsage(client).WaitAsync(TimeSpan.FromSeconds(10));
        await RefreshOrdering(client).WaitAsync(TimeSpan.FromSeconds(10));
        await RefreshFailures(client).WaitAsync(TimeSpan.FromSeconds(10));
        await AutomaticRefresh(client).WaitAsync(TimeSpan.FromSeconds(10));
        await RoomFlow(client).WaitAsync(TimeSpan.FromSeconds(10));
        await StopAndTimeout(client).WaitAsync(TimeSpan.FromSeconds(10));
        await HostTests.Run(client).WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task AggregateUsage(X509Certificate2 client)
    {
        var mock = new MockNode(First, "192.168.1.7", "small") { ApprovedClient = client.GetCertHashString(HashAlgorithmName.SHA256) };
        using var registry = new RemoteNodeRegistry((_, hash) => mock.Connect(hash), TimeSpan.FromSeconds(2));
        registry.Register(First, "node", A, PinA);
        await RejectAsync<UnauthorizedAccessException>(() => registry.RefreshTelemetryAsync(First));
        Check((await registry.RefreshTelemetryAsync(First,true)).Telemetry == null && mock.TelemetryCalls == 0,"unregistered telemetry leaked");
        registry.Enable(First, client, true);
        await registry.CheckAsync(First);
        var previousChecked = registry.List().Single().LastChecked;
        await Task.Delay(5);
        var read = await registry.RefreshTelemetryAsync(First,true);
        Check(read.LastChecked > previousChecked && read.LastChecked == read.Telemetry?.CheckedAt, "authenticated usage should renew connectivity");
        Check(read.Telemetry is { ActiveRequests:1, QueuedRequests:0 } &&
            read.Telemetry.Memory.AvailableBytes == (15L << 30) && read.Telemetry.Memory.UnifiedMemory &&
            mock.TelemetryCalls == 1 && mock.Inferences == 0, "aggregate usage");
        foreach (var behavior in new[]{Mode.BadMemory,Mode.WrongNode,Mode.WrongClient,Mode.Replay,Mode.OldHost})
        {
            mock.Behavior = behavior;
            var failed = await registry.RefreshTelemetryAsync(First,true);
            Check(failed.Telemetry == null && failed.State == RemoteNodeState.Online && mock.Inferences == 0,
                "bad telemetry must not overwrite inference route or display stale values");
        }
        mock.Behavior = Mode.Normal;
        await registry.RefreshTelemetryAsync(First,true);
        registry.Disable(First);
        Check(registry.List().Single().Telemetry == null, "revoked sample retained");
        Console.WriteLine("PASS aggregate telemetry validation, approval, older host, revoke");
    }

    private static async Task RefreshFailures(X509Certificate2 client)
    {
        var hash = client.GetCertHashString(HashAlgorithmName.SHA256);
        var failures = 0;
        foreach (var known in new[] { false, true })
        foreach (var (fault, expected) in new[]
        {
            (Mode.WrongNode, RemoteNodeState.InvalidResponse), (Mode.WrongClient, RemoteNodeState.InvalidResponse),
            (Mode.Replay, RemoteNodeState.InvalidResponse), (Mode.RedirectUsage, RemoteNodeState.InvalidResponse),
            (Mode.TlsFailure, RemoteNodeState.Offline), (Mode.Offline, RemoteNodeState.Offline),
            (Mode.Unavailable, RemoteNodeState.Offline), (Mode.Denied, RemoteNodeState.ApprovalRequired),
            (Mode.Timeout, RemoteNodeState.TimedOut), (Mode.StallUsage, RemoteNodeState.TimedOut)
        })
        {
            // Healthy status and second peer. Only the first peer's telemetry fails.
            var a = new MockNode(First, "192.168.1.7", "small") { ApprovedClient = hash, OtherPeer = Second };
            var b = new MockNode(Second, "100.64.2.3", "large") { ApprovedClient = hash };
            using var registry = new RemoteNodeRegistry((id, h) => (id == First ? a : b).Connect(h),
                fault == Mode.StallUsage ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2));
            registry.Register(First, "first", A, PinA);
            registry.Register(Second, "second", B, PinB);
            registry.Enable(First, client, true);
            registry.Enable(Second, client, true);
            var other = await registry.RefreshDeviceAsync(Second, true);
            if (known) Check((await registry.RefreshDeviceAsync(First, true)).Telemetry != null, "online seed");
            a.UsageOnly = fault;
            var status = a.StatusCalls;
            var usage = a.TelemetryCalls;
            var result = await registry.RefreshDeviceAsync(First, true);
            var stored = registry.List().Single(n => n.NodeId == First);
            var untouched = registry.List().Single(n => n.NodeId == Second);
            var ok = result.NodeId == First && result.State == expected && stored.State == expected &&
                result.Models.Count == 0 && stored.Models.Count == 0 && result.Telemetry == null && stored.Telemetry == null &&
                a.StatusCalls - status == (known ? 0 : 1) && a.TelemetryCalls - usage == 1 &&
                a.Inferences == 0 && b.Inferences == 0 && b.StatusCalls == 1 && b.TelemetryCalls == 1 &&
                untouched.State == RemoteNodeState.Online && untouched.LastChecked == other.LastChecked &&
                untouched.Models.Single() == "large" && untouched.Telemetry == other.Telemetry &&
                !JsonSerializer.Serialize(stored).Contains("private-");
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {fault} known={known} state={result.State} " +
                $"status={a.StatusCalls-status} telemetry={a.TelemetryCalls-usage} infer={a.Inferences}");
            if (!ok) { failures++; continue; }
            Reject<InvalidOperationException>(() => registry.CreateRoomProvider(Targets(), true));
            a.UsageOnly = null;
            Check((await registry.RefreshDeviceAsync(First, true)).Telemetry?.ModelId == "small", "explicit recovery");
        }
        Check(failures == 0, $"failed device refresh cases: {failures}");
    }

    private static async Task RefreshOrdering(X509Certificate2 client)
    {
        var mock = new MockNode(First, "192.168.1.7", "small") { ApprovedClient = client.GetCertHashString(HashAlgorithmName.SHA256) };
        using var registry = new RemoteNodeRegistry((_, hash) => mock.Connect(hash), TimeSpan.FromSeconds(2));
        registry.Register(First, "first", A, PinA);
        registry.Enable(First, client, true);
        await registry.RefreshDeviceAsync(First, true);
        var online = await registry.RefreshDeviceAsync(First, true);
        Check(online.State == RemoteNodeState.Online && online.Telemetry?.ModelId == "small" &&
            mock.StatusCalls == 1 && mock.TelemetryCalls == 2, "healthy refresh repeated status");
        mock.UsageOnly = Mode.UsageBusy;
        var busy = await registry.RefreshDeviceAsync(First, true);
        Check(busy.State == RemoteNodeState.Online && busy.Telemetry == null && mock.StatusCalls == 2,
            "busy telemetry should allow independent status");
        mock.UsageOnly = Mode.HoldUsage;
        var late = registry.RefreshDeviceAsync(First, true);
        await mock.Entered.Task;
        await Task.Delay(10);
        mock.Behavior = Mode.Offline;
        var newer = await registry.CheckAsync(First);
        mock.Release.SetResult();
        var result = await late;
        Check(newer.State == RemoteNodeState.Offline && result.State == newer.State &&
            result.LastChecked == newer.LastChecked && result.Telemetry == null && result.Models.Count == 0 &&
            mock.Inferences == 0, "late success overwrote newer offline check");
        Console.WriteLine("PASS healthy single telemetry, busy fallback and stale success discarded");
    }

    private static async Task AutomaticRefresh(X509Certificate2 client)
    {
        var mock = new MockNode(First, "192.168.1.7", "small") { ApprovedClient = client.GetCertHashString(HashAlgorithmName.SHA256) };
        using var registry = new RemoteNodeRegistry((_, hash) => mock.Connect(hash), TimeSpan.FromSeconds(2));
        registry.Register(First, "node", A, PinA);
        await RejectAsync<UnauthorizedAccessException>(() => registry.RefreshDeviceAsync(First));
        Check((await registry.RefreshDeviceAsync(First,true)).State == RemoteNodeState.Disabled && mock.StatusCalls == 0,
            "poll opened an unapproved link");
        registry.Enable(First,client,true);
        var fresh = await registry.RefreshDeviceAsync(First,true);
        Check(fresh.State == RemoteNodeState.Online && fresh.Telemetry is { ActiveRequests:1 } &&
            fresh.Telemetry.CheckedAt == fresh.LastChecked && mock.StatusCalls == 1 && mock.TelemetryCalls == 1,
            "approved peer did not publish fresh status and usage");
        mock.Behavior = Mode.Offline;
        var offline = await registry.RefreshDeviceAsync(First,true);
        Check(offline.State == RemoteNodeState.Offline && offline.Telemetry == null &&
            mock.StatusCalls == 1 && mock.TelemetryCalls == 2,"offline should invalidate verified state without a second request");
        mock.Behavior = Mode.OldHost;
        var legacy = await registry.RefreshDeviceAsync(First,true);
        Check(legacy.State == RemoteNodeState.Online && legacy.Telemetry == null && legacy.Models.Single() == "small",
            "older host status should stay verified despite unknown usage");
        mock.Behavior = Mode.LegacyBusy;
        var busy = await registry.RefreshDeviceAsync(First,true);
        Check(busy.State == RemoteNodeState.Online && busy.LastChecked == legacy.LastChecked &&
            busy.Telemetry == null, "legacy busy status invented freshness or invalidated active state");
        mock.Behavior = Mode.WrongClient;
        Check((await registry.RefreshDeviceAsync(First,true)).State == RemoteNodeState.InvalidResponse,"untrusted poll result accepted");
        mock.Behavior = Mode.Normal;
        await registry.RefreshDeviceAsync(First,true);
        var provider = registry.CreateRoomProvider(new Dictionary<Guid,RemoteModelTarget>
            { [Member.Id] = new(First,"small") },true);
        mock.Behavior = Mode.IgnoreCancellation;
        var inference = provider.RespondAsync(Turn,default);
        await mock.Entered.Task;
        var during = await registry.RefreshDeviceAsync(First,true);
        Check(during.State == RemoteNodeState.Online && during.Telemetry is { ActiveRequests:1 } &&
            !inference.IsCompleted && mock.Inferences == 1,"refresh blocked, canceled or duplicated inference");
        mock.Release.SetResult();
        Check(await inference == "public small","inference interrupted by independent probe");
        var prior = registry.List().Single();
        mock.Behavior = Mode.ProbeStall;
        using var stop = new CancellationTokenSource();
        var pending = registry.RefreshDeviceAsync(First,true,stop.Token);
        await mock.Stalled.Task;
        var calls = mock.StatusCalls;
        await registry.RefreshDeviceAsync(First,true);
        Check(mock.StatusCalls == calls,"concurrent poll overlapped");
        stop.Cancel();
        await RejectAsync<OperationCanceledException>(() => pending);
        var after = registry.List().Single();
        Check(after.LastChecked == prior.LastChecked && after.State == prior.State && after.Telemetry == prior.Telemetry,
            "cancelled poll overwrote last authenticated state");
        mock.Behavior = Mode.IgnoreStatusCancellation;
        mock.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        mock.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = registry.RefreshDeviceAsync(First,true);
        await mock.Entered.Task;
        registry.Disable(First);
        mock.Release.SetResult();
        Check((await late).State == RemoteNodeState.Disabled && registry.List().Single().Telemetry == null &&
            mock.Inferences == 1,"late poll restored revoked trust or sent a conversation");
        Console.WriteLine("PASS bounded approved-device refresh, offline recovery, legacy host, inference isolation, cancellation and revoke");
    }

    private static void DiscoveryProtocol()
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var query = RemoteDiscovery.Query(nonce);
        var reply = RemoteDiscovery.Reply(query,First,9443,PinA)!;
        var peer = System.Net.IPAddress.Parse("192.168.1.7");
        var mask = System.Net.IPAddress.Parse("255.255.255.0");
        Check(reply.Length == query.Length && RemoteDiscovery.Parse(reply,nonce,peer) is {} found &&
            found.NodeId == First && found.Port == 9443 && found.ServerSha256 == PinA, "discovery packet roundtrip");
        Check(RemoteDiscovery.Parse(reply,new byte[16],peer) == null &&
            RemoteDiscovery.Parse(reply,nonce,System.Net.IPAddress.Parse("8.8.8.8")) == null &&
            RemoteDiscovery.Reply(query[..20],First,9443,PinA) == null &&
            RemoteDiscovery.SameSubnet(peer,mask,System.Net.IPAddress.Parse("192.168.1.234")) &&
            !RemoteDiscovery.SameSubnet(peer,mask,System.Net.IPAddress.Parse("192.168.2.1")) &&
            !RemoteDiscovery.SameSubnet(peer,System.Net.IPAddress.Any,peer), "discovery bounds or subnet");
        query[95] = 1;
        Check(RemoteDiscovery.Reply(query,First,9443,PinA) == null,"invalid padding accepted");
        // Advertisements remain unauthenticated. Conflicting IDs, endpoints or
        // pins poison all involved hints, not an arbitrary winning row.
        var clean=new DiscoveredNode(First,peer,9443,PinA);
        var second=new DiscoveredNode(Second,System.Net.IPAddress.Parse("192.168.1.234"),9444,PinB);
        Check(RemoteDiscovery.FilterCandidates(new[]{clean,clean,second}).Length==2,"identical replies not deduplicated");
        Check(RemoteDiscovery.FilterCandidates(new[]{clean,clean with {Port=9445},second}).SequenceEqual(new[]{second}),"conflicting identity accepted");
        Check(RemoteDiscovery.FilterCandidates(new[]{clean,second with {Address=clean.Address,Port=clean.Port}}).Length==0,"endpoint collision accepted");
        Check(RemoteDiscovery.FilterCandidates(new[]{clean,second with {ServerSha256=clean.ServerSha256}}).Length==0,"pin collision accepted");
        Check(RemoteDiscovery.FilterCandidates(new[]{clean with {Address=System.Net.IPAddress.Parse("8.8.8.8")},clean with {Port=0}}).Length==0,"invalid public or port hint accepted");
        Console.WriteLine("PASS unauthenticated fixed-size discovery codec and subnet bounds; no network");
    }

    private static void CheckTransportPolicy(X509Certificate2 fixture)
    {
        // Inspect the production handler and its pinning policy without opening a connection.
        using var handler = RemoteNodeTransport.Create(fixture, fixture.GetCertHashString(HashAlgorithmName.SHA256));
        using var wrong = RemoteNodeTransport.Create(fixture, PinB);
        var validate = handler.SslOptions.RemoteCertificateValidationCallback!;
        Check(!handler.AllowAutoRedirect && !handler.UseCookies && !handler.UseProxy &&
            handler.PlaintextStreamFilter != null && handler.MaxConnectionsPerServer == 1 &&
            handler.SslOptions.ClientCertificates!.Count == 1 &&
            validate(handler, fixture, null, SslPolicyErrors.None) &&
            !validate(handler, fixture, null, SslPolicyErrors.RemoteCertificateNameMismatch) &&
            !validate(handler, fixture, null, SslPolicyErrors.RemoteCertificateChainErrors) &&
            !wrong.SslOptions.RemoteCertificateValidationCallback!(wrong, fixture, null, SslPolicyErrors.None),
            "certificate or transport policy");
        Console.WriteLine("PASS offline transport policy and pin checks");
    }

    private static async Task Enrollment(X509Certificate2 client)
    {
        var mock = new MockNode(First, "192.168.1.7", "small");
        using var registry = new RemoteNodeRegistry((_, hash) => mock.Connect(hash), TimeSpan.FromSeconds(2));
        foreach (var bad in new[] { "http://10.1.2.3", "https://127.0.0.1", "https://[::1]", "https://8.8.8.8",
            "https://localhost", "https://host.internal", "https://169.254.169.254", "https://172.32.0.1",
            "https://100.63.255.255", "https://100.128.0.1", "https://[::ffff:10.1.2.3]", A + "/v1",
            A + "/../", A + "?q=1", A + "#fragment", "https://user:pass@10.0.0.1", "https://10.1" })
            Reject<ArgumentException>(() => registry.Register(First, "bad", bad, PinA));
        foreach (var valid in new[] { "https://10.1.2.3", "https://172.31.1.1", "https://100.127.255.1",
            "https://[fd7a:115c:a1e0::1234]" })
        {
            registry.Register(First, "private", valid, PinA);
            registry.Remove(First);
        }
        Reject<ArgumentException>(() => registry.Register(First, "bad", A, "short"));
        registry.Register(First, "node", A, PinA);
        Reject<InvalidOperationException>(() => registry.Register(Second, "duplicate", A, PinB));
        Reject<InvalidOperationException>(() => registry.Enable(First, client));
        Check((await registry.CheckAsync(First)).State == RemoteNodeState.Disabled && mock.StatusCalls == 0, "not opt-in");
        registry.Enable(First, client, true);
        Check((await registry.CheckAsync(First)).State == RemoteNodeState.ApprovalRequired, "remote approval missing");
        var selected = Targets();
        selected.Remove(Moderator.Id);
        Reject<InvalidOperationException>(() => registry.CreateRoomProvider(selected, true));
        mock.ApprovedClient = client.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (var mode in new[] { Mode.WrongClient, Mode.WrongNode, Mode.Replay, Mode.BadAlias, Mode.Redirect,
                     Mode.Oversized, Mode.Offline })
        {
            mock.Behavior = mode;
            var before = mock.StatusCalls;
            var state = await registry.CheckAsync(First);
            Check(state.State == (mode == Mode.Offline ? RemoteNodeState.Offline : RemoteNodeState.InvalidResponse)
                && state.Models.Count == 0 && mock.StatusCalls == before + 1, "untrusted status or retry");
        }
        mock.Behavior = Mode.Normal;
        Check((await registry.CheckAsync(First)).Models.Single() == "small", "model discovery");
        Reject<InvalidOperationException>(() => registry.CreateRoomProvider(selected));
        var provider = registry.CreateRoomProvider(selected, true);
        selected.Clear();
        await RejectAsync<InvalidOperationException>(() => provider.RespondAsync(Turn with { Speaker = Moderator }, default));
        await RejectAsync<InvalidOperationException>(() => provider.RespondAsync(Turn with
            { Speaker = Member with { Model = "other" } }, default));
        mock.ApprovedClient = null;
        await RejectAsync<InvalidOperationException>(() => provider.RespondAsync(Turn, default));
        Check(mock.Inferences == 0 && registry.List()[0].State == RemoteNodeState.ApprovalRequired, "revoked prompt sent");
        mock.ApprovedClient = client.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (var mode in new[] { Mode.WrongModel, Mode.UnexpectedAction })
        {
            mock.Behavior = mode;
            await RejectAsync<InvalidOperationException>(() => provider.RespondAsync(Turn, default));
            Check(registry.List()[0].State == RemoteNodeState.InvalidResponse, "non-text or wrong model accepted");
        }
        registry.Disable(First);
        registry.Enable(First, client, true);
        await RejectAsync<InvalidOperationException>(() => provider.RespondAsync(Turn, default));
        Check(mock.Inferences == 2 && !JsonSerializer.Serialize(registry.List()).Contains(mock.ApprovedClient),
            "old provider still authorized or credential metadata exposed");
        Console.WriteLine("PASS private destinations, opt-in, authenticated peer, strict replies and revocation");
    }

    private static async Task RoomFlow(X509Certificate2 client)
    {
        var hash = client.GetCertHashString(HashAlgorithmName.SHA256);
        var worker = new MockNode(First, "192.168.1.7", "small") { ApprovedClient = hash };
        var judge = new MockNode(Second, "100.64.2.3", "large") { ApprovedClient = hash, Behavior = Mode.TokenLimit };
        using var registry = new RemoteNodeRegistry((id, peer) => (id == First ? worker : judge).Connect(peer),
            TimeSpan.FromSeconds(2));
        registry.Register(First, "lan", A, PinA);
        registry.Register(Second, "tail", B, PinB);
        foreach (var id in new[] { First, Second })
        {
            registry.Enable(id, client, true);
            Check((await registry.CheckAsync(id)).State == RemoteNodeState.Online, "node offline");
        }

        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"mock-{Guid.NewGuid():N}"));
        try
        {
            var path = Path.Combine(root.FullName, "room.json");
            var project = Guid.NewGuid();
            var session = Guid.NewGuid();
            var rooms = new RoomService(path);
            rooms.EnsureRoom(project);
            rooms.Configure(project, new([Member, Moderator], Moderator.Id, RoomDecisionMode.UserApproval, 1));
            await rooms.StartAsync(project, session, "room goal", registry.CreateRoomProvider(Targets(), true));
            rooms = new RoomService(path);
            var stopped = rooms.Snapshot(project);
            Check(stopped.FailedTurn is { Kind: RoomTurnFailureKind.TokenLimit, IsModerator: true } &&
                worker.Inferences == 1 && judge.Inferences == 1 && !File.ReadAllText(path).Contains("private-") &&
                !File.ReadAllText(path).Contains(hash), "partial output, fallback or automatic retry");
            judge.Behavior = Mode.Normal;
            await rooms.ResumeFailedTurnAsync(project, stopped.Revision, stopped.FailedTurn!.Id,
                registry.CreateRoomProvider(Targets(), true));
            var ready = rooms.Snapshot(project);
            Check(ready.Phase == RoomPhase.AwaitingUser && worker.Inferences == 1 && judge.Inferences == 2 &&
                worker.Histories.Single() == 0 && judge.Histories.SequenceEqual(new[] { 1, 1 }) &&
                judge.Goals.All(g => g == "room goal") && ready.Proposal == "public large", "wrong recovery route");
            rooms.Approve(project, ready.Revision, ready.Messages[^1].Id);
            Check(new RoomService(path).SessionMessages(project, session).Length == 2, "session mismatch");
            worker.Behavior = Mode.Offline;
            await rooms.StartAsync(project, session, "offline", registry.CreateRoomProvider(Targets(), true));
            Check(rooms.Snapshot(project).Phase == RoomPhase.Failed && worker.Inferences == 1 && judge.Inferences == 2
                && !File.ReadAllText(path).Contains("private-detail"), "offline fallback or leaked data");
        }
        finally { root.Delete(true); }
        Console.WriteLine("PASS room selection across two mock nodes, restart, failed-turn recovery, no fallback");
    }

    private static async Task StopAndTimeout(X509Certificate2 client)
    {
        var mock = new MockNode(First, "192.168.1.7", "small") { ApprovedClient = client.GetCertHashString(HashAlgorithmName.SHA256) };
        using var registry = new RemoteNodeRegistry((_, hash) => mock.Connect(hash), TimeSpan.FromMilliseconds(500));
        registry.Register(First, "a", A, PinA);
        registry.Enable(First, client, true);
        await registry.CheckAsync(First);
        var provider = registry.CreateRoomProvider(new Dictionary<Guid, RemoteModelTarget>
            { [Member.Id] = new(First, "small") }, true);
        mock.Behavior = Mode.Stall;
        await RejectAsync<TimeoutException>(() => provider.RespondAsync(Turn, default));
        Check(registry.List().Single().State == RemoteNodeState.TimedOut && mock.Inferences == 1, "timeout replay");
        mock.Stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var cancelled = provider.RespondAsync(Turn, stop.Token);
        await mock.Stalled.Task;
        stop.Cancel();
        await RejectAsync<OperationCanceledException>(() => cancelled);
        mock.Behavior = Mode.IgnoreCancellation;
        var pending = provider.RespondAsync(Turn, default);
        await mock.Entered.Task;
        await RejectAsync<InvalidOperationException>(() => provider.RespondAsync(Turn, default));
        registry.Disable(First);
        mock.Release.SetResult();
        await RejectAsync<OperationCanceledException>(() => pending);
        Check(registry.List().Single().State == RemoteNodeState.Disabled && mock.Inferences == 3, "late response or overlap");
        Console.WriteLine("PASS timeout, cancellation, duplicate blocking and late responses");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}
