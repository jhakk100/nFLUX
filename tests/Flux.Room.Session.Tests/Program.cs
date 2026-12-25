using Flux.Core.Rooms;
using System.Text.Json.Nodes;

var root = Path.Combine(AppContext.BaseDirectory, "room-session-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var project = Guid.NewGuid(); var otherProject = Guid.NewGuid();
var a = Guid.NewGuid(); var b = Guid.NewGuid();
try
{
    await SeparateHistories();
    await RevisionAndGuards();
    await CancelReportAndRecovery();
    await LegacyMigration();
    await InvalidIndex();
    await CompletedContext();
    await SessionRoleTagTests.Run(root).WaitAsync(TimeSpan.FromSeconds(20));
    ProjectRosterTests.Run(root);
    await IndependentRoomTests.Run(root).WaitAsync(TimeSpan.FromSeconds(12));
    await SessionSeedTests.Run(root).WaitAsync(TimeSpan.FromSeconds(20));
    DependencyPlannerTests.Run();
    await DependencyExecutionTests.Run(root).WaitAsync(TimeSpan.FromSeconds(25));
    await ExtendedTeamTests.Run(root).WaitAsync(TimeSpan.FromSeconds(20));
    await DirectedRoleTests.Run(root).WaitAsync(TimeSpan.FromSeconds(25));
    await QueuedGoalTests.Run(root).WaitAsync(TimeSpan.FromSeconds(20));
    await RoomRecoveryTests.Run(root).WaitAsync(TimeSpan.FromSeconds(45));
    Console.WriteLine("PASS all room/session projection tests");
}
finally { Directory.Delete(root, true); }

RoomService New(string name) => new(Path.Combine(root, name + ".json"));
static void Check(bool condition, string message)
{ if (!condition) throw new Exception("FAIL: " + message); }
static void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new Exception("FAIL: missing rejection: " + message);
}
static Guid Proposal(RoomState room) => room.Messages.Last(m => m.Revision == room.Revision && m.Kind == RoomMessageKind.ModeratorProposal).Id;
static void ApproveCurrent(RoomService service, Guid id)
{
    var s = service.Snapshot(id);
    service.Approve(id, s.Revision, Proposal(s));
}

async Task SeparateHistories()
{
    var service = New("separate");
    await service.StartAsync(project, a, "A-1", new Stub());
    var pending = service.Snapshot(project);
    Check(pending.OriginSessionId == a && pending.Revisions.Length == 1, "session origin");
    Check(service.SessionMessages(project, a).Select(m => m.Content).SequenceEqual(new[] { "A-1" }) &&
        service.SessionMessages(project, b).Length == 0, "only goal before approval");
    Reject(() => service.Approve(project, pending.Revision, Guid.NewGuid()), "wrong proposal message");
    service = New("separate"); // pending approval and origin survive
    ApproveCurrent(service, project);
    var initial = service.SessionMessages(project, a);
    Check(initial.Length == 2 && initial[1].Content == "result:A-1", "completed decision");
    var completed = service.Snapshot(project);
    var firstDecision = completed.Revisions[0].DecisionMessageId;
    service.Override(project, completed.Revision, firstDecision, "A manual");
    Reject(() => service.Override(project, completed.Revision, firstDecision, "stale manual"), "same revision stale decision");
    var overridden = service.SessionMessages(project, a);
    Check(overridden.Length == 2 && overridden[1].Content == "A manual" &&
        overridden[0].Id == initial[0].Id && overridden[1].Id != initial[1].Id, "one authoritative final decision");
    Check(service.Snapshot(project).Messages.Count(m => m.Kind == RoomMessageKind.Decision) == 2, "all audit decisions retained");
    await service.StartAsync(project, b, "B-1", new Stub());
    ApproveCurrent(service, project);
    await service.StartAsync(project, null, "project-only", new Stub());
    ApproveCurrent(service, project);
    await service.StartAsync(otherProject, a, "other-project", new Stub());
    ApproveCurrent(service, otherProject);
    service = New("separate");
    Check(service.SessionMessages(project, a).Select(m => m.Content).SequenceEqual(new[] { "A-1", "A manual" }),
        "A history after other goals and restart");
    Check(service.SessionMessages(project, b).Select(m => m.Content).SequenceEqual(new[] { "B-1", "result:B-1" }),
        "B history isolated");
    Check(service.SessionMessages(otherProject, a)[0].Content == "other-project", "project isolation even same session GUID");
    Check(service.Snapshot(project).Messages.Count(m => m.Kind == RoomMessageKind.User) == 3 &&
        service.Snapshot(project).OriginSessionId is null, "whole project transcript with unassigned origin");
    pending.Revisions[0] = pending.Revisions[0] with { OriginSessionId = b };
    Check(service.SessionHistory(project, a).Length == 1, "snapshot cannot mutate history");
    Console.WriteLine("PASS per-session projection, same-revision override, project-wide transcript, restart");
}

