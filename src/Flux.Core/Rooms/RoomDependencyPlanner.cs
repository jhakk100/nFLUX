namespace Flux.Core.Rooms;

public enum RoomDependencyBlock { None, InvalidMetadata, UnansweredRequired, BudgetExhausted }
public sealed record RoomDependencyStep(Guid? MemberId, int Round, bool IsModerator, Guid? FollowupQuestionId,
    RoomDependencyBlock Block);

/// <summary>A pure, deterministic scheduler for opt-in project role Q&A. It never invokes a model.
/// A committed dedicated response consumes its single question opportunity, even when it fails to answer.
/// Replay uses only app-stamped message IDs and validated typed metadata.</summary>
public static class RoomDependencyPlanner
{
    public const int MaxExtraTurns=8;
    public const int MaxExtraPerWorker=2;
    public const int MaxTotalWorkerTurns=24;

    public static RoomDependencyStep Next(RoomConfig config,IReadOnlyList<RoomMessage> prefix)
    {
        ArgumentNullException.ThrowIfNull(config);ArgumentNullException.ThrowIfNull(prefix);
        RoomService.ValidateConfig(config);
        if(!config.AutoRoster||!config.DirectedDialogue||prefix.Count>MaxTotalWorkerTurns)
            throw new ArgumentException("Invalid dependency scheduler scope or prefix.");
        var workers=config.Members.Where(m=>m.Id!=config.ModeratorId).ToDictionary(m=>m.Id);
        var scheduled=RoomService.Schedule(config).Where(t=>!t.IsModerator).ToArray();
        var history=new List<RoomMessage>(MaxTotalWorkerTurns);
        var usedQuestions=new HashSet<Guid>();
        var extraForWorker=new Dictionary<Guid,int>();
        var ids=new HashSet<Guid>();
        int baseIndex=0;
        foreach(var message in prefix)
        {
            var expected=Select();
            if(expected.Block!=RoomDependencyBlock.None||expected.IsModerator||message is null||
                message.Kind!=RoomMessageKind.Member||message.Revision<1||history.Count>0&&message.Revision!=history[0].Revision||message.Id==Guid.Empty||!ids.Add(message.Id)||
                message.MemberId!=expected.MemberId||message.FollowupQuestionId!=expected.FollowupQuestionId||
                !workers.TryGetValue(expected.MemberId!.Value,out var speaker)||message.Author!=speaker.Name)
                throw new ArgumentException("Invalid dependency checkpoint order.");
            ValidateMetadata(message,speaker,workers,history,expected);
            if(expected.FollowupQuestionId is Guid question)
            {
                if(!usedQuestions.Add(question))throw new ArgumentException("Repeated dependency followup.");
                extraForWorker[speaker.Id]=extraForWorker.GetValueOrDefault(speaker.Id)+1;
            }
            else baseIndex++;
            history.Add(message);
        }
        return Select();

        RoomDependencyStep Select()
        {
            RoomDependencyStep Block(RoomDependencyBlock kind)=>new(null,config.Rounds,false,null,kind);
            if(history.Any(m=>m.DirectedRejected))return Block(RoomDependencyBlock.InvalidMetadata);
            var pending=RoomDirectedDialogue.Pending(history).Where(q=>q.Required).ToArray();
            // Any committed dedicated attempt without an answer must stop, rather than retry.
            if(pending.Any(q=>usedQuestions.Contains(q.QuestionMessageId)))return Block(RoomDependencyBlock.UnansweredRequired);
            foreach(var q in pending)
            {
                var asked=history.Single(m=>m.Id==q.QuestionMessageId);
                Guid target=asked.DirectedQuestion!.TargetMemberId;
                if(!workers.ContainsKey(target))return Block(RoomDependencyBlock.InvalidMetadata);
                if(scheduled.Skip(baseIndex).Any(t=>t.Speaker.Id==target))continue;
                if(q.Blocked)return Block(RoomDependencyBlock.UnansweredRequired);
                if(usedQuestions.Count>=Math.Min(MaxExtraTurns,workers.Count*MaxExtraPerWorker)||
                    extraForWorker.GetValueOrDefault(target)>=MaxExtraPerWorker||history.Count>=MaxTotalWorkerTurns)
                    return Block(RoomDependencyBlock.BudgetExhausted);
                return new(target,config.Rounds,false,q.QuestionMessageId,RoomDependencyBlock.None);
            }
            if(baseIndex<scheduled.Length)
            {
                var turn=scheduled[baseIndex];
                return new(turn.Speaker.Id,turn.Round,false,null,RoomDependencyBlock.None);
            }
            if(pending.Length>0)return Block(RoomDependencyBlock.UnansweredRequired);
            return new(config.ModeratorId,config.Rounds,true,null,RoomDependencyBlock.None);
        }
    }

    internal static HashSet<Guid> PotentialTargets(RoomConfig config,IReadOnlyList<RoomMessage> prefix)
    {
        var extra=prefix.Where(m=>m.FollowupQuestionId.HasValue).ToArray();
        int baseCount=prefix.Count-extra.Length;
        var workers=config.Members.Where(m=>m.Id!=config.ModeratorId).ToArray();
        var remaining=RoomService.Schedule(config).Where(t=>!t.IsModerator).Skip(baseCount).Select(t=>t.Speaker.Id).ToHashSet();
        if(extra.Length<Math.Min(MaxExtraTurns,workers.Length*MaxExtraPerWorker))
            foreach(var worker in workers)
                if(extra.Count(m=>m.MemberId==worker.Id)<MaxExtraPerWorker)remaining.Add(worker.Id);
        return remaining;
    }

    private static void ValidateMetadata(RoomMessage message,RoomMember speaker,IReadOnlyDictionary<Guid,RoomMember> workers,
        List<RoomMessage> history,RoomDependencyStep expected)
    {
        if(message.DirectedRejected && (message.DirectedQuestion!=null||message.DirectedReply!=null))
            throw new ArgumentException("Conflicting dependency metadata.");
        if(message.DirectedQuestion is { } ask &&
            (expected.FollowupQuestionId.HasValue||ask.TargetMemberId==speaker.Id||
             !workers.TryGetValue(ask.TargetMemberId,out var target)||target.Name!=ask.TargetTag||
             !RoomDirectedDialogue.ValidText(ask.Text)))
            throw new ArgumentException("Invalid dependency target.");
        if(message.DirectedReply is { } reply)
        {
            var asked=history.SingleOrDefault(m=>m.Id==reply.QuestionMessageId);
            if(asked is null||asked.DirectedQuestion?.TargetMemberId!=speaker.Id||
                asked.MemberId!=reply.ToMemberId||asked.Author!=reply.ToTag||
                !RoomDirectedDialogue.ValidText(reply.Text)||!Enum.IsDefined(reply.Status)||
                expected.FollowupQuestionId.HasValue&&expected.FollowupQuestionId!=reply.QuestionMessageId||
                !RoomDirectedDialogue.Pending(history).Any(q=>q.QuestionMessageId==reply.QuestionMessageId))
                throw new ArgumentException("Invalid dependency reply provenance.");
        }
    }
}
