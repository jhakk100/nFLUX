using Flux.Core.Models;

// Sizes are metadata only. This catalog must never load weights or write files.
internal sealed class FitCatalog(string root, bool diverse = false) : IModelCatalog
{
    internal const long GiB = 1L << 30;
    internal const string Repo = "mock/fit-GGUF";
    internal const string BigRepo = "mock/large-GGUF";
    internal const string Small = "fit-Q4_K_M.gguf";
    internal const string Large = "fit-Q8_0.gguf";
    internal const string Unknown = "fit-F16.gguf";
    internal int Searches, Details, Unexpected;
    internal ModelSort Sort;
    internal int Limit;
    public string ModelsDirectory => root;
    public void SetModelsDirectory(string directory, bool userApproved = false)
    {
        Unexpected++;
        throw new InvalidOperationException();
    }

    private static HubModel Popular => new(Repo, 8200, 1, new[] { "gguf" }, null, false);

    private static HubModel LargeOnly => new(BigRepo, 9000, 0, new[] { "gguf" }, null, false);

    public Task<HubModel[]> SearchAsync(string query, ModelFormat format = ModelFormat.Gguf,
        ModelSort sort = ModelSort.Downloads, int limit = 30, CancellationToken ct = default)
    {
        Searches++;
        Sort = sort; Limit = limit;
        if (diverse)
        {
            string[] families = ["Gemma","Llama","Mistral","Phi","Granite","Nemotron","SmolLM"];
            return Task.FromResult(Enumerable.Range(0,35).Take(limit)
                .Select(i => new HubModel($"mock/{families[i%families.Length]}-{i}-GGUF", 10000-i, 1,
                    new[] { "gguf" }, null, false)).ToArray());
        }
        return Task.FromResult(new[] { LargeOnly, Popular });
    }

    public Task<HubModelDetails> GetDetailsAsync(string repoId, CancellationToken ct = default)
    {
        Details++;
        if (diverse)
            return Task.FromResult(new HubModelDetails(new HubModel(repoId,9000,1,["gguf"],null,false),
                new string('a',40),"MIT",
                [new HubModelFile(repoId,new string('a',40),"fixture-Q4_K_M.gguf",2*GiB,"Q4_K_M",null,
                    ModelFormat.Gguf,true,null)]));
        if (repoId != Repo && repoId != BigRepo) throw new InvalidDataException();
        var revision = new string('a', 40);
        HubModelFile FileInfo(string name, long? size, string quant) =>
            new(repoId, revision, name, size, quant, null, ModelFormat.Gguf, size.HasValue,
                size.HasValue ? null : "Unknown size");
        if (repoId == BigRepo)
            return Task.FromResult(new HubModelDetails(LargeOnly, revision, "MIT",
                new[] { FileInfo(Large, 16 * GiB, "Q8_0") }));
        return Task.FromResult(new HubModelDetails(Popular, revision, "MIT", new[]
        {
            FileInfo(Large, 16 * GiB, "Q8_0"),
            FileInfo(Small, 2 * GiB, "Q4_K_M"),
            FileInfo(Unknown, null, "F16")
        }));
    }

    public Task<LocalModel> DownloadAsync(HubModelFile file, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        Unexpected++;
        throw new InvalidOperationException();
    }

    public Task<LocalModel[]> ListLocalAsync(CancellationToken ct = default) =>
        Task.FromResult(Array.Empty<LocalModel>());
}
