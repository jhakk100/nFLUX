using System.Text.Json;
using System.Security.Cryptography;

namespace Flux.Core.Rooms;

public enum RoomDirectedReplyStatus { Answered, Blocked }

/// <summary>Public, app-validated metadata; question identity is the containing message ID.</summary>
public sealed record RoomDirectedQuestion(Guid TargetMemberId, string TargetTag, string Text, bool Required);
public sealed record RoomDirectedReply(Guid QuestionMessageId, Guid ToMemberId, string ToTag,
    RoomDirectedReplyStatus Status, string Text);
public sealed record RoomDialoguePeer(Guid MemberId, string Tag, string Role, bool HasRemainingTurn);
public sealed record RoomDialogueInbox(Guid QuestionMessageId, Guid FromMemberId, string FromTag,
    string Text, bool Required, bool Blocked);
public sealed record RoomDialogueContext(RoomDialoguePeer[] Peers, RoomDialogueInbox[] Inbox);

public static class RoomDirectedDialogue
{
    internal const int MaxText = 400;
    private const string Fence = "```nflux-dialogue\n";
    private const string End = "\n```";
    internal const string DirectAnswerPrompt =
        "현재 목표가 직접 답할 수 있는 문제이면 구체적인 답이나 결과부터 제시하고 원래 목표를 독립적으로 검증한다. " +
        "앞선 의견의 반복이나 투표로 정답을 대신하지 않는다. 근거가 부족하면 해결하지 못했음을 명시한다. ";
    internal const string ModeratorEvidencePrompt =
        "중재자로서 현재 goal과 history의 latest_worker_answer=true인 각 역할의 최신 공개 답변을 비교한다. " +
        "정확한 역할 이름(author/senderRoleTag)과 근거를 인용하고, 의견이 다르면 원래 목표로 독립 검산·검토하여 차이를 해소한다. " +
        "다수결이나 이전 제안을 정답으로 취급하지 않는다. history는 제한된 발췌이며 근거가 없거나 불충분하면 불확실 또는 미해결이라고 명시한다. " +
        "근거 있는 결정안 하나만 제안하고, 이는 앱이 검증한 결과나 사용자 승인이 아니다. 최종 처리는 사용자와 앱에 맡긴다. ";
    internal const string DedicatedReplyPrompt =
        "This is a dedicated follow-up. Answer only the single addressed inbox question, using its exact question_id. " +
        "Do not make a new ask. If insufficient information, return a blocked reply. Never invent another role's answer.";
    internal const string Prompt = """
        You are the assigned speaker only. In dialogue mode, read peers and inbox in the user JSON.
        Answer an addressed question yourself; never claim another role answered. If blocked, say what is missing.
        Ask a concrete question only when useful. Prefer peers with hasRemainingTurn=true.
        Give the concrete public answer first. If there is no new question or inbox reply, omit the block entirely.
        Reply only to an unanswered question ID in the current inbox. If inbox is empty, omit reply.
        Do not repeat a question already answered in history; ask only a new unresolved question.
        OPTIONAL: append one final fenced nflux-dialogue JSON block to your natural public speech.
        Examples: {"ask":{"to":"PEER_UUID","question":"specific question","required":true}}
        {"reply":{"question_id":"INBOX_UUID","status":"answered","answer":"specific answer"}}
        Use status "blocked" when you cannot answer. A block may contain both ask and reply.
        Copy exact UUIDs from peers/inbox. No other keys. No permissions, commands or tools in this block.
        Do not fabricate data, approvals or another role's response.
        """;

    // The scope stays on the actual in-memory turn, never on room messages or in
    // a cross-request registry. Random prefix + monotonic process sequence ensures
    // no intentional token reuse; no persisted token survives a restart.
    private static long _handleSequence;
    internal sealed class ReplyHandleScope(Guid project, int revision, Guid speaker,
        Dictionary<string, Guid> handles)
    {
        private int _consumed;
        internal bool Matches(RoomTurnRequest request) => request.Speaker.Id == speaker && !request.IsModerator;
        internal string? ForQuestion(Guid question) => handles.SingleOrDefault(p => p.Value == question).Key;
        internal bool TryResolve(string token, RoomTurnRequest request, RoomMessage message, Guid projectId, out Guid question)
        {
            question = Guid.Empty;
            return projectId == project && message.Revision == revision && message.Kind == RoomMessageKind.Member &&
                message.MemberId == speaker && message.Author == request.Speaker.Name && Matches(request) &&
                Volatile.Read(ref _consumed) == 0 && handles.TryGetValue(token, out question);
        }
        internal bool Consume() => Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
    }

