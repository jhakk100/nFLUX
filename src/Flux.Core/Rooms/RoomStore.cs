using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Flux.Core.Rooms;

/// <summary>Independent of the original conversation database. Called under the room service lock.</summary>
internal sealed class RoomStore(string path)
{
    private const int Schema = 2;
    private const int DirectedSchema = 3;
    private const int SeededSchema = 4;
    private const int ExtendedTeamSchema = 5;
    private const int AutoRosterSchema=6;
    private const int DependencySchema=7;
    private readonly AtomicStateFile _file = new(path);
    private bool _legacyLoaded;
    public static string? RestoreBackup(string path) =>
        new AtomicStateFile(path).Restore(candidate => _ = new RoomStore(candidate).Load());
    private sealed record Archive(int Version, RoomState[] Rooms);
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    public Dictionary<Guid, RoomState> Load()
    {
        var rooms = new Dictionary<Guid, RoomState>();
        using var input = _file.Open();
        if (input is null) return rooms;
        try
        {
            var archive = JsonSerializer.Deserialize<Archive>(input, Options);
            if (archive is null || archive.Version == 0) throw new JsonException("Missing room schema.");
            if (archive.Version is not (1 or Schema or DirectedSchema or SeededSchema or ExtendedTeamSchema or AutoRosterSchema or DependencySchema)) throw new IOException("Unsupported room schema.");
            if (archive.Rooms is null) throw new JsonException("Missing rooms.");

            foreach (var room in archive.Rooms)
            {
                if (room is null || room.ProjectId == Guid.Empty || !rooms.TryAdd(room.ProjectId, room)
                    || !Enum.IsDefined(room.Phase) || room.Revision < 0 || room.Goal is null
                    || room.CanContinue && room.Phase != RoomPhase.Interrupted
                    || room.Goal.Length > RoomService.MaxGoal || room.Proposal?.Length > RoomService.MaxProposal
                    || room.FinalDecision?.Length > RoomService.MaxDecision || room.Error?.Length > 1024
                    || room.Messages is null || room.Messages.Any(m => m is null || m.Id == Guid.Empty
                        || m.Revision < 1 || m.Revision > room.Revision || !Enum.IsDefined(m.Kind)
                        || string.IsNullOrWhiteSpace(m.Author) || m.Author.Length > 80 || string.IsNullOrWhiteSpace(m.Content)
                        || m.Content.Length > MessageLimit(m.Kind) ||
                        m.FollowupQuestionId is Guid follow && (follow==Guid.Empty||m.Kind!=RoomMessageKind.Member||m.MemberId is null||m.MemberId==Guid.Empty) ||
                        m.SenderRoleTag != null && (!SessionRoleTag.IsStored(m.SenderRoleTag) ||
                            m.SenderRoleTag != m.Author || (m.MemberId == null || m.MemberId == Guid.Empty) ||
                            m.Kind is not (RoomMessageKind.Member or RoomMessageKind.ModeratorProposal or RoomMessageKind.Decision))))
                    throw new JsonException("Invalid room.");
                RoomService.ValidateConfig(room.Config);
                if(archive.Version<DependencySchema&&UsesDependencyFollowup(room))
                    throw new JsonException("Dependency scheduler requires schema 7.");
                if(room.WaitingForQuestionId.HasValue && (!room.Config.DependencyFollowup||room.WaitingForQuestionId==Guid.Empty||room.Phase!=RoomPhase.WaitingForModel))
                    throw new JsonException("Invalid waiting dependency.");
                if(room.Config.AutoRoster && archive.Version<AutoRosterSchema)
                    throw new JsonException("Project room requires schema 6.");
                if(room.Config.AutoRoster && room.Revisions?.Any(r=>r.OriginSessionId.HasValue)==true)
                    throw new JsonException("Independent project history cannot have individual session origins.");
                if (archive.Version < ExtendedTeamSchema && UsesExtendedTeam(room))
                    throw new JsonException("Extended team requires schema 5.");
                if (archive.Version < DirectedSchema && UsesDirectedDialogue(room))
                    throw new JsonException("Directed dialogue requires schema 3.");
                if (archive.Version < SeededSchema && UsesSamplingSeed(room))
                    throw new JsonException("Sampling seed requires schema 4.");
                if (room.Messages.Any(m=>!Enum.IsDefined(m.SeedDisposition) ||
                    m.RequestedSamplingSeed is int seed && (seed < 0 || m.MemberId is null || m.MemberId == Guid.Empty ||
                        m.Kind is not (RoomMessageKind.Member or RoomMessageKind.ModeratorProposal)) ||
                    !m.RequestedSamplingSeed.HasValue && m.SeedDisposition != RoomSamplingSeedDisposition.Unconfirmed))
                    throw new JsonException("Invalid sampling seed metadata.");
                bool hasDecision = !string.IsNullOrWhiteSpace(room.FinalDecision);
                if ((room.Phase == RoomPhase.Idle) != (room.Revision == 0)
                    || (room.Revision > 0 && string.IsNullOrWhiteSpace(room.Goal))
                    || (room.Phase == RoomPhase.AwaitingUser && (string.IsNullOrWhiteSpace(room.Proposal)
                        || room.Config.DecisionMode != RoomDecisionMode.UserApproval))
                    || (room.Phase == RoomPhase.Completed) != hasDecision
                    || (room.Phase == RoomPhase.WaitingForModel
                        ? room.WaitingSince is null || !room.Config.Members.Any(m => m.Id == room.WaitingForMemberId)
                        : room.WaitingForMemberId is not null || room.WaitingSince is not null))
                    throw new JsonException("Inconsistent room phase.");
                var checkpoint = room;
                if (room.PendingFailureId is Guid pending)
                {
                    if (archive.Version < Schema || room.Phase != RoomPhase.Failed ||
                        room.Revisions?.LastOrDefault()?.LastFailure?.Id != pending)
                        throw new JsonException("Inconsistent pending failure ID.");
                    checkpoint = room with { CanContinue = true, PendingFailureId = null };
                }
                var normalized = NormalizeAndValidateHistory(checkpoint, legacy: archive.Version == 1);
                rooms[room.ProjectId] = normalized;
            }
            _legacyLoaded = archive.Version == 1;
            return rooms;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new IOException("협업방 저장 파일을 읽을 수 없습니다. 원본은 변경되지 않았습니다.", ex);
        }
    }

