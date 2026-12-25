using System.Buffers.Binary;
using System.Text.Json;
using System.Text;
using static Flux.Core.Models.MlxLayout;

namespace Flux.Core.Models;

// Only reads bounded JSON and tensor headers. Never imports Python, evaluates templates or loads weights.
internal sealed class MlxValidation(string? expectedFamily, IReadOnlyList<MlxBundleFile> files)
{
    private const int MaxTensors = 100_000;
    private readonly Dictionary<string, string> _index = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly bool _indexed = files.Any(f => f.Path == MlxLayout.Index);
    private long? _payload;
    private long _bytes;
    private string? _family;

    internal void Read(string directory, MlxBundleFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(Path.Combine(ModelLibrary.ValidateFolder(directory), file.Path));
        if (!ModelLibrary.Regular(info) || info.Length != file.SizeBytes) throw Unsupported();
        using var stream = info.OpenRead();
        if (stream.Length != file.SizeBytes) throw Unsupported();
        if (IsWeight(file.Path))
        {
            WeightsHeader(file, stream, ct);
            return;
        }

        var data = new byte[checked((int)file.SizeBytes)];
        stream.ReadExactly(data);
        if (file.Path == "chat_template.jinja")
        {
            // Validate only bounded UTF-8 text. This does NOT validate safety of rendering it.
            var template = new UTF8Encoding(false, true).GetString(data);
            if (string.IsNullOrWhiteSpace(template) || template.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                throw Unsupported();
            return;
        }
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 48 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw Unsupported();
        Unique(root, rejectCode: file.Path != "tokenizer.json");
        switch (file.Path)
        {
            case "config.json":
                _family = Family(root, hub: false);
                if (expectedFamily != null && _family != expectedFamily) throw Unsupported();
                break;
            case "tokenizer.json":
                var model = root.GetProperty("model");
                var vocab = model.GetProperty("vocab");
                if (root.TryGetProperty("auto_map", out _) || model.GetProperty("type").GetString() is not
                    ("BPE" or "Unigram" or "WordPiece") ||
                    !(vocab.ValueKind == JsonValueKind.Object && vocab.EnumerateObject().Any() ||
                      vocab.ValueKind == JsonValueKind.Array && vocab.GetArrayLength() > 0))
                    throw Unsupported();
                break;
            case "tokenizer_config.json":
                if (_family == "gemma4" && root.TryGetProperty("processor_class", out var declaredProcessor) &&
                    declaredProcessor.GetString() != "Gemma4Processor") throw Unsupported();
                if (root.TryGetProperty("tokenizer_class", out var tokenizer) &&
                    tokenizer.GetString() is not ("PreTrainedTokenizerFast" or "LlamaTokenizer" or
                        "LlamaTokenizerFast" or "GemmaTokenizer" or "GemmaTokenizerFast" or "CodeLlamaTokenizer"))
                    throw Unsupported();
                break;
            case "processor_config.json":
                if (root.GetProperty("processor_class").GetString() != "Gemma4Processor") throw Unsupported();
                if (root.TryGetProperty("image_processor", out var image) &&
                    image.GetProperty("image_processor_type").GetString() != "Gemma4ImageProcessor") throw Unsupported();
                if (root.TryGetProperty("feature_extractor", out var feature) &&
                    feature.GetProperty("feature_extractor_type").GetString() != "Gemma4AudioFeatureExtractor") throw Unsupported();
                break;
            case MlxLayout.Index:
                var shards = files.Where(f => IsWeight(f.Path)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                foreach (var pair in root.GetProperty("weight_map").EnumerateObject())
                {
                    ct.ThrowIfCancellationRequested();
                    var name = pair.Value.GetString();
                    if (!TensorName(pair.Name) || name == null || !shards.Contains(name) ||
                        _index.Count >= MaxTensors || !_index.TryAdd(pair.Name, name)) throw Unsupported();
                }
                if (!shards.SetEquals(_index.Values)) throw Unsupported();
                if (root.TryGetProperty("metadata", out var metadata) &&
                    metadata.TryGetProperty("total_size", out var size)) _payload = size.GetInt64();
                break;
        }
    }

    private static bool TensorName(string name) => name.Length is > 0 and <= 512 &&
        name != "__metadata__" && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private void WeightsHeader(MlxBundleFile file, Stream stream, CancellationToken ct)
    {
        Span<byte> bytes = stackalloc byte[8];
        stream.ReadExactly(bytes);
        long n = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (n is < 2 or > MaxHeader || n >= file.SizeBytes - 8) throw Unsupported();
        var header = new byte[(int)n];
        stream.ReadExactly(header);
        if (header[0] != '{') throw Unsupported();
        using var document = JsonDocument.Parse(header, new JsonDocumentOptions { MaxDepth = 8 });
        Unique(document.RootElement);
        long payload = file.SizeBytes - 8 - n;
        var ranges = new List<(long Begin, long End)>();
        foreach (var item in document.RootElement.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            if (item.Name == "__metadata__")
            {
                if (item.Value.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String)) throw Unsupported();
                continue;
            }
            if (!TensorName(item.Name) || _seen.Count >= MaxTensors || !_seen.Add(item.Name) ||
                _indexed && (!_index.Remove(item.Name, out var target) || target != file.Path)) throw Unsupported();
            long length = item.Value.GetProperty("dtype").GetString() switch
            {
                "U8" or "I8" or "BOOL" => 1,
                "U16" or "I16" or "F16" or "BF16" => 2,
                "U32" or "I32" or "F32" => 4,
                "U64" or "I64" or "F64" => 8,
                _ => throw Unsupported()
            };
            var shape = item.Value.GetProperty("shape");
            if (shape.GetArrayLength() > 16) throw Unsupported();
            foreach (var axis in shape.EnumerateArray())
            {
                long dim = axis.GetInt64();
                if (dim <= 0 || dim > payload / length) throw Unsupported();
                length *= dim;
            }
            var offsets = item.Value.GetProperty("data_offsets");
            if (offsets.GetArrayLength() != 2) throw Unsupported();
            long begin = offsets[0].GetInt64(), end = offsets[1].GetInt64();
            if (begin < 0 || end > payload || end <= begin || end - begin != length) throw Unsupported();
            ranges.Add((begin, end));
        }
        long cursor = 0;
        foreach (var range in ranges.OrderBy(r => r.Begin))
        {
            if (range.Begin != cursor) throw Unsupported();
            cursor = range.End;
        }
        if (cursor != payload) throw Unsupported();
        _bytes += payload;
    }

    internal string Finish()
    {
        if (_family != "gemma4" && files.Any(f => Gemma4Metadata(f.Path)) ||
            _seen.Count == 0 || _index.Count != 0 || _payload.HasValue && _bytes != _payload)
            throw Unsupported();
        return _family ?? throw Unsupported();
    }

    internal static bool Malformed(Exception ex) => ex is JsonException or InvalidOperationException
        or KeyNotFoundException or FormatException or OverflowException or ArgumentException;
}