async Task RevisionAndGuards()
{
    var service = New("revision");
    var blocker = new Blocker();
    var first = service.StartAsync(project, a, "original A", blocker);
    await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var old = service.Snapshot(project);
    Reject(() => service.StartAsync(project, b, "unexpected B", new Stub()), "same project single room");
    var next = service.ReviseAsync(project, old.Revision, "revised A", new Stub());
    await first.WaitAsync(TimeSpan.FromSeconds(5));
    var active = service.Snapshot(project);
    Check(active.OriginSessionId == a && active.Revisions.Length == 2 &&
        active.Revisions[0].Phase == RoomPhase.Cancelled &&
        active.Revisions[1].Phase == RoomPhase.WaitingForModel, "revision preserves origin and prior status");
    Reject(() => service.Cancel(project, old.Revision), "old cancel");
    Reject(() => service.Approve(project, old.Revision, Guid.NewGuid()), "old approve");
    Reject(() => service.Override(project, old.Revision, "old override"), "old override");
    Reject(() => service.ReviseAsync(project, old.Revision, "old revise", new Stub()), "old revise");
    blocker.Release.TrySetResult("late obsolete");
    await next.WaitAsync(TimeSpan.FromSeconds(5));
    ApproveCurrent(service, project);
    var messages = service.SessionMessages(project, a);
    Check(messages.Select(m => m.Content).SequenceEqual(new[] { "original A", "revised A", "result:revised A" })
        && service.SessionMessages(project, b).Length == 0 &&
        service.Snapshot(project).Messages.All(m => m.Content != "late obsolete"), "no stale output or misplaced origin");
    service = New("revision");
    Check(service.SessionHistory(project, a).Select(x => x.Phase).SequenceEqual(new[] { RoomPhase.Cancelled, RoomPhase.Completed })
        && service.SessionMessages(project, a).Select(m => m.Id).SequenceEqual(messages.Select(m => m.Id)), "durable identity/status");
    await service.StartAsync(project, b, "B after A", new Stub());
    ApproveCurrent(service, project);
    Check(service.SessionMessages(project, a).Length == 3 && service.SessionMessages(project, b).Length == 2,
        "one room sequential sessions");
    Console.WriteLine("PASS two-session conflict, revision inheritance, stale control and late reply rejection");
}

