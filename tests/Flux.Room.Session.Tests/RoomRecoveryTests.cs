using System.Text.Json;
using System.Text.Json.Nodes;
using Flux.Core.Rooms;

internal static class RoomRecoveryTests
{
    private static readonly Guid Project = Guid.NewGuid();
    private static readonly Guid Session = Guid.NewGuid();

    internal static async Task Run(string root)
    {
        await ResumeAndCancel(Path.Combine(root, "resume.json"));
        await BackupAndStaleWriter(Path.Combine(root, "room-backup.json"));
        await LargeHistory(Path.Combine(root, "room-long.json"));
    }

    private static async Task ResumeAndCancel(string path)
    {
        var rooms = new RoomService(path);
        var delayed = new PendingModerator();
        var active = rooms.StartAsync(Project, Session, "first", delayed);
        await delayed.Entered.Task;
        var before = rooms.Snapshot(Project);
        File.Copy(path, path + ".crash");
        File.Copy(path, path + ".config");
        var resumed = new RoomService(path + ".crash");
        Check(resumed.Snapshot(Project) is { Phase: RoomPhase.Interrupted, CanContinue: true }, "checkpoint");
        resumed = new RoomService(path + ".crash");
        var moderator = new PendingModerator();
        var continuation = resumed.ResumeAsync(Project, 1, moderator);
        await moderator.Entered.Task;
        Reject<InvalidOperationException>(() => resumed.ResumeAsync(Project, 1, new Stub()));
        Reject<InvalidOperationException>(() => resumed.StartAsync(Project, Session, "duplicate", new Stub()));
        Check(moderator.Calls.Count == 1 && moderator.Calls[0].IsModerator &&
            moderator.Calls[0].History.Select(m => m.Id).SequenceEqual(before.Messages.Skip(1).Select(m => m.Id)),
            "resume replayed a completed member");
        moderator.Release.SetResult("current proposal");
        await continuation;
        var pending = resumed.Snapshot(Project);
        Check(pending.Messages.Length == 4 && pending.Revisions.Length == 1 &&
            pending.OriginSessionId == Session && !pending.CanContinue, "duplicate goal or lost origin");
        resumed.Approve(Project, 1, pending.Messages[^1].Id);
        Reject<InvalidOperationException>(() => resumed.ReviseAsync(Project, 1, "late edit", new Stub()));
        Reject<InvalidOperationException>(() => resumed.ResumeAsync(Project, 1, new Stub()));
        Check(new RoomService(path + ".crash").SessionMessages(Project, Session).Length == 2, "restart projection");

        var changed = new RoomService(path + ".config");
        changed.Configure(Project, before.Config with { Rounds = 2 });
        var rerun = new Capture();
        await changed.ResumeAsync(Project, 1, rerun);
        Check(rerun.Calls.Count == 5 && rerun.Calls[0].History.Length == 0 &&
            changed.Snapshot(Project).Revision == 2, "changed configuration reused old progress");

        rooms.Cancel(Project, 1);
        await active;
        var fresh = new Capture();
        var retry = rooms.ResumeAsync(Project, 1, fresh);
        Reject<InvalidOperationException>(() => rooms.ResumeAsync(Project, 1, new Stub()));
        Reject<InvalidOperationException>(() => rooms.Cancel(Project, 1));
        Check(fresh.Calls.Count == 0, "provider overlap");
        delayed.Release.SetResult("late moderator");
        await retry;
        Check(fresh.Calls.Count == 3 && fresh.Calls[0].History.Length == 0 &&
            fresh.Calls.All(c => c.SessionContext.Count == 0) &&
            rooms.Snapshot(Project).Messages.All(m => m.Content != "late moderator") &&
            rooms.SessionHistory(Project, Session).Select(r => r.Phase)
                .SequenceEqual(new[] { RoomPhase.Cancelled, RoomPhase.AwaitingUser }), "cancel/retry isolation");
        Console.WriteLine("PASS checkpoint resume, duplicate calls, config change, cancellation, late moderator");
    }

