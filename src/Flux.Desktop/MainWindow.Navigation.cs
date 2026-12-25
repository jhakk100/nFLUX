using System.Text.Json;
using System.Text.Json.Serialization;
using Flux.Core;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    // A navigation hint only. Never persist drafts, titles, paths or routing decisions here.
    private sealed record NavigationSelection(
        [property: JsonRequired] int Version,
        [property: JsonRequired] Guid ProjectId,
        [property: JsonRequired] Guid SessionId,
        [property: JsonRequired] bool Shared);

    private static NavigationSelection ResolveSelection(FluxSnapshot snapshot, NavigationSelection? saved)
    {
        if (saved is not { Version: 1 } || saved.ProjectId == Guid.Empty ||
            !snapshot.Projects.Any(p => p.Id == saved.ProjectId)) saved = null;
        var project = saved?.ProjectId ?? snapshot.Projects.FirstOrDefault()?.Id ?? Guid.Empty;
        var shared = saved?.Shared ?? false;
        if (project == Guid.Empty) return new(1, Guid.Empty, Guid.Empty, false);
        var visible = snapshot.Sessions.Where(s => s.ProjectId == project && s.IsShared == shared);
        var session = saved == null ? null : visible.FirstOrDefault(s => s.Id == saved.SessionId);
        return new(1, project, (session ?? visible.FirstOrDefault())?.Id ?? Guid.Empty, shared);
    }

    private static NavigationSelection? ReadSelection()
    {
        try
        {
            var file = new FileInfo(ProfilePath("navigation.json"));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                file.Length is < 1 or > 1024) return null;
            using var input = file.OpenRead();
            Span<byte> bytes = stackalloc byte[(int)file.Length];
            input.ReadExactly(bytes);
            return JsonSerializer.Deserialize<NavigationSelection>(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void SaveSelection()
    {
        if (_projectId == Guid.Empty) return;
        var path = ProfilePath("navigation.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (new FileInfo(path).LinkTarget != null) return;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temp, options))
                JsonSerializer.Serialize(output, new NavigationSelection(1, _projectId, _sessionId, _sharedTab));
            File.Move(temp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Saving the optional selection must not interfere with shutdown.
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