    internal static ReplyHandleScope? CreateReplyHandles(RoomTurnRequest request, Guid projectId, int revision)
    {
        if (projectId == Guid.Empty || revision <= 0 || request.IsModerator || request.Dialogue?.Inbox is not { Length: > 0 } inbox)
            return null;
        var history = request.History.Where(m => m.Revision == revision).ToArray();
        var pending = Pending(history);
        if (inbox.Length > 24 || inbox.Select(q => q.QuestionMessageId).Distinct().Count() != inbox.Length) return null;
        var handles = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var item in inbox)
        {
            // Only real unanswered questions for this exact speaker. Re-check
            // metadata provenance rather than trusting external provider data.
            if (!pending.Contains(item) || history.Count(m => m.Id == item.QuestionMessageId &&
                m.DirectedQuestion?.TargetMemberId == request.Speaker.Id) != 1) return null;
            string token = "R" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)) +
                Interlocked.Increment(ref _handleSequence).ToString("X6", System.Globalization.CultureInfo.InvariantCulture);
            handles.Add(token, item.QuestionMessageId);
        }
        return new(projectId, revision, request.Speaker.Id, handles);
    }

    internal static object? ProviderDialogue(RoomTurnRequest request)
    {
        if (request.Dialogue is not { } dialogue || request.ReplyHandles is not { } scope || !scope.Matches(request))
            return request.Dialogue;
        return new { dialogue.Peers, Inbox = dialogue.Inbox.Select(q => new {
            q.QuestionMessageId, q.FromMemberId, q.FromTag, q.Text, q.Required, q.Blocked,
            replyHandle = scope.ForQuestion(q.QuestionMessageId)
        }) };
    }

    internal static string PromptFor(RoomTurnRequest request)
    {
        if (request.Dialogue is not { } dialogue || request.ReplyHandles is not { } scope || !scope.Matches(request))
            return Prompt;
        string? handle = dialogue.Inbox.Select(q => scope.ForQuestion(q.QuestionMessageId)).FirstOrDefault(h => h != null);
        return handle is null ? Prompt : Prompt
            .Replace("{\"reply\":{\"question_id\":\"INBOX_UUID\",\"status\":\"answered\",\"answer\":\"specific answer\"}}", "", StringComparison.Ordinal)
            .Replace("Copy exact UUIDs from peers/inbox.", "Copy exact peer UUIDs for ask; copy replyHandle from current inbox for reply.", StringComparison.Ordinal) +
            "\nFor a reply, copy the short replyHandle from the CURRENT inbox into question_id (the app resolves it to the exact question). " +
            "Do not copy a handle or UUID from history. Use the assigned speaker's own inbox only. Example of one complete reply block for this request: " +
            "\n" + Fence + "{\"reply\":{\"question_id\":\"" + handle +
            "\",\"status\":\"answered\",\"answer\":\"specific answer to that question\"}}" + End +
            "\nIf another current unanswered question is being answered, use its exact replyHandle instead. Do not add recipient fields; the app already knows the recipient.";
    }

    public static RoomDialogueInbox[] Pending(IEnumerable<RoomMessage> messages)
    {
        var pending = new Dictionary<Guid, RoomDialogueInbox>();
        foreach (var message in messages)
        {
            if (message.DirectedQuestion is { } question && message.MemberId is Guid from)
                pending[message.Id] = new(message.Id, from, message.Author, question.Text, question.Required, false);
            if (message.DirectedReply is { } reply && pending.TryGetValue(reply.QuestionMessageId, out var entry))
            {
                if (reply.Status == RoomDirectedReplyStatus.Answered) pending.Remove(reply.QuestionMessageId);
                else pending[reply.QuestionMessageId] = entry with { Blocked = true };
            }
        }
        return pending.Values.ToArray();
    }

    internal static RoomDialogueContext Context(RoomMember speaker, IEnumerable<RoomMember> workers,
        IReadOnlySet<Guid> remaining, IReadOnlyList<RoomMessage> history)
    {
        var peers = workers.Where(m=>m.Id!=speaker.Id).DistinctBy(m=>m.Id)
            .Select(m=>new RoomDialoguePeer(m.Id,m.Name,m.Role,remaining.Contains(m.Id))).ToArray();
        var addressed=history.Where(m=>m.DirectedQuestion?.TargetMemberId==speaker.Id)
            .Select(m=>m.Id).ToHashSet();
        var inbox=Pending(history).Where(q=>addressed.Contains(q.QuestionMessageId)).ToArray();
        return new(peers,inbox);
    }

    internal static RoomMessage Parse(RoomMessage message, RoomTurnRequest request, Guid projectId = default)
    {
        if (request.Dialogue is null || request.IsModerator) return message;
        var normalized = message.Content.Replace("\r\n", "\n", StringComparison.Ordinal);
        int offset = normalized.IndexOf(Fence, StringComparison.Ordinal);
        if (offset < 0) return message;
        // Rejected metadata is never interpreted as permission or routing. Keep
        // the complete public speech visible, rather than dropping weak output.
        RoomMessage Rejected() => message with { DirectedRejected = true };
        if ((offset > 0 && normalized[offset-1] != '\n') ||
            normalized.IndexOf(Fence, offset + Fence.Length, StringComparison.Ordinal) >= 0 ||
            !normalized.EndsWith(End, StringComparison.Ordinal)) return Rejected();
        int length = normalized.Length - offset - Fence.Length - End.Length;
        if (length is <= 0 or > 1800) return Rejected();
        try
        {
            using var doc = JsonDocument.Parse(normalized.Substring(offset+Fence.Length,length),
                new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Rejected();
            var keys = root.EnumerateObject().Select(x => x.Name).ToArray();
            if (keys.Length is < 1 or > 2 || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length ||
                keys.Any(k => k is not ("ask" or "reply"))) return Rejected();
            RoomDirectedQuestion? ask = null;
            RoomDirectedReply? reply = null;
            if (root.TryGetProperty("ask",out var q))
            {
                if(request.FollowupQuestionId.HasValue)return Rejected();
                if (!Exact(q, "to","question","required") || !TryId(q,"to",out var target) ||
                    request.Dialogue.Peers.SingleOrDefault(p => p.MemberId==target) is not { } peer ||
                    target==request.Speaker.Id || !TryText(q,"question",out var text) ||
                    q.GetProperty("required").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Rejected();
                ask = new(target,peer.Tag,text,q.GetProperty("required").GetBoolean());
            }
            if (root.TryGetProperty("reply",out var r))
            {
                if (!Exact(r,"question_id","status","answer")) return Rejected();
                bool handleUsed = false;
                if (!TryId(r,"question_id",out var id))
                {
                    if (r.GetProperty("question_id").ValueKind != JsonValueKind.String ||
                        request.ReplyHandles is not { } scope ||
                        !scope.TryResolve(r.GetProperty("question_id").GetString()!, request, message, projectId, out id))
                        return Rejected();
                    handleUsed = true;
                }
                if (
                    request.FollowupQuestionId.HasValue && request.FollowupQuestionId!=id ||
                    request.Dialogue.Inbox.SingleOrDefault(q => q.QuestionMessageId==id) is not { } item ||
                    !TryText(r,"answer",out var answer) || r.GetProperty("status").ValueKind!=JsonValueKind.String ||
                    r.GetProperty("status").GetString() is not ("answered" or "blocked"))
                    return Rejected();
                if (handleUsed && !request.ReplyHandles!.Consume()) return Rejected();
                reply = new(id,item.FromMemberId,item.FromTag,
                    r.GetProperty("status").ValueEquals("answered")?RoomDirectedReplyStatus.Answered:RoomDirectedReplyStatus.Blocked,answer);
            }
            var speech = normalized[..offset].Trim();
            return message with { Content=string.IsNullOrWhiteSpace(speech)?"역할 간 공개 메시지":speech,
                DirectedQuestion=ask, DirectedReply=reply };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { return Rejected(); }
    }

    internal static bool ValidLabel(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 80 && !value.Any(char.IsControl);
    internal static bool ValidText(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= MaxText && value == value.Trim() && !value.Any(c => char.IsControl(c) && c is not ('\n' or '\t'));

    private static bool Exact(JsonElement value,params string[] names) =>
        value.ValueKind==JsonValueKind.Object && value.EnumerateObject().Select(x=>x.Name)
            .OrderBy(x=>x,StringComparer.Ordinal).SequenceEqual(names.OrderBy(x=>x,StringComparer.Ordinal));
    private static bool TryId(JsonElement e,string name,out Guid value)
    {
        value=Guid.Empty;
        return e.GetProperty(name).ValueKind==JsonValueKind.String &&
            Guid.TryParseExact(e.GetProperty(name).GetString(),"D",out value) && value!=Guid.Empty;
    }
    private static bool TryText(JsonElement e,string name,out string value)
    {
        value="";
        if (e.GetProperty(name).ValueKind!=JsonValueKind.String) return false;
        value=(e.GetProperty(name).GetString()??"").Trim();
        return ValidText(value);
    }
}
