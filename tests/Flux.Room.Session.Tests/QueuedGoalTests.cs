using Flux.Core.Rooms;

internal static class QueuedGoalTests
{
    internal static async Task Run(string root)
    {
        var project = Guid.NewGuid();
        var origin = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        var other = Guid.NewGuid();
        var roomPath = Path.Combine(root, "queue-rooms.json");
        var queuePath = Path.Combine(root, "queued-goals.json");
        var rooms = new RoomService(roomPath);
        rooms.EnsureRoom(project);
        var slow = new Gate();
        var run = rooms.StartAsync(project, origin, "owner goal", slow);
        await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var active = rooms.Snapshot(project);
        var store = new QueuedGoalStore(queuePath);
        Check(QueuedGoalPolicy.CanQueue(active, project, waiting) &&
            !QueuedGoalPolicy.CanQueue(active, project, origin) &&
            !QueuedGoalPolicy.CanQueue(active, other, waiting), "only other session same room queue");
        var entry = store.Enqueue(active, project, waiting, "  next goal  ");
        var separate = store.Enqueue(active, project, Guid.NewGuid(), "another queue");
        Reject(() => store.Enqueue(active, project, waiting, "replace silently"));
        Check(entry.Goal == "next goal" && store.Get(other, waiting) == null &&
            !QueuedGoalPolicy.CanStart(entry, active, project, waiting), "same-session queue immutable and no busy start");
        Check(rooms.Snapshot(project).Revision == active.Revision && slow.Calls == 1, "queue performs no request");
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(queuePath) == (UnixFileMode.UserRead|UnixFileMode.UserWrite), "private queue file");
        store = new QueuedGoalStore(queuePath);
        Check(store.Get(project, waiting) == entry, "restore pending after reopen");
        store.Remove(separate);
        Reject(() => store.Remove(separate));
        Check(new QueuedGoalStore(queuePath).Get(project, separate.SessionId) == null, "cancel persists, stale cancel rejected");
        Check(!QueuedGoalPolicy.CanStart(entry, active with {Phase=RoomPhase.Interrupted, CanContinue=true}, project, waiting),
            "interrupted blocks queued start");
        slow.Release.TrySetResult("participant");
        await run.WaitAsync(TimeSpan.FromSeconds(8));
        var approval = rooms.Snapshot(project);
        Check(approval.Phase == RoomPhase.AwaitingUser && !QueuedGoalPolicy.CanStart(entry, approval, project, waiting),
            "unresolved moderator approval blocks queue");
        var failure = approval with {Phase=RoomPhase.Failed,CanContinue=true,Revisions=
            [approval.Revisions[0] with {LastFailure = new(Guid.NewGuid(),Guid.NewGuid(),"fixture",1,false,
                RoomTurnFailureKind.Timeout,null,DateTimeOffset.UtcNow)}]};
        Check(!QueuedGoalPolicy.CanStart(entry, failure, project, waiting), "recoverable failure blocks queue");
        rooms.Approve(project, approval.Revision, approval.Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal).Id);
        var completed = rooms.Snapshot(project);
        Check(QueuedGoalPolicy.CanStart(entry, completed, project, waiting) &&
            !QueuedGoalPolicy.CanStart(entry, completed, other, waiting) &&
            !QueuedGoalPolicy.CanStart(entry, completed, project, origin) &&
            !QueuedGoalPolicy.CanStart(entry, completed with {Revision=0}, project, waiting), "explicit ready, wrong scope and rollback guards");
        Check(rooms.Snapshot(project).Revision == approval.Revision, "approval did not auto-start queue");
        await rooms.StartAsync(project, waiting, entry.Goal, new Gate(fast:true));
        // Simulate a crash before deleting the queued record. It must stay
        // visible but non-runnable even after both files are reopened.
        var next = rooms.Snapshot(project);
        Check(next.Phase == RoomPhase.AwaitingUser && next.OriginSessionId == waiting && next.Goal == entry.Goal,
            "explicit goal starts ordinary room revision, still needs approval");
        rooms.Approve(project, next.Revision, next.Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal).Id);
        rooms = new RoomService(roomPath);
        store = new QueuedGoalStore(queuePath);
        Check(QueuedGoalPolicy.AlreadySubmitted(entry, rooms.Snapshot(project)) &&
            !QueuedGoalPolicy.CanStart(entry, rooms.Snapshot(project), project, waiting), "committed queue duplicate blocked after crash");
        store.Remove(entry);
        Check(new QueuedGoalStore(queuePath).Get(project, waiting) == null, "successful cleanup persists");
        // Unknown/corrupt queue formats fail closed without writing anything.
        var invalid = Path.Combine(root, "invalid-queued-goals.json");
        File.WriteAllText(invalid, "{\"Version\":999,\"Goals\":[]}");
        try { _ = new QueuedGoalStore(invalid); throw new Exception("invalid archive accepted"); }
        catch (IOException) { }
        Check(File.ReadAllText(invalid) == "{\"Version\":999,\"Goals\":[]}", "invalid queue unchanged");
        Console.WriteLine("PASS explicit queued-goal persistence, no execution, authority, cancellation, duplicate and scope guards");
    }
    private static void Check(bool pass,string label)
    { if (!pass) throw new Exception("Queue failure: " + label); }
    private static void Reject(Action action)
    { try { action(); } catch (InvalidOperationException) { return; } throw new Exception("expected rejection"); }
    private sealed class Gate(bool fast=false) : IChatRoomProvider
    {
        public string Name => "fixture";
        public TaskCompletionSource Entered {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Release {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)
        {
            Calls++; Entered.TrySetResult();
            if (!fast && Calls==1) return Release.Task.WaitAsync(ct);
            return Task.FromResult(request.IsModerator?"proposal":"participant");
        }
    }
}
