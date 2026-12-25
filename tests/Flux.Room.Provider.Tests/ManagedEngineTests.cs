using Flux.Core.Connections.Flm;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;

internal static class ManagedEngineTests
{
    private static void Check(bool pass, string label)
    {
        if (!pass) throw new Exception("Managed engine mock failure: " + label);
    }

    private static async Task<T> Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    public static async Task RunAsync()
    {
        var tmp = Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && (tmp.StartsWith("/var/") || tmp.StartsWith("/tmp/"))) tmp = "/private" + tmp;
        var dir = Path.Combine(tmp, "nflux managed " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        // Inert magic bytes only. No OS process, socket, actual engine or model is used.
        var llama = Path.Combine(dir, "llama-server");
        var llamaWin = Path.Combine(dir, "llama-server.exe");
        var flm = Path.Combine(dir, "flm.exe");
        var model = Path.Combine(dir, "sample gguf & test.gguf");
        try
        {
            File.WriteAllBytes(llama, [0xcf, 0xfa, 0xed, 0xfe]);
            File.WriteAllBytes(flm, [0x4d, 0x5a, 0, 0]);
            File.WriteAllBytes(llamaWin, [0x4d, 0x5a, 0, 0]);
            File.WriteAllBytes(model, Encoding.ASCII.GetBytes("GGUF" + new string('x', 20)));
            var mac = new ManagedEngineConfig(ManagedEngineKind.LlamaCpp, llama, model);
            var windows = new ManagedEngineConfig(ManagedEngineKind.Flm, flm, "gemma4-it:12b", 8192, "none", 2048);
            await Commands(mac);
            await Lifecycle(mac);
            await Flm(windows);
            await CatalogCompatibility(windows);
            await InstalledStateChanges(windows);
            var win = new Runtime(true);
            await using (var engine = Manager(win))
            {
                await engine.StartAsync(mac with { ExecutablePath = llamaWin });
                Check(win.Starts.Single().FileName == llamaWin && win.Bodies.Count == 0, "Windows llama-server");
            }
            Check(win.Kills == 1, "dispose unloads engine");
            await FailurePaths(mac, windows);
            Console.WriteLine("PASS: managed local engine offline process and HTTP scenarios.");
        }
        finally
        {
            foreach (var file in new[] { llama, llamaWin, flm, model, Path.Combine(dir, "unknown-seed-api.json") }) File.Delete(file);
            Directory.Delete(dir);
        }
    }

    private static ManagedLocalEngine Manager(Runtime runtime, int timeoutMs = 3000) =>
        new(runtime, TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(5));

    private static RoomTurnRequest Request(ManagedEngineInfo info, string marker) =>
        new("goal-" + marker, new RoomMember(Guid.NewGuid(), "author", info.RoomModel, "review"),
            [], false, 1, RoomDecisionMode.UserApproval)
        { SessionContext = [new RoomContextPair(1, "previous-" + marker, "decision-" + marker)] };

    private static async Task Commands(ManagedEngineConfig config)
    {
        var runtime = new Runtime(false);
        await using var engine = Manager(runtime);
        IManagedEngineCommands commands = new ManagedEngineCommands(engine);
        Check(commands.List().Single(x => x.PlatformSupported).Kind == ManagedEngineKind.LlamaCpp &&
            commands.Status() == null, "list and status only describe this process");
        await Reject<UnauthorizedAccessException>(() => commands.StartAsync(config, approved: false));
        Check(runtime.Starts.Count == 0 && runtime.Paths.Count == 0, "no start without explicit approval");
        var info = await commands.StartAsync(config, approved: true);
        var turn = Request(info, "cli");
        await Reject<UnauthorizedAccessException>(() => commands.RunAsync(turn, approved: false));
        await Reject<InvalidOperationException>(() => commands.RunAsync(turn with
            { Speaker = turn.Speaker with { Model = "other" } }, approved: true));
        Check(runtime.Bodies.Count == 0 && commands.Status() == info, "no automatic choice or unapproved inference");
        Check(await commands.RunAsync(turn, approved: true) == "OK" && runtime.Bodies.Count == 1, "one authorized CLI turn");
        await Reject<InvalidOperationException>(() => commands.StopAsync("managed:stale"));
        Check(runtime.Kills == 0, "stale stop denied");
        await commands.StopAsync(info.RoomModel);
        Check(commands.Status() == null && runtime.Kills == 1, "exact instance stop");
    }