    private static int MessageLimit(RoomMessageKind kind) => kind switch
    {
        RoomMessageKind.Member => RoomService.MaxSpeech,
        RoomMessageKind.ModeratorProposal => RoomService.MaxProposal,
        RoomMessageKind.Decision => RoomService.MaxDecision,
        _ => RoomService.MaxGoal
    };

    // Validate chronological groups in a single pass. Session projections rely on
    // this order and never need a second dictionary of the entire transcript.
    private static RoomState NormalizeAndValidateHistory(RoomState room, bool legacy)
    {
        if (room.Revisions is null || room.Revision > room.Messages.Length ||
            (!legacy && room.Revisions.Length != room.Revision))
            throw new JsonException("Missing room revision index.");
        var records = legacy ? new RoomRevisionInfo[room.Revision] : room.Revisions;
        var ids = new HashSet<Guid>();
        int cursor = 0;
        for (int i = 0; i < records.Length; i++)
        {
            int revision = i + 1;
            if (cursor >= room.Messages.Length || room.Messages[cursor].Revision != revision ||
                room.Messages[cursor].Kind != RoomMessageKind.User)
                throw new JsonException("Missing or unordered goal.");
            var goal = room.Messages[cursor++];
            if (!ids.Add(goal.Id)) throw new JsonException("Duplicate message ID.");
            RoomMessage? decision = null, proposal = null;
            var directedQuestions = new Dictionary<Guid,RoomMessage>();
            var answered = new HashSet<Guid>();
            var explicitlyBlocked=new HashSet<Guid>();
            var followed=new HashSet<Guid>();
            var extraByWorker=new Dictionary<Guid,int>();
            bool dependency= !legacy && records[i]?.DependencyFollowup==true;
            bool invalidDirected = false;
            int members = 0;
            bool current = revision == room.Revision;
            bool checkpoint = current && (room.CanContinue || room.Phase == RoomPhase.WaitingForModel);
            while (cursor < room.Messages.Length && room.Messages[cursor].Revision == revision)
            {
                var message = room.Messages[cursor++];
                if (!ids.Add(message.Id) || message.Kind == RoomMessageKind.User ||
                    (current && room.Phase == RoomPhase.AwaitingUser && message.Kind == RoomMessageKind.System) ||
                    (checkpoint && message.Kind != RoomMessageKind.Member))
                    throw new JsonException("Invalid revision transcript.");
                if(message.FollowupQuestionId is Guid follow)
                {
                    if(!dependency||message.Kind!=RoomMessageKind.Member||message.MemberId is not Guid target||
                        !directedQuestions.TryGetValue(follow,out var asked)||asked.DirectedQuestion?.Required!=true||
                        asked.DirectedQuestion.TargetMemberId!=target||answered.Contains(follow)||explicitlyBlocked.Contains(follow)||
                        !followed.Add(follow)||followed.Count>RoomDependencyPlanner.MaxExtraTurns||message.DirectedQuestion!=null||
                        message.DirectedReply is { } dedicatedReply&&dedicatedReply.QuestionMessageId!=follow)
                        throw new JsonException("Invalid followup provenance.");
                    extraByWorker[target]=extraByWorker.GetValueOrDefault(target)+1;
                    if(extraByWorker[target]>RoomDependencyPlanner.MaxExtraPerWorker)throw new JsonException("Followup worker limit.");
                }
                if (message.DirectedQuestion != null || message.DirectedReply != null || message.DirectedRejected)
                {
                    invalidDirected |= message.DirectedRejected;
                    if (message.Kind != RoomMessageKind.Member || message.MemberId is null || message.MemberId == Guid.Empty ||
                        message.DirectedRejected && (message.DirectedQuestion != null || message.DirectedReply != null))
                        throw new JsonException("Invalid role message.");
                    if (message.DirectedReply is { } reply)
                    {
                        if (!Enum.IsDefined(reply.Status) || !RoomDirectedDialogue.ValidText(reply.Text) ||
                            !directedQuestions.TryGetValue(reply.QuestionMessageId,out var question) ||
                            question.DirectedQuestion?.TargetMemberId != message.MemberId ||
                            question.MemberId != reply.ToMemberId || question.Author != reply.ToTag ||
                            answered.Contains(reply.QuestionMessageId)) throw new JsonException("Invalid role reply.");
                        if (reply.Status==RoomDirectedReplyStatus.Answered) answered.Add(reply.QuestionMessageId);
                        else explicitlyBlocked.Add(reply.QuestionMessageId);
                    }
                    if (message.DirectedQuestion is { } ask)
                    {
                        if (ask.TargetMemberId == Guid.Empty || ask.TargetMemberId == message.MemberId ||
                            !RoomDirectedDialogue.ValidLabel(ask.TargetTag) || !RoomDirectedDialogue.ValidText(ask.Text) ||
                            current && (checkpoint || room.Phase == RoomPhase.AwaitingUser) &&
                            (!room.Config.DirectedDialogue || !room.Config.Members.Any(m=>m.Id==ask.TargetMemberId &&
                                m.Id!=room.Config.ModeratorId && m.Name==ask.TargetTag)))
                            throw new JsonException("Invalid role question.");
                        directedQuestions.Add(message.Id,message);
                    }
                }
                if (message.Kind == RoomMessageKind.Decision) decision = message;
                if (message.Kind == RoomMessageKind.ModeratorProposal)
                {
                    if (decision is not null || proposal is not null) throw new JsonException("Unexpected proposal.");
                    proposal = message;
                }
                if (message.Kind == RoomMessageKind.Member)
                {
                    if (proposal is not null || decision is not null || ++members > (dependency?RoomDependencyPlanner.MaxTotalWorkerTurns:RoomService.MaxMemberTurns))
                        throw new JsonException("Invalid member turn.");
                }
            }

            if(members-followed.Count>RoomService.MaxMemberTurns)throw new JsonException("Base member turn limit.");
            if (legacy)
            {
                // Never infer legacy session ownership, including from unexpected extra fields.
                var phase = current ? room.Phase : decision is not null ? RoomPhase.Completed : RoomPhase.Interrupted;
                var error = current ? room.Error : decision is null ? "이전 목표의 완료 상태가 기록되어 있지 않습니다." : null;
                records[i] = new(revision, null, phase, goal.Id, decision?.Id, error, room.Messages[cursor - 1].CreatedAt);
            }

            if (proposal != null && (invalidDirected || directedQuestions.Values.Any(q=>q.DirectedQuestion!.Required && !answered.Contains(q.Id))))
                throw new JsonException("Unresolved role question or invalid metadata before moderator proposal.");
            var record = records[i];
            if (record is null || record.Revision != revision || record.OriginSessionId == Guid.Empty ||
                !Enum.IsDefined(record.Phase) || record.Phase == RoomPhase.Idle || record.Error?.Length > 1024 ||
                record.GoalMessageId != goal.Id || record.DecisionMessageId != decision?.Id ||
                (record.Phase == RoomPhase.Completed) != (decision is not null) ||
                (!current && record.Phase is RoomPhase.WaitingForModel or RoomPhase.AwaitingUser))
                throw new JsonException("Inconsistent revision index.");
            if(dependency && !room.Config.AutoRoster)throw new JsonException("Dependency mode outside independent project room.");
            if(record.LastFailure?.FollowupQuestionId is Guid failedQuestion &&
                (!dependency||!directedQuestions.TryGetValue(failedQuestion,out var failedAsk)||
                    failedAsk.DirectedQuestion?.TargetMemberId!=record.LastFailure.MemberId||record.LastFailure.IsModerator))
                throw new JsonException("Invalid failed dependency provenance.");
            if (record.LastFailure is { } failure &&
                (failure.Id == Guid.Empty || failure.MemberId == Guid.Empty || failure.FailedAt == default ||
                 string.IsNullOrWhiteSpace(failure.MemberName) || failure.MemberName.Length > 80 ||
                 failure.MemberName.Any(char.IsControl) || failure.Round is < 1 or > 2 || !Enum.IsDefined(failure.Kind) ||
                 failure.RequestedMaxTokens is <= 0 ||
                 (failure.Kind == RoomTurnFailureKind.TokenLimit && failure.RequestedMaxTokens is null) ||
                 ((failure.Kind is RoomTurnFailureKind.Timeout or RoomTurnFailureKind.Other) && failure.RequestedMaxTokens.HasValue)))
                throw new JsonException("Invalid room turn failure.");
            if (!current) continue;
            if (record.Phase != room.Phase || goal.Content != room.Goal || record.Error != room.Error ||
                decision?.Content != room.FinalDecision || (room.Proposal != null && room.Proposal != proposal?.Content))
                throw new JsonException("Inconsistent active revision.");
            if (checkpoint || room.Phase == RoomPhase.AwaitingUser)
            {
                if(record.DependencyFollowup!=room.Config.DependencyFollowup)
                    throw new JsonException("Dependency revision mode changed during execution.");
                if(record.DependencyFollowup)
                {
                    int begin=cursor-members-(proposal==null?0:1);
                    var step=RoomDependencyPlanner.Next(room.Config,room.Messages.Skip(begin).Take(members).ToArray());
                    if(step.Block!=RoomDependencyBlock.None||step.MemberId==null||
                        room.Phase==RoomPhase.WaitingForModel&&(step.MemberId!=room.WaitingForMemberId||step.FollowupQuestionId!=room.WaitingForQuestionId)||
                        room.Phase==RoomPhase.AwaitingUser&&(!step.IsModerator||proposal?.MemberId!=room.Config.ModeratorId||room.Messages[^1]!=proposal))
                        throw new JsonException("Invalid dependency checkpoint.");
                    if(room.Phase==RoomPhase.Failed&&
                        (record.LastFailure is not {} failed||string.IsNullOrWhiteSpace(room.Error)||failed.Kind==RoomTurnFailureKind.Other||
                         failed.MemberId!=step.MemberId||failed.MemberName!=room.Config.Members.Single(m=>m.Id==step.MemberId).Name||
                         failed.Round!=step.Round||failed.IsModerator!=step.IsModerator||failed.FollowupQuestionId!=step.FollowupQuestionId))
                        throw new JsonException("Failed dependency checkpoint mismatch.");
                    continue;
                }
                var schedule = RoomService.Schedule(room.Config).ToArray();
                if (members >= schedule.Length ||
                    (room.Phase == RoomPhase.WaitingForModel && schedule[members].Speaker.Id != room.WaitingForMemberId) ||
                    (room.Phase == RoomPhase.AwaitingUser && (members != schedule.Length - 1 ||
                        proposal?.MemberId != room.Config.ModeratorId || room.Messages[^1] != proposal)))
                    throw new JsonException("Inconsistent checkpoint or proposal.");
                if (room.Phase == RoomPhase.Failed)
                {
                    var next = schedule[members];
                    if (string.IsNullOrWhiteSpace(room.Error) || record.LastFailure is not { } failed ||
                        failed.Kind == RoomTurnFailureKind.Other || failed.MemberId != next.Speaker.Id ||
                        failed.MemberName != next.Speaker.Name || failed.Round != next.Round ||
                        failed.IsModerator != next.IsModerator)
                        throw new JsonException("Failure does not match the next scheduled turn.");
                }
                int start = cursor - members - (proposal == null ? 0 : 1);
                for (int n = 0; n < members; n++)
                    if (room.Messages[start + n].MemberId != schedule[n].Speaker.Id)
                        throw new JsonException("Invalid member order.");
            }
        }
        if (cursor != room.Messages.Length) throw new JsonException("Unexpected room messages.");
        return room with { Revisions = records };
    }

