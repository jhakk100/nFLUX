using System.Text.Json;

namespace Flux.Core.Models;

internal static class MlxLayout
{
    internal const string Weights = "model.safetensors", Index = "model.safetensors.index.json";
    internal const int MaxEntries = 80;
    internal const int MaxHeader = 8 * 1024 * 1024;
    private const int MaxShards = 64;
    private static readonly Dictionary<string, string> Families = new(StringComparer.Ordinal)
    {
        ["llama"] = "LlamaForCausalLM", ["mistral"] = "MistralForCausalLM",
        ["gemma"] = "GemmaForCausalLM", ["gemma2"] = "Gemma2ForCausalLM", ["phi3"] = "Phi3ForCausalLM",
        ["gemma4"] = "Gemma4ForConditionalGeneration"
    };

    internal static InvalidDataException Unsupported() =>
        new("공개 MLX 구성, 토크나이저 또는 가중치를 확인할 수 없습니다. 사용자 코드와 알 수 없는 형식은 지원하지 않습니다.");

    internal static void Unique(JsonElement element, bool rejectCode = false)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) Unique(child, rejectCode);
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!names.Add(field.Name) || (rejectCode && field.Name is
                "auto_map" or "custom_pipelines" or "trust_remote_code" or "model_file" or "tokenizer_file"))
                throw Unsupported();
            Unique(field.Value, rejectCode);
        }
    }

    internal static string Family(JsonElement config, bool hub)
    {
        if (config.ValueKind != JsonValueKind.Object) throw Unsupported();
        Unique(config, rejectCode: true);
        string? family = null;
        if (config.TryGetProperty("model_type", out var type))
        {
            family = type.GetString();
            if (family == null || !Families.ContainsKey(family)) throw Unsupported();
        }
        if (config.TryGetProperty("architectures", out var architectures))
        {
            if (architectures.GetArrayLength() != 1) throw Unsupported();
            var name = architectures[0].GetString();
            var inferred = Families.FirstOrDefault(p => p.Value == name).Key;
            if (inferred == null || family != null && inferred != family || family == null && !hub) throw Unsupported();
            family = inferred;
        }
        if (family == "gemma4" && !config.TryGetProperty("architectures", out _)) throw Unsupported();
        return family ?? throw Unsupported();
    }

    internal static MlxManifest Manifest(JsonElement root, string repoId, string revision)
    {
        Unique(root);
        var details = HubMetadata.Details(root, repoId);
        string family = Family(root.GetProperty("config"), hub: true);
        bool taggedMlx = details.Model.Tags.Contains("mlx", StringComparer.OrdinalIgnoreCase);
        if (details.Model.RepoId != repoId || details.Revision != revision || details.Model.Gated ||
            root.GetProperty("private").ValueKind != JsonValueKind.False ||
            root.GetProperty("gated").ValueKind != JsonValueKind.False ||
            root.TryGetProperty("modelId", out var other) && other.GetString() != repoId ||
            root.TryGetProperty("custom_pipelines", out _) || root.TryGetProperty("auto_map", out _) ||
            root.TryGetProperty("library_name", out var library) && library.GetString() != "mlx" &&
                !(family == "gemma4" && taggedMlx && library.GetString() == "transformers") ||
            !taggedMlx && library.ValueKind == JsonValueKind.Undefined ||
            details.Model.Tags.Any(t => t.Equals("custom_code", StringComparison.OrdinalIgnoreCase)))
            throw Unsupported();

        var files = new List<MlxBundleFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in root.GetProperty("siblings").EnumerateArray())
        {
            var name = child.GetProperty("rfilename").GetString();
            if (name == null || !names.Add(name) || names.Count > MaxEntries ||
                child.TryGetProperty("symlink", out _) || child.TryGetProperty("type", out var kind) && kind.GetString() != "file")
                throw Unsupported();
            if (Ignore(name)) continue;
            long? size = child.TryGetProperty("size", out var n) ? n.GetInt64() : null;
            string? sha = Digest(child);
            if (child.TryGetProperty("lfs", out var blob) && blob.ValueKind != JsonValueKind.Null)
            {
                if (blob.TryGetProperty("size", out var length))
                {
                    long bytes = length.GetInt64();
                    if (size != null && size != bytes) throw Unsupported();
                    size = bytes;
                }
                string? lfs = Digest(blob);
                if (sha != null && lfs != null && sha != lfs) throw Unsupported();
                sha ??= lfs;
            }
            files.Add(new(name, size ?? throw Unsupported(), sha));
        }
        var selected = Files(files, family);
        var label = repoId.Replace('/', '-');
        string folder = $"mlx-{label[..Math.Min(48, label.Length)]}-{revision}.mlx";
        return new(repoId, revision, family, folder, selected, selected.Sum(f => f.SizeBytes));
    }

    private static string? Digest(JsonElement file)
    {
        if (!file.TryGetProperty("sha256", out var value)) return null;
        var sha = value.GetString();
        if (sha is not { Length: 64 } || !sha.All(char.IsAsciiHexDigit)) throw Unsupported();
        return sha.ToLowerInvariant();
    }

    // Only these non-model documentation entries may be ignored. No scripts or alternative weights.
    internal static bool Ignore(string name) => name is ".gitattributes" or "README.md" or "LICENSE"
        or "LICENSE.md" or "LICENSE.txt" or "NOTICE" or "tokenizer.model";

    internal static bool IsWeight(string name) => name.EndsWith(".safetensors", StringComparison.Ordinal);

    internal static bool Gemma4Metadata(string name) => name is "processor_config.json" or "chat_template.jinja";

    internal static IReadOnlyList<MlxBundleFile> Files(List<MlxBundleFile> files, string? family = null)
    {
        var names = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        if (names.Count != files.Count || names.Count > MaxEntries ||
            !names.Contains("config.json") || !names.Contains("tokenizer.json") || !names.Contains("tokenizer_config.json"))
            throw Unsupported();
        int shards = names.Count(IsWeight);
        if (shards is < 1 or > MaxShards) throw Unsupported();
        if (shards == 1)
        {
            if (!names.Contains(Weights)) throw Unsupported();
        }
        else
        {
            if (!names.Contains(Index)) throw Unsupported();
            for (int i = 1; i <= shards; i++)
                if (!names.Contains(FormattableString.Invariant($"model-{i:D5}-of-{shards:D5}.safetensors")))
                    throw Unsupported();
        }
        foreach (var f in files)
        {
            if (family != null && family != "gemma4" && Gemma4Metadata(f.Path)) throw Unsupported();
            long max = f.Path switch
            {
                "config.json" or "tokenizer_config.json" or "special_tokens_map.json" or
                "generation_config.json" or "added_tokens.json" => 2L << 20,
                "tokenizer.json" => 32L << 20,
                // These are structurally inspected data only; no template is evaluated by the catalog.
                "processor_config.json" => 2L << 20,
                "chat_template.jinja" => 128L << 10,
                Index => MaxHeader,
                _ when IsWeight(f.Path) => 1L << 40,
                _ => throw Unsupported()
            };
            if (f.SizeBytes < (IsWeight(f.Path) ? 12 : 2) || f.SizeBytes > max) throw Unsupported();
        }
        if (files.Sum(f => f.SizeBytes) > 1L << 40) throw Unsupported();
        return Array.AsReadOnly(files.OrderBy(f => IsWeight(f.Path)).ThenBy(f => f.Path, StringComparer.Ordinal).ToArray());
    }
}
