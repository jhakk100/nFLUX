using System.Text.Json.Serialization;

namespace Flux.Core.Rooms;

public enum RoomDecisionMode { UserApproval, ModeratorAutonomy }
public enum RoomPhase { Idle, WaitingForModel, AwaitingUser, Completed, Cancelled, Failed, Interrupted }
public enum RoomMessageKind { User, Member, ModeratorProposal, Decision, System }
public sealed record RoomMember(Guid Id, string Name, string Model, string Role)
{
    /// <summary>Explicit project-session binding; Id is that stable UUID, Name is its role tag.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BoundSessionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SamplingSeed { get; init; }
}
public sealed record RoomConfig(RoomMember[] Members, Guid ModeratorId, RoomDecisionMode DecisionMode, int Rounds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DirectedDialogue { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoRoster { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DependencyFollowup { get; init; }
}
public sealed record RoomMessage(Guid Id, int Revision, string Author, RoomMessageKind Kind, string Content, DateTimeOffset CreatedAt, Guid? MemberId = null)
{
    /// <summary>Role tag at the time of this speech; never the conversation title.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SenderRoleTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoomDirectedQuestion? DirectedQuestion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoomDirectedReply? DirectedReply { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DirectedRejected { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? FollowupQuestionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RequestedSamplingSeed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RoomSamplingSeedDisposition SeedDisposition { get; init; }
}
public enum RoomSamplingSeedDisposition { Unconfirmed, Unsupported, Submitted }
public enum RoomTurnFailureKind { Other, TokenLimit, EmptyFinalContent, Timeout }
/// <summary>One failed request, without provider text, credentials or partial output.</summary>
public sealed record RoomTurnFailure(Guid Id, Guid MemberId, string MemberName, int Round, bool IsModerator,
    RoomTurnFailureKind Kind, int? RequestedMaxTokens, DateTimeOffset FailedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? FollowupQuestionId { get; init; }
}
/// <summary>References the shared room transcript; never duplicates its goal or final answer text.</summary>
public sealed record RoomRevisionInfo(int Revision, Guid? OriginSessionId, RoomPhase Phase,
    Guid GoalMessageId, Guid? DecisionMessageId, string? Error, DateTimeOffset UpdatedAt)
{
    /// <summary>Bounded diagnostic retained after recovery, cancellation or a user decision.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoomTurnFailure? LastFailure { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool DependencyFollowup { get; init; }
}
public sealed record RoomState(Guid ProjectId, RoomConfig Config, RoomPhase Phase, int Revision, string Goal,
    RoomMessage[] Messages, Guid? WaitingForMemberId, DateTimeOffset? WaitingSince, string? Proposal, string? FinalDecision, string? Error)
{
    /// <summary>An interrupted run or a recoverable failed turn with an unchanged configuration.</summary>
    public bool CanContinue { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? WaitingForQuestionId { get; init; }
    // Disk only. Earlier v2 readers reject CanContinue on any phase except Interrupted.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal Guid? PendingFailureId { get; init; }
    /// <summary>Only the currently actionable failure. Each new failure has a different ID.</summary>
    [JsonIgnore]
    public RoomTurnFailure? FailedTurn => Phase == RoomPhase.Failed && CanContinue ? Revisions.LastOrDefault()?.LastFailure : null;
    // Absent in v1 room archives. Old project-wide transcripts migrate without
    // inventing originating sessions.
    public RoomRevisionInfo[] Revisions { get; init; } = [];
    [JsonIgnore]
    public Guid? OriginSessionId => Revisions.LastOrDefault(r => r.Revision == Revision)?.OriginSessionId;
}
/// <summary>Bounded excerpt of one completed conversation in the originating session.</summary>
public sealed record RoomContextPair(int Revision, string Goal, string FinalDecision);
public sealed record RoomTurnRequest(string Goal, RoomMember Speaker, RoomMessage[] History, bool IsModerator,
    int Round, RoomDecisionMode DecisionMode)
{
    public IReadOnlyList<RoomContextPair> SessionContext { get; init; } = Array.Empty<RoomContextPair>();
    public RoomDialogueContext? Dialogue { get; init; }
    public bool ExtendedTeam { get; init; }
    public bool DependencyFollowup { get; init; }
    public Guid? FollowupQuestionId { get; init; }
    public int? SamplingSeed { get; init; }
    // Ephemeral local invocation context: never part of transport or archive schema.
    [JsonIgnore]
    internal RoomDirectedDialogue.ReplyHandleScope? ReplyHandles { get; init; }
}
public interface IRoomSamplingSeedSupport
{
    bool IsSamplingSeedUnsupported(RoomTurnRequest request);
    /// <summary>Submitted means the exact seed was sent on a known-capable successful route, not proof of deterministic output.</summary>
    RoomSamplingSeedDisposition GetSamplingSeedDisposition(RoomTurnRequest request) =>
        IsSamplingSeedUnsupported(request) ? RoomSamplingSeedDisposition.Unsupported : RoomSamplingSeedDisposition.Unconfirmed;
}

public interface IChatRoomProvider
{
    string Name { get; }
    Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken);
}

/// <summary>Optional resolved route for local, aggregate workload display. Never contains prompts or tokens.</summary>
public interface IRoomWorkloadRoute
{
    string? ResolveWorkloadModel(RoomTurnRequest request);
}

public sealed record RoomWorkload(string Model, int ActiveRequests, int QueuedRequests);
