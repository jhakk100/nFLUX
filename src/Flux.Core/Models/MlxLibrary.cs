namespace Flux.Core.Models;

internal static class MlxLibrary
{
    internal static void EnsureNew(string path)
    {
        ModelLibrary.EnsureNew(path);
        var name = Path.GetFileName(path);
        if (Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!)
            .Any(entry => name.Equals(Path.GetFileName(entry), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("같은 이름의 MLX 항목이 이미 있습니다.");
    }

    internal static List<MlxBundleFile> Entries(string directory, bool allowDocs, CancellationToken ct)
    {
        ModelLibrary.ValidateFolder(directory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<MlxBundleFile>();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if (!ModelLibrary.Regular(file) || !names.Add(file.Name) || names.Count > MlxLayout.MaxEntries)
                throw MlxLayout.Unsupported();
            if (allowDocs && MlxLayout.Ignore(file.Name)) continue;
            files.Add(new(file.Name, file.Length, null));
        }
        return files;
    }

    internal static LocalMlxBundle Validate(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        directory = ModelLibrary.ValidateFolder(directory);
        if (directory.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) throw MlxLayout.Unsupported();
        try
        {
            var files = MlxLayout.Files(Entries(directory, true, ct));
            var validation = new MlxValidation(null, files);
            foreach (var file in files) validation.Read(directory, file, ct);
            ct.ThrowIfCancellationRequested();
            return new(directory, MlxBundleState.Complete, files.Sum(f => f.SizeBytes), validation.Finish(), files);
        }
        catch (Exception ex) when (MlxValidation.Malformed(ex)) { throw MlxLayout.Unsupported(); }
    }

    internal static LocalMlxBundle[] List(string folder, CancellationToken ct, ISet<string>? references = null)
    {
        folder = ModelLibrary.ValidateFolder(folder);
        if (!Directory.Exists(folder)) return [];
        var result = new List<LocalMlxBundle>();
        foreach (var directory in Directory.EnumerateDirectories(folder))
        {
            ct.ThrowIfCancellationRequested();
            if (references?.Contains(directory) == true) continue;
            var name = Path.GetFileName(directory);
            if (!name.StartsWith("mlx-", StringComparison.Ordinal)) continue;
            bool partial = name.Length > 42 && name.EndsWith(".part", StringComparison.Ordinal) &&
                name[..^38].EndsWith(".mlx", StringComparison.Ordinal) && name[^38] == '.' &&
                Guid.TryParseExact(name.AsSpan(name.Length - 37, 32), "N", out _);
            if (!partial && !name.EndsWith(".mlx", StringComparison.Ordinal)) continue;
            try
            {
                if (!partial) result.Add(Validate(directory, ct));
                else
                {
                    var fragments = Entries(directory, false, ct);
                    result.Add(new(directory, MlxBundleState.Partial, fragments.Sum(f => f.SizeBytes),
                        null, fragments.AsReadOnly()));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException ||
                MlxValidation.Malformed(ex))
            {
                result.Add(new(directory, MlxBundleState.Invalid, 0, null, Array.Empty<MlxBundleFile>()));
            }
        }
        ct.ThrowIfCancellationRequested();
        return result.OrderBy(b => b.FullPath, StringComparer.Ordinal).ToArray();
    }
}
