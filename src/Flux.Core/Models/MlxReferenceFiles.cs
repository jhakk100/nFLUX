using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Flux.Core.Models;

// File identity is a cheap listing check. Only an explicit import/resolve reads payloads.
internal static class MlxReferenceFiles
{
    internal sealed record Stamp(string Name, long Length, DateTime Written, ulong Volume, ulong FileId,
        long ChangeSeconds = 0, long ChangeNanos = 0);

    internal static string LocalPath(string directory)
    {
        if (directory is null || !ProjectFolder.IsStoredPath(directory) || !Path.IsPathFullyQualified(directory))
            throw Unsafe();
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
            path.Split(Path.DirectorySeparatorChar).ElementAtOrDefault(1)?.ToLowerInvariant()
                is "volumes" or "network" or "net" or "afs")
            throw Unsafe();
        // ProjectFolder checks each ancestor from the root, including Windows drive aliases.
        return ProjectFolder.Validate(path) ?? throw Unsafe();
    }

    private static void LocalVolume(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed) throw Unsafe();
            return;
        }
        // Probe the actual mount, including file bind mounts, not just the root volume.
        var format = new DriveInfo(path).DriveFormat.ToLowerInvariant();
        if (format is not ("apfs" or "hfs" or "hfs+" or "ext2" or "ext3" or "ext4" or "xfs"
            or "btrfs" or "tmpfs" or "overlay" or "overlayfs" or "zfs")) throw Unsafe();
    }

    internal static Stamp[] Inspect(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LocalVolume(LocalPath(path));
        var files = new List<Stamp>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (info is not FileInfo file || !names.Add(info.Name) || names.Count > MlxLayout.MaxEntries ||
                (file.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0 ||
                !ModelLibrary.Regular(file) ||
                (MlxLayout.Ignore(file.Name) && file.Length > 32L << 20))
                throw Unsafe();
            LocalVolume(file.FullName);
            files.Add(Identity(file));
        }
        return files.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
    }

    internal static string[] Digests(string path, Stamp[] files, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var result = new string[files.Length];
        for (var i = 0; i < files.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var info = new FileInfo(Path.Combine(ModelLibrary.ValidateFolder(path), file.Name));
            if (!ModelLibrary.Regular(info) || Identity(info) != file) throw Changed();
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                1, FileOptions.SequentialScan);
            if (stream.Length != file.Length) throw Changed();
            for (long remaining = file.Length; remaining > 0;)
            {
                ct.ThrowIfCancellationRequested();
                int count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (count == 0) throw Changed();
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (stream.Length != file.Length) throw Changed();
            result[i] = Convert.ToHexString(hash.GetHashAndReset());
        }
        return result;
    }

    internal static InvalidDataException Changed() =>
        new("등록한 MLX 파일이 변경되었습니다. 참조 해제 후 원본을 다시 확인하세요.");
    private static IOException Unsafe() => new("내부 로컬 드라이브의 일반 MLX 폴더와 파일만 참조할 수 있습니다.");

    // Reject FIFOs, sockets and hard links before any parser opens an entry. Same native
    // layouts as LocalSkillFiles, extended with file IDs and Unix status change times.
    private static Stamp Identity(FileInfo file)
    {
        if (OperatingSystem.IsMacOS())
        {
            DarwinStat s;
            int rc = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinLstat64(file.FullName, out s) : DarwinLstat(file.FullName, out s);
            if (rc != 0 || (s.Mode & 0xf000) != 0x8000 || s.Links != 1) throw Unsafe();
            return new(file.Name, file.Length, file.LastWriteTimeUtc, s.Device, s.Id, s.Seconds, s.Nanos);
        }
        if (OperatingSystem.IsLinux())
        {
            const uint mask = 0x185; // TYPE | NLINK | CTIME | INO
            if (LinuxStatx(-100, file.FullName, 0x100, mask, out var s) != 0 || (s.Mask & mask) != mask ||
                (s.Mode & 0xf000) != 0x8000 || s.Links != 1) throw Unsafe();
            return new(file.Name, file.Length, file.LastWriteTimeUtc, s.Device, s.Id, s.Seconds, s.Nanos);
        }
        if (OperatingSystem.IsWindows())
        {
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!GetFileInformationByHandle(handle, out var s) || s.Links != 1 ||
                (s.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory |
                    FileAttributes.Device | FileAttributes.Offline)) != 0) throw Unsafe();
            return new(file.Name, file.Length, file.LastWriteTimeUtc, s.Volume, ((ulong)s.High << 32) | s.Low);
        }
        throw Unsafe();
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Id;
        [FieldOffset(64)] public long Seconds;
        [FieldOffset(72)] public long Nanos;
    }
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat")]
    private static extern int DarwinLstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);
    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64")]
    private static extern int DarwinLstat64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat stat);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Id;
        [FieldOffset(96)] public long Seconds;
        [FieldOffset(104)] public uint Nanos;
        [FieldOffset(136)] public ulong Device;
    }
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStatx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx stat);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinInfo
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, High, Low;
    }
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out WinInfo info);
}
