using System.Diagnostics;
using Flux.Core.Connections;

namespace Flux.Core.Rooms;

public sealed partial class RoomService
{
    public const int MaxParticipants = 9; // Eight role workers plus one moderator.
    internal const int MaxMemberTurns = (MaxParticipants - 1) * 2;
    internal const int MaxGoal = 32_000;
    internal const int MaxSpeech = 4_000;
    internal const int MaxProposal = 6_000;
    internal const int MaxDecision = 16_000;
    private readonly object _sync = new();
    // Shared by every project in this service, including revisions draining after cancellation.
    private readonly SemaphoreSlim _model;
    private readonly RoomStore _store;
    private readonly Dictionary<Guid, RoomState> _rooms;
    private readonly Dictionary<Guid, Run> _active = new();
    private readonly Dictionary<string,(int Active,int Queued)> _workload = new(StringComparer.Ordinal);
    private sealed record Run(Guid ProjectId, int Revision, CancellationTokenSource Source);
    internal sealed record Turn(RoomMember Speaker, int Round, bool IsModerator,Guid? FollowupQuestionId=null);
    private sealed class EmptyReplyException : Exception { }
    private sealed class UnresolvedDependencyException : Exception { }
    private sealed class InvalidDirectedMetadataException : Exception { }

    public event Action? Changed;

