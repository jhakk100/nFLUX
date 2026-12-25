using System.Net;
using System.Runtime.InteropServices;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Flux.Core;
using Flux.Core.Connections;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;
using Flux.Node;
using Entry = Flux.Node.Program;

namespace Flux.Node.Tests;

internal static class NodeTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private static async Task DerPreflight()
    {
        if (!OperatingSystem.IsLinux()) return; // Linux synthetic FIFO; other OS path semantics remain separately tested.
        var folder = Path.Combine(AppContext.BaseDirectory, "der-preflight-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var platform = new NodePlatform();
            var regular = Path.Combine(folder, "small.cer");
            var bytes = new byte[] { 1, 2, 3 }; // noncertificate fixture; parser/identity tests are separate
            File.WriteAllBytes(regular, bytes);
            Check(platform.ReadClientDer(regular).SequenceEqual(bytes), "regular DER bytes not preserved");
            var pipe = Path.Combine(folder, "synthetic-fifo.cer");
            Check(MkFifo(pipe, 384) == 0, "synthetic FIFO creation failed");
            try
            {
                var reading = Task.Run(() => platform.ReadClientDer(pipe));
                await reading.WaitAsync(TimeSpan.FromSeconds(2));
                throw new Exception("nonregular FIFO was accepted");
            }
            catch (ArgumentException) { }
            catch (TimeoutException) { throw new Exception("nonregular FIFO blocked certificate preflight"); }
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine("PASS bounded certificate preflight rejects unopened synthetic FIFO");
    }

    private static X509Certificate2 Issue(ECDsa key, bool server)
    {
        var request = new CertificateRequest("CN=synthetic", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
            { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, false));
        if (server)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Parse("100.64.0.9"));
            request.CertificateExtensions.Add(names.Build());
        }
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
    }

    private static string Pin(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public static async Task Main()
    {
        await DerPreflight();
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var server = Issue(serverKey, true);
        using var client = Issue(clientKey, false);
        using var shared = Issue(serverKey, false);
        using var wrongUsage = Issue(clientKey, true);
        var id = Guid.NewGuid();
        string root = OperatingSystem.IsWindows() ? @"C:\synthetic" : "/synthetic";
        string[] start = ["start", "--node-id", id.ToString("D"), "--bind", "100.64.0.9",
            "--port", "9443", "--alias", "demo-A", "--kind", "llama-cpp", "--exe",
            Path.Combine(root, "llama-server"), "--model", Path.Combine(root, "private.gguf"),
            "--server-sha256", Pin(server), "--client-der", Path.Combine(root, "peer.cer"),
            "--client-sha256", Pin(client).ToLowerInvariant(), "--approve-model", "--approve-listen", "--approve-client"];

        string[] Set(string key, string value)
        {
            string[] copy = [.. start];
            copy[Array.IndexOf(copy, key) + 1] = value;
            return copy;
        }

        async Task<Mock> Run(string[] args, int expected, string commands = "stop\n", Mock? mock = null,
            CancellationToken ct = default, TextReader? reader = null, bool? macArm64 = null)
        {
            mock ??= new Mock(server, client);
            int code = await Entry.RunAsync(args, reader ?? new StringReader(commands), mock.Output, mock, mock, ct, macArm64)
                .WaitAsync(TimeSpan.FromSeconds(5));
            string log = mock.Output.ToString();
            Check(code == expected, $"exit {code} instead of {expected}");
            Check(!log.Contains("SECRET") && !log.Contains("private.gguf") && !log.Contains("peer.cer") &&
                !log.Contains(Pin(server), StringComparison.OrdinalIgnoreCase) &&
                !log.Contains(Pin(client), StringComparison.OrdinalIgnoreCase), "sensitive output");
            if (expected == 2 || args.Length <= 1) Check(mock.Events.Count == 0, "access before approval");
            if (expected == 3) Check(!mock.Events.Contains("start"), "model started before authentication");
            if (mock.Granted != null) Check(!mock.Granted(), "grant retained after shutdown");
            Check(!mock.Events.Contains("run"), "status caused inference");
            return mock;
        }

        // Session-only CLI requires separate explicit snapshot/client/listener approval.
        // Parse and local format preflight only; no certificate store or socket touched.
        var folder=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"nflux-session-node-"+Guid.NewGuid().ToString("N")));
        try
        {
            var snapshotPath=Path.Combine(folder.FullName,"fixture.nflux-session.json");
            var snapshot=SessionHandoffCodec.Create(Guid.NewGuid(),Guid.NewGuid(),"fixture",[]);
            File.WriteAllBytes(snapshotPath,SessionHandoffCodec.Encode(snapshot));
            string[] share=["share-session","--node-id",id.ToString("D"),"--bind","100.64.0.9","--port","9443",
                "--snapshot",snapshotPath,"--server-sha256",Pin(server),"--client-der",Path.Combine(folder.FullName,"peer.cer"),
                "--client-sha256",Pin(client),"--approve-session","--approve-client","--approve-listen"];
            var sessionParsed=SessionShareCommand.Parse(share);
            Check(sessionParsed.Identity.Alias=="session-only" && !sessionParsed.Identity.Discover && sessionParsed.Snapshot==snapshotPath &&
                SessionHandoffCodec.Decode(SessionShareCommand.ReadSnapshot(snapshotPath)).HeadSha256==snapshot.HeadSha256,
                "session-only command or bounded bytes");
            void RejectShare(string[] argv)
            {
                try { _=SessionShareCommand.Parse(argv); } catch(ArgumentException) { return; }
                catch(InvalidOperationException) { return; }
                throw new Exception("unsafe session host args admitted");
            }
            foreach (var flag in new[]{"--approve-session","--approve-client","--approve-listen"})
                RejectShare(share.Where(x=>x!=flag).ToArray());
            RejectShare([..share,"--approve-discovery"]);
            RejectShare([..share,"--kind","llama-cpp"]);
            foreach (var address in new[]{"0.0.0.0","127.0.0.1","8.8.8.8","localhost"})
                RejectShare(share.Select(x=>x=="100.64.0.9" ? address : x).ToArray());
            if (OperatingSystem.IsLinux())
            {
                var pipe=Path.Combine(folder.FullName,"pipe.nflux-session.json");
                Check(MkFifo(pipe,384)==0,"synthetic session FIFO creation");
                var pendingPipe=Task.Run(()=>SessionShareCommand.ReadSnapshot(pipe));
                try { await pendingPipe.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("session FIFO accepted"); }
                catch (ArgumentException) { }
            }
        }
        finally { folder.Delete(true); }
        Console.WriteLine("PASS session-only command approval, private IP, no discovery/model flags, bounded local snapshot");

        await Run([], 0);
        await Run(["help"], 0);
        await Run(["status"], 2);
        foreach (string flag in new[] { "--approve-client", "--approve-listen", "--approve-model" })
            await Run(start.Where(x => x != flag).ToArray(), 2);
        await Run([.. start, "--approve-listen"], 2);
        await Run([.. start, "--port", "9444"], 2);
        await Run([.. start, "--password", "SECRET"], 2);
        foreach (var address in new[] { "0.0.0.0", "::", "127.0.0.1", "::1", "8.8.8.8", "localhost",
                     "10.1", "010.0.0.1", "100.128.0.1", "::ffff:10.0.0.1", "fd7a:115c:a1e0::1%5" })
            await Run(Set("--bind", address), 2);
        foreach (var port in new[] { "0", "-1", "65536", "auto" }) await Run(Set("--port", port), 2);
        await Run(Set("--node-id", Guid.Empty.ToString()), 2);
        await Run(Set("--model", "relative.gguf"), 2);
        await Run(Set("--exe", "command"), 2);
        await Run(Set("--alias", "../private"), 2);
        await Run(Set("--client-der", Path.Combine(root, "private.pfx")), 2);
        await Run(Set("--server-sha256", Pin(client)), 2);
        await Run(Set("--client-sha256", "SECRET"), 2);
        await Run(Set("--server-sha256", new string('A', 64)), 3);
        await Run(Set("--client-sha256", new string('B', 64)), 3);
        await Run(Set("--bind", "192.168.1.90"), 3);
        await Run(Set("--bind", "fd7a:115c:a1e0::1"), 3);
        await Run(Set("--client-sha256", Pin(shared)), 3, mock: new(server, shared));
        await Run(Set("--client-sha256", Pin(wrongUsage)), 3, mock: new(server, wrongUsage));
        await Run(start, 3, mock: new(server, client) { Reject = "client" });

        // Simulate supported and unsupported architectures without a model, listener, OS keychain or MLX install.
        string[] mlx = Set("--kind", "mlx-lm");
        mlx[Array.IndexOf(mlx, "--exe") + 1] = Path.Combine(root, "python3.12");
        mlx[Array.IndexOf(mlx, "--model") + 1] = Path.Combine(root, "private-mlx");
        var parsed = NodeOptions.Parse(mlx, true);
        Check(parsed.Model.Kind == ManagedEngineKind.MlxLm && parsed.Model.ContextSize == 4096 &&
              parsed.Model.MaxTokens == null && parsed.Model.ReasoningEffort == null &&
              parsed.Model.Model == Path.Combine(root, "private-mlx"), "MLX bounded defaults");
        await Run(mlx, 2, macArm64: false);
        if (!NodeOptions.NativeMacArm64) await Run(mlx, 2);
        foreach (var approval in new[] { "--approve-model", "--approve-client", "--approve-listen" })
            await Run(mlx.Where(x => x != approval).ToArray(), 2, macArm64: true);
        string[] InvalidMlx(string key, string value)
        {
            var copy = (string[])mlx.Clone();
            copy[Array.IndexOf(copy, key) + 1] = value;
            return copy;
        }
        await Run(InvalidMlx("--model", "owner/repo"), 2, macArm64: true);
        await Run(InvalidMlx("--model", "https://example.invalid/model"), 2, macArm64: true);
        await Run(InvalidMlx("--exe", Path.Combine(root, "shell")), 2, macArm64: true);
        await Run([.. mlx, "--max-tokens", "99999"], 2, macArm64: true);
        await Run(mlx, 3, mock: new(server, client) { Reject = "client" }, macArm64: true);
        await Run(mlx, 4, macArm64: true); // platform advertised but adapter unavailable: no fallback
        var mlxModel = new Mock(server, client) { Mlx = true };
        await Run(mlx, 0, "status\nstop\n", mlxModel, macArm64: true);
        Check(mlxModel.Events.SequenceEqual(new[] { "identity", "server", "client", "start", "listen", "drain", "stop" }),
              "MLX consent/cleanup order");
        Check(!mlxModel.Output.ToString().Contains("private-mlx") && !mlxModel.Output.ToString().Contains("python3.12"),
            "MLX path leaked");
        var badPort = await Run(mlx, 4, mock: new(server, client) { Mlx = true, MlxPort = 2345 }, macArm64: true);
        Check(!badPort.Events.Contains("listen") && badPort.Events.Last() == "stop", "MLX socket-bearing model exposed");
        var mlxFailed = await Run(mlx, 4, mock: new(server, client) { Mlx = true, FailBind = true }, macArm64: true);
        Check(mlxFailed.Events.Last() == "stop", "MLX bind failure cleanup");
        await Run(start, 3, mock: new(server, client) { Reject = "server" });

        Check(!NodeOptions.Parse(start).Discover && NodeOptions.Parse([..start,"--approve-discovery"]).Discover,
            "discovery must require explicit opt-in");
        await Run([..start,"--approve-discovery","--approve-discovery"],2);
        var normal = await Run(start, 0, "status\r\nstop\n");
        Check(normal.Events.SequenceEqual(new[] { "identity", "server", "client", "start", "listen", "drain", "stop" }),
            "unexpected start or cleanup order");
        Check(normal.Output.ToString().Split($"sharing {id:D} https://100.64.0.9:9443/ demo-A").Length == 3,
            "missing initial or requested status");
        Check((await Run(start, 0, "")).Events.Last() == "stop", "EOF cleanup");
        Check((await Run(start, 4, "run SECRET\n")).Events.Last() == "stop", "unexpected command cleanup");
        var busy = await Run(start, 4, mock: new(server, client) { Current = Mock.Other });
        Check(!busy.Events.Contains("start") && !busy.Events.Contains("stop"), "foreign engine touched");
        var stale = await Run(start, 4, mock: new(server, client) { Replace = true });
        Check(stale.Events.Last() == "drain" && stale.Current == Mock.Other, "replacement engine touched");
        var failed = await Run(start, 4, mock: new(server, client) { FailBind = true });
        Check(failed.Events.Last() == "stop" && !failed.Output.ToString().Contains("sharing"), "bind failure cleanup");
        var broken = await Run(start, 4, mock: new(server, client) { FailDrain = true });
        Check(broken.Events.Last() == "stop" && broken.Output.ToString().Contains("listener cleanup failed") &&
              !broken.Output.ToString().Contains("stopped"), "cleanup failure hidden");
        Check((await Run(start, 130, ct: new CancellationToken(true))).Events.Count == 0, "pre-canceled start");

        using var cancel = new CancellationTokenSource();
        var draining = new Mock(server, client) { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var pending = Run(start, 130, mock: draining, ct: cancel.Token, reader: new CancelReader(cancel));
        await draining.Draining.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!pending.IsCompleted && draining.Current != null, "premature model cleanup");
        draining.Hold.SetResult();
        Check((await pending).Events.Last() == "stop", "cancel cleanup");
        Console.WriteLine("PASS nflux-node mock CLI, identities, permissions and shutdown");
    }

    private sealed class CancelReader(CancellationTokenSource cancel) : TextReader
    {
        public override int Read()
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        }
    }

    private sealed class Mock(X509Certificate2 server, X509Certificate2 client) : IManagedEngineCommands, INodePlatform
    {
        internal static readonly ManagedEngineInfo Other = new(ManagedEngineKind.LlamaCpp, "other", "managed:other", 2345);
        internal ManagedEngineInfo? Current;
        internal List<string> Events { get; } = [];
        internal StringWriter Output { get; } = new();
        internal bool FailBind, Replace, FailDrain, Mlx;
        internal int MlxPort;
        internal string? Reject;
        internal Func<bool>? Granted;
        internal TaskCompletionSource? Hold;
        internal TaskCompletionSource Draining { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public X509Certificate2 OpenServer(NodeOptions options)
        {
            Events.Add("identity");
            return new X509Certificate2(server);
        }
        public byte[] ReadClientDer(string path) => client.RawData;
        public bool Trusted(X509Certificate2 certificate, string purpose)
        {
            string role = purpose == "1.3.6.1.5.5.7.3.1" ? "server" : "client";
            Events.Add(role);
            return Reject != role && Pin(certificate) == Pin(role == "server" ? server : client);
        }
        public Task<Func<Task>> ListenAsync(RemoteInferenceHost host, NodeOptions options,
            X509Certificate2 identity, CancellationToken ct)
        {
            Events.Add("listen");
            var verify = host.ServerOptions(identity).RemoteCertificateValidationCallback!;
            Granted = () => verify(host, client, null, SslPolicyErrors.None);
            Check(Granted() && !verify(host, server, null, SslPolicyErrors.None) &&
                !verify(host, client, null, SslPolicyErrors.RemoteCertificateChainErrors), "approval scope");
            if (FailBind) throw new IOException("SECRET");
            if (Replace) Current = Other;
            return Task.FromResult<Func<Task>>(async () =>
            {
                await host.StopAsync();
                Events.Add("drain");
                Draining.TrySetResult();
                if (Hold != null) await Hold.Task;
                if (FailDrain) throw new OperationCanceledException("SECRET");
            });
        }
        public IReadOnlyList<ManagedEngineDescriptor> List() => Mlx ? [new(ManagedEngineKind.MlxLm, true)] : [new(ManagedEngineKind.LlamaCpp, true)];
        public ManagedEngineInfo? Status() => Current;
        public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct)
        {
            Check(approved && Current == null &&
                (Mlx ? config.Kind == ManagedEngineKind.MlxLm && config.Model.EndsWith("private-mlx") &&
                       config.ContextSize == 4096 && config.MaxTokens == null && config.ReasoningEffort == null
                     : config.Kind == ManagedEngineKind.LlamaCpp && config.Model.EndsWith("private.gguf")), "engine approval");
            Events.Add("start");
            Current = new(config.Kind, "SECRET", "managed:" + Guid.NewGuid().ToString("N"), Mlx ? MlxPort : 2345);
            return Task.FromResult(Current);
        }
        public Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct)
        {
            Events.Add("run");
            throw new Exception("unexpected inference");
        }
        public Task StopAsync(string expectedRoomModel)
        {
            Check(Current?.RoomModel == expectedRoomModel && Granted?.Invoke() != true, "ownership or grant");
            Events.Add("stop");
            Current = null;
            return Task.CompletedTask;
        }
    }
}
