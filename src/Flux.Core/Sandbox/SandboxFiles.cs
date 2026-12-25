using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Flux.Core.Sandbox;

internal static class SandboxFiles
{
    public const int MaxFiles = 64, MaxFileBytes = 2 * 1024 * 1024, MaxTotalBytes = 16 * 1024 * 1024,
        MaxDirectoryDepth = 8, MaxEntries = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".yaml", ".yml", ".toml", ".csv", ".tsv", ".xml",
        ".html", ".css", ".js", ".ts", ".tsx", ".jsx", ".py", ".cs", ".csproj", ".sln", ".razor",
        ".java", ".c", ".h", ".cpp", ".hpp", ".rs", ".go", ".sql", ".sh", ".ps1", ".bat", ".cmd",
        ".rb", ".swift", ".kt", ".kts", ".fs", ".fsproj", ".vue", ".svelte", ".graphql",
        ".proto", ".ini", ".cfg", ".conf", ".properties", ".axaml", ".xaml", ".props", ".targets", ".gradle"
    };
    private static readonly HashSet<string> Reserved = new(
        new[] { "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$" }
        .Concat(new[] { "COM", "LPT" }.SelectMany(p => "123456789\u00b9\u00b2\u00b3".Select(c => p + c))),
        StringComparer.OrdinalIgnoreCase);

    public static string Relative(string path, bool mustBeFile = true)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path.Contains('\\') ||
            path.StartsWith('/') || Path.IsPathRooted(path))
            throw new IOException("안전하지 않은 상대 경로입니다.");
        var parts = path.Split('/');
        if (parts.Length > MaxDirectoryDepth) throw new IOException("폴더 깊이 제한 초과.");
        foreach (var part in parts)
            if (part.Length is 0 or > 100 || part.StartsWith('.') || part.EndsWith('.') ||
                char.IsWhiteSpace(part[0]) || char.IsWhiteSpace(part[^1]) || part.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format || "<>:\"|?*".Contains(c)) ||
                Reserved.Contains(part.Split('.')[0]) || !part.IsNormalized(NormalizationForm.FormC))
                throw new IOException($"허용되지 않는 경로 요소: {part}");
        if (mustBeFile && !Exts.Contains(Path.GetExtension(parts[^1])) &&
            parts[^1] is not ("Dockerfile" or "Makefile" or "LICENSE" or "README"))
            throw new IOException($"허용되지 않는 파일 형식: {parts[^1]}");
        return string.Join('/', parts);
    }

    public static string Join(string root, string relative, bool mustBeFile = true)
    {
        relative = Relative(relative, mustBeFile);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return Within(root, path) ? path : throw new IOException("작업 폴더 외부 경로입니다.");
    }

    public static bool Within(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var mode = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(root, mode) || path.StartsWith(
            root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar, mode);
    }

    public static bool IsLocalAbsolutePath(string path) => Path.IsPathFullyQualified(path) &&
        (!OperatingSystem.IsWindows() || (!path.StartsWith(@"\\") && !path.StartsWith("//")));

    public static void CheckNoLinks(string path, bool allowMissingLeaf = false)
    {
        path = Path.GetFullPath(path);
        var root = Path.GetPathRoot(path) ?? throw new IOException("절대 경로가 필요합니다.");
        var current = root;
        var rest = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < rest.Length; i++)
        {
            current = Path.Combine(current, rest[i]);
            FileAttributes attrs;
            try { attrs = File.GetAttributes(current); }
            catch (FileNotFoundException) when (allowMissingLeaf) { return; }
            catch (DirectoryNotFoundException) when (allowMissingLeaf) { return; }
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException($"링크 또는 장치 경로는 허용되지 않습니다: {rest[i]}");
            if (i != rest.Length - 1 && (attrs & FileAttributes.Directory) == 0)
                throw new IOException("상위 경로는 폴더여야 합니다.");
        }
    }

    public static byte[] ReadText(string path)
    {
        CheckNoLinks(path);
        CheckRegular(path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 0 || info.Length > MaxFileBytes)
            throw new IOException("파일 크기 제한 초과 또는 일반 파일 아님.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (OperatingSystem.IsWindows()) CheckWindowsLinks(stream.SafeFileHandle);
        using var bufferStream = new MemoryStream((int)info.Length);
        var buffer = new byte[16 * 1024];
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (bufferStream.Length + count > MaxFileBytes) throw new IOException("파일 크기 제한 초과.");
            bufferStream.Write(buffer, 0, count);
        }
        var bytes = bufferStream.ToArray();
        if (bytes.Length != info.Length || stream.Length != bytes.Length)
            throw new IOException("검증 중 파일 크기가 변경되었습니다.");
        var value = StrictUtf8.GetString(bytes);
        if (value.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r')))
            throw new IOException("이진 데이터 또는 제어 문자는 허용되지 않습니다.");
        return bytes;
    }

    public static SandboxManifest CopyInputs(string destination, IReadOnlyList<SandboxInputFile> inputs)
    {
        if (inputs.Count > MaxFiles) throw new IOException("입력 파일 개수 제한 초과.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var input in inputs)
        {
            var relative = Relative(input.RelativePath);
            if (!unique.Add(relative)) throw new IOException("중복 입력 경로입니다.");
            if (!IsLocalAbsolutePath(input.SourcePath)) throw new IOException("입력 원본은 로컬 절대 경로여야 합니다.");
            Relative(Path.GetFileName(input.SourcePath)); // no disguised hidden/unsafe source filename
            if (Path.GetFullPath(input.SourcePath).Split(Path.DirectorySeparatorChar)
                .Any(p => new[] { ".git", ".ssh", ".aws", ".codex", ".agents" }.Contains(p, StringComparer.OrdinalIgnoreCase)))
                throw new IOException("비밀 또는 원격 인증 폴더의 파일은 입력할 수 없습니다.");
            var bytes = ReadText(input.SourcePath);
            if ((total += bytes.Length) > MaxTotalBytes) throw new IOException("입력 용량 제한 초과.");
            WriteNew(Join(destination, relative), bytes);
        }
        return Scan(destination, allowEmpty: true);
    }

    public static SandboxManifest Scan(string root, bool allowEmpty = false, string? copyTo = null)
    {
        CheckNoLinks(root);
        var files = ImmutableArray.CreateBuilder<SandboxFile>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        int entries = 0;
        void Walk(string directory)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++entries > MaxEntries) throw new IOException("출력 항목 개수 제한 초과.");
                var relative = Path.GetRelativePath(root, item).Replace(Path.DirectorySeparatorChar, '/');
                var attrs = File.GetAttributes(item);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException("출력에 링크 또는 장치가 포함되어 있습니다.");
                var directoryItem = (attrs & FileAttributes.Directory) != 0;
                Relative(relative, mustBeFile: !directoryItem);
                if (!unique.Add(relative)) throw new IOException("대소문자 충돌 경로입니다.");
                if (directoryItem) { Walk(item); continue; }
                if (files.Count >= MaxFiles) throw new IOException("출력 파일 개수 제한 초과.");
                var bytes = ReadText(item);
                if ((total += bytes.Length) > MaxTotalBytes) throw new IOException("출력 용량 제한 초과.");
                files.Add(new SandboxFile(relative, bytes.Length, Hash(bytes)));
                if (copyTo is not null) WriteNew(Join(copyTo, relative), bytes);
            }
        }
        Walk(root);
        if (!allowEmpty && files.Count == 0) throw new IOException("생성된 검증 가능 파일이 없습니다.");
        var sorted = files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToImmutableArray();
        return new SandboxManifest(sorted, Fingerprint(sorted), total);
    }

    // During execution, do not descend output subdirectories that a
    // non-cooperative container could replace with symlinks between checks.
    // This is only an immediate top-level growth guard, not a filesystem quota.
    public static void CheckGrowth(string root)
    {
        long total = 0;
        int entries = 0;
        foreach (var item in Directory.EnumerateFileSystemEntries(root))
        {
            if (++entries > MaxEntries) throw new IOException("출력 항목 개수 제한 초과.");
            var attrs = File.GetAttributes(item);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("출력 링크/장치 발견.");
            if ((attrs & FileAttributes.Directory) == 0)
            {
                var size = new FileInfo(item).Length;
                if (size < 0 || size > MaxFileBytes || (total += size) > MaxTotalBytes)
                    throw new IOException("출력 용량 제한 초과.");
            }
        }
    }

    public static void WriteNew(string path, byte[] bytes)
    {
        CheckNoLinks(path, allowMissingLeaf: true);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CheckNoLinks(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        using var stream = new FileStream(path, options);
        stream.Write(bytes); stream.Flush(true);
    }

    public static string Fingerprint<T>(T value) => Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // Check regular file and reject hardlink before opening. Linux statx uses fixed ABI.
    private static void CheckRegular(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("일반 파일만 허용됩니다.");
            return;
        }
        ushort mode; uint links;
        if (OperatingSystem.IsLinux())
        {
            const uint mask = 0x205;
            if (LinuxStatx(-100, path, 0x100, mask, out var stat) != 0 || (stat.Mask & mask) != mask)
                throw new IOException("일반 파일 여부를 확인할 수 없습니다.");
            (mode, links) = (stat.Mode, stat.Links);
        }
        else if (OperatingSystem.IsMacOS())
        {
            DarwinStat stat;
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinLstat64(path, out stat) : DarwinLstat(path, out stat);
            if (result != 0) throw new IOException("일반 파일 여부를 확인할 수 없습니다.");
            (mode, links) = (stat.Mode, stat.Links);
        }
        else throw new PlatformNotSupportedException("이 OS의 일반 파일 검증은 아직 지원하지 않습니다.");
        if ((mode & 0xF000) != 0x8000 || links != 1) throw new IOException("일반 파일이 아니거나 하드링크입니다.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx { [FieldOffset(0)] public uint Mask; [FieldOffset(16)] public uint Links; [FieldOffset(28)] public ushort Mode; }
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx stat);
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat { [FieldOffset(4)] public ushort Mode; [FieldOffset(6)] public ushort Links; }
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int DarwinLstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int DarwinLstat64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [StructLayout(LayoutKind.Sequential)]
    private struct WinFileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out WinFileInfo info);
    private static void CheckWindowsLinks(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Device | (uint)FileAttributes.Directory)) != 0)
            throw new IOException("일반 파일 여부를 확인할 수 없거나 하드링크입니다.");
    }
}
