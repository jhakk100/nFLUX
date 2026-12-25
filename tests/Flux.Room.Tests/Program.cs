using Flux.Core.Rooms;

internal static class Program
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();

    private static async Task Main()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"room-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            Func<string, Task>[] cases = [Defaults, ScheduleAndApproval, Autonomy, Revision,
                CancelAndOverride, Projects, Recovery, FailedRevisionSave, FailedCancelSave, Failures,
                SafeOutputFailures, TurnRecovery, RecoveryActions, OfflineDemo, WorkloadCounts];
            foreach (var test in cases)
            {
                var path = Path.Combine(directory, test.Method.Name + ".json");
                await test(path).WaitAsync(Timeout);
                Console.WriteLine($"PASS {test.Method.Name}");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static Task Defaults(string path)
    {
        var service = new RoomService(path);
        var changes = 0;
        service.Changed += () => changes++;
        var first = service.EnsureRoom(A);
        var again = service.EnsureRoom(A);
        Check(changes == 1 && first.Phase == RoomPhase.Idle && first.Revision == 0, "idempotent creation");
        Check(first.Config.Members.SequenceEqual(again.Config.Members) &&
            first.Config.Members.All(m => m.Model == "demo") &&
            first.Config.DecisionMode == RoomDecisionMode.UserApproval, "default config");
        first.Config.Members[0] = Member("mutated");
        Check(service.Snapshot(A).Config.Members.SequenceEqual(again.Config.Members), "member snapshot leaked");
        var cfg = Config();
        var members = cfg.Members.ToArray();
        service.Configure(A, cfg);
        cfg.Members[0] = Member("mutated");
        var reopened = new RoomService(path).EnsureRoom(A);
        Check(reopened.Config.Members.SequenceEqual(members) &&
            reopened.Config.ModeratorId == cfg.ModeratorId, "durable member IDs");
        Throws<ArgumentException>(() => service.EnsureRoom(Guid.Empty));
        Throws<InvalidOperationException>(() => service.ReviseAsync(A, "no goal", new Stub()));
        Throws<InvalidOperationException>(() => service.Approve(A));
        Throws<InvalidOperationException>(() => service.Override(A, "no goal"));
        foreach (var invalid in new[]
        {
            cfg with { Rounds = 0 }, cfg with { Rounds = 3 }, cfg with { ModeratorId = Guid.NewGuid() },
            cfg with { Members = [members[0]] }, cfg with { Members = [.. members, .. Enumerable.Range(0, 6).Select(i => Member($"extra-{i}"))] },
            cfg with { Members = [members[1], members[1]] }, cfg with { DecisionMode = (RoomDecisionMode)8 },
            cfg with { Members = [members[1], members[0] with { Model = " " }] }
        }) Throws<ArgumentException>(() => service.Configure(A, invalid));
        Check(changes == 2, "invalid commands mutated room");
        var capacity = new RoomService(path + ".capacity");
        capacity.EnsureRoom(A);
        foreach (int limit in new[] { 5, 9 })
        {
            var roster = members.Concat(Enumerable.Range(0, limit - members.Length).Select(i => Member($"worker-{i}"))).ToArray();
            capacity.Configure(A, cfg with { Members = roster });
            var saved = capacity.Snapshot(A).Config;
            Check(saved.Members.SequenceEqual(roster) && saved.ModeratorId == cfg.ModeratorId,
                $"valid {limit}-member team did not preserve roster and moderator");
        }
        return Task.CompletedTask;
    }

    private static async Task ScheduleAndApproval(string path)
    {
        var service = new RoomService(path);
        service.EnsureRoom(A);
        var cfg = Config();
        service.Configure(A, cfg);
        var observed = new List<RoomState>();
        service.Changed += () => throw new InvalidOperationException("unrelated subscriber");
        service.Changed += () => observed.Add(service.Snapshot(A));
        var provider = new Stub();
        await service.StartAsync(A, "목표", provider);
        int[] order = [0, 2, 3, 0, 2, 3, 1];
        Check(provider.Calls.Count == 7 && observed.Count == 8, "bounded turns and transitions");
        for (int i = 0; i < order.Length; i++)
        {
            var call = provider.Calls[i];
            Check(call.Speaker == cfg.Members[order[i]] && call.IsModerator == (i == 6) &&
                call.Round == (i < 3 ? 1 : 2) && call.Goal == "목표", "round, role or order");
            Check(call.History.Select(m => m.Content).SequenceEqual(Enumerable.Range(0, i).Select(n => $"turn-{n}"))
                && call.History.All(m => m.Revision == 1 && m.Kind == RoomMessageKind.Member), "public history");
            var waiting = observed[i];
            Check(waiting.Phase == RoomPhase.WaitingForModel && waiting.WaitingForMemberId == call.Speaker.Id
                && waiting.WaitingSince.HasValue, "waiting metadata");
        }
        var awaiting = observed[^1];
        Check(awaiting.Phase == RoomPhase.AwaitingUser && awaiting.FinalDecision is null &&
            awaiting.Proposal == "turn-6" && NoWait(awaiting) &&
            awaiting.Messages[^1].Kind == RoomMessageKind.ModeratorProposal, "approval gate");
        awaiting.Messages[0] = awaiting.Messages[0] with { Content = "snapshot mutation" };
        provider.Calls[^1].History[0] = awaiting.Messages[0];
        Check(service.Snapshot(A).Messages[0].Content == "목표" &&
            service.Snapshot(A).Messages[1].Content == "turn-0", "message isolation");
        Throws<InvalidOperationException>(() => service.StartAsync(A, "duplicate", provider));
        Throws<InvalidOperationException>(() => service.Configure(A, Config(RoomDecisionMode.ModeratorAutonomy)));
        service = new RoomService(path);
        Check(service.Snapshot(A).Phase == RoomPhase.AwaitingUser, "approval survives restart");
        service.Approve(A);
        var completed = new RoomService(path).Snapshot(A);
        Check(completed.Phase == RoomPhase.Completed && completed.FinalDecision == "turn-6"
            && completed.Messages[^1] is { Kind: RoomMessageKind.Decision, MemberId: null }, "human approval");
        Throws<InvalidOperationException>(() => service.Approve(A));
    }

    private static async Task Autonomy(string path)
    {
        var service = new RoomService(path);
        service.EnsureRoom(A);
        var cfg = Config(RoomDecisionMode.ModeratorAutonomy);
        cfg = cfg with { Members = cfg.Members[..2], Rounds = 1 };
        service.Configure(A, cfg);
        var provider = new Stub();
        await service.StartAsync(A, "first", provider);
        var result = service.Snapshot(A);
        Check(provider.Calls.Count == 2 && provider.Calls.All(c => c.DecisionMode == cfg.DecisionMode)
            && result.Phase == RoomPhase.Completed && result.FinalDecision == "turn-1"
            && result.Messages[^1].MemberId == cfg.ModeratorId && NoWait(result), "autonomous decision");
        service.Override(A, "user wins");
        Check(new RoomService(path).Snapshot(A).FinalDecision == "user wins", "user supersedes autonomy");
        var next = new Stub();
        await service.StartAsync(A, "second", next);
        Check(service.Snapshot(A).Revision == 2 && next.Calls[0].History.Length == 0, "fresh goal context");
    }

    private static async Task Revision(string path)
    {
        var service = new RoomService(path);
        var stale = new Blocker(r => r.IsModerator);
        var first = service.StartAsync(A, "first", stale);
        await stale.Entered.Task;
        Throws<InvalidOperationException>(() => service.StartAsync(A, "duplicate", new Stub()));
        Throws<InvalidOperationException>(() => service.Approve(A));
        var superseded = new Stub();
        var second = service.ReviseAsync(A, "second", superseded);
        var newest = new Stub();
        var third = service.ReviseAsync(A, "third", newest);
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Check(service.Snapshot(A) is { Revision: 3, Goal: "third", Proposal: null }
            && stale.Token.IsCancellationRequested && superseded.Calls.Count == 0 && newest.Calls.Count == 0,
            "immediate replacement, serialized inference");
        stale.Release.SetResult("obsolete proposal");
        await third;
        var current = new RoomService(path).Snapshot(A);
        Check(current.Phase == RoomPhase.AwaitingUser && current.Revision == 3 &&
            current.Messages.All(m => m.Content != "obsolete proposal") &&
            current.Messages.Any(m => m.Kind == RoomMessageKind.Member && m.Revision == 1), "revision audit");
        Check(newest.Calls.All(r => r.Goal == "third" && r.History.All(m => m.Revision == 3)),
            "old context forwarded");
        await service.ReviseAsync(A, "fourth", new Stub());
        Check(service.Snapshot(A).Revision == 4, "revise pending proposal");
        service.Cancel(A);
        Throws<InvalidOperationException>(() => service.Approve(A));
        Check(service.Snapshot(A) is { Phase: RoomPhase.Cancelled, FinalDecision: null, Proposal: null },
            "cancel pending proposal");
    }

    private static async Task CancelAndOverride(string path)
    {
        var service = new RoomService(path);
        var blocked = new Blocker(_ => true);
        var run = service.StartAsync(A, "cancel", blocked);
        await blocked.Entered.Task;
        service.Cancel(A);
        await run;
        var cancelled = service.Snapshot(A);
        Check(cancelled.Phase == RoomPhase.Cancelled && cancelled.Messages.Length == 1 &&
            NoWait(cancelled) && blocked.Token.IsCancellationRequested, "cancel in flight");
        blocked.Release.SetException(new InvalidOperationException("obsolete failure"));
        var moderator = new Blocker(r => r.IsModerator);
        run = service.StartAsync(A, "restart", moderator);
        await moderator.Entered.Task;
        service.Override(A, "manual");
        await run;
        moderator.Release.SetResult("obsolete");
        await service.StartAsync(B, "drain", new Stub());
        var done = new RoomService(path).Snapshot(A);
        Check(done is { Phase: RoomPhase.Completed, Revision: 2, FinalDecision: "manual", Proposal: null }
            && NoWait(done) && done.Messages.All(m => m.Content != "obsolete") &&
            done.Messages[^1].MemberId == null && done.Error == null, "override in flight");
    }

    private static async Task WorkloadCounts(string path)
    {
        var service = new RoomService(path);
        var first = new Blocker(_ => true);
        var second = new Blocker(_ => true);
        var running = service.StartAsync(A,"first",first);
        await first.Entered.Task;
        Check(service.Workload().Single() is { ActiveRequests:1,QueuedRequests:0 },"active request missing");
        var waiting = service.StartAsync(B,"second",second);
        for (int i=0; i<200 && service.Workload().Single().QueuedRequests == 0; i++) await Task.Delay(10);
        Check(service.Workload().Single() is { ActiveRequests:1,QueuedRequests:1 },"queued request missing");
        service.Cancel(B);
        await waiting;
        Check(service.Workload().Single() is { ActiveRequests:1,QueuedRequests:0 },"cancelled queue still counted");
        service.Cancel(A);
        await running;
        Check(service.Workload().Single().ActiveRequests == 1,"draining provider reported idle");
        first.Release.SetResult("stale");
        for (int i=0; i<200 && service.Workload().Length > 0; i++) await Task.Delay(10);
        Check(service.Workload().Length == 0,"drained request retained");
    }

    private static async Task Projects(string path)
    {
        var service = new RoomService(path);
        var blocked = new Blocker(_ => true);
        using var cts = new CancellationTokenSource();
        var first = service.StartAsync(A, "A", blocked, cts.Token);
        await blocked.Entered.Task;
        var queued = new Stub();
        var second = service.StartAsync(B, "B", queued);
        service.Cancel(B);
        await second;
        Check(queued.Calls.Count == 0 && service.Snapshot(A).Phase == RoomPhase.WaitingForModel, "queued cancel");
        second = service.StartAsync(B, "B2", queued);
        cts.Cancel();
        await first;
        Check(queued.Calls.Count == 0 && service.Snapshot(A).Phase == RoomPhase.Cancelled, "external cancel");
        blocked.Release.SetResult("stale A");
        await second;
        Check(queued.Calls.Count == 3 && queued.Calls.All(r => r.Goal == "B2" &&
            r.History.All(m => m.Revision == 2)) && service.Snapshot(A).Messages.Length == 1,
            "cross-project isolation");
        Throws<OperationCanceledException>(() => service.StartAsync(A, "no", queued, cts.Token));
    }

    private static async Task Recovery(string path)
    {
        var service = new RoomService(path);
        var blocked = new Blocker(r => r.IsModerator);
        var first = service.StartAsync(A, "interrupted", blocked);
        await blocked.Entered.Task;
        File.Copy(path, path + ".snapshot");
        service.Cancel(A);
        blocked.Release.SetResult("obsolete");
        await first;
        var restarted = new RoomService(path + ".snapshot");
        var interrupted = restarted.Snapshot(A);
        Check(interrupted.Phase == RoomPhase.Interrupted && NoWait(interrupted) &&
            interrupted.Messages.Length == 3 && interrupted.FinalDecision is null, "recovery of live turn");
        await restarted.StartAsync(A, "retry", new Stub());
        Check(restarted.Snapshot(A).Phase == RoomPhase.AwaitingUser, "retry after interruption");
        File.WriteAllText(path, "{invalid");
        Throws<IOException>(() => new RoomService(path));
        Check(File.ReadAllText(path) == "{invalid", "corrupt file changed");
    }

    private static async Task FailedRevisionSave(string path)
    {
        var service = new RoomService(path);
        var blocked = new Blocker(r => r.IsModerator);
        var original = service.StartAsync(A, "original", blocked);
        await blocked.Entered.Task;
        // Force the atomic rename to fail without relying on OS-specific file locks.
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);
        try
        {
            var rejected = new Stub();
            bool failed = false;
            try { await service.ReviseAsync(A, "unsaved", rejected); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
            Check(failed && !blocked.Token.IsCancellationRequested && rejected.Calls.Count == 0 &&
                service.Snapshot(A) is { Revision: 1, Goal: "original", Phase: RoomPhase.WaitingForModel },
                "failed revision invalidated active run");
        }
        finally
        {
            Directory.Delete(path);
            File.Move(path + ".saved", path);
            blocked.Release.SetResult("original proposal");
        }
        await original;
        Check(new RoomService(path).Snapshot(A).Proposal == "original proposal", "original run lost");
    }

    private static async Task FailedCancelSave(string path)
    {
        var service = new RoomService(path);
        var blocked = new Blocker(_ => true);
        var active = service.StartAsync(A, "cannot save cancel", blocked);
        await blocked.Entered.Task;
        File.Move(path, path + ".held");
        Directory.CreateDirectory(path);
        bool failed = false;
        try { service.Cancel(A, 1); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        finally
        {
            Directory.Delete(path);
            File.Move(path + ".held", path);
        }
        Check(failed && blocked.Token.IsCancellationRequested, "disk failure allowed inference to continue");
        await active;
        var stopped = service.Snapshot(A);
        Check(stopped.Phase == RoomPhase.Cancelled && stopped.Error != null && NoWait(stopped),
            "cancel failure left active state");
        blocked.Release.SetResult("late after disk failure");
        await service.StartAsync(A, "new", new Stub());
        var restored = new RoomService(path).Snapshot(A);
        Check(restored.Revisions[0].Phase == RoomPhase.Cancelled &&
            restored.Messages.All(m => m.Content != "late after disk failure"), "cancelled response persisted");
    }

    private static async Task Failures(string path)
    {
        var service = new RoomService(path);
        service.EnsureRoom(A);
        Throws<ArgumentException>(() => service.StartAsync(A, new string('a', 32_001), new Stub()));
        foreach (var provider in new[] { new Stub(_ => " "), new Stub(_ => new string('x', 4001)),
                     new Stub(_ => throw new InvalidOperationException("private-value")) })
        {
            await service.StartAsync(A, "failure", provider);
            var state = service.Snapshot(A);
            Check(provider.Calls.Count == 1 && state.Phase == RoomPhase.Failed && NoWait(state) &&
                state.FinalDecision is null && state.Error is not null && !File.ReadAllText(path).Contains("private-value"),
                "failed turn committed or leaked data");
        }
        await service.StartAsync(A, "proposal limit", new Stub(r => r.IsModerator ? new string('x', 6001) : "ok"));
        Check(service.Snapshot(A) is { Phase: RoomPhase.Failed, Proposal: null }, "moderator limit");
        await service.StartAsync(A, "retry", new Stub());
        Check(service.Snapshot(A).Phase == RoomPhase.AwaitingUser, "gate released after failure");
    }

    private static async Task SafeOutputFailures(string path)
    {
        var service = new RoomService(path);
        service.EnsureRoom(A);
        var session = Guid.NewGuid();
        var config = Config();
        service.Configure(A, config with { Members = [config.Members[0] with { Model = "local-a" },
            config.Members[1] with { Model = "local-moderator" }], Rounds = 1 });
        foreach (bool moderator in new[] { false, true })
        {
            var handler = new OutputHandler(moderator);
            using var provider = new RoomOpenAiProvider("http://127.0.0.1:1234/v1", "secret-key", handler);
            await service.StartAsync(A, session, "output check", provider);
            var state = service.Snapshot(A);
            service = new RoomService(path);
            var restored = service.Snapshot(A);
            var budget = moderator ? 1280 : 768;
            var reason = moderator ? "최종 답변을 보내지 않았습니다" : "출력 토큰 한도에 도달";
            Check(state.Phase == RoomPhase.Failed && state.Error is { } error &&
                error.Contains(reason) && error.Contains($"{budget}토큰") && error.Contains("짧은 답변") &&
                restored.Phase == RoomPhase.Failed && restored.Error == error && restored.Revisions[^1].Error == error &&
                NoWait(restored) && restored.Proposal is null && restored.FinalDecision is null,
                "safe output guidance lost on failure or restart");
            Check(handler.Budgets.SequenceEqual(moderator ? new[] { 768, 1280 } : new[] { 768 }) &&
                !File.ReadAllText(path).Contains("secret-"), "POST retried or private model data persisted");
            var failure = restored.FailedTurn ?? throw new Exception("no recovery checkpoint");
            var speaker = config.Members[moderator ? 1 : 0];
            Check(failure == state.FailedTurn && failure.MemberId == speaker.Id && failure.MemberName == speaker.Name &&
                failure.IsModerator == moderator && failure.Round == 1 && failure.RequestedMaxTokens == budget &&
                failure.Kind == (moderator ? RoomTurnFailureKind.EmptyFinalContent : RoomTurnFailureKind.TokenLimit) &&
                restored.Error!.Contains(speaker.Name) && restored.OriginSessionId == session, "wrong speaker or failure");
            Throws<InvalidOperationException>(() => service.Approve(A));
            var retry = new OutputHandler(null);
            using var next = new RoomOpenAiProvider("http://127.0.0.1:1234/v1", "secret-key", retry);
            await service.ResumeFailedTurnAsync(A, restored.Revision, failure.Id, next);
            service = new RoomService(path);
            var ready = service.Snapshot(A);
            Check(retry.Models.SequenceEqual(moderator ? new[] { "local-moderator" } : new[] { "local-a", "local-moderator" }) &&
                retry.HistorySizes.SequenceEqual(moderator ? new[] { 1 } : new[] { 0, 1 }) &&
                ready is { Phase: RoomPhase.AwaitingUser, FailedTurn: null, Error: null, FinalDecision: null } &&
                ready.Revision == restored.Revision && ready.Messages.Take(restored.Messages.Length).SequenceEqual(restored.Messages) &&
                ready.Revisions[^1].LastFailure == failure, "recovery skipped approval, repeated work or changed history");
            service.Approve(A, ready.Revision, ready.Messages[^1].Id);
            Check(new RoomService(path).SessionHistory(A, session)[^1].LastFailure == failure, "lost failure after approval");
        }

        var untrusted = new Stub(_ => throw new InvalidOperationException("secret-raw-body"));
        await service.StartAsync(A, "ordinary failure", untrusted);
        var failed = new RoomService(path).Snapshot(A);
        Check(untrusted.Calls.Count == 1 && failed.Phase == RoomPhase.Failed &&
            failed.Error is not null && failed.FailedTurn is null && !failed.CanContinue &&
            !File.ReadAllText(path).Contains("secret-"),
            "untrusted exception was retried or persisted");
    }

    private sealed class OutputHandler(bool? moderator) : HttpMessageHandler
    {
        public List<int> Budgets { get; } = [];
        public List<string> Models { get; } = [];
        public List<int> HistorySizes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.Method == HttpMethod.Post, "unexpected HTTP method");
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Budgets.Add(body.RootElement.GetProperty("max_tokens").GetInt32());
            Models.Add(body.RootElement.GetProperty("model").GetString()!);
            using var input = System.Text.Json.JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            HistorySizes.Add(input.RootElement.GetProperty("history").GetArrayLength());
            Check(!input.RootElement.GetRawText().Contains("secret-"), "private output included on retry");
            var response = moderator == false
                ? """{"choices":[{"finish_reason":"length","message":{"content":"secret-partial","reasoning_content":"secret-reasoning"}}]}"""
                : moderator is null || Budgets.Count == 1
                    ? """{"choices":[{"finish_reason":"stop","message":{"content":"public member"}}]}"""
                    : """{"choices":[{"finish_reason":"stop","message":{"content":null,"reasoning_content":"secret-reasoning"}}]}""";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(response, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task TurnRecovery(string path)
    {
        var service = new RoomService(path);
        var session = Guid.NewGuid();
        var config = service.EnsureRoom(A).Config;
        var members = config.Members.Select((m, i) => m with { Model = $"local-{i}" }).ToArray();
        service.Configure(A, config with { Members = members, Rounds = 2 });
        var timeout = new Stub(r => r.Round == 2 && r.Speaker.Id == members[2].Id
            ? throw new TimeoutException("secret-server-state") : $"speech-{r.History.Length}");
        await service.StartAsync(A, session, "two rounds", timeout);
        service = new RoomService(path);
        var state = service.Snapshot(A);
        var failure = state.FailedTurn ?? throw new Exception("missing timeout");
        Check(timeout.Calls.Count == 4 && state.Messages.Length == 4 && state.CanContinue && NoWait(state) &&
            failure is { Kind: RoomTurnFailureKind.Timeout, Round: 2, IsModerator: false, RequestedMaxTokens: null } &&
            failure.MemberId == members[2].Id && !File.ReadAllText(path).Contains("secret-") &&
            service.SessionMessages(A, session).Length == 1, "timeout replay or invalid projection");

        var forged = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var room = forged["Rooms"]![0]!;
        Check(!room["CanContinue"]!.GetValue<bool>() &&
            room["PendingFailureId"]!.GetValue<Guid>() == failure.Id, "incompatible v2 checkpoint");
        room["PendingFailureId"] = Guid.NewGuid().ToString();
        File.WriteAllText(path + ".stale", forged.ToJsonString());
        Throws<IOException>(() => new RoomService(path + ".stale"));
        room["PendingFailureId"] = failure.Id.ToString();
        room["Revisions"]![0]!["LastFailure"]!["MemberId"] = members[0].Id.ToString();
        File.WriteAllText(path + ".forged", forged.ToJsonString());
        Throws<IOException>(() => new RoomService(path + ".forged"));

        service.Configure(A, state.Config);
        var empty = new Stub(_ => " ");
        await service.ResumeFailedTurnAsync(A, 1, failure.Id, empty);
        service = new RoomService(path);
        var retry = service.Snapshot(A).FailedTurn ?? throw new Exception("missing empty reply");
        Check(empty.Calls.Count == 1 && empty.Calls[0].Speaker == members[2] &&
            retry.Id != failure.Id && retry.Kind == RoomTurnFailureKind.EmptyFinalContent &&
            service.Snapshot(A).Messages.SequenceEqual(state.Messages), "duplicate work or stale failure ID");
        var next = new Stub();
        Throws<InvalidOperationException>(() => service.ResumeFailedTurnAsync(A, 1, failure.Id, next));
        Throws<InvalidOperationException>(() => service.ResumeFailedTurnAsync(A, 0, retry.Id, next));
        await service.ResumeAsync(A, 1, next);
        var ready = new RoomService(path).Snapshot(A);
        Check(next.Calls.Count == 2 && next.Calls[0].Speaker == members[2] && next.Calls[0].Round == 2 &&
            next.Calls[0].History.SequenceEqual(state.Messages.Skip(1)) && next.Calls[1].IsModerator &&
            next.Calls[1].History.Length == 4 && ready.Messages.Length == 6 && ready.Revision == 1 &&
            ready.Phase == RoomPhase.AwaitingUser && ready.Revisions.Single().LastFailure == retry &&
            ready.OriginSessionId == session, "did not resume at the failed turn");
    }

    private static async Task RecoveryActions(string path)
    {
        var service = new RoomService(path);
        var session = Guid.NewGuid();
        var timeout = new Stub(r => r.IsModerator ? throw new TimeoutException() : "first");
        await service.StartAsync(A, session, "restart", timeout);
        var failed = service.Snapshot(A).FailedTurn!;
        service.Cancel(A, 1);
        service = new RoomService(path);
        Check(service.Snapshot(A) is { Phase: RoomPhase.Cancelled, CanContinue: false, FailedTurn: null } &&
            service.SessionHistory(A, session).Single().LastFailure == failed, "cancel lost failure audit");
        Throws<InvalidOperationException>(() => service.ResumeFailedTurnAsync(A, 1, failed.Id, timeout));
        await service.StartAsync(A, session, "restart", timeout);
        Check(timeout.Calls.Count == 6, "new goal reused cancelled work");
        var second = service.Snapshot(A).FailedTurn!;
        await service.ReviseAsync(A, 2, "revised", timeout);
        var revised = service.Snapshot(A);
        Check(revised.Revision == 3 && revised.Goal == "revised" && revised.OriginSessionId == session &&
            revised.Revisions[1].Phase == RoomPhase.Failed && revised.Revisions[1].LastFailure == second &&
            timeout.Calls[6].History.Length == 0, "revised goal inherited failed work");
        Throws<InvalidOperationException>(() => service.Cancel(A, 2));
        Throws<InvalidOperationException>(() => service.ResumeFailedTurnAsync(A, 2, second.Id, timeout));

        var blocked = new Blocker(_ => true);
        var current = revised.FailedTurn!;
        var running = service.ResumeFailedTurnAsync(A, 3, current.Id, blocked);
        await blocked.Entered.Task;
        Throws<InvalidOperationException>(() => service.ResumeFailedTurnAsync(A, 3, current.Id, timeout));
        service.Override(A, 3, null, "user choice");
        await running;
        var other = new Stub();
        var queued = service.StartAsync(B, Guid.NewGuid(), "other project", other);
        Check(blocked.Token.IsCancellationRequested && other.Calls.Count == 0, "overlapping inference");
        blocked.Release.SetException(new TimeoutException("secret-late"));
        await queued;
        var final = new RoomService(path).Snapshot(A);
        Check(final is { Phase: RoomPhase.Completed, FinalDecision: "user choice", Error: null, FailedTurn: null } &&
            final.Revisions[^1].LastFailure == current && !File.ReadAllText(path).Contains("secret-"),
            "late failure replaced user decision");

        await service.StartAsync(A, session, "new config", timeout);
        var before = service.Snapshot(A);
        service.Configure(A, before.Config with { Rounds = 2 });
        service = new RoomService(path);
        Throws<InvalidOperationException>(() => service.ResumeFailedTurnAsync(A, 4, before.FailedTurn!.Id, timeout));
        var fresh = new Stub();
        await service.ResumeAsync(A, 4, fresh);
        Check(fresh.Calls.Count == 5 && fresh.Calls[0].History.Length == 0 &&
            service.Snapshot(A).Revision == 5, "changed team reused a checkpoint");
    }

    private static async Task OfflineDemo(string path)
    {
        var service = new RoomService(path);
        await service.StartAsync(A, "오프라인 검증", new RoomDemoProvider());
        var state = service.Snapshot(A);
        Check(state.Phase == RoomPhase.AwaitingUser && state.Proposal?.Contains("데모") == true,
            "offline simulation");
        service.Approve(A);
        Check(service.Snapshot(A).FinalDecision == state.Proposal, "demo approval");
    }

    private static RoomMember Member(string name) => new(Guid.NewGuid(), name, "same-model", "검토");
    private static RoomConfig Config(RoomDecisionMode mode = RoomDecisionMode.UserApproval)
    {
        RoomMember[] members = [Member("a"), Member("moderator"), Member("b"), Member("c")];
        return new(members, members[1].Id, mode, 2);
    }

    private static bool NoWait(RoomState state) => state.WaitingForMemberId is null && state.WaitingSince is null;
    private static void Check(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }

    private static void Throws<T>(Action test) where T : Exception
    {
        try { test(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private sealed class Stub(Func<RoomTurnRequest, string>? reply = null) : IChatRoomProvider
    {
        public string Name => "fake";
        public List<RoomTurnRequest> Calls { get; } = new();
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add(request);
            return Task.FromResult(reply?.Invoke(request) ?? $"turn-{Calls.Count - 1}");
        }
    }

    private sealed class Blocker(Func<RoomTurnRequest, bool> block) : IChatRoomProvider, IRoomWorkloadRoute
    {
        public string Name => "ignores cancellation";
        public string? ResolveWorkloadModel(RoomTurnRequest request) => "managed:fixture";
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
        {
            if (!block(request)) return Task.FromResult("public speech");
            Token = ct;
            Entered.TrySetResult();
            return Release.Task;
        }
    }
}
