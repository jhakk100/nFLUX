using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;

internal static class HostTests
{
    private const string Address = "https://192.168.1.9:9443";
    private static readonly Guid Node = Guid.NewGuid();
    private static readonly ManagedEngineConfig Config = new(ManagedEngineKind.LlamaCpp, "never-open", "never-load");

    internal static async Task Run(X509Certificate2 client)
    {
        var hash = RemoteNodeTransport.Fingerprint(client);
        var engine = new FakeEngine();
        await using var host = new RemoteInferenceHost(Node, engine, TimeSpan.FromSeconds(1));
        using var registry = new RemoteNodeRegistry((_, peer) => new MemoryLink(host, peer), TimeSpan.FromSeconds(3));
        registry.Register(Node, "mock", Address, new string('B', 64));
        registry.Enable(Node, client, true);
        Check((await registry.CheckAsync(Node)).State == RemoteNodeState.Offline, "host not disabled");
        var model = engine.Info.RoomModel;
        Reject<UnauthorizedAccessException>(() => host.Enable("public", model, Config));
        Reject<ArgumentException>(() => host.Enable("../path", model, Config, true));
        Reject<ArgumentException>(() => host.Enable("public", model, Config with { MaxTokens = 4000 }, true));
        host.Enable("public", model, Config, true);
        Reject<UnauthorizedAccessException>(() => host.ApproveDevice(client));
        Check((await registry.CheckAsync(Node)).State == RemoteNodeState.ApprovalRequired, "approval missing");
        var options = host.ServerOptions(client);
        var validate = options.RemoteCertificateValidationCallback!;
        Check(options.ClientCertificateRequired && !validate(host, client, null, SslPolicyErrors.None), "unapproved TLS peer");
        host.ApproveDevice(client, true);
        Check(validate(host, client, null, SslPolicyErrors.None) &&
            !validate(host, client, null, SslPolicyErrors.RemoteCertificateChainErrors), "certificate validation");
        Check((await registry.CheckAsync(Node)).Models.Single() == "public", "catalog");
        string status = JsonSerializer.Serialize(new { nodeId = Node, requestId = Guid.NewGuid() });
        using (var tls = new SslStream(new MemoryStream()))
        using (var req = Request(status))
        using (var denied = await host.HandleAsync(tls, IPAddress.Parse("10.1.1.2"), req))
            Check(denied.StatusCode == HttpStatusCode.Unauthorized, "unauthenticated stream");
        await Expect(host, "spoof", status, 403);
        await Expect(host, hash, status, 200);
        await Expect(host, hash, status, 409);
        await Expect(host, hash, status, 404, "start");
        await Expect(host, hash, status[..^1] + ",\"command\":\"forbidden\"}", 400);
        await Expect(host, hash, status[..^1] + ",\"requestId\":null}", 400);
        await Expect(host, hash, new string('a', 128 * 1024 + 1), 413);
        await Expect(host, hash, TurnBody("other", 768), 403, "infer");
        await Expect(host, hash, TurnBody("public", 999), 400, "infer");
        Check(engine.Turns.Count == 0, "invalid request reached model");

        var project = Guid.NewGuid();
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"host-{Guid.NewGuid():N}"));
        try
        {
            var rooms = new RoomService(Path.Combine(dir.FullName, "rooms.json"));
            var team = rooms.EnsureRoom(project).Config;
            var members = team.Members.Take(2).Select(m => m with { Model = "public" }).ToArray();
            rooms.Configure(project, team with { Members = members });
            var targets = members.ToDictionary(m => m.Id, m => new RemoteModelTarget(Node, "public"));
            var provider = registry.CreateRoomProvider(targets, true);
            var first = Guid.NewGuid();
            await rooms.StartAsync(project, first, "session-A", provider);
            rooms.Approve(project);
            await rooms.StartAsync(project, first, "A next", provider);
            rooms.Approve(project);
            await rooms.StartAsync(project, Guid.NewGuid(), "session-B", provider);
            Check(engine.Turns.Count == 6 && engine.Turns.All(t => t.Speaker.Model == model) &&
                engine.Turns[2].SessionContext.Single().Goal == "session-A" &&
                engine.Turns[4].History.Length == 0 && engine.Turns[5].History.Length == 1 &&
                engine.Turns.Skip(4).All(t => t.SessionContext.Count == 0), "session or model leakage");
            rooms.Approve(project);
            engine.Limit = true;
            await rooms.StartAsync(project, first, "limit", provider);
            Check(rooms.Snapshot(project).FailedTurn?.Kind == RoomTurnFailureKind.TokenLimit, "lost typed output failure");
            engine.Limit = false;
        }
        finally { dir.Delete(true); }

        var original = engine.Info;
        engine.Info = original with { RoomModel = "managed:replacement" };
        Check((await registry.CheckAsync(Node)).State == RemoteNodeState.Offline, "stale engine routing");
        engine.Info = original;
        Check((await registry.CheckAsync(Node)).State == RemoteNodeState.Online, "host did not recover");
        engine.Block = true;
        using (var cancel = new CancellationTokenSource())
        using (var request = Request(TurnBody("public", 768), "infer"))
        {
            var disconnected = host.HandleAuthenticatedAsync(hash, request, cancel.Token);
            await engine.Started.Task;
            // The host returns 409 on status while inferring; usage must use the other lane.
            var refreshed = await registry.RefreshDeviceAsync(Node,true);
            Check(refreshed.State == RemoteNodeState.Online && refreshed.Telemetry is { ModelId:"public" } &&
                !engine.Token.IsCancellationRequested && !disconnected.IsCompleted,
                "automatic refresh did not use independent telemetry lane");
            cancel.Cancel();
            try
            {
                using var response = await disconnected;
                throw new Exception("caller cancellation ignored");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(engine.Token.IsCancellationRequested, "client disconnect did not reach engine");
            var draining = host.RevokeDeviceAsync(client);
            engine.Release.SetResult("cancelled");
            await draining;
        }
        host.ApproveDevice(client, true);
        engine.ResetGate();
        var waiting = Expect(host, hash, TurnBody("public", 768), 504, "infer");
        await engine.Started.Task;
        await Expect(host, hash, TurnBody("public", 768), 409, "infer");
        await waiting;
        Check(engine.Token.IsCancellationRequested, "timeout did not cancel inference");
        var revoke = host.RevokeDeviceAsync(client);
        Check(!revoke.IsCompleted, "lost draining task");
        engine.Release.SetResult("discard");
        await revoke;
        await Expect(host, hash, status, 403);
        host.ApproveDevice(client, true);
        engine.ResetGate();
        var late = Expect(host, hash, TurnBody("public", 768), 403, "infer");
        await engine.Started.Task;
        var stop = host.StopAsync();
        await late;
        Check(engine.Token.IsCancellationRequested && !stop.IsCompleted, "stop did not retain active task");
        engine.Release.SetResult("late");
        await stop;
        await Expect(host, hash, status, 503);
        Check(engine.Turns.Count == 10, "duplicate inference");
        Console.WriteLine("PASS authenticated in-memory host, room sessions, stale engine, bounds, timeout and shutdown");
    }

    private static string TurnBody(string model, int maxTokens) => JsonSerializer.Serialize(new
    {
        nodeId = Node, requestId = Guid.NewGuid(), model, maxTokens, goal = "goal", round = 1, isModerator = false,
        name = "worker", role = "review", decisionMode = "UserApproval", history = Array.Empty<object>(),
        sessionContext = Array.Empty<object>()
    });

    private static HttpRequestMessage Request(string body, string route = "status") =>
        new(HttpMethod.Post, Address + "/nflux/v1/" + route)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task Expect(RemoteInferenceHost host, string hash, string body, int code, string route = "status")
    {
        using var request = Request(body, route);
        request.Headers.TryAddWithoutValidation("X-Client-Sha256", "spoof");
        using var response = await host.HandleAuthenticatedAsync(hash, request, default);
        Check((int)response.StatusCode == code, $"expected {code}, got {response.StatusCode}");
        if (code != 200) Check((await response.Content.ReadAsByteArrayAsync()).Length == 0, "raw error response");
    }

    private sealed class MemoryLink(RemoteInferenceHost host, string hash) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            host.HandleAuthenticatedAsync(hash, request, ct);
    }

    private sealed class FakeEngine : IManagedEngineCommands
    {
        internal ManagedEngineInfo Info = new(ManagedEngineKind.LlamaCpp, "internal", $"managed:{Guid.NewGuid():N}", 12345);
        internal List<RoomTurnRequest> Turns { get; } = [];
        internal bool Limit, Block;
        internal CancellationToken Token;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ResetGate()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public ManagedEngineInfo Status() => Info;
        public Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default)
        {
            Check(approved && turn.Speaker.Model == Info.RoomModel, "unapproved inference");
            Turns.Add(turn);
            if (Limit) throw new ModelOutputException(ModelOutputFailure.TokenLimit, 768);
            if (!Block) return Task.FromResult("public");
            Token = ct;
            Started.TrySetResult();
            return Release.Task;
        }
        public IReadOnlyList<ManagedEngineDescriptor> List() => throw new NotSupportedException();
        public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task StopAsync(string expectedRoomModel) => throw new NotSupportedException();
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("missing " + typeof(T).Name);
    }
}