    private static async Task Lifecycle(ManagedEngineConfig config)
    {
        var fake = new Runtime(false) { Loading = true };
        await using var engine = Manager(fake);
        var info = await engine.StartAsync(config);
        Check(info == engine.Current && ManagedLocalEngine.IsManagedModel(info.RoomModel) &&
            !config.ToString().Contains(config.Model) && !info.ToString().Contains("sample"), "opaque room reference");
        Check(await engine.StartAsync(config) == info && fake.Starts.Count == 1 && fake.Bodies.Count == 0, "reuse weights");
        var start = fake.Starts.Single();
        Check(!start.UseShellExecute && start.Arguments.Length == 0 &&
            start.ArgumentList.SequenceEqual(new[] { "--model", config.Model, "--alias", info.ModelId, "--host", "127.0.0.1",
                "--port", "41235", "--ctx-size", "4096", "--parallel", "1", "--offline", "--no-webui", "--no-mmproj", "--log-disable" }),
            "GGUF kept as one argument, local offline single slot");
        Check(fake.Paths.SequenceEqual(new[] { "/health", "/health", "/v1/models" }), "ready after 503 without inference");
        await Reject<InvalidOperationException>(() => engine.StartAsync(config with { ContextSize = 8192 }));
        await using var other = Manager(new Runtime(false));
        await Reject<InvalidOperationException>(() => other.StartAsync(config));
        await other.StopAsync();
        Check(fake.Kills == 0, "no cross-instance stop");
        using var registry = new ApiConnectionRegistry(Path.Combine(Path.GetDirectoryName(config.Model)!, "router.json"),
            fake.Transport());
        using (var unbound = new RegisteredRoomProvider(registry, new RoomDemoProvider(), true))
            await Reject<InvalidOperationException>(() => unbound.RespondAsync(Request(info, "stale"), default));
        using (var router = new RegisteredRoomProvider(registry, new RoomDemoProvider(), true) { ManagedEngine = engine })
        {
            var a = router.RespondAsync(Request(info, "only-A"), default);
            var b = router.RespondAsync(Request(info, "only-B"), default);
            await Task.WhenAll(a, b);
        }
        Check(engine.Current == info && fake.Kills == 0, "room disposal does not unload the shared engine");
        Check(fake.MaxConcurrent == 1 && fake.Bodies.Count == 2 && fake.Bodies[0].Contains("previous-only-A") &&
            !fake.Bodies[0].Contains("only-B") && fake.Bodies[1].Contains("previous-only-B") &&
            !fake.Bodies[1].Contains("only-A") && !fake.Bodies[0].Contains("reasoning_effort"), "isolated contexts, serialized POST");
        fake.FailPost = true;
        await Reject<InvalidOperationException>(() => engine.TestAsync());
        Check(fake.Bodies.Count == 3 && engine.GetRecentDiagnostics()[0].Outcome == ModelOutcome.HttpError, "no inference replay");
        fake.FailPost = false;
        fake.BlockPost = true;
        var pending = engine.TestAsync();
        await fake.PostEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(engine.Usage is { ActiveRequests:1,QueuedRequests:0 }, "managed active telemetry");
        using var cancel = new CancellationTokenSource();
        var queued = engine.TestAsync(cancel.Token);
        Check(engine.Usage is { ActiveRequests:1,QueuedRequests:1 }, "managed queue telemetry");
        cancel.Cancel();
        var cancelled = await Reject<OperationCanceledException>(() => queued);
        Check(cancelled.CancellationToken == cancel.Token && fake.Bodies.Count == 4, "queued cancellation before dispatch");
        Check(engine.Usage is { ActiveRequests:1,QueuedRequests:0 }, "cancelled request retained in queue");
        await engine.StopAsync();
        await Reject<OperationCanceledException>(() => pending);
        Check(engine.Current == null && engine.Usage == null && fake.Kills == 1 && engine.GetRecentDiagnostics().Count == 0, "unload after cancellation");
        var next = await engine.StartAsync(config);
        Check(next.RoomModel != info.RoomModel && next.ModelId != info.ModelId, "fresh process identity");
        await Reject<InvalidOperationException>(() => engine.RespondAsync(Request(info, "stale"), default));
        fake.ListenerOwned = false;
        await Reject<InvalidOperationException>(() => engine.TestAsync());
        Check(fake.Bodies.Count == 4, "stale and foreign endpoint denied");
        fake.FailKillOnce = true;
        await Reject<InvalidOperationException>(() => engine.StopAsync());
        await Reject<InvalidOperationException>(() => other.StartAsync(config));
        await engine.StopAsync();
        await engine.StopAsync();
        Check(fake.Kills == 2, "failed shutdown retains lease and handle for retry");
    }

