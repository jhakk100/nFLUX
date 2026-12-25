using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flux.Core.Models;

internal static class HubMetadata
{
    private static readonly Regex Quant = new(
        @"(?:^|[._/-])(?<q>(?:I?Q|TQ)[1-8](?:_(?:K|XXS|XS|XL|S|M|L|NL|R4|[0-9])){0,3}|BF16|F16|F32|MXFP4|[1-8][-]?BIT)(?=$|[._/-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static string? Quantization(string fileName)
    {
        var match = Quant.Match(fileName);
        return match.Success ? match.Groups["q"].Value.ToUpperInvariant() : null;
    }

    // MTP/speculative-draft sidecars can be much smaller than the base GGUF and cannot be loaded alone.
    // Examine separator-delimited tokens in the whole repository path, not substring matches.
    internal static bool SingleModel(string name) =>
        name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
        !Regex.IsMatch(name, @"(?:^|[ /_.()+-])(?:mtp|draft|drafter)(?=$|[ /_.()+-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) &&
        !Regex.IsMatch(name, @"(?:-\d+-of-\d+\.gguf$|(?:^|[_.-])(?:mmproj|imatrix|adapter|lora)(?:[_.-]|$))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static bool RepoId(string? id)
    {
        if (id is not { Length: > 0 and <= 193 }) return false;
        var parts = id.Split('/');
        return parts.Length is 1 or 2 && parts.All(p => p.Length is > 0 and <= 96 &&
            p[0] is not ('.' or '-') && p[^1] is not ('.' or '-') && !p.Contains("..") &&
            !p.Contains("--") && !p.EndsWith(".git", StringComparison.OrdinalIgnoreCase) &&
            p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
    }

    private static bool SafePath(string name)
    {
        var parts = name.Split('/');
        return parts.Length <= 10 && parts.All(p => p.Length is > 0 and <= 176 && p == p.Trim() &&
            !p.StartsWith('.') && !p.EndsWith('.') && !p.Contains("..") &&
            p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' or '(' or ')' or '+') &&
            !Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]) *(\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    // Untrusted display metadata must not contain invisible directional/format controls or
    // line separators that can alter the presentation of the approval details.
    private static bool DisplaySafe(string value)
    {
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        return true;
    }

    private static string? Value(JsonElement item, string key, int max = 128) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } text &&
        text.Length <= max && DisplaySafe(text) ? text : null;

    private static long? Number(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var n) && n >= 0 ? n : null;

    private static bool Restricted(JsonElement item, string key) =>
        item.TryGetProperty(key, out var flag) && flag.ValueKind != JsonValueKind.False;

    internal static HubModel? ParseModel(JsonElement item)
    {
        var id = Value(item, "id", 193) ?? Value(item, "modelId", 193);
        if (!RepoId(id) || Restricted(item, "private") || Restricted(item, "disabled")) return null;
        var tags = item.TryGetProperty("tags", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)
                .Where(t => t.Length is > 0 and <= 180 && DisplaySafe(t)).Take(100).ToArray()
            : Array.Empty<string>();
        return new(id!, Number(item, "downloads") ?? -1, Number(item, "likes") ?? -1, tags,
            item.TryGetProperty("lastModified", out var date) && date.ValueKind == JsonValueKind.String &&
            date.TryGetDateTimeOffset(out var time) ? time : null, Restricted(item, "gated"));
    }

    // Default suggestions use a bounded set of recognizable families/publishers.
    // An explicit typed search is never subject to these recommendation restrictions.
    internal static bool Suggested(HubModel item) => RecommendationFamily(item) != null;

    internal static string? RecommendationFamily(HubModel item)
    {
        if (item.Gated || item.Downloads < 0) return null;
        var parts = item.RepoId.Split('/');
        if (parts.Length != 2 || parts[0].ToLowerInvariant() is not
            ("google" or "meta-llama" or "microsoft" or "mistralai" or "ibm-granite" or "huggingfacetb" or
             "bartowski" or "ggml-org" or "unsloth" or "mlx-community" or "lmstudio-community" or
             "quantfactory" or "thebloke" or "hugging-quants" or "nvidia" or "openai")) return null;
        if (Regex.IsMatch(string.Join(" ", item.Tags.Prepend(item.RepoId)),
            @"qwen|deepseek|yi-|glm-|baichuan|minimax|internlm|chatglm|hunyuan|kimi-|moonshot",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return null;
        var name = parts[1];
        // Permit optional publisher prefixes for popular converted weights, e.g.
        // Meta-Llama-* and NVIDIA-Nemotron-*. Keep matching family boundaries.
        var match = Regex.Match(name,
            @"^(?:(?:Meta|Microsoft|NVIDIA|IBM|OpenAI)-)?(?<family>Llama|Gemma|Phi|SmolLM|Mistral|Mixtral|Granite|Nemotron|GPT-OSS)(?=[-._0-9]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return match.Success ? match.Groups["family"].Value.ToLowerInvariant() : null;
    }

    internal static HubModelDetails Details(JsonElement root, string expected)
    {
        var model = ParseModel(root);
        var revision = Value(root, "sha", 64);
        if (model == null || !string.Equals(model.RepoId, expected, StringComparison.OrdinalIgnoreCase) ||
            revision is not { Length: 40 or 64 } || !revision.All(char.IsAsciiHexDigit) ||
            !root.TryGetProperty("siblings", out var files) || files.ValueKind != JsonValueKind.Array ||
            files.GetArrayLength() > 10000) throw new JsonException();
        string? license = root.TryGetProperty("cardData", out var card) ? Value(card, "license") : null;
        license ??= model.Tags.FirstOrDefault(t => t.StartsWith("license:", StringComparison.Ordinal))?[8..];
        var result = new List<HubModelFile>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool mlx = model.Tags.Contains("mlx", StringComparer.OrdinalIgnoreCase) ||
            model.RepoId.StartsWith("mlx-community/", StringComparison.OrdinalIgnoreCase) ||
            Value(root, "library_name") == "mlx";
        bool publicAccess = root.TryGetProperty("private", out var privacy) && privacy.ValueKind == JsonValueKind.False &&
            root.TryGetProperty("gated", out var gate) && gate.ValueKind == JsonValueKind.False;
        foreach (var file in files.EnumerateArray())
        {
            var path = Value(file, "rfilename", 512);
            if (path == null || !SafePath(path)) continue;
            bool gguf = path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
            if (!gguf && !(mlx && path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))) continue;
            if (!names.Add(path)) throw new JsonException();
            var size = Number(file, "size");
            file.TryGetProperty("lfs", out var lfs);
            var blobSize = Number(lfs, "size");
            var digest = Value(lfs, "sha256", 64);
            bool malformed = (lfs.ValueKind == JsonValueKind.Object && lfs.TryGetProperty("sha256", out _) &&
                (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))) ||
                (size != null && blobSize != null && blobSize != size);
            size ??= blobSize;
            string? reason = !publicAccess ? "로그인이나 별도 허가가 필요하거나 공개 상태를 확인할 수 없습니다." :
                !gguf ? "MLX 다중 파일 다운로드는 지원하지 않습니다." :
                !SingleModel(path) ? "분할 파일과 보조 파일은 단독 모델로 지원하지 않습니다." :
                malformed ? "파일 크기 또는 체크섬 정보가 일치하지 않습니다." :
                size is null or < 24 or > (1L << 40) ? "정확한 단일 파일 크기를 확인할 수 없습니다." : null;
            var quant = Value(file, "quantization", 32);
            if (quant != null && !quant.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) quant = null;
            var inferred = quant == null ? Quantization(path) : null;
            result.Add(new HubModelFile(model.RepoId, revision, path, malformed ? null : size, quant ?? inferred,
                malformed ? null : digest?.ToLowerInvariant(), gguf ? ModelFormat.Gguf : ModelFormat.Mlx, reason == null, reason)
                { QuantizationFromName = inferred != null });
        }
        return new(model, revision, license, result.OrderBy(f => !f.CanDownload)
            .ThenBy(f => f.SizeBytes ?? long.MaxValue).ThenBy(f => f.Path, StringComparer.Ordinal).ToArray());
    }
}
