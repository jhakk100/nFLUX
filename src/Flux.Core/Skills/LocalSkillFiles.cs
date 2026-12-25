using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Flux.Core.Skills;

internal static class LocalSkillFiles
{
    public const int MaxSelectedBytes = 20 * 1024 * 1024;
    public const int MaxArtifactBytes = 20 * 1024 * 1024;

    public static async Task<byte[]> ReadSelectedAsync(string path, string[] extensions, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || !Path.IsPathFullyQualified(path) ||
            path.Any(char.IsControl) || !extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
            path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(p => p is "." or ".."))
            throw new SkillInputException("사용자가 선택한 지원 형식의 로컬 절대 파일 경로만 허용됩니다.");
        if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\") || path.StartsWith("//") ||
            path[2..].Contains(':')))
            throw new SkillInputException("네트워크·장치·대체 데이터 스트림 경로는 허용되지 않습니다.");
        path = Path.GetFullPath(path);
        if (path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => new[] { ".ssh", ".aws", ".codex", ".agents", ".git", ".gnupg" }.Contains(p, StringComparer.OrdinalIgnoreCase)))
            throw new SkillInputException("인증·비밀 설정·내부 저장 경로는 읽을 수 없습니다.");
        NoLinks(path);
        Regular(path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaxSelectedBytes)
            throw new SkillInputException("빈 파일 또는 20 MiB를 초과한 파일은 읽을 수 없습니다.");
        // Share.Read prevents normal concurrent writers on Windows. Local adversarial
        // path replacement is outside this MVP's trusted-host threat model.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            32 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (OperatingSystem.IsWindows()) WindowsRegular(stream.SafeFileHandle);
        using var bytes = new MemoryStream((int)info.Length);
        var buffer = new byte[32 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + read > MaxSelectedBytes)
                throw new SkillInputException("파일 크기 제한을 초과했습니다.");
            bytes.Write(buffer, 0, read);
        }
        if (bytes.Length != info.Length || stream.Length != bytes.Length)
            throw new SkillInputException("읽는 동안 파일 크기가 변경되었습니다.");
        return bytes.ToArray();
    }

    public static async Task<string> SaveArtifactAsync(string extension, byte[] bytes, CancellationToken ct)
    {
        if (extension is not (".pdf" or ".png" or ".svg") ||
            bytes.Length is <= 0 or > MaxArtifactBytes)
            throw new SkillInputException("출력 파일 형식 또는 크기가 제한을 초과했습니다.");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local) || !Path.IsPathFullyQualified(local) ||
            OperatingSystem.IsWindows() && local.StartsWith(@"\\"))
            throw new SkillInputException("로컬 앱 저장 위치를 확인할 수 없습니다.");
        var root = Path.Combine(local, "FLUX2", "Artifacts", "LocalSkills");
        NoLinks(root, allowMissing: true);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        NoLinks(root);

        var target = Path.Combine(root, $"skill-{Guid.NewGuid():N}{extension}");
        var created = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.Asynchronous | FileOptions.WriteThrough };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(target, options))
            {
                created = true;
                await stream.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            NoLinks(target);
            var readback = await ReadSelectedAsync(target, [extension], ct).ConfigureAwait(false);
            if (readback.Length != bytes.Length || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(readback), SHA256.HashData(bytes)))
                throw new SkillInputException("생성 파일의 저장 후 검증이 실패했습니다.");
            created = false;
            return target;
        }
        finally
        {
            if (created)
            {
                // Delete only the newly created private staging artifact, never user input/project files.
                try { NoLinks(target); File.Delete(target); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (SkillInputException) { }
            }
        }
    }

    private static void NoLinks(string path, bool allowMissing = false)
    {
        var root = Path.GetPathRoot(path) ?? throw new SkillInputException("절대 경로가 필요합니다.");
        var current = root;
        var rest = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < rest.Length; i++)
        {
            current = Path.Combine(current, rest[i]);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) when (allowMissing) { return; }
            catch (DirectoryNotFoundException) when (allowMissing) { return; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new SkillInputException("심볼릭 링크·재분석 지점·장치 경로는 읽거나 쓸 수 없습니다.");
            if (i != rest.Length - 1 && (attributes & FileAttributes.Directory) == 0)
                throw new SkillInputException("상위 경로가 일반 폴더가 아닙니다.");
        }
    }

    private static void Regular(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw new SkillInputException("일반 파일만 읽을 수 있습니다.");
            return;
        }
        ushort mode; uint links;
        if (OperatingSystem.IsLinux())
        {
            const uint mask = 0x205;
            if (LinuxStatx(-100, path, 0x100, mask, out var stat) != 0 || (stat.Mask & mask) != mask)
                throw new SkillInputException("일반 파일 여부를 확인할 수 없습니다.");
            (mode, links) = (stat.Mode, stat.Links);
        }
        else if (OperatingSystem.IsMacOS())
        {
            DarwinStat stat;
            var rc = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinLstat64(path, out stat) : DarwinLstat(path, out stat);
            if (rc != 0) throw new SkillInputException("일반 파일 여부를 확인할 수 없습니다.");
            (mode, links) = (stat.Mode, stat.Links);
        }
        else throw new SkillInputException("현재 OS의 일반 파일 검증을 지원하지 않습니다.");
        if ((mode & 0xf000) != 0x8000 || links != 1)
            throw new SkillInputException("일반 파일이 아니거나 하드링크입니다.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx { [FieldOffset(0)] public uint Mask; [FieldOffset(16)] public uint Links; [FieldOffset(28)] public ushort Mode; }
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out Statx stat);
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat { [FieldOffset(4)] public ushort Mode; [FieldOffset(6)] public ushort Links; }
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int DarwinLstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int DarwinLstat64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [StructLayout(LayoutKind.Sequential)]
    private struct WinInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out WinInfo info);
    private static void WindowsRegular(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Device | (uint)FileAttributes.Directory)) != 0)
            throw new SkillInputException("일반 파일 여부를 확인할 수 없거나 하드링크입니다.");
    }
}