    private static bool UsesDirectedDialogue(RoomState room) => room.Config.DirectedDialogue ||
        room.Messages.Any(m=>m.DirectedQuestion!=null || m.DirectedReply!=null || m.DirectedRejected);

    private static bool UsesDependencyFollowup(RoomState room)=>room.Config.DependencyFollowup||room.WaitingForQuestionId.HasValue||
        room.Messages.Any(m=>m.FollowupQuestionId.HasValue)||
        room.Revisions?.Any(r=>r!=null&&(r.DependencyFollowup||r.LastFailure?.FollowupQuestionId.HasValue==true))==true;

    private static bool UsesExtendedTeam(RoomState room)
    {
        if (room.Config.Members.Length > 4) return true;
        int revision=0, count=0;
        foreach(var message in room.Messages)
        {
            if (message.Revision!=revision) { revision=message.Revision; count=0; }
            if (message.Kind==RoomMessageKind.Member && ++count>6) return true;
        }
        return false;
    }

    private static bool UsesSamplingSeed(RoomState room) => room.Config.Members.Any(m=>m.SamplingSeed.HasValue) ||
        room.Messages.Any(m=>m.RequestedSamplingSeed.HasValue || m.SeedDisposition != RoomSamplingSeedDisposition.Unconfirmed);

    public void Save(IEnumerable<RoomState> rooms)
    {
        // Directed metadata affects approval semantics. Old applications must
        // reject it instead of accidentally finalizing a required dependency.
        var states=rooms.ToArray();
        var archive = new Archive(states.Any(UsesDependencyFollowup)?DependencySchema:states.Any(s=>s.Config.AutoRoster)?AutoRosterSchema:states.Any(UsesExtendedTeam)?ExtendedTeamSchema:states.Any(UsesSamplingSeed)?SeededSchema:states.Any(UsesDirectedDialogue)?DirectedSchema:Schema,
            states.Select(room => room.FailedTurn is { } failed
            ? room with { CanContinue = false, PendingFailureId = failed.Id } : room).ToArray());
        _file.Write(output => JsonSerializer.Serialize(output, archive, Options), _legacyLoaded);
        _legacyLoaded = false;
    }
}
