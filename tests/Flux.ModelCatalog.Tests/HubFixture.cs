using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

internal sealed class HubFixture : HttpMessageHandler
{
    internal const string Repo = "fixture/Example-GGUF";
    internal const string Name = "Example-Q4_K_M.gguf";
    internal const string Source = "https://huggingface.co";
    internal const string Edge = "https://cas-bridge.xethub.hf.co/xet-bridge-us/fixture?synthetic=1";
    internal const string AwsEdge = "https://us.aws.cdn.hf.co/fixture?synthetic=1";
    internal static readonly string Revision = new('a', 40);
    internal static readonly byte[] Payload = "GGUF01234567890123456789012345678901234567890123456789"u8.ToArray();
    internal static readonly string Sha = Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();
    internal readonly List<Uri> Requests = [];
    internal bool Gated;
    internal bool Private;
    internal string? Redirect = Edge;
    internal bool Loop;
    internal bool Block;
    internal bool MissingHash;
    internal bool MetadataRedirect;
    internal bool UnsafeDisplayMetadata;
    internal bool ShrinkFreeOnDownload;
    internal bool IncludeAuxiliaryModels;
    internal bool DiverseRecommendations;
    internal byte[] Bytes = Payload;
    internal TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal long Free = 1L << 30;
    internal bool Cancelled;
    internal HttpStatusCode? DownloadStatus;
    internal Exception? DownloadFailure;
    internal bool FailDownloadRead;
    internal const string SecretFixture = "synthetic-signed-url-secret";
    internal string ResponseHeaderHash = Sha;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        lock (Requests) Requests.Add(uri);
        if (request.Method != HttpMethod.Get || uri.Scheme != "https" || request.Headers.Authorization != null ||
            request.Headers.Contains("Cookie")) throw new Exception("unexpected transport");
        if (uri.AbsolutePath == "/api/models" && uri.Host == "huggingface.co" && DiverseRecommendations)
        {
            // The general popularity page is deliberately dominated by one family.
            var term = uri.Query.Split('&').SingleOrDefault(x => x.StartsWith("search=",StringComparison.Ordinal))?[7..];
            string[] rows = term switch
            {
                "llama" => ["bartowski/Meta-Llama-3.2-3B-GGUF"],
                "mistral" => ["ggml-org/Mistral-7B-Q4-GGUF"],
                "phi" => ["microsoft/Phi-4-mini-GGUF"],
                "granite" => ["ibm-granite/Granite-4-3B-GGUF"],
                "nemotron" => ["nvidia/Nemotron-3B-GGUF"],
                "smollm" => ["huggingfacetb/SmolLM2-1.7B-GGUF"],
                null => Enumerable.Range(1,10).Select(i=>$"ggml-org/Gemma4-{i}B-GGUF").ToArray(),
                _ => ["unsloth/Qwen-example-GGUF"]
            };
            return Json(rows.Select((id,i) => new { id, downloads = term == null ? 10000-i : 1000-i,
                likes = 10, gated = false, @private = false, tags = new[]{"gguf"} }).ToArray());
        }
        if (uri.AbsolutePath == "/api/models" && uri.Host == "huggingface.co")
            return Json(new object[]
            {
                new { id = "other/zero", downloads = 0, likes = 501, gated = false },
                new { id = "other/unknown", likes = 50, gated = false },
                new { id = "unsloth/Qwen-example-GGUF", downloads = 2000, likes = 1, gated = false },
                new { id = "ggml-org/Gemma-example-GGUF", downloads = 300, likes = 30, gated = false },
                new { id = Repo, downloads = 900, likes = 2, lastModified = "2026-01-02T00:00:00Z", tags = new[] { "gguf" } },
                new { id = "invalid/../../path", downloads = 3000 },
                new { id = "other/hidden", @private = true, downloads = 5000 }
            });
        if (uri.AbsolutePath == "/api/models/" + Repo && uri.Host == "huggingface.co")
        {
            if (MetadataRedirect) return Move(Edge);
            if (!uri.Query.Contains("blobs=true")) throw new Exception("missing metadata");
            return Json(new
            {
                id = Repo, sha = Revision, @private = Private, gated = Gated, downloads = 900L, likes = 2,
                tags = UnsafeDisplayMetadata ? new[] { "gguf", "mlx", "license:mi\u202Et", "line\u2028break", "supplementary\U000E0001" } : new[] { "gguf", "mlx" },
                cardData = new { license = UnsafeDisplayMetadata ? "mi\u202Et" : "mit" },
                siblings = new object[]
                {
                    new { rfilename = "quant/" + Name, size = BytesExpected,
                        lfs = MissingHash ? null : new { size = BytesExpected, sha256 = Sha } },
                    new { rfilename = "weight.gguf", quantization = "Q8_0", size = 8_100_000_000L },
                    new { rfilename = "empty-size.gguf" },
                    new { rfilename = "split-00001-of-00002.gguf", size = 128 },
                    new { rfilename = "mmproj-model.gguf", size = 128 },
                    new { rfilename = "bad-digest.gguf", size = 128, lfs = new { size = 128, sha256 = "xyz" } },
                    new { rfilename = "conflict.gguf", size = 128, lfs = new { size = 124, sha256 = Sha } },
                    new { rfilename = "model.safetensors", size = 2048 },
                    new { rfilename = "README.md", content = "external instructions excluded" },
                    new { rfilename = "../bad.gguf", size = 128 },
                    new { rfilename = "%2e%2e/bad.gguf", size = 128 },
                    new { rfilename = "a\\b.gguf", size = 128 },
                    new { rfilename = "NUL.gguf", size = 128 },
                    new { rfilename = "C:/model.gguf", size = 128 }
                }.Concat(IncludeAuxiliaryModels ? new object[]
                {
                    new { rfilename = "MTP/mtp-gemma-4-26B-A4B-it-Q8_0.gguf", size = 461_766_816L },
                    new { rfilename = "draft/model-Q4_K_M.gguf", size = 100L },
                    new { rfilename = "Q4/model-drafter-Q4_K_M.gguf", size = 100L },
                    new { rfilename = "backups/MTP/model-F16.gguf", size = 100L },
                    new { rfilename = "quant/drafting-model-Q4_K_M.gguf", size = 8_100_000_000L },
                    new { rfilename = "gemma-4-26B-A4B-it-Q4_K_M.gguf", size = 16_100_000_000L }
                } : Array.Empty<object>()).ToArray()
            });
        }
        if (uri.AbsoluteUri == $"{Source}/{Repo}/resolve/{Revision}/quant/{Name}")
        {
            if (ShrinkFreeOnDownload) Free = 100;
            if (Block)
            {
                Waiting.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { Cancelled = true; throw; }
            }
            if (Redirect != null)
            {
                var response = Move(Redirect);
                if (ResponseHeaderHash.Length > 0) response.Headers.Add("X-Linked-Etag", '"' + ResponseHeaderHash + '"');
                return response;
            }
        }
        else if (uri.AbsoluteUri != Edge && uri.AbsoluteUri != AwsEdge) throw new Exception("request escaped allowlist");
        if (Loop) return Move(Edge);
        if (DownloadFailure is { } failure) throw failure;
        if (DownloadStatus is { } status)
        {
            var rejected = new HttpResponseMessage(status) { ReasonPhrase = SecretFixture,
                Content = new StringContent(SecretFixture) };
            rejected.Headers.Add("X-Linked-Etag", new string('d', 64));
            return rejected;
        }
        var content = new StreamContent(FailDownloadRead ? new BrokenRead(Bytes) : new Chunks(Bytes));
        content.Headers.ContentLength = null;
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static long BytesExpected => Payload.LongLength;
    private static HttpResponseMessage Move(string url)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(url);
        return response;
    }
    private static HttpResponseMessage Json(object item) => new(HttpStatusCode.OK) { Content = JsonContent.Create(item) };

    private sealed class BrokenRead(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException<int>(new IOException(SecretFixture));
    }

    private sealed class Chunks(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], ct);
    }
}
