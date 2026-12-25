namespace Flux.Core.Rooms;

public sealed partial class RoomService
{
    private static HandoffTurn[] HandoffPairs(RoomState? room,Guid id)
    {
        if (room == null) return [];
        var selected = room.Revisions.Where(r => r.OriginSessionId == id).ToArray();
        if (selected.Any(r => r.Phase != RoomPhase.Completed || r.DecisionMessageId == null))
            throw new InvalidOperationException("Only sessions containing completed conversation pairs are transferable. Finish active or unsupported turns first.");
        if (selected.Length > SessionHandoffCodec.MaxTurns)
            throw new InvalidOperationException("Session exceeds the transfer revision limit.");
        var messages = room.Messages.ToDictionary(m => m.Id);
        return selected.Select(r =>
        {
            var user = messages[r.GoalMessageId]; var assistant = messages[r.DecisionMessageId!.Value];
            // Only these two authoritative message kinds, not intermediate member discussion.
            return new HandoffTurn(user.Id,user.CreatedAt.ToUniversalTime(),user.Content,
                assistant.Id,assistant.CreatedAt.ToUniversalTime(),assistant.Content);
        }).ToArray();
    }

    internal HandoffTurn[] HandoffCompletedTurns(Guid project,Guid id)
    {
        lock (_sync) return HandoffPairs(_rooms.GetValueOrDefault(project),id);
    }

    private static int ValidateAppend(RoomState? room,SessionHandoff handoff)
    {
        if (room != null && (Busy(room) || room.CanContinue))
            throw new InvalidOperationException("Destination project has an active or resumable discussion. Finish it first.");
        var existing = HandoffPairs(room,handoff.SessionId);
        int count = SessionHandoffCodec.Compare(existing,handoff);
        if (count != 0 && room != null)
        {
            var ids = room.Messages.Select(m => m.Id).ToHashSet();
            foreach (var pair in handoff.Turns.Skip(existing.Length))
                if (!ids.Add(pair.UserId) || !ids.Add(pair.AssistantId))
                    throw new InvalidOperationException("Message ID conflicts with another existing room revision.");
        }
        return count;
    }

    internal void PreviewHandoffImport(Guid project,SessionHandoff handoff)
    {
        lock (_sync) _ = ValidateAppend(_rooms.GetValueOrDefault(project),handoff);
    }

    internal int AppendHandoff(Guid project,SessionHandoff handoff)
    {
        int appended;
        lock (_sync)
        {
            var room = _rooms.GetValueOrDefault(project);
            appended = ValidateAppend(room,handoff);
            if (appended == 0) return 0;
            room ??= NewRoom(project);
            var messages = room.Messages.ToList();
            var revisions = room.Revisions.ToList();
            var revision = room.Revision;
            foreach (var pair in handoff.Turns.TakeLast(appended))
            {
                revision = checked(revision + 1);
                messages.Add(new(pair.UserId,revision,"사용자",RoomMessageKind.User,pair.Goal,pair.UserAt));
                messages.Add(new(pair.AssistantId,revision,"이전 대화",RoomMessageKind.Decision,pair.Decision,pair.AssistantAt));
                revisions.Add(new(revision,handoff.SessionId,RoomPhase.Completed,pair.UserId,pair.AssistantId,null,pair.AssistantAt));
            }
            var last = handoff.Turns[^1];
            Commit(room with
            {
                Revision = revision,Phase=RoomPhase.Completed,Goal=last.Goal,FinalDecision=last.Decision,
                Messages=messages.ToArray(),Revisions=revisions.ToArray(),Proposal=null,Error=null,
                CanContinue=false,PendingFailureId=null,WaitingForMemberId=null,WaitingSince=null
            });
        }
        Notify();
        return appended;
    }
}
