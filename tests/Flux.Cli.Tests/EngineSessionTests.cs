using System.Text.Json;
using Flux.Cli;
using Flux.Core.Connections;
using Flux.Core.Rooms;

internal static class EngineSessionTests
{
    private const string Instance = "managed:00000000000000000000000000000001";
    private const string Run = "engine run --instance " + Instance + " --approve-run\n";
    private const string Stop = "engine stop --instance " + Instance + " --approve-stop\n";
    private static readonly string[] Start = ["engine", "start", "--kind", "llama-cpp", "--exe",
        Path.Combine(AppContext.BaseDirectory, "private-exe"), "--model",
        Path.Combine(AppContext.BaseDirectory, "private-model.gguf"), "--approve-start"];

    internal static async Task RunAsync()
    {
        var fake = new Commands();
        await Execute(fake, Start[..^1], "", 3);
        await Execute(fake, [.. Start, "--extra"], "", 2);
        await Execute(fake, ["engine", "stop", "--instance", Instance, "--approve-stop"], "", 2);
        await Execute(fake, ["engine", "run", "--instance", Instance, "--approve-run"], "", 2);
        Check(fake.Starts == 0 && fake.Stops == 0, "unapproved start");
        var results = await Execute(fake, Start, "engine status\r\n" + Run + "first\n" + Run + "second\n" + Stop, 0);
        Check(fake.Starts == 1 && fake.Stops == 1 && fake.Turns.Select(t => t.Goal).SequenceEqual(new[] { "first", "second" }) &&
            fake.Turns.All(t => t.History.Length == 0 && t.SessionContext.Count == 0 && t.Speaker.Model == Instance) &&
            results.Select(r => r.GetProperty("state").GetString()).SequenceEqual(
                new[] { "ready", "ready", "awaiting-input", "answered", "awaiting-input", "answered", "stopped" }),
            "session lifecycle or state output");
        Check(results[0].GetProperty("instance").GetString() == Instance, "missing execution handle");
        var flm = Start.ToArray();
        flm[3] = "flm";
        flm[7] = "demo:1b";
        fake = new Commands();
        await Execute(fake, flm, "", 0);
        Check(fake.Kind == ManagedEngineKind.Flm && fake.Stops == 1, "FLM or EOF cleanup");
        foreach (var reason in new[] { ModelOutputFailure.TokenLimit, ModelOutputFailure.EmptyFinalContent })
        {
            fake = new Commands { OutputFailure = reason };
            var recovered = await Execute(fake, flm, Run + "first\nengine status\n" + Run + "second\n" + Stop, 0);
            var failure = recovered.Single(x => x.GetProperty("state").GetString() == "turn-failed");
            Check(failure.GetProperty("reason").GetString() == reason.ToString() &&
                failure.GetProperty("canRunAgain").GetBoolean() &&
                failure.GetProperty("requestedMaxTokens").GetInt32() == 768 &&
                failure.GetProperty("diagnostic").GetProperty("httpStatusCode").GetInt32() == 200 &&
                !failure.TryGetProperty("answer", out _), "safe typed completed-response error");
            Check(fake.Starts == 1 && fake.Stops == 1 && fake.Turns.Select(x => x.Goal).SequenceEqual(new[] {"first", "second"}) &&
                recovered.Select(x => x.GetProperty("state").GetString()).SequenceEqual(new[]
                {"ready", "awaiting-input", "turn-failed", "ready", "awaiting-input", "answered", "stopped"}),
                "same engine, explicit new turn, no replay");
            foreach (var suffix in new[] { "", Stop })
            {
                fake = new Commands { OutputFailure = reason };
                await Execute(fake, flm, Run + "first\n" + suffix, 6);
                Check(fake.Stops == 1 && fake.Turns.Count == 1, "unresolved failure exit code and teardown");
            }
        }
        fake = new Commands { TurnTimeout = true, PriorDiagnostic = true };
        var timeout = await Execute(fake, flm, Run + "first\n" + Run + "second\n", 6);
        var timeoutFailure = timeout.Single(x => x.GetProperty("state").GetString() == "turn-failed");
        Check(timeoutFailure.GetProperty("reason").GetString() == "Timeout" &&
            !timeoutFailure.GetProperty("canRunAgain").GetBoolean() &&
            timeoutFailure.GetProperty("diagnostic").ValueKind == JsonValueKind.Null &&
            fake.Turns.Count == 1 && fake.Stops == 1, "timeout never retries or displays stale diagnostic");
        fake = new Commands { OutputFailure = ModelOutputFailure.TokenLimit, Replace = true };
        var replaced = await Execute(fake, flm, Run + "first\n" + Run + "second\n", 6);
        Check(!replaced.Single(x => x.GetProperty("state").GetString()=="turn-failed").GetProperty("canRunAgain").GetBoolean() &&
            fake.Turns.Count == 1 && fake.Stops == 0, "failed output after replacement must not continue or stop foreign engine");

        var mlx = Start.ToArray();
        mlx[3] = "mlx-lm";
        mlx[7] = Path.Combine(AppContext.BaseDirectory, "private-model-folder");
        fake = new Commands();
        await Execute(fake, mlx[..^1], "", 3);
        await Execute(fake, mlx, "", 6); // false platform descriptor must not call Start.
        Check(fake.Starts == 0 && fake.Stops == 0 && fake.Turns.Count == 0, "unsupported MLX invocation or fallback");
        fake = new Commands { MlxSupported = true };
        var remote = mlx.ToArray();
        remote[7] = "owner/remote-model";
        await Execute(fake, remote, "", 2);
        await Execute(fake, [.. mlx, "--reasoning", "high"], "", 2);
        Check(fake.Starts == 0, "nonlocal MLX or unsupported option accepted");
        var mlxReady = await Execute(fake, mlx, "engine status\n" + Run + "fixture\n" + Stop, 0);
        Check(fake.Starts == 1 && fake.Kind == ManagedEngineKind.MlxLm && fake.Turns.Count == 1 && fake.Stops == 1 &&
            mlxReady.Where(x => x.GetProperty("state").GetString() == "ready").All(x =>
                x.GetProperty("transport").GetString() == "private-stdio" && !x.TryGetProperty("port", out _)),
            "MLX private stdio lifecycle");
        fake = new Commands { MlxSupported = true, Fail = true };
        var diagnostic = await Execute(fake, mlx, Run + "sensitive\n", 6);
        var report = diagnostic.Single(x => x.GetProperty("state").GetString()=="worker-diagnostic").GetProperty("diagnostic");
        Check(report.GetProperty("phase").GetString()=="Turn" &&
            report.GetProperty("outcome").GetString()=="UnexpectedExit" &&
            report.GetProperty("exitCode").GetInt32()==71 &&
            !report.GetProperty("exitObservedAfterTerminationRequest").GetBoolean(),
            "CLI publishes bounded MLX failure report without raw exception");
        var status = await Execute(fake, ["engine","status"], "", 0);
        Check(status.Single().GetProperty("diagnostic").GetProperty("exitCode").GetInt32()==71 &&
            !status.Single().GetProperty("running").GetBoolean(), "explicit CLI status retains last report");
        fake = new Commands { MlxSupported = true, BadMlxPort = true };
        var badPort = await Execute(fake, mlx, Run + "hidden\n", 3);
        Check(fake.Starts == 1 && fake.Stops == 1 && fake.Turns.Count == 0 && badPort.Length == 0,
            "invalid MLX transport advertised");
        foreach (var invalid in new[] { Run.Replace(Instance, "managed:stale"), Run.Replace(" --approve-run", ""),
                     Stop.Replace(" --approve-stop", ""), Stop.Replace(Instance, "managed:stale") })
        {
            fake = new Commands();
            await Execute(fake, Start, invalid + "hidden\n", 3);
            Check(fake.Stops == 1 && fake.Turns.Count == 0, "missing approval or stale identity");
        }
        fake = new Commands();
        await Execute(fake, Start, Run + new string('a', 32001), 2);
        Check(fake.Turns.Count == 0 && fake.Stops == 1, "unbounded input");
        fake = new Commands { Fail = true };
        await Execute(fake, Start, Run + "sensitive\n", 6);
        Check(fake.Stops == 1 && fake.Turns.Count == 1, "failed request replay or orphan");
        fake = new Commands { Replace = true };
        var stale = await Execute(fake, Start, Run + "input\n", 6);
        Check(fake.Stops == 0 && stale.All(x => !x.TryGetProperty("answer", out _)), "replaced engine affected");
        using var cancel = new CancellationTokenSource();
        fake = new Commands { Block = true };
        var pending = Execute(fake, Start, Run + "input\n", 130, cancel.Token);
        await fake.Started.Task;
        cancel.Cancel();
        await pending;
        Check(fake.Stops == 1 && fake.Current == null, "cancellation left engine active");
        Console.WriteLine("PASS in-process CLI start, repeated approved runs, stale IDs, FLM, MLX private stdio and platform gate, EOF, cancellation and stop");
    }

