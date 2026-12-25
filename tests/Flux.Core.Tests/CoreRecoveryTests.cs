using System.Text.Json;
using Flux.Core;

internal static class CoreRecoveryTests
{
    internal static async Task Run(string directory)
    {
        await Checkpoint(Path.Combine(directory, "checkpoint.json"));
        await GuardedCommands(Path.Combine(directory, "commands.json"));
        await Context(Path.Combine(directory, "context.json"));
        await Persistence(Path.Combine(directory, "backup.json"));
    }

    private static SessionInfo First(FluxService service) => service.Snapshot().Sessions.Single();

    private static async Task Checkpoint(string path)
    {
        var service = new FluxService(path);
        Guid session = First(service).Id;
        var provider = new Probe("second");
        var pending = service.StartAsync(session, "recover", provider);
        await provider.Entered.Task;
        File.Copy(path, path + ".crash");
        service.Cancel(session);
        provider.Release.TrySetResult("late second");
        await pending;

        var restored = new FluxService(path + ".crash");
        var job = First(restored).Job!;
        Check(job.Status == JobStatus.Interrupted && job.Tasks[0].Status == WorkStatus.Completed,
            "first worker checkpoint");
        var resumed = new Probe("synthesis");
        var run = restored.ResumeAsync(session, job.Id, job.Revision, resumed);
        await resumed.Entered.Task;
        Reject<InvalidOperationException>(() => restored.ResumeAsync(session, job.Id, job.Revision, new Probe()));
        Reject<InvalidOperationException>(() => restored.Cancel(session, job.Id, job.Revision));
        Reject<InvalidOperationException>(() => restored.StartAsync(session, "duplicate", new Probe()));
        Check(resumed.Plans.Count == 0 && resumed.Workers.SequenceEqual(new[] { "second" }) &&
            resumed.Synthesis!.Tasks.Select(t => t.Result).SequenceEqual(new[] { "done first", "done second" }),
            "resume repeated plan or omitted saved result");
        File.Copy(path + ".crash", path + ".synthesis");
        resumed.Release.SetResult("recovered answer");
        await run;
        var done = First(new FluxService(path + ".crash"));
        Check(done.Job is { Revision: 2, Status: JobStatus.Completed } && done.Messages.Length == 2 &&
            done.Messages[1].Content == "recovered answer" && done.JobHistory.Single().Status == JobStatus.Interrupted,
            "duplicated question or lost archived checkpoint");

        var synthesis = new FluxService(path + ".synthesis");
        var only = new Probe();
        await synthesis.ResumeAsync(session, job.Id, 2, only);
        Check(only.Plans.Count == 0 && only.Workers.Count == 0 && only.Synthesis?.Tasks.Length == 2 &&
            First(synthesis).Messages.Length == 2, "synthesis checkpoint repeated workers");
        Console.WriteLine("PASS interrupted worker and synthesis resume without duplicate messages");
    }

    private static async Task GuardedCommands(string path)
    {
        var service = new FluxService(path);
        Guid session = First(service).Id;
        var delayed = new Probe("synthesis");
        var run = service.StartAsync(session, "superseded", delayed);
        await delayed.Entered.Task;
        var first = First(service).Job!;
        var next = new Probe("first");
        var revision = service.ReviseAsync(session, first.Id, 1, "new", next);
        await next.Entered.Task;
        await run;
        Reject<InvalidOperationException>(() => service.Cancel(session, first.Id, 1));
        Reject<InvalidOperationException>(() => service.ReviseAsync(session, first.Id, 1, "old edit", new Probe()));
        Reject<InvalidOperationException>(() => service.Cancel(session, Guid.NewGuid(), 2));
        delayed.Release.TrySetResult("obsolete final");
        service.Cancel(session, first.Id, 2);
        await revision;
        var retry = service.ResumeAsync(session, first.Id, 2, next);
        Check(next.Plans.Count == 1, "same provider reused before draining cancellation");
        next.Release.SetResult("worker reply");
        await retry;
        var done = First(new FluxService(path));
        Check(next.Plans.Count == 2 && next.Plans.All(p => p.History.Length == 0) &&
            done.Job is { Revision: 3, Status: JobStatus.Completed } &&
            done.Messages.Count(m => m.Role == "assistant") == 1 &&
            done.Messages.All(m => m.Content != "obsolete final") && done.Messages.Length == 3,
            "stale context, duplicate retry or late synthesis");
        Console.WriteLine("PASS cancel/retry, stale job guards, late synthesis and provider reuse");
    }

