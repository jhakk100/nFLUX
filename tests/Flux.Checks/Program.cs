using Flux.Core;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
var dir = Path.Combine(Path.GetTempPath(), "flux-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var path = Path.Combine(dir, "state.json");
try
{
    var service = new FluxService(path);
    var project = service.CreateProject("검증 프로젝트");
    var session = service.CreateSession(project, "협업 검증");
    var simple = new ControlledProvider(false);
    await service.StartAsync(session, "두 파트 조사", simple);
    var first = service.Snapshot().Sessions.Single(s => s.Id == session);
    Check(first.Job?.Status == JobStatus.Completed, "normal completion");
    Check(first.Job!.Tasks.Length == 2 && first.Job.Tasks.All(t => t.Status == WorkStatus.Completed), "two results");
    Check(first.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("result:두 파트 조사")), "principal final");
    Console.WriteLine("PASS: create, plan, two workers, synthesize");

    var old = new ControlledProvider(true);
    var oldRun = service.StartAsync(session, "기존 요구", old);
    await old.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await service.ReviseAsync(session, "수정된 요구", new ControlledProvider(false));
    old.Release.TrySetResult();
    await oldRun.WaitAsync(TimeSpan.FromSeconds(10));
    var revised = service.Snapshot().Sessions.Single(s => s.Id == session);
    Check(revised.Job?.Status == JobStatus.Completed && revised.Job.Prompt.Contains("수정된 요구"), "revision stays current");
    Check(revised.Job!.Tasks.All(t => t.Result?.Contains("기존 요구") != true), "stale worker result rejected");
    Check(!revised.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("result:기존 요구")), "no old synthesis visible");
    Console.WriteLine("PASS: revision rejects late results");

    var cancel = new ControlledProvider(true);
    var cancelRun = service.StartAsync(session, "취소 검사", cancel);
    await cancel.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    service.Cancel(session);
    cancel.Release.TrySetResult();
    await cancelRun.WaitAsync(TimeSpan.FromSeconds(10));
    var cancelled = service.Snapshot().Sessions.Single(s => s.Id == session);
    Check(cancelled.Job?.Status == JobStatus.Cancelled, "cancel status");
    Check(!cancelled.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("result:취소 검사")), "no cancelled synthesis");
    Console.WriteLine("PASS: cancel rejects late work");

    var reopened = new FluxService(path).Snapshot().Sessions.Single(s => s.Id == session);
    Check(reopened.Job?.Status == JobStatus.Cancelled && reopened.Messages.Length == cancelled.Messages.Length, "durable state");
    Console.WriteLine("PASS: reopen restores session");

    var restart = new FluxService(path);
    var stopped = reopened.Job!;
    await restart.ResumeAsync(session, stopped.Id, stopped.Revision, new ControlledProvider(false))
        .WaitAsync(TimeSpan.FromSeconds(10));
    var resumed = new FluxService(path).Snapshot().Sessions.Single(s => s.Id == session);
    Check(resumed.Job is { Status: JobStatus.Completed, Revision: 2 } &&
        resumed.Messages.Count(m => m.Role == "user" && m.Content == "취소 검사") == 1 &&
        resumed.Messages[^1].Content.Contains("result:취소 검사"), "retry duplicated the user request");
    Console.WriteLine("PASS: explicit retry after restart");
} finally { Directory.Delete(dir, recursive:true); }

sealed class ControlledProvider(bool waitForRelease) : IModelProvider
{
    public string Name => "integration-test";
    public TaskCompletionSource Entered {get;} = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release {get;} = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<IReadOnlyList<PlannedTask>> PlanAsync(PlanRequest request, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PlannedTask>>(new[] {new PlannedTask("조사","조사"),new PlannedTask("검토","검토")});
    public async Task<string> ExecuteAsync(WorkerRequest request, CancellationToken ct)
    {
        if(waitForRelease) { Entered.TrySetResult(); await Release.Task; } // deliberately ignores cancellation
        return "result:" + request.Prompt + ":" + request.Task.Title;
    }
    public Task<string> SynthesizeAsync(SynthesisRequest request, CancellationToken ct)
        => Task.FromResult("result:"+request.Prompt+" / "+string.Join(" / ",request.Tasks.Select(x=>x.Result)));
}
