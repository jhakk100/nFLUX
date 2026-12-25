using System.Net;
using Flux.Core.Models;

internal static class Program
{
    private static async Task Main()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"model-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var test in new Func<string, IModelCatalog, HubFixture, Task>[]
                { Browse, DiverseRecommendations, Transfer, Failures, Cancellation, FolderAndRace, DisplayMetadata, BudgetDuringTransfer, AuxiliaryModels, AwsRedirect, DownloadTransportErrors })
            {
                var folder = Path.Combine(root, test.Method.Name);
                using var handler = new HubFixture();
                using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                IModelCatalog catalog = new ModelCatalog(http, folder, _ => handler.Free);
                await test(folder, catalog, handler).WaitAsync(TimeSpan.FromSeconds(15));
                Console.WriteLine($"PASS {test.Method.Name}");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task DownloadTransportErrors(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        async Task Verify(HttpStatusCode? status)
        {
            try { await catalog.DownloadAsync(file, true); }
            catch (HttpRequestException ex)
            {
                Check(ex.StatusCode == status && ex.InnerException == null &&
                    !ex.ToString().Contains(HubFixture.SecretFixture), "transport type/status/sanitization");
                Check(!File.Exists(Path.Combine(folder,HubFixture.Name)), "failed transfer was published");
                return;
            }
            throw new Exception("Expected sanitized HTTP error");
        }
        // Verify origin access errors (even with a mismatching irrelevant ETag),
        // and rate limits on a separately authenticated allowed CDN redirect.
        hub.Redirect = null;
        hub.DownloadStatus = HttpStatusCode.Forbidden;
        await Verify(HttpStatusCode.Forbidden);
        hub.DownloadStatus = HttpStatusCode.NotFound;
        await Verify(HttpStatusCode.NotFound);
        hub.DownloadStatus = HttpStatusCode.PartialContent;
        await Reject<InvalidDataException>(() => catalog.DownloadAsync(file,true));
        hub.Redirect = HubFixture.Edge;
        hub.DownloadStatus = HttpStatusCode.TooManyRequests;
        await Verify(HttpStatusCode.TooManyRequests);
        hub.DownloadStatus = null;
        hub.DownloadFailure = new HttpRequestException(HubFixture.SecretFixture, new IOException(HubFixture.SecretFixture),
            HttpStatusCode.BadGateway);
        await Verify(HttpStatusCode.BadGateway);
        hub.DownloadFailure = new IOException(HubFixture.SecretFixture);
        await Verify(null);
        hub.DownloadFailure = new OperationCanceledException();
        await Reject<TimeoutException>(() => catalog.DownloadAsync(file,true));
        hub.DownloadFailure = null;
        hub.FailDownloadRead = true;
        await Verify(null);
        hub.FailDownloadRead = false;
        // The core return value, not a late cancellation flag, determines whether the commit completed.
        using var late = new CancellationTokenSource();
        var completed = await catalog.DownloadAsync(file,true,new ProgressLog(p => {
            if (p.Stage == ModelDownloadStage.Completed) late.Cancel();
        }),late.Token);
        Check(late.IsCancellationRequested && File.Exists(completed.FullPath) &&
            File.ReadAllBytes(completed.FullPath).SequenceEqual(HubFixture.Payload), "late cancellation lost committed GGUF");
    }

    private static async Task AuxiliaryModels(string folder, IModelCatalog catalog, HubFixture hub)
    {
        hub.IncludeAuxiliaryModels = true;
        var details = await catalog.GetDetailsAsync(HubFixture.Repo);
        var auxiliary = new[] { "MTP/mtp-gemma-4-26B-A4B-it-Q8_0.gguf", "draft/model-Q4_K_M.gguf",
            "Q4/model-drafter-Q4_K_M.gguf", "backups/MTP/model-F16.gguf" };
        foreach (var path in auxiliary)
        {
            var file = details.Files.Single(x => x.Path == path);
            Check(!file.CanDownload && file.UnavailableReason != null, "auxiliary offered as standalone: " + path);
            await Reject<UnauthorizedAccessException>(() => catalog.DownloadAsync(file, true));
        }
        Check(hub.Requests.Count == 1 && !Directory.Exists(folder), "auxiliary transfer attempted");
        foreach (var path in new[] { "quant/drafting-model-Q4_K_M.gguf", "gemma-4-26B-A4B-it-Q4_K_M.gguf" })
            Check(details.Files.Single(x => x.Path == path).CanDownload, "legitimate base hidden: " + path);
    }

    private static async Task AwsRedirect(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        hub.Redirect = "https://us.aws.cdn.hf.co.example.org/fixture";
        await Reject<InvalidDataException>(() => catalog.DownloadAsync(file, true));
        Check(hub.Requests.Count == 2, "lookalike storage host was contacted");
        hub.Redirect = HubFixture.AwsEdge;
        var result = await catalog.DownloadAsync(file, true);
        Check(hub.Requests.Count == 4 && hub.Requests[^1].AbsoluteUri == HubFixture.AwsEdge &&
            File.ReadAllBytes(result.FullPath).SequenceEqual(HubFixture.Payload), "official AWS CDN transfer");
    }

    private static async Task Browse(string folder, IModelCatalog catalog, HubFixture hub)
    {
        Check(hub.Requests.Count == 0 && (await catalog.ListLocalAsync()).Length == 0, "background request");
        var popular = await catalog.SearchAsync("Qwen &sort=likes");
        Check(popular.Select(m => m.Downloads).SequenceEqual(new long[] { 2000, 900, 300, 0, -1 }) &&
            popular[0].RepoId.Contains("Qwen") && popular[1].LastModified.HasValue, "popularity or explicit search");
        var query = hub.Requests.Single().Query;
        Check(query.Contains("filter=gguf") && query.Contains("sort=downloads") && query.Contains("direction=-1") &&
            query.Contains("%26sort%3Dlikes"), "unsafe query or sort");
        Check((await catalog.SearchAsync("model", ModelFormat.Mlx, ModelSort.Likes))[0].Likes == 501 &&
            hub.Requests[^1].Query.Contains("filter=mlx"), "MLX or likes sort");
        Check((await catalog.SearchAsync("model", sort: ModelSort.LastModified))[0].RepoId == HubFixture.Repo, "date sort");
        Check((await catalog.SearchAsync("")).Single().Downloads == 300, "recommendation policy");
        var count = hub.Requests.Count;
        foreach (var id in new[] { "../x", "org/../x", "bad?query", "file:///tmp", "org/%2e%2e", "a\\b" })
            await Reject<ArgumentException>(() => catalog.GetDetailsAsync(id));
        Check(hub.Requests.Count == count, "unsafe repo requested");
        var details = await catalog.GetDetailsAsync(HubFixture.Repo);
        Check(details.License == "mit" && details.Revision == HubFixture.Revision && details.Files.Length == 8 &&
            details.Files.Count(f => f.CanDownload) == 2 && details.Model.Tags.Contains("gguf"), "unsafe files or metadata");
        var small = details.Files[0];
        Check(small.Path == "quant/" + HubFixture.Name && small.Quantization == "Q4_K_M" &&
            small.QuantizationFromName && small.Sha256 == HubFixture.Sha &&
            small.SizeBytes == HubFixture.Payload.LongLength, "actual file size, digest or quant");
        var large = details.Files[1];
        Check(!large.QuantizationFromName && large.Quantization == "Q8_0" && large.SizeBytes == 8_100_000_000L,
            "metadata quant or 64-bit size");
        Check(details.Files.Single(x => x.Path == "empty-size.gguf").SizeBytes == null &&
            !details.Files.Single(x => x.Format == ModelFormat.Mlx).CanDownload, "missing size or manifest");
        hub.Gated = true;
        var gated = await catalog.GetDetailsAsync(HubFixture.Repo);
        Check(gated.Files.All(f => !f.CanDownload && f.UnavailableReason != null), "gated file");
        await Reject<UnauthorizedAccessException>(() => catalog.DownloadAsync(gated.Files[0], true));
        hub.Private = true;
        await Reject<InvalidDataException>(() => catalog.GetDetailsAsync(HubFixture.Repo));
        hub.MetadataRedirect = true;
        await Reject<InvalidDataException>(() => catalog.GetDetailsAsync(HubFixture.Repo));
        Check(!Directory.Exists(folder), "metadata created files");
    }

    private static async Task DiverseRecommendations(string folder, IModelCatalog catalog, HubFixture hub)
    {
        hub.DiverseRecommendations = true;
        var results = await catalog.SearchAsync("",limit:8);
        Check(hub.Requests.Count == 7 && results.Length == 8 &&
            results.Select(m => HubMetadata.RecommendationFamily(m)).Distinct().Count() == 7 &&
            results.Select(m=>m.Downloads).SequenceEqual(results.Select(m=>m.Downloads).OrderDescending()),
            "top-page family concentration or unbounded supplemental requests");
        Check(results.Any(m=>m.RepoId.Contains("Llama")) &&
            results.Any(m=>m.RepoId.Contains("Phi")) && results.Any(m=>m.RepoId.Contains("SmolLM")),
            "small non-Gemma families omitted from recommendations");
        int count = hub.Requests.Count;
        var typed = await catalog.SearchAsync("Qwen");
        Check(hub.Requests.Count == count+1 && typed.Single().RepoId.Contains("Qwen"),
            "typed search must bypass recommendation restrictions and supplemental searches");
        Check(!Directory.Exists(folder),"recommendations created local files");
    }

    private static async Task Transfer(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        await Reject<UnauthorizedAccessException>(() => catalog.DownloadAsync(file));
        await Reject<UnauthorizedAccessException>(() => catalog.DownloadAsync(file with { Path = "../file.gguf" }, true));
        await Reject<UnauthorizedAccessException>(() => catalog.DownloadAsync(file with { Sha256 = null }, true));
        Check(hub.Requests.Count == 1 && !Directory.Exists(folder), "unapproved transfer");
        hub.Free = 100;
        await Reject<IOException>(() => catalog.DownloadAsync(file, true));
        Check(hub.Requests.Count == 1, "space checked too late");
        hub.Free = 1L << 30;
        var log = new List<ModelDownloadProgress>();
        var result = await catalog.DownloadAsync(file, true, new ProgressLog(log.Add));
        Check(log.First().Stage == ModelDownloadStage.Preparing && log.Last().Stage == ModelDownloadStage.Completed &&
            log.Any(x => x.Stage == ModelDownloadStage.Verifying) &&
            log.Last().BytesReceived == HubFixture.Payload.Length && hub.Requests.Count == 3, "progress or redirect");
        Check(result.FullPath == Path.Combine(folder, HubFixture.Name) &&
            File.ReadAllBytes(result.FullPath).SequenceEqual(HubFixture.Payload) &&
            Directory.GetFiles(folder).Length == 1 && (await catalog.ListLocalAsync()).Single().FullPath == result.FullPath,
            "library index or atomic publish");
        await Reject<IOException>(() => catalog.DownloadAsync(file, true));
        Check(hub.Requests.Count == 3, "existing file downloaded again");
    }

    private static async Task Failures(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        foreach (string url in new[] { "http://cdn-lfs.hf.co/a", "https://huggingface.co/login",
            "https://cdn-lfs.hf.co.example.org/a", "https://evil@cdn-lfs.hf.co/a", "https://127.0.0.1/a",
            "https://cdn-lfs.hf.co:8443/a", "https://hf.co/a" })
        {
            var before = hub.Requests.Count;
            hub.Redirect = url;
            await Reject<InvalidDataException>(() => catalog.DownloadAsync(file, true));
            Check(hub.Requests.Count == before + 1, "origin escaped");
        }
        hub.Redirect = HubFixture.Edge;
        hub.Loop = true;
        await Reject<InvalidDataException>(() => catalog.DownloadAsync(file, true));
        hub.Loop = false;
        hub.ResponseHeaderHash = new string('0', 64);
        await Reject<InvalidDataException>(() => catalog.DownloadAsync(file, true));
        hub.ResponseHeaderHash = HubFixture.Sha;
        foreach (var body in new byte[][] { HubFixture.Payload[..^1], [.. HubFixture.Payload, 0],
            new byte[HubFixture.Payload.Length], [.. HubFixture.Payload[..^1], 1] })
        {
            hub.Bytes = body;
            await Reject<InvalidDataException>(() => catalog.DownloadAsync(file, true));
        }
        Check(!File.Exists(Path.Combine(folder, HubFixture.Name)) && Directory.GetFiles(folder).All(p => p.EndsWith(".part")) &&
            (await catalog.ListLocalAsync()).Length == 0, "partial file visible");
        hub.MissingHash = true;
        file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        Check(file.Sha256 == null, "invented checksum");
        await Reject<InvalidDataException>(() => catalog.DownloadAsync(file, true)); // linked ETag still authenticates the bytes
        hub.Bytes = HubFixture.Payload;
        hub.Redirect = null;
        await catalog.DownloadAsync(file, true);
        Check((await catalog.ListLocalAsync()).Length == 1, "header and size only fallback");
    }

    private static async Task Cancellation(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        hub.Block = true;
        using var stop = new CancellationTokenSource();
        var running = catalog.DownloadAsync(file, true, ct: stop.Token);
        await hub.Waiting.Task;
        try
        {
            await Reject<InvalidOperationException>(() => catalog.DownloadAsync(file, true));
            await Reject<InvalidOperationException>(() => Task.Run(() => catalog.SetModelsDirectory(folder + "-other", true)));
        }
        finally { stop.Cancel(); }
        await Reject<OperationCanceledException>(() => running);
        Check(hub.Cancelled && hub.Requests.Count == 2, "request not cancelled or duplicated");
        hub.Block = false;
        using var final = new CancellationTokenSource();
        var progress = new ProgressLog(p => { if (p.Stage == ModelDownloadStage.Verifying) final.Cancel(); });
        await Reject<OperationCanceledException>(() => catalog.DownloadAsync(file, true, progress, final.Token));
        Check(Directory.GetFiles(folder).Single().EndsWith(".part") && (await catalog.ListLocalAsync()).Length == 0,
            "cancelled transfer published");
        await catalog.DownloadAsync(file, true);
        Check((await catalog.ListLocalAsync()).Length == 1 && Directory.GetFiles(folder, "*.part").Length == 1,
            "implicit cleanup or lost retry");
    }

    private static async Task FolderAndRace(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        await catalog.DownloadAsync(file, true);
        var next = folder + "-next";
        await Reject<UnauthorizedAccessException>(() => Task.Run(() => catalog.SetModelsDirectory(next)));
        await Reject<ArgumentException>(() => Task.Run(() => catalog.SetModelsDirectory(Path.Combine(folder, "..", "other"), true)));
        catalog.SetModelsDirectory(next, true);
        await Reject<UnauthorizedAccessException>(() => catalog.DownloadAsync(file, true));
        Check(File.Exists(Path.Combine(folder, HubFixture.Name)) && (await catalog.ListLocalAsync()).Length == 0, "moved user data");
        file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        var destination = Path.Combine(next, HubFixture.Name);
        var race = new ProgressLog(p =>
        {
            if (p.Stage == ModelDownloadStage.Verifying) File.WriteAllText(destination, "existing");
        });
        await Reject<IOException>(() => catalog.DownloadAsync(file, true, race));
        Check(File.ReadAllText(destination) == "existing" && (await catalog.ListLocalAsync()).Length == 0,
            "overwrote a competing file or indexed invalid header");
        var link = folder + "-link";
        try { Directory.CreateSymbolicLink(link, folder); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            Console.WriteLine("SKIP symlink creation unavailable");
            return;
        }
        await Reject<IOException>(() => Task.Run(() => catalog.SetModelsDirectory(Path.Combine(link, "sub"), true)));
        File.CreateSymbolicLink(Path.Combine(next, "symlink.gguf"), Path.Combine(folder, HubFixture.Name));
        Check((await catalog.ListLocalAsync()).Length == 0, "symlink indexed");
    }

    private static async Task DisplayMetadata(string folder, IModelCatalog catalog, HubFixture hub)
    {
        hub.UnsafeDisplayMetadata = true;
        var details = await catalog.GetDetailsAsync(HubFixture.Repo);
        Check(details.License == null && details.Model.Tags.SequenceEqual(new[] { "gguf", "mlx" }),
            "untrusted directional, supplementary format, or line separator metadata displayed");
        Check(details.Files.Any(f => f.CanDownload), "display guard changed public file eligibility");
    }

    private static async Task BudgetDuringTransfer(string folder, IModelCatalog catalog, HubFixture hub)
    {
        var file = (await catalog.GetDetailsAsync(HubFixture.Repo)).Files[0];
        hub.ShrinkFreeOnDownload = true;
        await Reject<IOException>(() => catalog.DownloadAsync(file, true));
        Check(Directory.GetFiles(folder).Length == 0, "disk reserve exhausted during headers created partial file");
        hub.ShrinkFreeOnDownload = false;
        hub.Free = 1L << 30;
        var progress = new ProgressLog(p =>
        {
            if (p.Stage == ModelDownloadStage.Downloading && p.BytesReceived == 0) hub.Free = 100;
        });
        await Reject<IOException>(() => catalog.DownloadAsync(file, true, progress));
        Check((await catalog.ListLocalAsync()).Length == 0 && Directory.GetFiles(folder).All(p => p.EndsWith(".part")),
            "stream with exhausted disk reserve published file");
    }

    private sealed class ProgressLog(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
