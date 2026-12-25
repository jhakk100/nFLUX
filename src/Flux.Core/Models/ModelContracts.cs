namespace Flux.Core.Models;

public enum ModelFormat { Gguf, Mlx }
public enum ModelSort { Downloads, Likes, LastModified }
public enum ModelDownloadStage { Preparing, Downloading, Verifying, Completed }

/// <summary>Counts are -1 when the Hub did not supply a value.</summary>
public sealed record HubModel(string RepoId, long Downloads, long Likes, string[] Tags,
    DateTimeOffset? LastModified, bool Gated);

public sealed record HubModelDetails(HubModel Model, string Revision, string? License, HubModelFile[] Files);
public sealed record HubModelFile(string RepoId, string Revision, string Path, long? SizeBytes,
    string? Quantization, string? Sha256, ModelFormat Format, bool CanDownload, string? UnavailableReason)
{
    public bool QuantizationFromName { get; init; }
}
public sealed record LocalModel(string FileName, string FullPath, long SizeBytes, string? Quantization,
    DateTimeOffset LastModified);
public sealed record ModelDownloadProgress(ModelDownloadStage Stage, long BytesReceived, long TotalBytes);

public interface IModelCatalog
{
    string ModelsDirectory { get; }
    void SetModelsDirectory(string directory, bool userApproved = false);
    Task<HubModel[]> SearchAsync(string query, ModelFormat format = ModelFormat.Gguf,
        ModelSort sort = ModelSort.Downloads, int limit = 30, CancellationToken ct = default);
    Task<HubModelDetails> GetDetailsAsync(string repoId, CancellationToken ct = default);
    Task<LocalModel> DownloadAsync(HubModelFile file, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default);
    Task<LocalModel[]> ListLocalAsync(CancellationToken ct = default);
}
