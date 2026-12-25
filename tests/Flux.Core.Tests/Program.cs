using Flux.Core;

var dir = Path.Combine(Path.GetTempPath(), "FluxCoreTests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
try
{
    await TestCompleteAndPersistence();
    await TestRevision();
    await TestCancel();
    await TestFailure();
    await TestInterrupted();
    await TestSnapshotIsolation();
    await TestPlanBounds();
    await CoreRecoveryTests.Run(dir).WaitAsync(TimeSpan.FromSeconds(45));
    await ProviderTests.RunAsync();
    Console.WriteLine("PASS: all FLUX core tests passed.");
}
finally
{
    Directory.Delete(dir, recursive: true);
}

FluxService Service(string name) => new(Path.Combine(dir, name + ".json"));

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
}

static SessionInfo First(FluxService service) => service.Snapshot().Sessions[0];

async Task TestCompleteAndPersistence()
{
    var service = Service("complete");
    var id = First(service).Id;
    var provider = new ScriptedProvider();
    await service.StartAsync(id, "hello", provider);
    var session = First(service);
    Assert(session.Job?.Status == JobStatus.Completed, "completed job");
    Assert(session.Job!.Tasks.All(t => t.Status == WorkStatus.Completed), "both workers completed");
    Assert(session.Messages.Select(m => m.Role).SequenceEqual(new[] { "user", "assistant" }), "only main assistant exposed");
    Assert(session.Messages[^1].Content == "integrated:hello", "main synthesis");
    Assert(provider.MaxConcurrent == 1, "sequential requests");
    var reload = First(Service("complete"));
    Assert(reload.Job?.Status == JobStatus.Completed && reload.Messages.Length == 2, "restart persistence");
    Assert(reload.Messages[1].Content == session.Messages[1].Content, "persisted assistant result");
    Console.WriteLine("PASS complete/persistence/sequential");
}

async Task TestRevision()
{
    var service = Service("revision");
    var id = First(service).Id;
    var oldProvider = new ScriptedProvider(blockWorker: true);
    var old = service.StartAsync(id, "old scope", oldProvider);
    await oldProvider.WorkerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var original = First(service).Job!;
    var next = service.ReviseAsync(id, "new scope", new ScriptedProvider());
    await next.WaitAsync(TimeSpan.FromSeconds(5));
    var revised = First(service);
    Assert(revised.Job?.Id == original.Id && revised.Job.Revision == 2, "same job/revision increments");
    Assert(revised.Messages.Count(m => m.Role == "assistant") == 1 &&
        revised.Messages[^1].Content == "integrated:new scope", "new scope only committed");
    oldProvider.Release.TrySetResult("STALE_OUTPUT");
    await old.WaitAsync(TimeSpan.FromSeconds(5));
    var after = First(service);
    Assert(after.Job?.Revision == 2 && after.Job.Status == JobStatus.Completed, "late response discarded");
    Assert(after.Messages.Length == 3 && after.Messages.All(m => !m.Content.Contains("STALE_OUTPUT")), "stale output not exposed");
    Assert(after.JobHistory.Length == 1 && after.JobHistory[0].Status == JobStatus.Cancelled, "revision audit");
    var reload = First(Service("revision"));
    Assert(reload.Job?.Revision == 2 && reload.Messages.Length == 3, "revision persisted");
    Console.WriteLine("PASS stale revision");
}

async Task TestCancel()
{
    var service = Service("cancel");
    var id = First(service).Id;
    var provider = new ScriptedProvider(blockWorker: true);
    var task = service.StartAsync(id, "cancel", provider);
    await provider.WorkerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    service.Cancel(id);
    Assert(First(service).Job?.Status == JobStatus.Cancelled, "immediate cancellation");
    await task.WaitAsync(TimeSpan.FromSeconds(5));
    provider.Release.TrySetResult("ignored");
    Assert(First(service).Messages.Length == 1, "no fabricated answer after cancellation");
    await service.StartAsync(id, "restart", new ScriptedProvider());
    Assert(First(service).Job?.Status == JobStatus.Completed, "new run after cancel");
    Console.WriteLine("PASS cancellation/restart");
}

