namespace Flux.Core.Models;

internal static class ModelLibrary
{
    internal static string ValidateFolder(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            directory.StartsWith(@"\\", StringComparison.Ordinal) || directory.StartsWith("//", StringComparison.Ordinal) ||
            directory.Any(char.IsControl) || directory.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar })
                .Any(p => p is "." or ".."))
            throw new ArgumentException("로컬 보관함의 절대 경로를 지정하세요.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (full == Path.GetPathRoot(full) || (OperatingSystem.IsWindows() &&
            (full.AsSpan(2).Contains(':') || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)))
            throw new ArgumentException("드라이브 안의 로컬 폴더를 선택하세요.");
        for (var current = new DirectoryInfo(full); current != null; current = current.Parent)
        {
            if (current.LinkTarget != null || (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException("연결된 폴더를 보관함으로 사용할 수 없습니다.");
            if (File.Exists(current.FullName)) throw new IOException("보관함 경로에 일반 파일이 있습니다.");
        }
        return full;
    }

    internal static void EnsureNew(string path)
    {
        if (File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null)
            throw new IOException("같은 이름의 파일 또는 폴더가 이미 있습니다. 덮어쓰지 않았습니다.");
    }

    internal static long FreeBytes(string path) =>
        new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : path).AvailableFreeSpace;

    internal static bool Regular(FileInfo file) => file.Exists && file.LinkTarget == null &&
        (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;

    internal static LocalModel[] List(string folder, CancellationToken ct)
    {
        folder = ValidateFolder(folder);
        if (!Directory.Exists(folder)) return [];
        var files = new List<LocalModel>();
        Span<byte> header = stackalloc byte[4];
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if (!HubMetadata.SingleModel(file.Name)) continue;
            try
            {
                if (!Regular(file) || file.Length < 24) continue;
                using var stream = File.OpenRead(path);
                stream.ReadExactly(header);
                if (!header.SequenceEqual("GGUF"u8)) continue;
                files.Add(new(file.Name, file.FullName, file.Length, HubMetadata.Quantization(file.Name), file.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A concurrent or inaccessible file. */ }
        }
        ct.ThrowIfCancellationRequested();
        return files.OrderByDescending(f => f.LastModified).ThenBy(f => f.FileName, StringComparer.Ordinal).ToArray();
    }
}
