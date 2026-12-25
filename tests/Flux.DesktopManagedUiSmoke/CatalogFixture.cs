using System.Net;
using System.Reflection;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Flux.Core.Models;

// The real catalog parses, sorts, downloads and indexes. No network handler fallback.
internal sealed class CatalogFixture : HttpMessageHandler
{
    internal const string Query = "fixture";
    internal const string Repo = "mock/fixture-GGUF";
    internal const string FileName = "fixture-Q4_K_M.gguf";
    internal const string LessPopular = "mock/fixture-alpha-GGUF";
    internal const string Zero = "mock/fixture-zero-GGUF";
    internal const string Unknown = "mock/fixture-unknown-GGUF";
    internal static readonly byte[] Payload = "GGUF0123456789abcdefghijklmnopqrstuvwxyz"u8.ToArray();
    private static readonly string Revision = new('b', 40);
    private static readonly string Hash = Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();
    internal int Searches, Details, Transfers, Requests, Unexpected;
    internal volatile bool Block, Canceled, BlockSearch;
    internal IModelCatalog Catalog { get; }
    internal string Destination => Path.Combine(Catalog.ModelsDirectory, FileName);

    private readonly HttpClient _client;
    internal long FreeBytes = 8L << 30;

    internal CatalogFixture(string root)
    {
        _client = new HttpClient(this, disposeHandler: false);
        var ctor = typeof(ModelCatalog).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(HttpClient), typeof(string), typeof(Func<string, long>) }, null)
            ?? throw new MissingMethodException("Catalog must accept a mock transport");
        Func<string, long> disk = _ => Interlocked.Read(ref FreeBytes);
        Catalog = (IModelCatalog)ctor.Invoke(new object[] { _client, root, disk });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _client.Dispose();
        base.Dispose(disposing);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = Respond(request);
        if (BlockSearch && request.RequestUri!.AbsolutePath == "/api/models")
        {
            using (response) await Task.Delay(Timeout.Infinite,ct);
        }
        return response;
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        Interlocked.Increment(ref Requests);
        var uri = request.RequestUri!;
        if (request.Method != HttpMethod.Get || uri.Scheme != "https" || uri.Host != "huggingface.co" ||
            request.Headers.Authorization != null) throw UnexpectedRequest();
        if (uri.AbsolutePath == "/api/models")
        {
            Interlocked.Increment(ref Searches);
            if (!uri.Query.Contains(Query) || !uri.Query.Contains("sort=downloads") || !uri.Query.Contains("direction=-1")) throw UnexpectedRequest();
            object Row(string id, long downloads, long likes) =>
                new { id, modelId = id, downloads, likes, tags = new[] { "gguf" }, gated = false };
            return Json(new object[] {
                new { id = Unknown, modelId = Unknown, tags = new[] { "gguf" }, gated = false },
                Row(Zero, 0, 900), Row(LessPopular, 9, 300), Row(Repo, 1200, 1)
            });
        }
        if (uri.AbsolutePath == "/api/models/" + LessPopular)
        {
            Interlocked.Increment(ref Details);
            return Json(new
            {
                id = LessPopular, modelId = LessPopular, sha = Revision, @private = false,
                tags = new[] { "gguf" }, gated = false, downloads = 9, likes = 300,
                siblings = Array.Empty<object>()
            });
        }
        if (uri.AbsolutePath == "/api/models/" + Repo)
        {
            Interlocked.Increment(ref Details);
            return Json(new
            {
                id = Repo, modelId = Repo, sha = Revision, @private = false, tags = new[] { "gguf" }, gated = false,
                cardData = new { license = "mit" }, downloads = 1200, likes = 1,
                siblings = new[] { new { rfilename = FileName, size = Payload.Length,
                    lfs = new { sha256 = Hash, size = Payload.Length } } }
            });
        }
        if (uri.AbsolutePath == $"/{Repo}/resolve/{Revision}/{FileName}")
        {
            Interlocked.Increment(ref Transfers);
            HttpContent content = Block ? new StreamContent(new PartialStream(this)) : new ByteArrayContent(Payload);
            return new(HttpStatusCode.OK) { Content = content };
        }
        throw UnexpectedRequest();
    }

    // Transfer one chunk, then block with the catalog's real cancellation token.
    private sealed class PartialStream(CatalogFixture fixture) : MemoryStream(Payload, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position == 0) return await base.ReadAsync(buffer[..8], ct);
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { fixture.Canceled = true; throw; }
            throw new InvalidOperationException();
        }
    }

    private Exception UnexpectedRequest()
    {
        Interlocked.Increment(ref Unexpected);
        return new InvalidDataException("Unexpected catalog request");
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(value)
    };
}