async Task TestFailure()
{
    var service = Service("failure");
    await service.StartAsync(First(service).Id, "fail", new ScriptedProvider(failWorker: true));
    var session = First(service);
    Assert(session.Job?.Status == JobStatus.Failed, "worker failure visible");
    Assert(session.Job!.Tasks[0].Status == WorkStatus.Failed, "failed task retained");
    Assert(session.Job.Tasks[1].Status == WorkStatus.Cancelled, "remaining task cancelled");
    Assert(session.Messages.Length == 1, "no fake assistant on failure");
    Console.WriteLine("PASS provider failure");
}

async Task TestInterrupted()
{
    var service = Service("interrupted");
    var provider = new ScriptedProvider(blockWorker: true);
    var id = First(service).Id;
    var running = service.StartAsync(id, "interrupted by crash", provider);
    await provider.WorkerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Snapshot a live state to a separate file to simulate process death without
    // racing two writers to the same file.
    var source = Path.Combine(dir, "interrupted.json");
    var recovery = Path.Combine(dir, "recovery.json");
    File.Copy(source, recovery);
    var recovered = First(Service("recovery"));
    Assert(recovered.Job?.Status == JobStatus.Interrupted, "interrupted restart");
    Assert(recovered.Job!.Tasks[0].Status == WorkStatus.Cancelled, "no orphan worker");
    Assert(recovered.Messages.Length == 1, "no fabricated answer during recovery");

    service.Cancel(id);
    provider.Release.TrySetResult("ignored");
    await running;
    Console.WriteLine("PASS interrupted restart");
}

async Task TestSnapshotIsolation()
{
    var service = Service("isolation");
    await service.StartAsync(First(service).Id, "isolated", new ScriptedProvider());
    var snapshot = service.Snapshot();
    snapshot.Sessions[0].Messages[0] = new(Guid.NewGuid(), "user", "MUTATED", DateTimeOffset.UtcNow);
    snapshot.Sessions[0].Job!.Tasks[0] = snapshot.Sessions[0].Job!.Tasks[0] with { Result = "MUTATED" };
    Assert(First(service).Messages[0].Content == "isolated", "message snapshot isolated");
    Assert(First(service).Job!.Tasks[0].Result != "MUTATED", "task snapshot isolated");
    Console.WriteLine("PASS snapshot isolation");
}

async Task TestPlanBounds()
{
    var service = Service("bounds");
    var id = First(service).Id;
    try
    {
        await service.StartAsync(id, new string('x', FluxService.MaxPromptLength + 1), new ScriptedProvider());
        throw new Exception("oversized prompt unexpectedly accepted");
    }
    catch (ArgumentException) { }

    await service.StartAsync(id, "too many", new ScriptedProvider(planCount: FluxService.MaxTasks + 1));
    Assert(First(service).Job?.Status == JobStatus.Failed, "oversized plan rejected");
    Assert(First(service).Messages.All(m => m.Role == "user"), "no result committed for invalid plan");
    Console.WriteLine("PASS bounds");
}

sealed class ScriptedProvider(bool blockWorker = false, bool failWorker = false, int planCount = 2) : IModelProvider
{
    private int _concurrent;
    public int MaxConcurrent { get; private set; }
    public string Name => "Test provider (not a model)";
    public TaskCompletionSource WorkerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<PlannedTask>> PlanAsync(PlanRequest request, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PlannedTask>>(
            Enumerable.Range(1, planCount).Select(n => new PlannedTask($"Task {n}", $"Instruction {n}")).ToArray());

    public async Task<string> ExecuteAsync(WorkerRequest request, CancellationToken ct)
    {
        var concurrent = Interlocked.Increment(ref _concurrent);
        MaxConcurrent = Math.Max(MaxConcurrent, concurrent);
        try
        {
            if (failWorker) throw new InvalidOperationException("scripted failure");
            if (blockWorker)
            {
                WorkerEntered.TrySetResult();
                // Deliberately ignore cancellation to test the revision lease.
                return await Release.Task;
            }
            await Task.Delay(20, ct);
            return "worker:" + request.Task.Title;
        }
        finally { Interlocked.Decrement(ref _concurrent); }
    }

    public Task<string> SynthesizeAsync(SynthesisRequest request, CancellationToken ct)
        => Task.FromResult("integrated:" + request.Prompt);
}