    private static async Task CatalogCompatibility(ManagedEngineConfig windows)
    {
        int mismatches = 0;
        foreach (var (label, text, allowed) in new (string, string, bool)[]
        {
            ("installed", "{\"models\":[{\"tag\":\"fixture:4b\",\"installed\":true}]}", true),
            ("bom_utf8", "\ufeff{\"models\":[{\"tag\":\"fixture:4b\",\"downloaded\":true}]}", true),
            ("known_preamble", "[FLM] Fetching models from: private-fixture\r\n{\"models\":[{\"tag\":\"fixture:4b\",\"installed\":true}]}", true),
            ("noisy", "private-fixture\n[{\"tag\":\"fixture:4b\",\"installed\":true}]", false),
            ("invalid_json", "{\"models\":[", false),
            ("conflicting_installed", "[{\"tag\":\"fixture:4b\",\"installed\":true,\"downloaded\":false}]", false),
            ("duplicate_installed", "[{\"tag\":\"fixture:4b\",\"installed\":false,\"installed\":true}]", false),
            ("duplicate_tag", "[{\"tag\":\"fixture:4b\",\"installed\":true},{\"tag\":\"fixture:4b\",\"installed\":false}]", false),
            ("no_installation_proof", "[{\"tag\":\"fixture:4b\",\"outdated\":true}]", false),
            ("wrong_tag_display_match", "[{\"tag\":\"other:4b\",\"name\":\"fixture:4b\",\"installed\":true}]", false),
            ("absent", "[{\"tag\":\"fixture:4b\",\"installed\":false}]", false),
            ("extra_document", "[{\"tag\":\"fixture:4b\",\"installed\":true}]\n{}", false),
        })
        {
            var fake = new Runtime(true) { Catalog = Encoding.UTF8.GetBytes(text) };
            await using var engine = Manager(fake);
            var commands = new ManagedEngineCommands(engine);
            bool started = false;
            try
            {
                var info = await commands.StartAsync(windows with { Model = "fixture:4b" }, approved: true);
                started = true;
                await commands.StopAsync(info.RoomModel);
            }
            catch (InvalidOperationException ex)
            {
                Check(ex is FlmStartupException { Stage: FlmStartupStage.Catalog or FlmStartupStage.Installation } &&
                    !ex.ToString().Contains("private-fixture") && ex.InnerException == null, "sanitized catalog failure");
            }
            if (started != allowed || fake.Starts.Count != (allowed ? 5 : 1))
            {
                Console.WriteLine($"FAIL catalog case {label}, started={started}, calls={fake.Starts.Count}");
                mismatches++;
            }
            Check(fake.Bodies.Count == 0 && engine.Current == null, "no chat or leaked engine on selection");
        }
        Check(mismatches == 0, "FLM catalog acceptance differs from trusted selection");
        Console.WriteLine("PASS: 12 FLM start catalog cases through approved commands");
    }