    private static async Task<JsonElement[]> Execute(Commands engine, string[] args, string lines, int expected,
        CancellationToken ct = default)
    {
        using var input = new StringReader(lines);
        using var output = new StringWriter();
        using var error = new StringWriter();
        int result = await CliApplication.ExecuteAsync(args, input, output, error, engine, ct);
        Check(result == expected, $"CLI engine returned {result} instead of {expected}");
        // The one explicit public transport label is not fixture data. All other private-* markers remain forbidden.
        var scrubbed = output.ToString().Replace("\"transport\":\"private-stdio\"", "\"transport\":\"stdio\"", StringComparison.Ordinal);
        Check(!scrubbed.Contains("private-") && !error.ToString().Contains("private-") &&
            !error.ToString().Contains("sensitive"), "configuration or internal details leaked");
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            using var reply = JsonDocument.Parse(line);
            return reply.RootElement.Clone();
        }).ToArray();
    }

    private sealed class Commands : IManagedEngineCommands
    {
        internal int Starts, Stops;
        internal bool Fail, Block, Replace, MlxSupported, BadMlxPort, TurnTimeout, PriorDiagnostic;
        internal ModelOutputFailure? OutputFailure;
        private ModelCompletionDiagnostic? _completion;
        public ModelCompletionDiagnostic? LatestCompletion() => _completion;
        internal ManagedEngineKind Kind;
        internal ManagedEngineInfo? Current;
        internal readonly List<RoomTurnRequest> Turns = [];
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<ManagedEngineDescriptor> List() =>
            [new(ManagedEngineKind.LlamaCpp, true), new(ManagedEngineKind.Flm, true), new(ManagedEngineKind.MlxLm, MlxSupported)];
        public ManagedEngineInfo? Status() => Current;
        private MlxWorkerDiagnostic? _diagnostic;
        public MlxWorkerDiagnostic? MlxDiagnostic()=>_diagnostic;
        public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default)
        {
            Check(approved && Current == null && config.ContextSize == 4096 && config.ReasoningEffort == null &&
                (config.Kind == ManagedEngineKind.MlxLm ? config.MaxTokens == 768 : config.MaxTokens == null),
                "unapproved, unbounded or duplicate engine");
            Starts++;
            if (PriorDiagnostic) _completion = new(DateTimeOffset.UtcNow, TimeSpan.Zero, ModelOperation.Participant,
                ModelOutcome.Success, 200, ModelFinishReason.Stop, 768, null, null, null, null);
            Kind = config.Kind;
            Current = new(Kind, "private-id", Instance, Kind == ManagedEngineKind.MlxLm && !BadMlxPort ? 0 : 9876);
            return Task.FromResult(Current);
        }
        public async Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default)
        {
            Check(approved && Current?.RoomModel == turn.Speaker.Model, "unapproved run");
            Turns.Add(turn);
            Started.TrySetResult();
            if (Block) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (TurnTimeout) throw new TimeoutException("private-timeout");
            if (OutputFailure is { } failure)
            {
                OutputFailure = null;
                if (Replace) Current = new(Kind, "private-id", "managed:another", 9999);
                _completion = new(DateTimeOffset.UtcNow, TimeSpan.Zero, ModelOperation.Participant,
                    failure == ModelOutputFailure.TokenLimit ? ModelOutcome.TokenLimit : ModelOutcome.EmptyFinalContent,
                    200, failure == ModelOutputFailure.TokenLimit ? ModelFinishReason.Length : ModelFinishReason.Stop,
                    768, 20, 768, 788, null);
                // Test only: constructor intentionally internal to Flux.Core.
                throw (ModelOutputException)Activator.CreateInstance(typeof(ModelOutputException),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null,
                    new object[] {failure, 768}, null)!;
            }
            if (Fail)
            {
                if(Kind==ManagedEngineKind.MlxLm) _diagnostic=new(MlxWorkerPhase.Turn,MlxWorkerOutcome.UnexpectedExit,71,false);
                throw new InvalidOperationException("private-body");
            }
            if (Replace) Current = new(Kind, "private-id", "managed:another", 9999);
            return "ok";
        }
        public Task StopAsync(string expectedRoomModel)
        {
            Check(Current?.RoomModel == expectedRoomModel, "foreign process stop");
            Current = null;
            Stops++;
            return Task.CompletedTask;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
