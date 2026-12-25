using Flux.Core.Models;

internal sealed class CatalogDouble(string root) : IModelCatalog, IMlxCatalog
{
    internal const string Repo = "mlx-community/fixture-4bit";
    internal static readonly string Revision = new('b', 40);
    private static readonly HubModel Model = new(Repo, 61, 9, new[] { "mlx" }, null, false);
    private static readonly MlxBundleFile[] Files =
    {
        new("config.json", 256, null),
        new("tokenizer_config.json", 256, null),
        new("tokenizer.json", 512, null),
        new("model.safetensors", 3072, new string('c', 64))
    };
    internal readonly MlxManifest Manifest = new(Repo, Revision, "llama",
        $"mlx-mlx-community-fixture-4bit-{Revision}.mlx", Files, Files.Sum(f => f.SizeBytes));
    internal MlxManifest? InvalidManifest;
    internal int Searches, Details, Manifests, Downloads, Validations, Unexpected;
    internal MlxBundleState ValidationState = MlxBundleState.Complete;
    internal bool Block = true, Cancelled, Completed, PauseAfterCommit;
    internal HttpRequestException? DownloadFailure;
    internal TaskCompletionSource Published = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Requests => Searches + Details + Manifests + Downloads;
    internal string BundlePath => Path.Combine(root, Manifest.DirectoryName);
    public string ModelsDirectory => root;
    private Exception UnexpectedCall()
    {
        Unexpected++;
        return new InvalidOperationException("Unexpected catalog operation");
    }

    public void SetModelsDirectory(string directory, bool userApproved = false) => throw UnexpectedCall();
    public Task<LocalModel> DownloadAsync(HubModelFile file, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default) => throw UnexpectedCall();
    public Task<LocalModel[]> ListLocalAsync(CancellationToken ct = default) =>
        Task.FromResult(new[] { new LocalModel("original.gguf", Path.Combine(root, "original.gguf"),
            128, "Q4", DateTimeOffset.UnixEpoch) });

    public Task<HubModel[]> SearchAsync(string query, ModelFormat format = ModelFormat.Gguf,
        ModelSort sort = ModelSort.Downloads, int limit = 30, CancellationToken ct = default)
    {
        Searches++;
        if (format != ModelFormat.Mlx || query != "fixture") throw UnexpectedCall();
        return Task.FromResult(new[] { Model });
    }

    public Task<HubModelDetails> GetDetailsAsync(string repoId, CancellationToken ct = default)
    {
        Details++;
        if (repoId != Repo) throw UnexpectedCall();
        var weight = Files.Last();
        return Task.FromResult(new HubModelDetails(Model, Revision, "mit", new[] {
            new HubModelFile(Repo, Revision, weight.Path, weight.SizeBytes, "4bit", weight.Sha256,
                ModelFormat.Mlx, false, "Bundle only")
        }));
    }

    public Task<MlxManifest> GetMlxManifestAsync(string repoId, string revision, CancellationToken ct = default)
    {
        Manifests++;
        if (repoId != Repo || revision != Revision || Details == 0) throw UnexpectedCall();
        return Task.FromResult(InvalidManifest ?? Manifest);
    }

    public async Task<LocalMlxBundle> DownloadMlxAsync(MlxManifest manifest, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        Downloads++;
        if (!userApproved || !ReferenceEquals(manifest, Manifest) || Completed || progress == null) throw UnexpectedCall();
        progress.Report(new(ModelDownloadStage.Downloading, manifest.TotalBytes / 2, manifest.TotalBytes));
        if (DownloadFailure is { } failure) throw failure;
        try
        {
            if (Block) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { Cancelled = true; throw; }
        Directory.CreateDirectory(BundlePath);
        Completed = true;
        progress.Report(new(ModelDownloadStage.Completed, manifest.TotalBytes, manifest.TotalBytes));
        // The core's atomic move has succeeded. Cancellation now cannot undo its commit.
        if (PauseAfterCommit) await Published.Task;
        return Complete();
    }

    private LocalMlxBundle Complete() => new(BundlePath, MlxBundleState.Complete, Manifest.TotalBytes,
        Manifest.ModelType, Files);

    public Task<LocalMlxBundle[]> ListLocalMlxAsync(CancellationToken ct = default)
    {
        var bundles = new List<LocalMlxBundle>
        {
            new(Path.Combine(root, "mlx-broken.mlx"), MlxBundleState.Invalid, 0, null, Array.Empty<MlxBundleFile>()),
            new(Path.Combine(root, "mlx-incomplete.mlx." + new string('a', 32) + ".part"),
                MlxBundleState.Partial, Files[0].SizeBytes, null, Files.Take(1).ToArray())
        };
        if (Completed) bundles.Add(Complete() with { Files = Files.Select(f => f with { Sha256 = null }).ToArray() });
        return Task.FromResult(bundles.ToArray());
    }

    public Task<LocalMlxBundle> ValidateLocalMlxAsync(string directory, bool userApproved = false,
        CancellationToken ct = default)
    {
        Validations++;
        if (!userApproved || directory != BundlePath || !Completed) throw UnexpectedCall();
        return Task.FromResult(Complete() with { State = ValidationState });
    }
}