    private static async Task InstalledStateChanges(ManagedEngineConfig config)
    {
        byte[] List(bool outdated) => JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new { tag = "other:1b", installed = true, outdated = true },
            new { tag = config.Model, installed = true, outdated }
        });
        Check(FlmCatalog.TryModels(List(false), out var initial) &&
            initial.Single(m => m.Tag == config.Model).State == FlmModelState.Downloaded, "initial selection installed");

        foreach (int changedAt in new[] { 1, 2 })
        {
            int reads = 0;
            var runtime = new Runtime(true) { ReadList = () => List(++reads == changedAt) };
            await using var engine = Manager(runtime);
            var commands = new ManagedEngineCommands(engine);
            var failure = await Reject<FlmStartupException>(() => commands.StartAsync(config, true));
            string[] expected = changedAt == 1 ? ["list"] : ["list", "check", "version", "list"];
            Check(failure.Stage == FlmStartupStage.UpdateRequired && failure.Message.Contains("갱신") &&
                failure.InnerException == null && !failure.Message.Contains(config.Model) &&
                runtime.Starts.Select(s => s.ArgumentList[0]).SequenceEqual(expected) &&
                runtime.Disposals == expected.Length && runtime.Paths.Count == 0 && runtime.Bodies.Count == 0 &&
                runtime.Kills == 0 && commands.Status() == null, "no serve, pull, retry or request on update-required");
        }

        using var cancel = new CancellationTokenSource();
        int count = 0;
        var valid = new Runtime(true) { ReadList = () =>
        {
            if (++count == 2) cancel.Cancel();
            return List(false);
        }};
        await using var owned = Manager(valid);
        var api = new ManagedEngineCommands(owned);
        var error = await Reject<OperationCanceledException>(() => api.StartAsync(config, true, cancel.Token));
        Check(error.CancellationToken == cancel.Token && valid.Disposals == 4 && valid.Kills == 0 &&
            valid.Starts.Select(s => s.ArgumentList[0]).SequenceEqual(new[] { "list", "check", "version", "list" }) &&
            api.Status() == null && valid.Paths.Count == 0 && valid.Bodies.Count == 0, "cancel before serve releases lease");
        var info = await api.StartAsync(config, true);
        Check(info.ModelId == config.Model && valid.Starts.Count == 9 && valid.Starts.Last().ArgumentList[0] == "serve" &&
            valid.Paths.SequenceEqual(new[] { "/api/ps" }) && valid.Bodies.Count == 0,
            "explicit start allowed for current selected model despite unrelated outdated model");
        await api.StopAsync(info.RoomModel);
        Console.WriteLine("PASS: FLM stale at selection or before serve rejected, cancellation, valid mixed catalog start");
    }

    private static async Task Flm(ManagedEngineConfig config)
    {
        var fake = new Runtime(true);
        await using var engine = Manager(fake);
        var info = await engine.StartAsync(config);
        Check(fake.Starts.All(start => start.Environment["FLM_DISABLE_UPDATE_CHECK"] == "1") &&
            info.ModelId == config.Model && info.SupportsRequestSeed && fake.Starts.Count == 5 &&
            fake.Starts[0].ArgumentList.SequenceEqual(new[] { "list", "--json" }) &&
            fake.Starts[1].ArgumentList.SequenceEqual(new[] { "check", config.Model }) &&
            fake.Starts[2].ArgumentList.SequenceEqual(new[] { "version", "--json" }) &&
            fake.Starts[3].ArgumentList.SequenceEqual(new[] { "list", "--json" }) &&
            fake.Starts[4].ArgumentList.SequenceEqual(new[] { "serve", config.Model, "--host", "127.0.0.1",
                "--port", "41235", "--ctx-len", "8192", "--q-len", "1", "--quiet" }) &&
            fake.Paths.SequenceEqual(new[] { "/api/ps" }), "installed verified FLM, resident not catalog");
        Check((await engine.TestAsync()).Contains("OK"), "registered test path");
        using var doc = JsonDocument.Parse(fake.Bodies.Single());
        Check(doc.RootElement.GetProperty("model").GetString() == config.Model &&
            doc.RootElement.GetProperty("max_tokens").GetInt32() == 2048 &&
            doc.RootElement.GetProperty("reasoning_effort").GetString() == "none" &&
            !doc.RootElement.TryGetProperty("seed", out _), "explicit FLM options, default omits seed");
        foreach (var seed in new[] { 42, 84, 42, int.MaxValue, 0 })
        {
            Check(await engine.RespondAsync(Request(info, "seeded") with { SamplingSeed=seed }, default) == "OK", "owned FLM seeded request through public turn");
            using var seeded = JsonDocument.Parse(fake.Bodies.Last());
            Check(seeded.RootElement.GetProperty("seed").GetInt32() == seed &&
                seeded.RootElement.GetProperty("temperature").GetDouble() == 0.2, "exact bounded seed, unchanged temperature");
        }
        using (var unusedRegistry = new ApiConnectionRegistry(Path.Combine(Path.GetDirectoryName(config.ExecutablePath)!, "seed-router.json"),fake.Transport()))
        using (var router = new RegisteredRoomProvider(unusedRegistry,new RoomDemoProvider(),true) { ManagedEngine=engine })
        {
            Check(await router.RespondAsync(Request(info,"routed") with { SamplingSeed=778 }, default)=="OK","registered router actual managed seed wire");
            using var sent=JsonDocument.Parse(fake.Bodies.Last());
            Check(sent.RootElement.GetProperty("seed").GetInt32()==778 &&
                !sent.RootElement.GetProperty("messages").GetRawText().Contains("SamplingSeed") &&
                !sent.RootElement.GetProperty("messages").GetRawText().Contains("\"seed\""),
                "seed metadata is transport only, not prompt/history");
        }
        int before = fake.Bodies.Count;
        await Reject<ArgumentOutOfRangeException>(() => engine.RespondSeededAsync(Request(info,"negative"), -1, default));
        Check(fake.Bodies.Count == before, "negative seed rejected before network");
        IManagedEngineCommands commands = new ManagedEngineCommands(engine);
        foreach (var reason in new[] { ModelOutputFailure.TokenLimit, ModelOutputFailure.EmptyFinalContent })
        {
            fake.OutputFailure = reason;
            int priorPosts = fake.Bodies.Count;
            var error = await Reject<ModelOutputException>(() => commands.RunAsync(Request(info, "failure"), approved: true));
            var completion = commands.LatestCompletion();
            Check(error.Reason == reason && error.RequestedMaxTokens == 2048 && completion?.Outcome ==
                (reason == ModelOutputFailure.TokenLimit ? ModelOutcome.TokenLimit : ModelOutcome.EmptyFinalContent) &&
                completion.HttpStatusCode == 200 && fake.Bodies.Count == priorPosts + 1 &&
                fake.Kills == 0 && commands.Status() == info && engine.Usage is { ActiveRequests:0,QueuedRequests:0 },
                "definitive FLM output failure leaves owned engine active, no retry");
            Check(await commands.RunAsync(Request(info, "next"), approved: true) == "OK" &&
                fake.Bodies.Count == priorPosts + 2 && commands.LatestCompletion()?.Outcome == ModelOutcome.Success &&
                fake.Starts.Count == 5, "next explicitly approved FLM turn, no restart");
        }
        await engine.StopAsync();
        Check(fake.Kills == 1 && fake.Disposals == 5, "owned server only, exited CLI handles disposed");
        foreach (var version in new[] { "1.0.10", "1.0.14-beta", "2.0.0", "", "invalid" })
        {
            var old = new Runtime(true) { Version = version };
            await using var unsupported = Manager(old);
            var unsupportedInfo = await unsupported.StartAsync(config);
            Check(!unsupportedInfo.SupportsRequestSeed, "unknown or unsupported FLM version disabled");
            Check(await unsupported.RespondAsync(Request(unsupportedInfo, "safe default") with { SamplingSeed=123 }, default) == "OK",
                "unsupported route still usable");
            using var absent = JsonDocument.Parse(old.Bodies.Single());
            Check(!absent.RootElement.TryGetProperty("seed", out _), "unsupported route never sends seed");
        }
        foreach (var text in new[] { "{\"version\":\"1.0.14\",\"version\":\"1.0.14\"}", "{}", "[]", "bad" })
            Check(!FlmAdapter.SupportsSeed(Encoding.UTF8.GetBytes(text)), "malformed version disables seed");
        Check(FlmAdapter.SupportsSeed(Encoding.UTF8.GetBytes("{\"version\":\"v1.0.11\"}")), "minimum supported FLM version");
        // Generic registration is not made a seed-capable route by its loopback URL.
        var unknown = new Runtime(true);
        using var ordinary = new ApiConnectionRegistry(Path.Combine(Path.GetDirectoryName(config.ExecutablePath)!, "unknown-seed-api.json"),unknown.Transport());
        var connection = ordinary.Register("unverified", "http://127.0.0.1:41235/v1");
        Check(await ordinary.CompleteAsync(connection.Id, config.Model, "fixture", "fixture", 64, 1000,
            TimeSpan.FromSeconds(2), default, ModelOperation.Participant, managedSeed:123) == "OK", "unverified registry route usable");
        using var unknownBody = JsonDocument.Parse(unknown.Bodies.Single());
        Check(!unknownBody.RootElement.TryGetProperty("seed",out _),"unverified registered endpoint never receives seed");
        Console.WriteLine("PASS: FLM seeded capability exact version, bounds, unsupported omission, no retry");
    }

    private static async Task FailurePaths(ManagedEngineConfig mac, ManagedEngineConfig windows)
    {
        var invalid = new Runtime(true);
        await using (var engine = Manager(invalid))
        {
            foreach (var bad in new[] { windows with { Model = "--host" }, windows with { Model = "model:cloud" },
                windows with { Model = "name-oga-hipep:12b" }, windows with { Model = "model:12b --host" },
                windows with { ExecutablePath = "flm.exe" }, windows with { ExecutablePath = mac.Model },
                windows with { ContextSize = 100 }, windows with { MaxTokens = 4097 }, windows with { ReasoningEffort = "off" } })
                await Reject<InvalidOperationException>(() => engine.StartAsync(bad));
            Check(invalid.Starts.Count == 0, "invalid selection produces no process");
        }
        var missing = new Runtime(true) { Installed = false };
        await using (var engine = Manager(missing))
        {
            var error = await Reject<FlmStartupException>(() => engine.StartAsync(windows));
            Check(error.Stage == FlmStartupStage.Installation && !error.ToString().Contains("private-marker") && missing.Starts.Count == 1 && missing.Paths.Count == 0,
                "never serve uninstalled tag or expose catalog");
        }
        var broken = new Runtime(true) { CheckFailed = true };
        await using (var engine = Manager(broken))
        {
            var failure = await Reject<FlmStartupException>(() => engine.StartAsync(windows));
            Check(failure.Stage == FlmStartupStage.Check && broken.Starts.Count == 2 && broken.Paths.Count == 0, "failed integrity check before launch");
        }
        var wrong = new Runtime(true) { WrongId = true };
        await using (var engine = Manager(wrong, 200))
        {
            var timeout = await Reject<FlmStartupTimeoutException>(() => engine.StartAsync(windows));
            Check(timeout.Stage == FlmStartupStage.Readiness && wrong.Kills == 1 && wrong.Bodies.Count == 0, "foreign resident never ready, bounded wait");
        }
        var device = new Runtime(true) { Device = "gpu" };
        await using (var engine = Manager(device))
        {
            var error = await Reject<FlmStartupException>(() => engine.StartAsync(windows));
            Check(error.Stage == FlmStartupStage.Device && device.Kills == 1 && device.Bodies.Count == 0 &&
                engine.Current == null, "explicit non-NPU device rejected before inference");
        }
        var flmCancel = new Runtime(true) { WrongId = true };
        await using (var engine = Manager(flmCancel))
        using (var cancel = new CancellationTokenSource())
        {
            var commands = new ManagedEngineCommands(engine);
            var start = commands.StartAsync(windows, true, cancel.Token);
            await flmCancel.Probed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancel.Cancel();
            var cancelled = await Reject<OperationCanceledException>(() => start);
            Check(cancelled.CancellationToken == cancel.Token && flmCancel.Kills == 1 &&
                commands.Status() == null && flmCancel.Bodies.Count == 0, "cancel FLM startup and release ownership");
            flmCancel.WrongId = false;
            flmCancel.Loading = true;
            var restarted = await commands.StartAsync(windows, true);
            Check(await commands.RunAsync(Request(restarted, "short"), true) == "OK" &&
                flmCancel.Bodies.Count == 1, "one short public answer after explicit restart and transient readiness");
            await commands.StopAsync(restarted.RoomModel);
        }
        Console.WriteLine("PASS: FLM check/device/readiness timeout, approval, cancellation, cleanup, restart, short reply");
        var never = new Runtime(false) { WrongId = true };
        await using (var engine = Manager(never))
        {
            await Reject<InvalidOperationException>(() => engine.StartAsync(windows));
            await Reject<InvalidOperationException>(() => engine.StartAsync(mac with { Model = mac.ExecutablePath }));
            using var cancel = new CancellationTokenSource();
            var starting = engine.StartAsync(mac, cancel.Token);
            await never.Probed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancel.Cancel();
            var error = await Reject<OperationCanceledException>(() => starting);
            Check(error.CancellationToken == cancel.Token && never.Kills == 1 && never.Bodies.Count == 0,
                "readiness cancellation terminates only the child");
        }
        var redirect = new Runtime(false) { Redirect = true };
        await using (var engine = Manager(redirect))
        {
            await Reject<InvalidOperationException>(() => engine.StartAsync(mac));
            Check(redirect.Kills == 1 && redirect.Paths.Count == 1, "no redirect or fallback");
        }
    }

    private sealed class Runtime(bool windows) : IEngineRuntime
    {
        public bool Windows => windows;
        public bool Mac => !windows;
        public int ChoosePort() => 41235;
        public List<ProcessStartInfo> Starts { get; } = [];
        public List<string> Paths { get; } = [];
        public List<string> Bodies { get; } = [];
        public int Kills, Disposals, MaxConcurrent, Active;
        public bool Installed = true, ListenerOwned = true;
        public string Version = "1.0.14";
        public byte[]? Catalog;
        public Func<byte[]>? ReadList;
        public string Device = "npu";
        public bool CheckFailed, Loading, WrongId, Redirect, FailPost, BlockPost, FailKillOnce;
        public ModelOutputFailure? OutputFailure;
        public TaskCompletionSource PostEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Probed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEngineProcess Start(ProcessStartInfo start, bool captureCatalog)
        {
            Starts.Add(start);
            Check(!start.UseShellExecute && captureCatalog == (start.ArgumentList[0] is "list" or "version"), "direct executable");
            return new Child(this, start.ArgumentList[0]);
        }
        public HttpMessageHandler Transport() => new Handler(this);

        private sealed class Child(Runtime runtime, string verb) : IEngineProcess
        {
            public bool HasExited { get; private set; } = verb is "list" or "check" or "version";
            public bool OwnsListener(int port) => runtime.ListenerOwned && !HasExited && port == 41235;
            public Task<byte[]> ReadCatalogAsync(CancellationToken ct) => Task.FromResult(verb == "version"
                ? JsonSerializer.SerializeToUtf8Bytes(new { version = runtime.Version })
                : runtime.ReadList?.Invoke() ?? runtime.Catalog ?? JsonSerializer.SerializeToUtf8Bytes(new { models = new[] { new { tag = "gemma4-it:12b", installed = runtime.Installed, notes = "private-marker" } } }));
            public Task<int> WaitAsync(CancellationToken ct) => Task.FromResult(verb == "check" && runtime.CheckFailed ? 1 : 0);
            public void Kill()
            {
                if (runtime.FailKillOnce) { runtime.FailKillOnce = false; throw new IOException("private-marker"); }
                Check(!HasExited && verb is "serve" or "--model", "only live server handle");
                HasExited = true;
                runtime.Kills++;
            }
            public void Dispose() { runtime.Disposals++; }
        }

        private sealed class Handler(Runtime runtime) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var url = request.RequestUri!;
                Check(url.Scheme == "http" && url.Host == "127.0.0.1" && url.Port == 41235 &&
                    request.Headers.Authorization == null, "loopback only without credentials");
                runtime.Paths.Add(url.AbsolutePath);
                if (request.Method == HttpMethod.Get)
                {
                    runtime.Probed.TrySetResult();
                    if (runtime.Redirect) return new HttpResponseMessage(HttpStatusCode.Redirect);
                    if (runtime.Loading) { runtime.Loading = false; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }
                    if (url.AbsolutePath == "/health") return Json(new { status = "ok" });
                    var arguments = runtime.Starts.Last().ArgumentList;
                    bool flm = arguments[0] == "serve";
                    var id = runtime.WrongId ? "wrong" : flm ? arguments[1] : arguments[3];
                    return flm
                        ? Json(new { models = new[] { new { name = id, details = new { device = runtime.Device } } } })
                        : Json(new { data = new[] { new { id } } });
                }
                Check(request.Method == HttpMethod.Post && url.AbsolutePath == "/v1/chat/completions", "chat endpoint");
                runtime.Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
                runtime.MaxConcurrent = Math.Max(runtime.MaxConcurrent, Interlocked.Increment(ref runtime.Active));
                try
                {
                    if (runtime.FailPost) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (runtime.OutputFailure is { } failure)
                    {
                        runtime.OutputFailure = null;
                        return Json(new { choices = new[] { new {
                            finish_reason = failure == ModelOutputFailure.TokenLimit ? "length" : "stop",
                            message = new { content = failure == ModelOutputFailure.TokenLimit ? "private-prefix" : "",
                                reasoning_content = "private-hidden" } } } });
                    }
                    if (runtime.BlockPost) runtime.PostEntered.TrySetResult();
                    await Task.Delay(runtime.BlockPost ? Timeout.Infinite : 10, ct);
                    return Json(new { choices = new[] { new { finish_reason = "stop", message = new { content = "OK" } } } });
                }
                finally { Interlocked.Decrement(ref runtime.Active); }
            }

            private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json")
            };
        }
    }
}
