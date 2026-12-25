using System.Text.Json;

namespace Flux.Core.Rooms;

/// <summary>One explicit, locally saved goal; not a running request, approval or provider configuration.</summary>
public sealed record QueuedGoal(Guid Id, Guid ProjectId, Guid SessionId, int AfterRevision, string Goal)
{
    public override string ToString() => $"QueuedGoal({Id:D})";
}

public static class QueuedGoalPolicy
{
    public static bool IsBlocked(RoomState state) =>
        state.Phase is RoomPhase.WaitingForModel or RoomPhase.AwaitingUser or RoomPhase.Interrupted ||
        state.FailedTurn != null;

    public static bool CanQueue(RoomState room, Guid project, Guid session) =>
        project != Guid.Empty && session != Guid.Empty && room.ProjectId == project &&
        room.OriginSessionId != session && IsBlocked(room);

    public static bool AlreadySubmitted(QueuedGoal goal, RoomState room)
    {
        if (room.ProjectId != goal.ProjectId) return false;
        var candidates = room.Revisions.Where(revision => revision.Revision > goal.AfterRevision &&
            revision.OriginSessionId == goal.SessionId).Select(revision => revision.GoalMessageId).ToHashSet();
        return candidates.Count > 0 && room.Messages.Any(message => candidates.Contains(message.Id) &&
            message.Kind == RoomMessageKind.User && string.Equals(message.Content, goal.Goal, StringComparison.Ordinal));
    }

    public static bool CanStart(QueuedGoal goal, RoomState room, Guid project, Guid session) =>
        project != Guid.Empty && session != Guid.Empty && project == goal.ProjectId &&
        session == goal.SessionId && room.ProjectId == project && room.Revision >= goal.AfterRevision &&
        !IsBlocked(room) && !AlreadySubmitted(goal, room);
}

/// <summary>Profile-local pending goals. No automatic execution, provider approval, export or background writes.</summary>
public sealed class QueuedGoalStore
{
    private const int Capacity = 64;
    private const long MaxBytes = 16 * 1024 * 1024;
    private readonly string _path;
    private readonly AtomicStateFile _file;
    private Dictionary<(Guid Project, Guid Session), QueuedGoal> _goals = new();
    private sealed record Archive(int Version, QueuedGoal[] Goals);
    public QueuedGoalStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "queued-goals.json"));
        _file = new AtomicStateFile(_path);
        EnsureLocalFile();
        using var input = _file.Open();
        if (input is null) return;
        try
        {
            if (input.Length > MaxBytes) throw new JsonException();
            var archive = JsonSerializer.Deserialize<Archive>(input);
            if (archive is null || archive.Version != 1 || archive.Goals is null ||
                archive.Goals.Length > Capacity || archive.Goals.Select(g => g?.Id).Distinct().Count() != archive.Goals.Length)
                throw new JsonException();
            foreach (var goal in archive.Goals)
            {
                if (goal is null || goal.Id == Guid.Empty || goal.ProjectId == Guid.Empty ||
                    goal.SessionId == Guid.Empty || goal.AfterRevision < 0 || string.IsNullOrWhiteSpace(goal.Goal) ||
                    goal.Goal.Length > RoomService.MaxGoal || goal.Goal != goal.Goal.Trim() ||
                    !_goals.TryAdd((goal.ProjectId, goal.SessionId), goal))
                    throw new JsonException();
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { throw new IOException("대기 목표 저장 파일을 읽을 수 없습니다. 원본은 변경되지 않았습니다."); }
    }

    public QueuedGoal? Get(Guid project, Guid session) => _goals.GetValueOrDefault((project, session));

    public QueuedGoal Enqueue(RoomState room, Guid project, Guid session, string goal)
    {
        if (!QueuedGoalPolicy.CanQueue(room, project, session))
            throw new InvalidOperationException("다른 세션의 진행 중인 협업이 있어야 대기 등록할 수 있습니다.");
        goal = goal?.Trim() ?? "";
        if (goal.Length is 0 or > RoomService.MaxGoal || _goals.Count >= Capacity || Get(project, session) != null)
            throw new InvalidOperationException("대기 목표의 길이, 저장 한도 또는 기존 등록을 확인하세요.");
        var entry = new QueuedGoal(Guid.NewGuid(), project, session, room.Revision, goal);
        var next = new Dictionary<(Guid, Guid), QueuedGoal>(_goals) { [(project, session)] = entry };
        Commit(next);
        return entry;
    }

    // Check the exact pending identity so a stale UI event cannot remove a newer request.
    public void Remove(QueuedGoal expected)
    {
        if (Get(expected.ProjectId, expected.SessionId) != expected)
            throw new InvalidOperationException("대기 목표가 변경되었습니다. 다시 확인하세요.");
        var next = new Dictionary<(Guid, Guid), QueuedGoal>(_goals);
        next.Remove((expected.ProjectId, expected.SessionId));
        Commit(next);
    }

    private void EnsureLocalFile()
    {
        var file = new FileInfo(_path);
        if (file.LinkTarget != null || file.Exists && (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > MaxBytes))
            throw new IOException("대기 목표 저장 파일을 확인하세요.");
    }

    private void Commit(Dictionary<(Guid Project, Guid Session), QueuedGoal> next)
    {
        EnsureLocalFile();
        _file.Write(output => JsonSerializer.Serialize(output, new Archive(1, next.Values.ToArray())), false);
        _goals = next;
    }
}
