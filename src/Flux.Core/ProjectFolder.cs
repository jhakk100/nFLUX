using System.Runtime.InteropServices;
using System.Text;

namespace Flux.Core;

/// <summary>
/// Validates a folder binding without reading contents or creating any directory.
/// Bindings are metadata, not authorizations for subsequent file access.
/// </summary>
internal static class ProjectFolder
{
    private const string Invalid = "사용자가 직접 선택한, 루트가 아닌 기존 로컬 일반 폴더만 연결할 수 있습니다.";
    // Persistence checks syntax only. A missing path or a path from a different
    // supported OS remains displayable, and is rechecked by the chooser API.
    internal static bool IsStoredPath(string? path)
    {
        if (path is null) return true;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 ||
            path.Any(char.IsControl) || path.StartsWith(@"\\") || path.StartsWith("//") ||
            path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(p => p is "." or ".."))
            return false;
        if (path.StartsWith('/')) return path.Length > 1 && !path.Contains('\\');
        return path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
            path[2] is '/' or '\\' && !path[2..].Contains(':') &&
            path[3..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .All(p => !p.EndsWith('.') && !p.EndsWith(' '));
    }

    public static string? Validate(string? path)
    {
        if (path is null) return null;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 ||
                path.Any(char.IsControl) || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\") || path.StartsWith("//") ||
                path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(p => p is "." or ".."))
                throw Bad();
            if (OperatingSystem.IsWindows())
            {
                // Reject UNC/device/stream path forms and Windows trailing-dot/space normalization aliases.
                if (path.Length < 3 || path[1] != ':' || !char.IsAsciiLetter(path[0]) ||
                    path[2..].Contains(':') ||
                    path[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                        .Any(p => p.EndsWith('.') || p.EndsWith(' ')))
                    throw Bad();
            }
            else if (path.Contains('\\')) throw Bad();

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.GetPathRoot(full) ?? throw Bad();
            if (full.Equals(Path.TrimEndingDirectorySeparator(root),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw Bad();
            if (OperatingSystem.IsWindows())
            {
                if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
                    throw Bad();
                var target = new StringBuilder(4096);
                if (QueryDosDevice(root[..2], target, target.Capacity) == 0 ||
                    !target.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
                    throw Bad(); // reject detectable substituted/redirected drive aliases
            }
            else
            {
                // Some Unix network mount types are exposed explicitly by DriveInfo.
                // This reads mount metadata, not the user's project contents.
                var mount = DriveInfo.GetDrives()
                    .Where(d => full == d.Name || full.StartsWith(
                        Path.EndsInDirectorySeparator(d.Name) ? d.Name : d.Name + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal))
                    .OrderByDescending(d => d.Name.Length).FirstOrDefault();
                if (mount?.DriveType == DriveType.Network) throw Bad();
            }

            // Inspect metadata only for every ancestor, before checking the leaf.
            // Do not follow detectable symlinks, junctions, or other reparse points.
            var current = root;
            foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.Directory) == 0 ||
                    (attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    new DirectoryInfo(current).LinkTarget is not null)
                    throw Bad();
            }
            if (OperatingSystem.IsWindows())
            {
                // Detect 8.3 short-name aliases without enumerating any folder.
                var longPath = new StringBuilder(4096);
                var length = GetLongPathName(full, longPath, (uint)longPath.Capacity);
                if (length == 0 || length >= longPath.Capacity ||
                    !full.Equals(longPath.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw Bad();
            }
            return full;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            throw Bad();
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int max);
    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint max);

    private static ArgumentException Bad() => new(Invalid, "userSelectedExistingFolder");
}