    private static async Task BackupAndStaleWriter(string path)
    {
        var rooms = new RoomService(path);
        await rooms.StartAsync(Project, Session, "goal", new Stub());
        var stale = new RoomService(path);
        var pending = rooms.Snapshot(Project);
        var broken = JsonNode.Parse(File.ReadAllText(path))!;
        broken["Rooms"]![0]!["Proposal"] = "different from moderator message";
        File.WriteAllText(path + ".forged", broken.ToJsonString());
        Reject<IOException>(() => new RoomService(path + ".forged"));
        rooms.Approve(Project, pending.Revision, pending.Messages[^1].Id);
        var approvedBytes = File.ReadAllBytes(path);
        Reject<IOException>(() => stale.Cancel(Project, 1));
        Reject<InvalidOperationException>(() => RoomService.RestoreBackup(path));
        Check(approvedBytes.SequenceEqual(File.ReadAllBytes(path)), "stale service wrote over user decision");
        rooms.Override(Project, 1, "more recent");
        File.WriteAllText(path, "{truncated");
        Reject<IOException>(() => new RoomService(path));
        var damaged = RoomService.RestoreBackup(path);
        Check(damaged is not null && File.ReadAllText(damaged) == "{truncated" &&
            approvedBytes.SequenceEqual(File.ReadAllBytes(path)), "original bytes not preserved");
        var restored = new RoomService(path);
        Check(restored.SessionMessages(Project, Session)[^1].Content == pending.Proposal, "restored decision");
        File.Move(path, path + ".missing");
        Reject<IOException>(() => new RoomService(path));
        Check(RoomService.RestoreBackup(path) is null && File.Exists(path), "missing primary recovery");
        File.WriteAllText(path, "{damaged");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, ".nflux-recovery", Path.GetFileName(path) + ".bak"), "{bad");
        Reject<IOException>(() => RoomService.RestoreBackup(path));
        Check(File.ReadAllText(path) == "{damaged", "invalid backup replaced primary");
        Console.WriteLine("PASS room stale writer, forged proposal, missing/corrupt file recovery, corrupt backup rejection");
    }

    private static async Task LargeHistory(string path)
    {
        const int count = 2_000;
        var other = Guid.NewGuid();
        var seed = new RoomService(path).EnsureRoom(Project);
        var messages = new List<RoomMessage>();
        var records = new List<RoomRevisionInfo>();
        var now = DateTimeOffset.UtcNow;
        for (int i = 1; i <= count; i++)
        {
            var goal = new RoomMessage(Guid.NewGuid(), i, "user", RoomMessageKind.User, $"goal-{i}", now);
            var decision = new RoomMessage(Guid.NewGuid(), i, "user", RoomMessageKind.Decision, $"decision-{i}", now);
            messages.Add(goal);
            messages.Add(decision);
            records.Add(new(i, i % 2 == 0 ? Session : other, RoomPhase.Completed, goal.Id, decision.Id, null, now));
        }
        var config = seed.Config with { Rounds = 2, Members = [.. seed.Config.Members,
            new RoomMember(Guid.NewGuid(), "extra", "demo", "check")] };
        var archive = seed with { Phase = RoomPhase.Completed, Revision = count, Config = config,
            Goal = messages[^2].Content, FinalDecision = messages[^1].Content,
            Revisions = records.ToArray(), Messages = messages.ToArray() };
        File.WriteAllText(path, JsonSerializer.Serialize(new { Version = 2, Rooms = new[] { archive } }));
        var rooms = new RoomService(path);
        var provider = new LongTurns();
        await rooms.StartAsync(Project, Session, "latest", provider);
        var last = provider.Calls[^1];
        Check(provider.Calls.Count == 7 && last.History.Length == 6 &&
            last.History.All(m => m.Content.Length <= 1500 && !m.Content.Any(char.IsSurrogate)) &&
            last.History.Sum(m => m.Content.Length) <= 9000, "history length or surrogate split");
        Check(last.SessionContext.Select(c => c.Revision).SequenceEqual(new[] { count - 2, count }),
            "unrelated older sessions reached prompt");
        rooms = new RoomService(path);
        Check(rooms.SessionMessages(Project, Session).Length == count + 1 &&
            rooms.SessionMessages(Project, other).Length == count &&
            rooms.Snapshot(Project).Messages[^2].Content.Length == 4000, "audit history lost");
        Console.WriteLine("PASS 2000 mixed session revisions, bounded model history, intact audit transcript");
    }

    private static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception("FAIL " + why);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class PendingModerator : IChatRoomProvider
    {
        public string Name => "pending moderator";
        public List<RoomTurnRequest> Calls { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            if (!request.IsModerator) return Task.FromResult("committed member");
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    private sealed class LongTurns : IChatRoomProvider
    {
        public string Name => "long turns";
        public List<RoomTurnRequest> Calls { get; } = [];
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            return Task.FromResult(new string('a', 1498) + "😀" + new string('b', 2500));
        }
    }
}
