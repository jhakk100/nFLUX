using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Flux.Mlx.Tests")]

namespace Flux.Core.Models;

public sealed record MlxBundleFile(string Path, long SizeBytes, string? Sha256);
public sealed record MlxManifest(string RepoId, string Revision, string ModelType, string DirectoryName,
    IReadOnlyList<MlxBundleFile> Files, long TotalBytes);

public enum MlxBundleState { Complete, Partial, Invalid }

/// <summary>Complete describes the file layout only. A missing Sha256 means no verified source digest.</summary>
public sealed record LocalMlxBundle(string FullPath, MlxBundleState State, long SizeBytes,
    string? ModelType, IReadOnlyList<MlxBundleFile> Files)
{
    /// <summary>Transient reference, scoped to this catalog. Never a grant to run the model.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ReferenceId { get; init; }
    public bool CanRun => false;
}

public interface IMlxCatalog
{
    Task<MlxManifest> GetMlxManifestAsync(string repoId, string revision, CancellationToken ct = default);
    Task<LocalMlxBundle> DownloadMlxAsync(MlxManifest manifest, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default);
    Task<LocalMlxBundle[]> ListLocalMlxAsync(CancellationToken ct = default);
    Task<LocalMlxBundle> ValidateLocalMlxAsync(string directory, bool userApproved = false,
        CancellationToken ct = default);
}

/// <summary>Optional, session-only references to selected local folders. Does not copy or delete files.</summary>
public interface IMlxReferenceCatalog
{
    Task<LocalMlxBundle> ImportLocalMlxAsync(string directory, bool userApproved = false,
        CancellationToken ct = default);
    /// <summary>Use the ID at each launch. Never fall back to a cached path if resolution fails.</summary>
    Task<LocalMlxBundle> ResolveLocalMlxAsync(Guid referenceId, bool userApproved = false,
        CancellationToken ct = default);
    bool RemoveLocalMlxReference(Guid referenceId, bool userApproved = false);
}