async Task CancelReportAndRecovery()
{
    var path = Path.Combine(root, "recover.json");
    var service = new RoomService(path);
    var blocker = new Blocker();
    var run = service.StartAsync(project, a, "interrupted A", blocker);
    await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    File.Copy(path, path + ".interrupted");
    var snap = service.Snapshot(project);
    service.Cancel(project, snap.Revision);
    blocker.Release.TrySetResult("obsolete");
    await run.WaitAsync(TimeSpan.FromSeconds(5));
    Check(service.SessionHistory(project, a)[0].Phase == RoomPhase.Cancelled &&
        service.SessionMessages(project, a).Length == 1, "cancelled only goal");
    var recovered = new RoomService(path + ".interrupted");
    Check(recovered.SessionHistory(project, a)[0].Phase == RoomPhase.Interrupted &&
        recovered.SessionMessages(project, a).Length == 1, "interrupted persisted");
    recovered = new RoomService(path + ".interrupted");
    Check(recovered.SessionHistory(project, a)[0].Phase == RoomPhase.Interrupted, "recovery persisted");
    var failed = new Failing();
    await service.StartAsync(project, b, "failed B", failed);
    Check(service.SessionHistory(project, b)[0].Phase == RoomPhase.Failed &&
        service.SessionMessages(project, b).Length == 1, "failed only goal");
    var manual = new Blocker();
    var running = service.StartAsync(project, b, "manual B", manual);
    await manual.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var current = service.Snapshot(project);
    service.Override(project, current.Revision, null, "owner decides");
    manual.Release.TrySetResult("late stale report");
    await running.WaitAsync(TimeSpan.FromSeconds(5));
    Check(service.SessionMessages(project, b).Select(m => m.Content).SequenceEqual(new[] { "failed B", "manual B", "owner decides" })
        && service.Snapshot(project).Messages.All(m => m.Content != "late stale report"), "manual report beats stale worker");
    Console.WriteLine("PASS cancel/interruption/failure/owner report races");
}

async Task LegacyMigration()
{
    var path = Path.Combine(root, "legacy.json");
    var service = new RoomService(path);
    await service.StartAsync(project, a, "legacy old", new Stub());
    service.Cancel(project, 1);
    await service.StartAsync(project, b, "legacy approved", new Stub());
    ApproveCurrent(service, project);
    var original = service.Snapshot(project);
    var json = JsonNode.Parse(File.ReadAllText(path))!;
    json["Version"] = 1;
    json["Rooms"]!.AsArray()[0]!.AsObject().Remove("Revisions");
    var legacyBytes = json.ToJsonString();
    File.WriteAllText(path, legacyBytes);
    service = new RoomService(path);
    Check(File.ReadAllText(path) == legacyBytes, "lazy read-only v1 migration");
    var migrated = service.Snapshot(project);
    Check(migrated.Messages.SequenceEqual(original.Messages) && migrated.Revisions.All(r => r.OriginSessionId is null),
        "legacy audit kept; unknown session not invented");
    Check(service.SessionMessages(project, a).Length == 0 && service.SessionMessages(project, b).Length == 0,
        "old unlinked history never leaks into arbitrary session");
    Check(migrated.Revisions[0].Phase == RoomPhase.Interrupted && migrated.Revisions[1].Phase == RoomPhase.Completed,
        "unknown old status distinguished");
    await service.StartAsync(project, a, "new linked", new Stub());
    ApproveCurrent(service, project);
    service = new RoomService(path);
    Check(service.SessionMessages(project, a).Select(m => m.Content).SequenceEqual(new[] { "new linked", "result:new linked" })
        && service.Snapshot(project).Revisions.Length == 3, "new index persisted beside legacy");
    Check(JsonNode.Parse(File.ReadAllText(path))!["Version"]!.GetValue<int>() == 2, "schema 2 on first write");
    var backup = Directory.GetFiles(root, "legacy.json.v1-*.bak");
    Check(backup.Length == 1 && File.ReadAllText(backup[0]) == legacyBytes, "untouched v1 backup");
    Console.WriteLine("PASS old archive migration without guessed session, lazy load and untouched backup");
}

async Task InvalidIndex()
{
    var path = Path.Combine(root, "invalid.json");
    var service = new RoomService(path);
    await service.StartAsync(project, a, "goal", new Stub());
    ApproveCurrent(service, project);
    var valid = File.ReadAllText(path);
    var json = JsonNode.Parse(valid)!;
    json["Rooms"]!.AsArray()[0]!["Revisions"]!.AsArray()[0]!["GoalMessageId"] = Guid.NewGuid();
    var corrupt = json.ToJsonString();
    File.WriteAllText(path, corrupt);
    var rejected = false;
    try { _ = new RoomService(path); } catch (IOException) { rejected = true; }
    Check(rejected && File.ReadAllText(path) == corrupt, "invalid index rejected and corrupt unchanged");
    json = JsonNode.Parse(valid)!;
    json["Rooms"]!.AsArray()[0]!.AsObject().Remove("Revisions");
    var missing = json.ToJsonString();
    File.WriteAllText(path, missing);
    rejected = false;
    try { _ = new RoomService(path); } catch (IOException) { rejected = true; }
    Check(rejected && File.ReadAllText(path) == missing, "schema 2 missing index rejected");
    Console.WriteLine("PASS invalid and missing schema 2 index rejected without reset");
}

