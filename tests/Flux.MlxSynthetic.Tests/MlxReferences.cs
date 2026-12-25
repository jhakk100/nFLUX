using Flux.Core.Connections;
using Flux.Core.Models;

internal static class MlxReferences
{
    private const string Shard = "model-00002-of-00002.safetensors";

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Unexpected MLX reference state");
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static string Write(FixtureHandler f, string? folder = null)
    {
        f.Gemma4();
        folder ??= f.Folder + "-external";
        Directory.CreateDirectory(folder);
        foreach (var (name, data) in f.Files) File.WriteAllBytes(Path.Combine(folder, name), data);
        return folder;
    }

    internal static async Task Lifecycle(FixtureHandler fixture)
    {
        using var f = fixture;
        IMlxReferenceCatalog refs = f.Catalog;
        IMlxCatalog catalog = f.Catalog;
        var path = Write(f);
        var managed = Write(f, Path.Combine(f.Folder, "mlx-managed.mlx"));
        Check((await catalog.ListLocalMlxAsync()).Single().ReferenceId == null);
        await Reject<UnauthorizedAccessException>(() => refs.ImportLocalMlxAsync(path));
        await Reject<OperationCanceledException>(() => refs.ImportLocalMlxAsync(path, true, new(true)));
        await Reject<InvalidOperationException>(() => refs.ImportLocalMlxAsync(managed, true));
        var bundle = await refs.ImportLocalMlxAsync(path + Path.DirectorySeparatorChar, true);
        var id = bundle.ReferenceId!.Value;
        Check(id != Guid.Empty && !bundle.CanRun && bundle.FullPath == path && bundle.ModelType == "gemma4" &&
            bundle.State == MlxBundleState.Complete && bundle.Files.All(x => x.Sha256 == null));
        Check(!System.Text.Json.JsonSerializer.Serialize(bundle).Contains("ReferenceId"));
        Check((await refs.ImportLocalMlxAsync(path, true)).ReferenceId == id);
        var listed = await catalog.ListLocalMlxAsync();
        Check(listed.Length == 2 && listed.Single(b => b.ReferenceId == null).FullPath == managed &&
            listed.Single(b => b.ReferenceId == id).State == MlxBundleState.Complete);
        Check((await catalog.ValidateLocalMlxAsync(path, true)).ReferenceId == id);
        await Reject<UnauthorizedAccessException>(() => refs.ResolveLocalMlxAsync(id));
        await Reject<OperationCanceledException>(() => refs.ResolveLocalMlxAsync(id, true, new(true)));
        Check((await refs.ResolveLocalMlxAsync(id, true)).FullPath == path);
        using var other = new FixtureHandler(f.Folder, "fixture/other", new string('b', 40));
        Check((await other.Catalog.ListLocalMlxAsync()).Single().FullPath == managed);
        await Reject<InvalidOperationException>(() => other.Catalog.ResolveLocalMlxAsync(id, true));
        var settings = f.Folder + "-runtime.json";
        RuntimeSetupService Setup() => new(f.Folder + "-runtime", settings);
        await Reject<UnauthorizedAccessException>(() => Task.FromResult(Setup().RememberMlxFolder(path)));
        Check(!File.Exists(settings) && Setup().RememberMlxFolder(bundle.FullPath, true));
        var restarted = Setup();
        var hint = restarted.SavedMlxFolders().Single();
        Check(hint == path && !File.ReadAllText(settings).Contains(id.ToString()) &&
            !restarted.RememberMlxFolder(path, true) && (await other.Catalog.ListLocalMlxAsync()).Length == 1);
        await Reject<UnauthorizedAccessException>(() => other.Catalog.ImportLocalMlxAsync(hint));
        var restored = await other.Catalog.ImportLocalMlxAsync(hint, true);
        Check(restored.ReferenceId is Guid fresh && fresh != id && !restored.CanRun &&
            (await other.Catalog.ResolveLocalMlxAsync(fresh, true)).FullPath == path &&
            other.Catalog.RemoveLocalMlxReference(fresh, true));
        Check(restarted.ForgetMlxFolder(hint, true) && Setup().SavedMlxFolders().Length == 0);
        Console.WriteLine("PASS restarted MLX folder hint, fresh opt-in import, new ID, revalidation and forget");
        await Reject<UnauthorizedAccessException>(() => Task.FromResult(refs.RemoveLocalMlxReference(id)));
        Check(refs.RemoveLocalMlxReference(id, true) && !refs.RemoveLocalMlxReference(id, true));
        Check((await catalog.ListLocalMlxAsync()).Single().FullPath == managed &&
            f.Catalog.ModelsDirectory == f.Folder && Directory.GetFileSystemEntries(f.Folder).Length == 1);
        Check(f.Files.All(e => File.ReadAllBytes(Path.Combine(path, e.Key)).SequenceEqual(e.Value)));
        Check((await refs.ImportLocalMlxAsync(path, true)).ReferenceId != id);
        await Reject<InvalidOperationException>(() => refs.ResolveLocalMlxAsync(id, true));
        Check(f.Requests.Count == 0 && other.Requests.Count == 0);
    }