    private static async Task Context(string path)
    {
        var seed = new FluxService(path).Snapshot();
        var now = DateTimeOffset.UtcNow;
        var messages = new List<MessageInfo>();
        for (int i = 0; i < 2000; i++)
        {
            messages.Add(new(Guid.NewGuid(), "user", "abandoned", now));
            messages.Add(new(Guid.NewGuid(), "user", $"question-{i}", now));
            messages.Add(new(Guid.NewGuid(), "assistant", $"answer-{i}", now));
        }
        var state = seed with { Projects=seed.Projects.Select(p=>p with{IsPersonal=false}).ToArray(), Sessions = [seed.Sessions[0] with { Messages = messages.ToArray(), SamplingSeed = null }] };
        File.WriteAllText(path, JsonSerializer.Serialize(new { SchemaVersion = 2, State = state }));
        var service = new FluxService(path);
        Guid session = First(service).Id;
        var first = new Probe();
        await service.StartAsync(session, "big", first);
        var history = first.Plans.Single().History;
        Check(history.Length == 16 && history[0].Content == "question-1992" && history[^1].Content == "answer-1999"
            && history.All(m => m.Content != "abandoned"), "completed pairs only");
        var next = new Probe();
        await service.StartAsync(session, "after", next);
        var bounded = next.Plans.Single().History;
        Check(bounded.Length == 2 && bounded[0].Content == "big" &&
            bounded.Sum(m => m.Content.Length) <= 64000 && !bounded[1].Content.Any(char.IsSurrogate) &&
            next.Synthesis!.History.SequenceEqual(bounded), "history suffix over budget or broken Unicode");
        var saved = First(new FluxService(path));
        Check(saved.Messages.Length == 6004 && saved.Messages[^3].Content.Length == 65536, "audit lost");
        Console.WriteLine("PASS 6000 historical messages, pair limit, Unicode and size bounds");
    }

    private static async Task Persistence(string path)
    {
        var service = new FluxService(path);
        var session = First(service).Id;
        await service.StartAsync(session, "stable", new Probe());
        byte[] valid = File.ReadAllBytes(path);
        var stale = new FluxService(path);
        service.RenameSession(session, "changed");
        Reject<IOException>(() => stale.RenameSession(session, "stale"));
        Reject<InvalidOperationException>(() => FluxService.RestoreBackup(path));
        File.WriteAllText(path, "{\"SchemaVersion\":99}");
        Reject<IOException>(() => FluxService.RestoreBackup(path));
        Check(File.ReadAllText(path) == "{\"SchemaVersion\":99}", "future schema rolled back");
        File.WriteAllText(path, "{truncated");
        Reject<IOException>(() => new FluxService(path));
        string? quarantined = FluxService.RestoreBackup(path);
        Check(quarantined != null && File.ReadAllText(quarantined) == "{truncated" &&
            File.ReadAllBytes(path).SequenceEqual(valid), "primary not restored exactly");

        var current = new FluxService(path);
        var provider = new Probe("first");
        var work = current.StartAsync(session, "save failure", provider);
        await provider.Entered.Task;
        File.Move(path, path + ".held");
        Directory.CreateDirectory(path);
        provider.Release.TrySetResult("answer");
        try
        {
            await work;
            throw new Exception("persistent save failure was hidden");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            Directory.Delete(path);
            File.Move(path + ".held", path);
        }
        Check(First(current).Job?.Status == JobStatus.Failed, "orphaned active job after failed save");
        await current.StartAsync(session, "retry", new Probe());
        Check(First(new FluxService(path)).Job?.Status == JobStatus.Completed, "storage retry");
        Console.WriteLine("PASS previous generation, stale writer rejection, recovery after failed checkpoint");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception("FAIL " + why);
    }

    private sealed class Probe(string? block = null) : IModelProvider
    {
        public string Name => "synthetic";
        public List<PlanRequest> Plans { get; } = [];
        public List<string> Workers { get; } = [];
        public SynthesisRequest? Synthesis { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<PlannedTask>> PlanAsync(PlanRequest request, CancellationToken ct)
        {
            Plans.Add(request);
            return Task.FromResult<IReadOnlyList<PlannedTask>>([new("first", "a"), new("second", "b")]);
        }
        public Task<string> ExecuteAsync(WorkerRequest request, CancellationToken ct)
        {
            Workers.Add(request.Task.Title);
            return Respond(request.Task.Title, "done " + request.Task.Title);
        }
        public Task<string> SynthesizeAsync(SynthesisRequest request, CancellationToken ct)
        {
            Synthesis = request;
            if (request.Prompt == "big")
            {
                int cut = 64000 - request.Prompt.Length - "\n[이전 대화 일부 생략]".Length;
                return Task.FromResult(new string('x', cut - 1) + "😀" + new string('y', 65536 - cut - 1));
            }
            return Respond("synthesis", "answer " + request.Prompt);
        }
        private Task<string> Respond(string stage, string value)
        {
            if (stage != block) return Task.FromResult(value);
            Entered.TrySetResult();
            return Release.Task;
        }
    }
}
