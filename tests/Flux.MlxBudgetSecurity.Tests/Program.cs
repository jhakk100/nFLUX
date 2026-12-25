using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Flux.Core.Models;

// This suite uses only synthetic JSON, a tiny safetensors header and an in-memory HTTP handler.
// No HF request, model weights, native runtime, or OS disk capacity probing occurs.
var cases = args.Length == 1 && args[0] == "--body-only" ? new[] { "body" } : new[] { "healthy", "headers", "body" };
foreach (var stage in cases)
{
    var folder = Path.Combine(AppContext.BaseDirectory, "mlx-budget-" + Guid.NewGuid().ToString("N"));
    try
    {
        using var handler = new Fixture(stage);
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var ctor = typeof(ModelCatalog).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(HttpClient), typeof(string), typeof(Func<string, long>) }, null)!;
        var catalog = (ModelCatalog)ctor.Invoke(new object[] { http, folder, (Func<string, long>)(_ => handler.Free) });
        var manifest = await catalog.GetMlxManifestAsync(Fixture.Repo, Fixture.Revision);
        if (stage == "healthy")
        {
            var bundle = await catalog.DownloadMlxAsync(manifest, true);
            Check(bundle.State == MlxBundleState.Complete && bundle.Files.Count == 4, "healthy synthetic bundle failed");
        }
        else
        {
            bool refused = false;
            try { await catalog.DownloadMlxAsync(manifest, true); }
            catch (IOException) { refused = true; }
            Check(refused, "disk reserve not rejected");
            var partial = Directory.GetDirectories(folder, "*.part").Single();
            Check(Directory.GetDirectories(folder).Length == 1, "capacity loss published a bundle");
            var files = Directory.GetFiles(partial);
            if (stage == "headers")
                Check(files.Length == 0, "headers consumed reserve but downloader created a file");
            else
                Check(files.Length == 1 && new FileInfo(files[0]).Length == 0, "body consumed reserve but downloader wrote bytes");
        }
    }
    finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    Console.WriteLine("PASS MLX synthetic disk space: " + stage);
}

static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

sealed class Fixture(string stage) : HttpMessageHandler
{
    public const string Repo = "fixture/Mlx";
    public static readonly string Revision = new('a', 40);
    public long Free = 1L << 30;
    private static readonly Dictionary<string, byte[]> Files = new()
    {
        ["config.json"] = Encoding.UTF8.GetBytes("{\"model_type\":\"llama\"}"),
        ["tokenizer_config.json"] = Encoding.UTF8.GetBytes("{\"tokenizer_class\":\"PreTrainedTokenizerFast\"}"),
        ["tokenizer.json"] = Encoding.UTF8.GetBytes("{\"model\":{\"type\":\"BPE\",\"vocab\":{\"x\":0}}}"),
        ["model.safetensors"] = TinyHeader()
    };
    private static byte[] TinyHeader()
    {
        var header = Encoding.UTF8.GetBytes("{\"weight\":{\"dtype\":\"U8\",\"shape\":[1],\"data_offsets\":[0,1]}}");
        var bytes = new byte[8 + header.Length + 1];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, header.Length);
        header.CopyTo(bytes, 8);
        return bytes;
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.Host != "huggingface.co" || uri.Scheme != "https" || request.Method != HttpMethod.Get || request.Headers.Authorization != null)
            throw new Exception("Unexpected request");
        if (uri.AbsolutePath == $"/api/models/{Repo}/revision/{Revision}")
        {
            var info = new { id = Repo, sha = Revision, @private = false, gated = false,
                tags = new[] { "mlx" }, library_name = "mlx", config = new { model_type = "llama" },
                siblings = Files.Select(p => new { rfilename = p.Key, size = p.Value.Length }).ToArray() };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(info), Encoding.UTF8, "application/json") });
        }
        var prefix = $"/{Repo}/resolve/{Revision}/";
        if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) || !Files.TryGetValue(uri.AbsolutePath[prefix.Length..], out var bytes))
            throw new Exception("Unexpected fixture path");
        if (stage == "headers") Free = 100;
        var stream = new ShrinkStream(bytes, () => { if (stage == "body") Free = 100; });
        var content = new StreamContent(stream);
        content.Headers.ContentLength = bytes.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
    private sealed class ShrinkStream(byte[] bytes, Action read) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            read();
            return base.ReadAsync(buffer, ct);
        }
    }
}