    internal static async Task GemmaScale(FixtureHandler fixture)
    {
        using var f = fixture;
        const int perShard = 1448;
        var map = new Dictionary<string, string>();
        foreach (var name in f.Files.Keys.Where(n => n.EndsWith(".safetensors")).ToArray())
        {
            var header = new Dictionary<string, object>();
            for (int i = 0; i < perShard; i++)
            {
                var key = "synthetic." + map.Count;
                map.Add(key, name);
                header.Add(key, new { dtype = "U8", shape = new[] { 1 }, data_offsets = new[] { i, i + 1 } });
            }
            var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(header);
            var data = new byte[8 + json.Length + perShard];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data, json.Length);
            json.CopyTo(data, 8);
            f.Files[name] = data;
        }
        f.Files["model.safetensors.index.json"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { metadata = new { total_size = 2896 }, weight_map = map });
        var bundle = await f.Catalog.ImportLocalMlxAsync(Write(f), true);
        var checkedBundle = await f.Catalog.ResolveLocalMlxAsync(bundle.ReferenceId!.Value, true);
        Check(checkedBundle.ModelType == "gemma4" && !checkedBundle.CanRun && map.Count == 2896 &&
            checkedBundle.SizeBytes == f.Files.Values.Sum(v => v.Length) && f.Requests.Count == 0);
    }

    internal static async Task ManagedOverlap(FixtureHandler fixture)
    {
        using var f = fixture;
        var folder = f.Folder + "-new";
        var path = Write(f, Path.Combine(folder, "mlx-overlap.mlx"));
        var id = (await f.Catalog.ImportLocalMlxAsync(path, true)).ReferenceId!.Value;
        f.Catalog.SetModelsDirectory(folder, true);
        Check((await f.Catalog.ListLocalMlxAsync()).Single().ReferenceId == id);
        File.WriteAllText(Path.Combine(path, "README.md"), "synthetic");
        Check((await f.Catalog.ListLocalMlxAsync()).Single().State == MlxBundleState.Invalid);
        await Reject<InvalidDataException>(() => f.Catalog.ResolveLocalMlxAsync(id, true));
        f.Catalog.SetModelsDirectory(f.Folder, true);
        Check(f.Catalog.RemoveLocalMlxReference(id, true) && File.Exists(Path.Combine(path, "README.md")));
        Check(f.Requests.Count == 0);
    }

    internal static async Task Changed(FixtureHandler fixture)
    {
        using var f = fixture;
        var catalog = f.Catalog;
        var path = Write(f);
        var id = (await catalog.ImportLocalMlxAsync(path, true)).ReferenceId!.Value;
        var file = Path.Combine(path, Shard);
        var written = File.GetLastWriteTimeUtc(file);
        var replacement = File.ReadAllBytes(file);
        replacement[^1] ^= 1; // valid header, identical length and mtime, changed payload
        File.WriteAllBytes(file, replacement);
        File.SetLastWriteTimeUtc(file, written);
        await Reject<InvalidDataException>(() => catalog.ResolveLocalMlxAsync(id, true));
        await Reject<InvalidDataException>(() => catalog.ValidateLocalMlxAsync(path, true));
        await Reject<InvalidDataException>(() => catalog.ImportLocalMlxAsync(path, true));
        File.Delete(file);
        var invalid = (await catalog.ListLocalMlxAsync()).Single();
        Check(invalid.ReferenceId == id && invalid.State == MlxBundleState.Invalid && !invalid.CanRun);
        await Reject<InvalidDataException>(() => catalog.ResolveLocalMlxAsync(id, true));
        Directory.Move(path, path + "-moved");
        Check((await catalog.ListLocalMlxAsync()).Single().State == MlxBundleState.Invalid);
        await Reject<ArgumentException>(() => catalog.ResolveLocalMlxAsync(id, true));
        Check(catalog.RemoveLocalMlxReference(id, true) && Directory.Exists(path + "-moved"));
        Check(f.Requests.Count == 0);
    }

    internal static async Task Boundaries(FixtureHandler fixture)
    {
        using var f = fixture;
        var path = Write(f);
        var catalog = f.Catalog;
        foreach (var invalid in new[] { "relative", "https://invalid.example/test", "//invalid.example/folder",
            @"\\invalid.example\share", Path.Combine(path, "..", Path.GetFileName(path)) })
            await Reject<IOException>(() => catalog.ImportLocalMlxAsync(invalid, true));
        await Reject<IOException>(() => catalog.ImportLocalMlxAsync(Write(f, path + ".part"), true));
        var script = Path.Combine(path, "loader.py");
        File.WriteAllText(script, "# synthetic only");
        await Reject<InvalidDataException>(() => catalog.ImportLocalMlxAsync(path, true));
        File.Delete(script);
        File.WriteAllText(Path.Combine(path, "tokenizer_config.json"), """{"custom_code":"untrusted"}""");
        await Reject<InvalidDataException>(() => catalog.ImportLocalMlxAsync(path, true));
        Write(f);
        File.Delete(Path.Combine(path, Shard));
        await Reject<InvalidDataException>(() => catalog.ImportLocalMlxAsync(path, true));
        Write(f);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path + "-link", path);
            await Reject<ArgumentException>(() => catalog.ImportLocalMlxAsync(path + "-link", true));
            var id = (await catalog.ImportLocalMlxAsync(path, true)).ReferenceId!.Value;
            File.CreateSymbolicLink(Path.Combine(path, "README.md"), Path.Combine(path, Shard));
            await Reject<IOException>(() => catalog.ResolveLocalMlxAsync(id, true));
            Check((await catalog.ListLocalMlxAsync()).Single().State == MlxBundleState.Invalid);
            Check(catalog.RemoveLocalMlxReference(id, true));
            await Reject<IOException>(() => catalog.ImportLocalMlxAsync(path, true));
        }
        Check((await catalog.ListLocalMlxAsync()).Length == 0 && f.Requests.Count == 0);
    }

    internal static async Task Revocation(FixtureHandler fixture)
    {
        using var f = fixture;
        var path = Write(f);
        var catalog = f.Catalog;
        var id = (await catalog.ImportLocalMlxAsync(path, true)).ReferenceId!.Value;
        // Hold the read queue so revocation deterministically precedes the pending validation.
        var queue = (SemaphoreSlim)typeof(ModelCatalog).GetField("_referenceReads",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(catalog)!;
        await queue.WaitAsync();
        try
        {
            var pending = catalog.ResolveLocalMlxAsync(id, true);
            Check(!pending.IsCompleted && catalog.RemoveLocalMlxReference(id, true));
            await Reject<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { queue.Release(); }
        Check((await catalog.ListLocalMlxAsync()).Length == 0 && File.Exists(Path.Combine(path, Shard)));
        Check(f.Requests.Count == 0);
    }
}
