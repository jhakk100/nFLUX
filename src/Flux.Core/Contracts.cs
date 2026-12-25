namespace Flux.Core;

public enum JobStatus
{
    Planning, Running, Synthesizing, Completed, Failed, Cancelled, Interrupted
}

public enum WorkStatus
{
    Pending, Running, Completed, Failed, Cancelled
}

public sealed record ProjectInfo(Guid Id, string Name)
{
    /// <summary>User-selected folder, retained for display even if it later disappears.</summary>
    public string? WorkspaceFolder { get; init; }
    /// <summary>Built-in personal workspace, excluded from project collaboration. Never infer this from a displayed name after migration.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPersonal { get; init; }
}

public sealed record MessageInfo(Guid Id, string Role, string Content, DateTimeOffset CreatedAt);

public sealed record WorkItemInfo(
    Guid Id, string Title, string Instruction, WorkStatus Status,
    string? Result, string? Error);

public sealed record JobInfo(
    Guid Id, int Revision, string Prompt, string Provider,
    JobStatus Status, WorkItemInfo[] Tasks, string? Error);

public sealed record SessionInfo(
    Guid Id, Guid ProjectId, string Title, MessageInfo[] Messages, JobInfo? Job)
{
    // Historical runs and superseded revisions are available for inspection,
    // never as committed assistant messages or inputs to workers.
    public JobInfo[] JobHistory { get; init; } = [];
    public Guid? HandoffOriginDeviceId { get; init; }
    public bool IsShared { get; init; }
    /// <summary>Optional local project-unique role label, separate from the conversation title.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleTag { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SamplingSeed { get; init; }
}

public sealed record FluxSnapshot(ProjectInfo[] Projects, SessionInfo[] Sessions)
{
    public Guid? HandoffDeviceId { get; init; }
}

public sealed record PlannedTask(string Title, string Instruction);
public sealed record PlanRequest(string Prompt, MessageInfo[] History);
public sealed record WorkerRequest(string Prompt, PlannedTask Task, MessageInfo[] History);
public sealed record SynthesisRequest(string Prompt, WorkItemInfo[] Tasks, MessageInfo[] History);

/// <summary>Implementations specify a model backend, not work state or tool permissions.</summary>
public interface IModelProvider
{
    string Name { get; }
    Task<IReadOnlyList<PlannedTask>> PlanAsync(PlanRequest request, CancellationToken ct);
    Task<string> ExecuteAsync(WorkerRequest request, CancellationToken ct);
    Task<string> SynthesizeAsync(SynthesisRequest request, CancellationToken ct);
}
