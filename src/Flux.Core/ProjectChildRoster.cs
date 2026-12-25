namespace Flux.Core;

/// <summary>The actual child-session roster, independent of the room execution snapshot and history.</summary>
public sealed record ProjectChild(Guid SessionId, string? RoleTag, string Title, int? SamplingSeed, bool IsShared);
public sealed record ProjectChildRoster(Guid ProjectId, bool IsPersonal, ProjectChild[] Children);
