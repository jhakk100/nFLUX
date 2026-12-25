using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Flux.Core.Connections;

[assembly: InternalsVisibleTo("Flux.ModelCatalog.Tests")]

namespace Flux.Core.Models;

/// <summary>Public Hub metadata and an opt-in local library. No credentials, model execution or remote code.</summary>
public sealed partial class ModelCatalog : IModelCatalog
{
    private const string Hub = "https://huggingface.co";
    private readonly HttpClient _client;
    private readonly Func<string, long> _freeBytes;
    private readonly object _gate = new();
    private readonly ConditionalWeakTable<HubModelFile, Selection> _issued = new();
    private sealed record Selection(long FolderVersion);
    private long _folderVersion;
    private string _folder;
    private bool _downloading;

    public ModelCatalog() : this(NetworkGuard.PublicClient, DefaultFolder(), ModelLibrary.FreeBytes) { }

    // Tests inject only an in-memory handler, a temporary library and synthetic disk capacity.
    internal ModelCatalog(HttpClient client, string folder, Func<string, long> freeBytes)
    {
        _client = client;
        _folder = Path.GetFullPath(folder);
        _freeBytes = freeBytes;
    }

    private static string DefaultFolder()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var docs = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify)
            : "";
        if (string.IsNullOrEmpty(docs)) docs = Path.Combine(root, "Documents");
        if (!Path.IsPathFullyQualified(docs)) throw new IOException("문서 폴더를 확인하세요.");
        return Path.Combine(docs, "nflux", "models");
    }

    public string ModelsDirectory { get { lock (_gate) return _folder; } }

    public void SetModelsDirectory(string directory, bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException("보관함 폴더 변경 승인이 필요합니다.");
        var folder = ModelLibrary.ValidateFolder(directory);
        lock (_gate)
        {
            if (_downloading) throw new InvalidOperationException("다운로드가 끝난 뒤 폴더를 변경하세요.");
            if (_folder == folder) return;
            _folder = folder;
            _folderVersion++;
        }
    }

    public Task<LocalModel[]> ListLocalAsync(CancellationToken ct = default)
    {
        var folder = ModelsDirectory;
        return Task.Run(() => ModelLibrary.List(folder, ct), ct);
    }

    public async Task<HubModel[]> SearchAsync(string query, ModelFormat format = ModelFormat.Gguf,
        ModelSort sort = ModelSort.Downloads, int limit = 30, CancellationToken ct = default)
    {
        if (query == null || query.Length > 256 || query.Any(char.IsControl) || !Enum.IsDefined(format) ||
            !Enum.IsDefined(sort) || limit is < 1 or > 100) throw new ArgumentException("검색 조건을 확인하세요.");
        query = query.Trim();
        var filter = format == ModelFormat.Gguf ? "gguf" : "mlx";
        string sortBy = sort switch { ModelSort.Likes => "likes", ModelSort.LastModified => "lastModified", _ => "downloads" };
        async Task<HubModel[]> Page(string term, int take, CancellationToken token)
        {
            string url = $"{Hub}/api/models?filter={filter}&sort={sortBy}&direction=-1&limit={take}" +
                "&expand=downloads&expand=likes&expand=tags&expand=lastModified&expand=private&expand=gated&expand=disabled";
            if (term.Length != 0) url += "&search=" + Uri.EscapeDataString(term);
            using var doc = await MetadataAsync(url, token).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw InvalidMetadata();
            return doc.RootElement.EnumerateArray().Take(100).Select(HubMetadata.ParseModel).OfType<HubModel>().ToArray();
        }

        var first = await Page(query, query.Length == 0 ? 100 : limit, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (query.Length != 0) return Ranked(first).Take(limit).ToArray();
        var candidates = first.Where(HubMetadata.Suggested).ToList();

        // The popularity page often contains predominantly one newly released family.
        // A user-requested empty search may supplement that page with a fixed, bounded
        // family search set. No auth, account-specific information or typed search term
        // is sent by these requests. Supplemental failures leave the main page usable.
        if (candidates.Count < limit || candidates.Select(HubMetadata.RecommendationFamily).Distinct().Count() < 4)
        {
            string[] families = ["llama", "mistral", "phi", "granite", "nemotron", "smollm"];
            using var supplementalBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            supplementalBudget.CancelAfter(TimeSpan.FromSeconds(12));
            async Task<HubModel[]> Supplement(string family)
            {
                try
                {
                    var rows = await Page(family, 30, supplementalBudget.Token).ConfigureAwait(false);
                    return rows.Where(HubMetadata.Suggested).ToArray();
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or
                    InvalidOperationException or TimeoutException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    return [];
                }
            }
            foreach (var batch in families.Chunk(3))
            {
                ct.ThrowIfCancellationRequested();
                if (supplementalBudget.IsCancellationRequested) break;
                foreach (var rows in await Task.WhenAll(batch.Select(Supplement)).ConfigureAwait(false))
                    candidates.AddRange(rows);
            }
        }
        ct.ThrowIfCancellationRequested();
        var ranked = Ranked(candidates);
        // Reserve one position per represented family, then fill remaining positions
        // by the chosen sort. Display the selected set in that same sort order.
        var represented = ranked.DistinctBy(HubMetadata.RecommendationFamily).Take(limit).Select(m => m.RepoId).ToHashSet(StringComparer.Ordinal);
        foreach (var model in ranked)
        {
            if (represented.Count == limit) break;
            represented.Add(model.RepoId);
        }
        return ranked.Where(m => represented.Contains(m.RepoId)).ToArray();

        HubModel[] Ranked(IEnumerable<HubModel> models)
        {
            var unique = models.DistinctBy(m => m.RepoId);
            var ordered = sort switch
            {
                ModelSort.Likes => unique.OrderByDescending(m => m.Likes),
                ModelSort.LastModified => unique.OrderByDescending(m => m.LastModified),
                _ => unique.OrderByDescending(m => m.Downloads)
            };
            return ordered.ThenBy(m => m.RepoId, StringComparer.Ordinal).ToArray();
        }
    }

    public async Task<HubModelDetails> GetDetailsAsync(string repoId, CancellationToken ct = default)
    {
        if (!HubMetadata.RepoId(repoId)) throw new ArgumentException("저장소 ID를 확인하세요.");
        long version;
        lock (_gate) version = _folderVersion;
        using var doc = await MetadataAsync($"{Hub}/api/models/{repoId}?blobs=true", ct).ConfigureAwait(false);
        HubModelDetails details;
        try { details = HubMetadata.Details(doc.RootElement, repoId); }
        catch (JsonException) { throw InvalidMetadata(); }
        ct.ThrowIfCancellationRequested();
        foreach (var file in details.Files)
            if (file.CanDownload) _issued.Add(file, new(version));
        return details;
    }

    private static InvalidDataException InvalidMetadata() => new("Hugging Face의 공개 파일 정보를 확인할 수 없습니다.");

    private async Task<JsonDocument> MetadataAsync(string url, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException("Hugging Face 요청 한도에 도달했습니다. 잠시 후 다시 확인하세요.");
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0)
                throw InvalidMetadata();
            var bytes = await NetworkGuard.ReadBoundedAsync(response.Content, 4 * 1024 * 1024, deadline.Token)
                .ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 48 });
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception) when (deadline.IsCancellationRequested) { throw new TimeoutException("모델 조회 시간이 초과되었습니다."); }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or
            NetworkGuard.ResponseTooLargeException or OperationCanceledException) { throw InvalidMetadata(); }
    }

    public async Task<LocalModel> DownloadAsync(HubModelFile file, bool userApproved = false,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ct.ThrowIfCancellationRequested();
        string folder;
        lock (_gate)
        {
            if (!userApproved || !file.CanDownload || !_issued.TryGetValue(file, out var selection) ||
                selection.FolderVersion != _folderVersion)
                throw new UnauthorizedAccessException("현재 보관함과 공개 저장소의 파일을 다시 확인하고 다운로드를 승인하세요.");
            if (_downloading) throw new InvalidOperationException("현재 다운로드가 끝난 뒤 다시 시도하세요.");
            _downloading = true;
            folder = _folder;
        }
        try
        {
            return await Task.Run(() => TransferAsync(folder, file, progress, ct), ct).ConfigureAwait(false);
        }
        finally { lock (_gate) _downloading = false; }
    }
}