async Task CompletedContext()
{
    var service = New("context");
    await service.StartAsync(project, a, "first A", new Stub());
    ApproveCurrent(service, project);
    await service.StartAsync(project, a, "second A", new Stub());
    ApproveCurrent(service, project);
    service.Override(project, service.Snapshot(project).Revision, "corrected A");
    var bCapture = new Capture();
    await service.StartAsync(project, b, "B confidential", bCapture);
    Check(bCapture.Calls.All(r => r.SessionContext.Count == 0), "B never sees preceding A");
    ApproveCurrent(service, project);
    await service.StartAsync(project, a, "discard unapproved", new Stub());
    service.Cancel(project);
    await service.StartAsync(project, a, "discard failed", new Failing());
    await service.StartAsync(project, null, "project-only confidential", new Stub());
    ApproveCurrent(service, project);
    service = New("context");
    var longGoal = new string('G', 500);
    var followup = new Capture();
    await service.StartAsync(project, a, longGoal, followup);
    Check(followup.Calls.All(r => r.SessionContext.Select(p => p.Goal).SequenceEqual(new[] { "first A", "second A" })
        && r.SessionContext[1].FinalDecision == "corrected A" && r.Goal == longGoal), "A sees only completed own pairs and authoritative override");
    Check(followup.Calls.All(r => r.History.All(m => m.Kind == RoomMessageKind.Member && m.Revision == service.Snapshot(project).Revision)),
        "earlier pairs separate from current-round speeches");
    var revised = new Capture();
    await service.ReviseAsync(project, service.Snapshot(project).Revision, "revised A", revised);
    Check(revised.Calls.All(r => r.SessionContext.SequenceEqual(followup.Calls[0].SessionContext)), "unapproved superseded goal excluded");
    ApproveCurrent(service, project);
    service.Override(project, service.Snapshot(project).Revision, new string('D', 500));
    await service.StartAsync(project, a, longGoal, new Stub());
    ApproveCurrent(service, project);
    var bounded = new Capture();
    await service.StartAsync(project, a, "latest A", bounded);
    Check(bounded.Calls.All(r => r.SessionContext.Count == 2 && r.SessionContext[0].Goal == "revised A"
        && r.SessionContext[0].FinalDecision.Length == 360 && r.SessionContext[1].Goal.Length == 240
        && r.SessionContext[1].FinalDecision.Length == 360
        && r.SessionContext.Sum(p => p.Goal.Length + p.FinalDecision.Length) <= 1200),
        "latest two clipped pairs only");
    service.Cancel(project);
    var nullCapture = new Capture();
    await service.StartAsync(project, null, "unbound", nullCapture);
    Check(nullCapture.Calls.All(r => r.SessionContext.Count == 0), "unlinked origin no context");
    Console.WriteLine("PASS same-session completed context, isolation, revision exclusion, persistence and bounds");
}

sealed class Capture : IChatRoomProvider
{
    public string Name => "capturing fake";
    public List<RoomTurnRequest> Calls { get; } = new();
    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
    {
        Calls.Add(request);
        return Task.FromResult(request.IsModerator ? "result:" + request.Goal : "worker:" + request.Goal);
    }
}
sealed class Stub : IChatRoomProvider
{
    public string Name => "fake provider";
    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
        => Task.FromResult(request.IsModerator ? "result:" + request.Goal : "worker:" + request.Goal);
}
sealed class Blocker : IChatRoomProvider
{
    public string Name => "noncooperative fake";
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
    { Entered.TrySetResult(); return Release.Task; }
}
sealed class Failing : IChatRoomProvider
{
    public string Name => "fake failure";
    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
        => throw new IOException("private failure");
}