    private static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "rooms.json");

    /// <summary>Offline only. Returns the preserved damaged file path, or null if it was missing.</summary>
    public static string? RestoreBackup(string? storagePath = null) => RoomStore.RestoreBackup(storagePath ?? DefaultPath);

    public RoomService(string? storagePath = null, RoomDispatchGate? dispatchGate=null)
    {
        _model = (dispatchGate??new RoomDispatchGate()).Semaphore;
        _store = new RoomStore(storagePath ?? DefaultPath);
        _rooms = _store.Load();
        var interrupted = _rooms.Values.Where(r => r.Phase == RoomPhase.WaitingForModel).ToArray();
        foreach (var room in interrupted)
            _rooms[room.ProjectId] = TrackCurrentRevision(Stop(room, RoomPhase.Interrupted, "앱이 종료되어 토론이 중단되었습니다. 다시 시작하세요.") with { CanContinue = true });
        if (interrupted.Length > 0) _store.Save(_rooms.Values);
    }

    public RoomState EnsureRoom(Guid projectId)
    {
        RoomState created;
        lock (_sync)
        {
            if (_rooms.TryGetValue(projectId, out var room)) return Copy(room);
            created = NewRoom(projectId);
            Commit(created);
        }
        Notify();
        return Copy(created);
    }

    public RoomState EnsureProjectRoom(Guid projectId)
    {
        if(projectId==Guid.Empty)throw new ArgumentException("Project required.");
        RoomState created;
        lock(_sync)
        {
            if(_rooms.TryGetValue(projectId,out var existing))
            {
                if(!existing.Config.AutoRoster)throw new InvalidOperationException("Not a project roster room.");
                return Copy(existing);
            }
            created=new(projectId,new RoomConfig([],Guid.Empty,RoomDecisionMode.UserApproval,1){AutoRoster=true},
                RoomPhase.Idle,0,"",[],null,null,null,null,null);
            Commit(created);
        }
        Notify();
        return Copy(created);
    }

    public RoomState Snapshot(Guid projectId)
    {
        lock (_sync) return Copy(Get(projectId));
    }

    // These snapshots intentionally omit all transcripts, prompts, tokens, and project names.
    public IReadOnlyDictionary<Guid, RoomConfig> ModelConfigurations()
    {
        lock (_sync) return _rooms.ToDictionary(p => p.Key,
            p => p.Value.Config with { Members = p.Value.Config.Members.ToArray() });
    }

    public RoomWorkload[] Workload()
    {
        lock (_sync) return _workload.Select(p => new RoomWorkload(p.Key, p.Value.Active, p.Value.Queued)).ToArray();
    }

    private void TrackWorkload(string? model, int active, int queued)
    {
        if (model == null) return;
        lock (_sync)
        {
            var old = _workload.GetValueOrDefault(model);
            var next = (old.Active + active, old.Queued + queued);
            if (next == (0,0)) _workload.Remove(model);
            else _workload[model] = next;
        }
    }

    /// <summary>Only revisions explicitly bound to this project/session; no legacy origin guessing.</summary>
    public RoomRevisionInfo[] SessionHistory(Guid projectId, Guid sessionId)
    {
        if (sessionId == Guid.Empty) return [];
        lock (_sync)
            return _rooms.TryGetValue(projectId, out var room)
                ? room.Revisions.Where(r => r.OriginSessionId == sessionId).ToArray() : [];
    }

    /// <summary>
    /// Stable chronological projection. Every revision contributes its submitted goal;
    /// only a completed revision contributes its latest authoritative decision.
    /// Superseded/cancelled/failed/interrupted/pending revisions do not fabricate an answer.
    /// </summary>
    public Flux.Core.MessageInfo[] SessionMessages(Guid projectId, Guid sessionId)
    {
        if (sessionId == Guid.Empty) return [];
        lock (_sync)
        {
            if (!_rooms.TryGetValue(projectId, out var room)) return [];
            // The store verifies chronological groups, one goal and the last authoritative decision.
            var result = new List<Flux.Core.MessageInfo>();
            foreach (var message in room.Messages)
            {
                if (message.Kind is not (RoomMessageKind.User or RoomMessageKind.Decision)) continue;
                var revision = room.Revisions[message.Revision - 1];
                if (revision.OriginSessionId != sessionId) continue;
                if (message.Id == revision.GoalMessageId || message.Id == revision.DecisionMessageId)
                    result.Add(new(message.Id, message.Kind == RoomMessageKind.User ? "user" : "assistant",
                        message.Content, message.CreatedAt));
            }
            return result.ToArray();
        }
    }

    public void Configure(Guid projectId, RoomConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(config.Members);
        config = config with { Members = config.Members.ToArray() };
        ValidateConfig(config);
        for (var i = 0; i < config.Members.Length; i++)
        {
            var m = config.Members[i];
            config.Members[i] = m with
            {
                Name = m.Name.Trim(), Model = m.Model.Trim(), Role = m.Role.Trim()
            };
        }
        lock (_sync)
        {
            var room = Get(projectId);
            if(room.Config.AutoRoster!=config.AutoRoster)throw new InvalidOperationException("Room type cannot be changed.");
            if (Busy(room)) throw new InvalidOperationException("현재 토론을 중지하거나 결정을 마친 뒤 설정을 변경하세요.");
            if (room.Config.ModeratorId == config.ModeratorId && room.Config.Rounds == config.Rounds &&
                room.Config.DecisionMode == config.DecisionMode && room.Config.DirectedDialogue == config.DirectedDialogue &&
                room.Config.DependencyFollowup==config.DependencyFollowup &&
                room.Config.Members.SequenceEqual(config.Members)) return;
            Commit(room with { Config = config, CanContinue = false });
        }
        Notify();
    }

    // Legacy project-wide calls remain supported; origin-less room goals are deliberately
    // not written to any session history.
    public Task StartAsync(Guid projectId, string goal, IChatRoomProvider provider, CancellationToken ct = default)
        => Launch(projectId, null, goal, provider, false, null, ct);

    public Task StartAsync(Guid projectId, Guid? sessionId, string goal, IChatRoomProvider provider, CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty) throw new ArgumentException("세션 ID가 올바르지 않습니다.", nameof(sessionId));
        return Launch(projectId, sessionId, goal, provider, false, null, ct);
    }

    public Task ReviseAsync(Guid projectId, string userDirection, IChatRoomProvider provider, CancellationToken ct = default)
        => Launch(projectId, null, userDirection, provider, true, null, ct);

    public Task ReviseAsync(Guid projectId, int expectedRevision, string userDirection, IChatRoomProvider provider, CancellationToken ct = default)
        => Launch(projectId, null, userDirection, provider, true, expectedRevision, ct);

    /// <summary>Explicit retry. Unchanged checkpoints reuse committed turns. Other retries start a fresh revision.</summary>
    public Task ResumeAsync(Guid projectId, int expectedRevision, IChatRoomProvider provider, CancellationToken ct = default)
        => Launch(projectId, null, "", provider, true, expectedRevision, ct, resume: true);

    /// <summary>Retry only the reviewed failure. Never fall back to restarting the goal.
    /// The caller must check the originating session and obtain provider consent again.</summary>
    public Task ResumeFailedTurnAsync(Guid projectId, int expectedRevision, Guid expectedFailureId,
        IChatRoomProvider provider, CancellationToken ct = default)
        => Launch(projectId, null, "", provider, true, expectedRevision, ct, resume: true, expectedFailureId: expectedFailureId);

    private Task Launch(Guid projectId, Guid? sessionId, string goal, IChatRoomProvider provider,
        bool revise, int? expectedRevision, CancellationToken ct, bool resume = false, Guid? expectedFailureId = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!resume) goal = Text(goal, MaxGoal, "목표");
        RoomMessage[] prefix = [];
        ct.ThrowIfCancellationRequested();
        Run run;
        Run? previous;
        Turn[] turns;
        RoomDecisionMode mode;
        bool directed;
        RoomConfig executionConfig;
        IReadOnlyList<RoomContextPair> sessionContext;
        lock (_sync)
        {
            var room = _rooms.TryGetValue(projectId, out var existing) ? existing : NewRoom(projectId);
            CheckRevision(room, expectedRevision);
            ct.ThrowIfCancellationRequested();
            if (resume)
            {
                if (expectedFailureId.HasValue && room.FailedTurn?.Id != expectedFailureId)
                    throw new InvalidOperationException("실패한 차례가 변경되었습니다. 현재 토론 상태를 확인하세요.");
                if (room.Phase is not (RoomPhase.Interrupted or RoomPhase.Failed or RoomPhase.Cancelled))
                    throw new InvalidOperationException("중단되었거나 실패한 토론만 재개할 수 있습니다.");
                goal = room.Goal;
            }
            else if (revise && expectedRevision.HasValue && !Busy(room) && room.FailedTurn is null)
                throw new InvalidOperationException("토론이 종료되었습니다. 최신 상태를 확인하세요.");
            if (revise && room.Phase == RoomPhase.Idle)
                throw new InvalidOperationException("수정할 목표가 없습니다.");
            if (!revise && Busy(room))
                throw new InvalidOperationException("토론이 진행 중입니다. 목표 수정 또는 중지를 사용하세요.");

            if(room.Config.AutoRoster && (room.Config.Members.Length<2 || room.Config.Members.Any(m=>m.Model=="unconfigured")))
                throw new InvalidOperationException("협업할 세션과 모델을 먼저 지정하세요.");
            if(room.Config.AutoRoster && sessionId.HasValue)
                throw new InvalidOperationException("Independent project room does not use a personal session origin.");
            executionConfig=room.Config;
            turns = Schedule(room.Config).ToArray();
            mode = room.Config.DecisionMode;
            directed = room.Config.DirectedDialogue;
            var continuing = resume && room.CanContinue;
            var revision = continuing ? room.Revision : checked(room.Revision + 1);
            var origin = revise ? room.OriginSessionId : sessionId;
            sessionContext = CompletedContext(room, origin);
            if (continuing)
            {
                // The stored checkpoint includes the user goal and only committed speeches.
                int start = room.Messages.Length;
                while (start > 0 && room.Messages[start - 1].Kind == RoomMessageKind.Member) start--;
                prefix = room.Messages[start..];
                if (start == 0 || room.Messages[start - 1].Id != room.Revisions[^1].GoalMessageId ||
                    room.Revisions[^1].DependencyFollowup!=executionConfig.DependencyFollowup ||
                    (!executionConfig.DependencyFollowup && (prefix.Length >= turns.Length ||
                    prefix.Where((m, i) => m.MemberId != turns[i].Speaker.Id).Any())))
                    throw new InvalidOperationException("저장된 발언 순서가 달라 재개할 수 없습니다. 새 목표로 시작하세요.");
            }
            else
            {
                var goalMessage = Message(revision, "사용자", RoomMessageKind.User, goal);
                var index = new RoomRevisionInfo(revision, origin, RoomPhase.WaitingForModel,
                    goalMessage.Id, null, null, goalMessage.CreatedAt){DependencyFollowup=executionConfig.DependencyFollowup};
                RoomRevisionInfo[] revisions = [.. room.Revisions, index];
                if (revise && Busy(room))
                    revisions[^2] = revisions[^2] with { Phase = RoomPhase.Cancelled, DecisionMessageId = null,
                        Error = $"새 목표 REV {revision:00}로 대체되었습니다.", UpdatedAt = goalMessage.CreatedAt };
                room = room with { Revision = revision, Goal = goal, Messages = [.. room.Messages, goalMessage],
                    Revisions = revisions };
            }
            var firstStep=executionConfig.DependencyFollowup?RoomDependencyPlanner.Next(executionConfig,prefix):null;
            if(firstStep is {Block:not RoomDependencyBlock.None})
                throw new InvalidOperationException("필수 질문을 해결할 수 없습니다. 새 목표를 검토하세요.");
            var firstMember=firstStep?.MemberId??turns[prefix.Length].Speaker.Id;
            run = new Run(projectId, revision, CancellationTokenSource.CreateLinkedTokenSource(ct));
            try
            {
                Commit(room with
                {
                    Phase = RoomPhase.WaitingForModel, CanContinue = false,
                    WaitingForMemberId = firstMember, WaitingForQuestionId=firstStep?.FollowupQuestionId, WaitingSince = DateTimeOffset.UtcNow,
                    Proposal = null, FinalDecision = null, Error = null
                });
            }
            catch
            {
                run.Source.Dispose();
                throw;
            }
            _active.TryGetValue(projectId, out previous);
            _active[projectId] = run;
        }
        CancelSource(previous);
        Notify();
        return Task.Run(() => DiscussAsync(run, provider, goal, mode, turns, prefix, sessionContext, directed,executionConfig));
    }

    public void Cancel(Guid projectId) => CancelCore(projectId, null);
    public void Cancel(Guid projectId, int expectedRevision) => CancelCore(projectId, expectedRevision);
    private void CancelCore(Guid projectId, int? expectedRevision)
    {
        Run? previous = null;
        bool changed = false;
        try
        {
            lock (_sync)
            {
                var room = Get(projectId);
                CheckRevision(room, expectedRevision);
                if (!Busy(room) && room.FailedTurn is null) return;
                // A disk failure must never turn a user stop into permission to keep running.
                var stopped = Stop(room, RoomPhase.Cancelled, null);
                _active.Remove(projectId, out previous);
                changed = true;
                try { Commit(stopped); }
                catch
                {
                    _rooms[projectId] = TrackCurrentRevision(stopped with { Error = "취소 상태를 저장하지 못했습니다." });
                    throw;
                }
            }
        }
        finally
        {
            CancelSource(previous);
            if (changed) Notify();
        }
    }

    public void Approve(Guid projectId) => ApproveCore(projectId, null, null);
    public void Approve(Guid projectId, int expectedRevision, Guid proposalMessageId)
    {
        if (proposalMessageId == Guid.Empty) throw new ArgumentException("중재안 ID가 필요합니다.", nameof(proposalMessageId));
        ApproveCore(projectId, expectedRevision, proposalMessageId);
    }
    private void ApproveCore(Guid projectId, int? expectedRevision, Guid? proposalMessageId)
    {
        lock (_sync)
        {
            var room = Get(projectId);
            CheckRevision(room, expectedRevision);
            if (room.Phase != RoomPhase.AwaitingUser || room.Proposal is null)
                throw new InvalidOperationException("승인 대기 중인 중재안이 없습니다.");
            if (proposalMessageId.HasValue && room.Messages.LastOrDefault(m =>
                m.Revision == room.Revision && m.Kind == RoomMessageKind.ModeratorProposal)?.Id != proposalMessageId)
                throw new InvalidOperationException("다른 중재안입니다. 현재 제안을 다시 확인하세요.");
            Commit(Decide(room, room.Proposal, "사용자"));
        }
        Notify();
    }

    public void Override(Guid projectId, string decision) => OverrideCore(projectId, null, false, null, decision);
    public void Override(Guid projectId, int expectedRevision, string decision)
        => OverrideCore(projectId, expectedRevision, false, null, decision);
    public void Override(Guid projectId, int expectedRevision, Guid? expectedDecisionMessageId, string decision)
        => OverrideCore(projectId, expectedRevision, true, expectedDecisionMessageId, decision);
    private void OverrideCore(Guid projectId, int? expectedRevision, bool checkDecision, Guid? expectedDecisionMessageId, string decision)
    {
        decision = Text(decision, MaxDecision, "최종 결정");
        Run? previous;
        lock (_sync)
        {
            var room = Get(projectId);
            CheckRevision(room, expectedRevision);
            if (room.Phase == RoomPhase.Idle) throw new InvalidOperationException("먼저 목표를 입력하세요.");
            if (checkDecision && room.Revisions.LastOrDefault(r => r.Revision == room.Revision)?.DecisionMessageId != expectedDecisionMessageId)
                throw new InvalidOperationException("최종 결정이 변경되었습니다. 다시 확인하세요.");
            Commit(Decide(room, decision, "사용자"));
            _active.Remove(projectId, out previous);
        }
        CancelSource(previous);
        Notify();
    }

    internal static IEnumerable<Turn> Schedule(RoomConfig config)
    {
        for (var round = 1; round <= config.Rounds; round++)
            foreach (var member in config.Members)
                if (member.Id != config.ModeratorId) yield return new Turn(member, round, false);
        yield return new Turn(config.Members.Single(m => m.Id == config.ModeratorId), config.Rounds, true);
    }

    private static IReadOnlyList<RoomContextPair> CompletedContext(RoomState room, Guid? origin)
    {
        if (origin is null) return Array.Empty<RoomContextPair>();
        var pairs = new List<RoomContextPair>(2);
        RoomMessage? decision = null;
        for (int i = room.Messages.Length - 1; i >= 0 && pairs.Count < 2; i--)
        {
            var message = room.Messages[i];
            var record = room.Revisions[message.Revision - 1];
            if (record.OriginSessionId != origin || record.Phase != RoomPhase.Completed) continue;
            if (record.DecisionMessageId == message.Id) decision = message;
            if (record.GoalMessageId != message.Id || decision is null || decision.Revision != message.Revision) continue;
            pairs.Add(new(message.Revision, RoomTurnContext.Clip(message.Content, 240),
                RoomTurnContext.Clip(decision.Content, 360)));
            decision = null;
        }
        pairs.Reverse();
        return pairs.AsReadOnly();
    }

    private static RoomMessage Excerpt(RoomMessage message) => message.Content.Length <= 1500
        ? message : message with { Content = RoomTurnContext.Clip(message.Content, 1500) };

    private async Task DiscussAsync(Run run, IChatRoomProvider provider, string goal,
        RoomDecisionMode mode, Turn[] turns, RoomMessage[] prefix, IReadOnlyList<RoomContextPair> sessionContext,
        bool directed,RoomConfig executionConfig)
    {
        var ct = run.Source.Token;
        // At most sixteen base and eight opt-in serial dependency speeches. Never duplicate the goal or forward past revisions.
        var history = new List<RoomMessage>(turns.Length - 1);
        Turn? requesting = null;
        bool extendedTeam=turns.Select(t=>t.Speaker.Id).Distinct().Count()>4;
        try
        {
            foreach (var message in prefix) history.Add(Excerpt(message));
            // Older checkpoints could advance past a rejected reply before a later turn failed.
            if (directed && history.Any(m => m.DirectedRejected)) throw new InvalidDirectedMetadataException();
            for (var index = prefix.Length; executionConfig.DependencyFollowup || index < turns.Length; index++)
            {
                var step=executionConfig.DependencyFollowup?RoomDependencyPlanner.Next(executionConfig,history):null;
                if(step is {Block:not RoomDependencyBlock.None})throw new InvalidOperationException("Invalid dependency checkpoint.");
                var turn=step==null?turns[index]:new Turn(executionConfig.Members.Single(m=>m.Id==step.MemberId),
                    step.Round,step.IsModerator,step.FollowupQuestionId);
                bool terminal=false;
                if (directed && turn.IsModerator && RoomDirectedDialogue.Pending(history).Any(q => q.Required))
                    throw new UnresolvedDependencyException();
                var remaining=executionConfig.DependencyFollowup
                    ? (turn.FollowupQuestionId.HasValue ? new HashSet<Guid>() : RoomDependencyPlanner.PotentialTargets(executionConfig,history))
                    : turns.Skip(index+1).Where(t=>!t.IsModerator).Select(t=>t.Speaker.Id).ToHashSet();
                var dialogue=directed?RoomDirectedDialogue.Context(turn.Speaker,turns.Where(t=>!t.IsModerator).Select(t=>t.Speaker),remaining,history):null;
                if(turn.FollowupQuestionId is Guid qid && dialogue!=null)
                    dialogue=dialogue with {Inbox=dialogue.Inbox.Where(q=>q.QuestionMessageId==qid).ToArray()};
                var request = new RoomTurnRequest(goal, turn.Speaker, history.ToArray(),
                    turn.IsModerator, turn.Round, mode) { SessionContext = sessionContext,
                    ExtendedTeam = extendedTeam, DependencyFollowup=executionConfig.DependencyFollowup,FollowupQuestionId=turn.FollowupQuestionId,
                    SamplingSeed = turn.Speaker.SamplingSeed, Dialogue=dialogue };
                if (directed)
                    request = request with { ReplyHandles=RoomDirectedDialogue.CreateReplyHandles(request,run.ProjectId,run.Revision) };
                requesting = turn;
                var response = await RequestAsync(run, provider, request, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(response)) throw new EmptyReplyException();
                var content = Text(response, turn.IsModerator ? MaxProposal : MaxSpeech, "모델 응답");
                requesting = null; // Never attribute a persistence error to the speaker.
                var message = Message(run.Revision, turn.Speaker.Name,
                    turn.IsModerator ? RoomMessageKind.ModeratorProposal : RoomMessageKind.Member,
                    content, turn.Speaker.Id) with { SenderRoleTag = turn.Speaker.BoundSessionId.HasValue ? turn.Speaker.Name : null,
                    FollowupQuestionId=turn.FollowupQuestionId,
                    RequestedSamplingSeed = request.SamplingSeed,
                    SeedDisposition = request.SamplingSeed.HasValue && provider is IRoomSamplingSeedSupport support
                        ? support.GetSamplingSeedDisposition(request) : RoomSamplingSeedDisposition.Unconfirmed };
                if (directed) message = RoomDirectedDialogue.Parse(message, request, run.ProjectId);

                lock (_sync)
                {
                    if (!Current(run)) return;
                    ct.ThrowIfCancellationRequested();
                    var room = Get(run.ProjectId);
                    var updated = room with { Messages = [.. room.Messages, message] };
                    if (turn.IsModerator)
                    {
                        updated = updated with
                        {
                            Phase = RoomPhase.AwaitingUser, WaitingForMemberId = null, WaitingForQuestionId=null, WaitingSince = null,
                            Proposal = content
                        };
                        if (mode == RoomDecisionMode.ModeratorAutonomy)
                            updated = Decide(updated, content, turn.Speaker.Name, turn.Speaker.Id);
                        Commit(updated);
                        _active.Remove(run.ProjectId);terminal=true;
                    }
                    else
                    {
                        history.Add(Excerpt(message));
                        var next=executionConfig.DependencyFollowup?RoomDependencyPlanner.Next(executionConfig,history):null;
                        // Rejected metadata permanently prevents a proposal in this revision.
                        // Commit the public speech and stop together, before scheduling any further inference.
                        var block = next?.Block ?? RoomDependencyBlock.None;
                        if (next is null && message.DirectedRejected)
                            block = RoomDirectedDialogue.Pending(history).Any(q => q.Required)
                                ? RoomDependencyBlock.UnansweredRequired : RoomDependencyBlock.InvalidMetadata;
                        if (block != RoomDependencyBlock.None)
                        {
                            string error=block switch
                            {
                                RoomDependencyBlock.BudgetExhausted=>"필수 역할 질문 추가 발언 한도에 도달했습니다. 자동 결정을 중지했습니다.",
                                RoomDependencyBlock.InvalidMetadata=>SafeDetail(new InvalidDirectedMetadataException()),
                                _=>SafeDetail(new UnresolvedDependencyException())
                            };
                            Commit(Stop(updated,RoomPhase.Failed,error));
                            _active.Remove(run.ProjectId);terminal=true;
                        }
                        else Commit(updated with
                        {
                            WaitingForMemberId = next?.MemberId??turns[index + 1].Speaker.Id,
                            WaitingForQuestionId=next?.FollowupQuestionId,
                            WaitingSince = DateTimeOffset.UtcNow
                        });
                    }
                }
                Notify();
                if(terminal)break;
            }
        }
        catch (Exception ex)
        {
            bool changed = false;
            try
            {
                lock (_sync)
                {
                    if (!Current(run)) return;
                    var room = Get(run.ProjectId);
                    var cancelled = ct.IsCancellationRequested;
                    var failure = cancelled || requesting is null ? null : DescribeFailure(requesting, ex);
                    var stopped = cancelled
                        ? Stop(room, RoomPhase.Cancelled, null)
                        : Stop(room, RoomPhase.Failed, ErrorMessage(ex, failure)) with
                        {
                            CanContinue = failure is { Kind: not RoomTurnFailureKind.Other }
                        };
                    _active.Remove(run.ProjectId);
                    changed = true;
                    try { Commit(stopped, failure); }
                    catch
                    {
                        // Storage failure must not leave the UI waiting for a dead run.
                        _rooms[run.ProjectId] = TrackCurrentRevision(Stop(room, RoomPhase.Failed, "협업방 상태를 저장하지 못했습니다."));
                        throw;
                    }
                }
            }
            finally { if (changed) Notify(); }
        }
        finally { run.Source.Dispose(); }
    }

    private async Task<string> RequestAsync(Run run, IChatRoomProvider provider, RoomTurnRequest request,
        CancellationToken ct)
    {
        var model = (provider as IRoomWorkloadRoute)?.ResolveWorkloadModel(request);
        if (model is { Length: > 512 }) model = null;
        TrackWorkload(model, 0, 1);
        try { await _model.WaitAsync(ct).ConfigureAwait(false); }
        catch { TrackWorkload(model, 0, -1); throw; }
        TrackWorkload(model, 1, -1);
        Task<string>? pending = null;
        try
        {
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (!Current(run)) throw new OperationCanceledException();
            }
            pending = provider.RespondAsync(request, ct);
            return await pending.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // Let the cancelled caller return immediately, but keep the single inference
            // slot occupied until the actual provider task finishes, even if it ignores ct.
            if (pending is null || pending.IsCompleted)
            {
                TrackWorkload(model, -1, 0);
                _model.Release();
                // Observe already-faulted tasks even when the caller was cancelled.
                if (pending?.IsFaulted == true) _ = pending.Exception;
            }
            else _ = ReleaseAfterAsync(pending, model);
        }
    }

    private async Task ReleaseAfterAsync(Task<string> pending, string? model)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) { /* Already handled by the caller, or a superseded turn. */ }
        finally { TrackWorkload(model, -1, 0); _model.Release(); }
    }

    private static RoomTurnFailure DescribeFailure(Turn turn, Exception error)
    {
        var kind = error switch
        {
            ModelOutputException { Reason: ModelOutputFailure.TokenLimit } => RoomTurnFailureKind.TokenLimit,
            ModelOutputException { Reason: ModelOutputFailure.EmptyFinalContent } or EmptyReplyException
                => RoomTurnFailureKind.EmptyFinalContent,
            TimeoutException => RoomTurnFailureKind.Timeout,
            _ => RoomTurnFailureKind.Other
        };
        return new(Guid.NewGuid(), turn.Speaker.Id, turn.Speaker.Name, turn.Round, turn.IsModerator,
            kind, (error as ModelOutputException)?.RequestedMaxTokens, DateTimeOffset.UtcNow){FollowupQuestionId=turn.FollowupQuestionId};
    }

    // Do not persist arbitrary exception text from a provider or HTTP handler.
    private static string ErrorMessage(Exception error, RoomTurnFailure? failure)
    {
        var detail = SafeDetail(error);
        if (failure is null) return detail;
        var role = failure.IsModerator ? "중재자" : "참여자";
        return $"{failure.Round}라운드 {role} ‘{failure.MemberName}’ 응답 실패. {detail} 자동으로 재시도하지 않습니다.";
    }

    private static string SafeDetail(Exception error) => error switch
    {
        // This sealed type builds its message only from the failure kind and requested token budget.
        ModelOutputException output => output.Message,
        EmptyReplyException => "모델이 최종 답변을 보내지 않았습니다. 모델 설정을 확인하세요.",
        UnresolvedDependencyException => "필수 역할 질문에 답변이 없거나 차단되었습니다. 자동 결정을 중지했습니다. 협업방을 확인하고 사용자가 수정하거나 직접 결정하세요.",
        InvalidDirectedMetadataException => "역할 메시지 형식을 확인할 수 없습니다. 일반 발언을 보존했고 자동 결정을 중지했습니다. 사용자가 수정하거나 직접 결정하세요.",
        TimeoutException => "모델 응답 제한 시간이 지났습니다. 다시 요청하기 전에 서버에서 이전 작업이 끝났는지 확인하세요.",
        IOException or UnauthorizedAccessException => "협업방 저장 또는 연결에 실패했습니다.",
        ArgumentException => "목표와 참여자 설정, 모델 응답 길이를 확인하세요.",
        _ => "모델 응답을 받지 못했습니다. 로컬 서버와 모델 설정을 확인하세요."
    };

    private bool Current(Run run) => _active.TryGetValue(run.ProjectId, out var active)
        && ReferenceEquals(active, run) && Get(run.ProjectId).Revision == run.Revision;

    private static bool Busy(RoomState room) =>
        room.Phase is RoomPhase.WaitingForModel or RoomPhase.AwaitingUser;

    private static RoomState Stop(RoomState room, RoomPhase phase, string? error) => room with
    {
        Phase = phase, CanContinue = false, WaitingForMemberId = null, WaitingForQuestionId=null, WaitingSince = null,
        Proposal = null, FinalDecision = null, Error = error
    };

    private static RoomState Decide(RoomState room, string content, string author, Guid? id = null) => room with
    {
        Phase = RoomPhase.Completed, CanContinue = false, WaitingForMemberId = null, WaitingForQuestionId=null, WaitingSince = null,
        FinalDecision = content, Error = null,
        Messages = [.. room.Messages, Message(room.Revision, author, RoomMessageKind.Decision, content, id) with
        { SenderRoleTag = id.HasValue && room.Config.Members.Any(m => m.Id == id && m.BoundSessionId.HasValue) ? author : null }]
    };

    private static RoomMessage Message(int revision, string author, RoomMessageKind kind, string content,
        Guid? id = null) => new(Guid.NewGuid(), revision, author, kind, content, DateTimeOffset.UtcNow, id);

    private static RoomState NewRoom(Guid projectId)
    {
        if (projectId == Guid.Empty) throw new ArgumentException("프로젝트 ID가 필요합니다.", nameof(projectId));
        RoomMember[] members =
        [
            new(Guid.NewGuid(), "중재자", "demo", "의견을 종합하여 최종안을 제시합니다."),
            new(Guid.NewGuid(), "기획자", "demo", "목표와 실행 방법을 제안합니다."),
            new(Guid.NewGuid(), "검토자", "demo", "제안의 한계와 대안을 검토합니다.")
        ];
        return new RoomState(projectId, new RoomConfig(members, members[0].Id, RoomDecisionMode.UserApproval, 1),
            RoomPhase.Idle, 0, "", [], null, null, null, null, null);
    }

    internal static void ValidateConfig(RoomConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Members is null || config.Members.Length>MaxParticipants ||
            (!config.AutoRoster && config.Members.Length<2) || config.Rounds is < 1 or > 2
            || !Enum.IsDefined(config.DecisionMode) || config.DirectedDialogue && config.Members.Length < 3)
            throw new ArgumentException("참여자 2~9명 (중재자 포함), 1~2라운드 및 결정 방식을 지정하세요.");
        if(config.DependencyFollowup&&(!config.AutoRoster||!config.DirectedDialogue||config.Members.Length<3))
            throw new ArgumentException("Dependency followup requires independent directed role collaboration.");
        if(config.AutoRoster && config.Members.Length==0)
        {
            if(config.ModeratorId!=Guid.Empty || config.DirectedDialogue)throw new ArgumentException("Empty project room cannot have a moderator.");
            return;
        }
        if(config.AutoRoster && config.Members.Any(m=>m==null || m.BoundSessionId!=m.Id))
            throw new ArgumentException("Project roster requires exact child session bindings.");
        var ids = new HashSet<Guid>();
        var seeds = new HashSet<int>();
        foreach (var m in config.Members)
        {
            if (m is null || m.Id == Guid.Empty || !ids.Add(m.Id))
                throw new ArgumentException("참여자 ID는 서로 달라야 합니다.");
            if (m.SamplingSeed is int seed && (seed < 0 || !seeds.Add(seed)))
                throw new ArgumentException("참여자 시드는 음이 아닌 서로 다른 값이어야 합니다.");
            Text(m.Name, 80, "이름");
            Text(m.Model, 256, "모델 ID");
            Text(m.Role, 512, "역할");
            if (m.Name.Any(char.IsControl) || m.Model.Any(char.IsControl))
                throw new ArgumentException("이름과 모델 ID에는 제어 문자를 사용할 수 없습니다.");
            if (m.BoundSessionId.HasValue && (m.BoundSessionId != m.Id || !SessionRoleTag.IsStored(m.Name)))
                throw new ArgumentException("세션 참여자 ID와 이름표를 확인하세요.");
        }
        if (config.Members.Any(m => m.BoundSessionId.HasValue) &&
            config.Members.Select(m => m.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != config.Members.Length)
            throw new ArgumentException("협업방 참여자 이름표는 서로 달라야 합니다.");
        if (!ids.Contains(config.ModeratorId)) throw new ArgumentException("참여자 중 한 명을 중재자로 선택하세요.");
    }

    private static string Text(string? value, int limit, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit)
            throw new ArgumentException($"{field}은(는) 1~{limit:N0}자로 입력하세요.");
        return value.Trim();
    }

    private static RoomState Copy(RoomState room) => room with
    {
        Config = room.Config with { Members = room.Config.Members.ToArray() },
        Messages = room.Messages.ToArray(),
        Revisions = room.Revisions.ToArray()
    };

    private static void CheckRevision(RoomState room, int? expectedRevision)
    {
        if (expectedRevision.HasValue && room.Revision != expectedRevision.Value)
            throw new InvalidOperationException("협업방 목표가 변경되었습니다. 현재 REV를 다시 확인하세요.");
    }

    private static RoomState TrackCurrentRevision(RoomState room, RoomTurnFailure? failure = null)
    {
        if (room.Revision == 0) return room;
        var current = room.Revisions.LastOrDefault(r => r.Revision == room.Revision)
            ?? throw new InvalidOperationException("현재 협업방 목표의 기록이 없습니다.");
        Guid? decisionId = null;
        if (room.Phase == RoomPhase.Completed)
            decisionId = room.Messages.LastOrDefault(m => m.Revision == room.Revision && m.Kind == RoomMessageKind.Decision)?.Id
                ?? throw new InvalidOperationException("최종 결정 메시지가 없습니다.");
        if (failure is null && current.Phase == room.Phase && current.DecisionMessageId == decisionId && current.Error == room.Error)
            return room;
        var updated = current with { Phase = room.Phase, DecisionMessageId = decisionId,
            Error = room.Error, UpdatedAt = DateTimeOffset.UtcNow, LastFailure = failure ?? current.LastFailure };
        var revisions = room.Revisions.ToArray();
        revisions[^1] = updated;
        return room with { Revisions = revisions };
    }

    private RoomState Get(Guid id) => _rooms.TryGetValue(id, out var room) ? room
        : throw new ArgumentException("해당 프로젝트의 협업방이 없습니다.", nameof(id));

    private void Commit(RoomState room, RoomTurnFailure? failure = null)
    {
        room = TrackCurrentRevision(room, failure);
        _store.Save(_rooms.Values.Where(r => r.ProjectId != room.ProjectId).Append(room));
        _rooms[room.ProjectId] = room;
    }

    private static void CancelSource(Run? run)
    {
        if (run is not null) _ = CancelAsync(run.Source);
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        // Mark cancellation immediately without running provider callbacks on the UI thread.
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (AggregateException ex) { Debug.WriteLine(ex.GetType()); }
    }

    private void Notify()
    {
        if (Changed is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { Debug.WriteLine(ex.GetType()); }
        }
    }
}
