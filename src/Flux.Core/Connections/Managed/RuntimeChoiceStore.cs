using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flux.Core.Connections;

// These are path hints and change detectors only. No permission, model content or reference IDs.
internal sealed record RuntimeChoice(string Path, string Sha256, string? CatalogSha256)
{
    public override string ToString() => "Runtime path hint";
}

internal sealed record RuntimeChoices(int Version, RuntimeChoice? Mlx, RuntimeChoice? Flm, string[] Folders)
{
    internal RuntimeChoice? For(ManagedEngineKind kind) => kind == ManagedEngineKind.MlxLm ? Mlx : Flm;
    internal RuntimeChoices Set(ManagedEngineKind kind, RuntimeChoice? value) =>
        kind == ManagedEngineKind.MlxLm ? this with { Mlx = value } : this with { Flm = value };
}

// The desktop already owns the profile's single-instance lock. Only explicit user actions write.
internal sealed class RuntimeChoiceStore(string file)
{
    private const int Limit = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new()
        { MaxDepth = 5, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static bool LocalSyntax(string path) =>
        !string.IsNullOrWhiteSpace(path) && ProjectFolder.IsStoredPath(path) && Path.IsPathFullyQualified(path) &&
        path.Split('/').ElementAtOrDefault(1)?.ToLowerInvariant() is not ("volumes" or "network" or "net" or "afs");

    // Only check syntax for saved folders. Reopening a model requires an explicitly approved import.
    private static void Validate(RuntimeChoices data)
    {
        static bool Hash(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigit);
        static bool Valid(RuntimeChoice? item) => item is null || (LocalSyntax(item.Path) && Hash(item.Sha256) &&
            (item.CatalogSha256 == null || Hash(item.CatalogSha256)));
        if (data.Version != 1 || !Valid(data.Mlx) || !Valid(data.Flm) || data.Folders is not { Length: <= 64 } ||
            !data.Folders.All(LocalSyntax) || data.Folders.Distinct(StringComparer.Ordinal).Count() != data.Folders.Length)
            throw new InvalidDataException();
    }

    // Check from the root down. Never follow a saved link before checking its ancestors.
    internal static bool Exists(string path, bool directory = false)
    {
        if (!LocalSyntax(path)) throw new InvalidDataException();
        var root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new InvalidDataException();
        string current = root;
        var parts = path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new InvalidDataException();
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileAttributes attr;
            try { attr = File.GetAttributes(current); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
            if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0 ||
                attr.HasFlag(FileAttributes.Directory) != (directory || i < parts.Length - 1))
                throw new InvalidDataException();
        }
        return true;
    }

    internal RuntimeChoices Read()
    {
        if (!Exists(file)) return new(1, null, null, []);
        if (new FileInfo(file).Length is <= 0 or > Limit) throw new InvalidDataException();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > Limit) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var data = JsonSerializer.Deserialize<RuntimeChoices>(bytes, Json) ?? throw new InvalidDataException();
        Validate(data);
        return data;
    }

    internal void Write(RuntimeChoices data, CancellationToken ct = default)
    {
        Validate(data);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        if (bytes.Length > Limit) throw new InvalidDataException();
        var folder = Path.GetDirectoryName(file)!;
        if (!Exists(folder, true)) throw new DirectoryNotFoundException();
        var temp = Path.Combine(folder, ".runtime-" + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        ct.ThrowIfCancellationRequested();
        bool created = false;
        try
        {
            using (var stream = new FileStream(temp, options))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            var replace = Exists(file);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, file, replace);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }
}
