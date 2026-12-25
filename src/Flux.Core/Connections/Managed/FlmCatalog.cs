using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flux.Core.Connections.Flm;

public enum FlmModelState { Unknown, Downloaded, NotDownloaded, Outdated }
public sealed record FlmModel(string Tag, FlmModelState State, bool NpuTag, bool DownloadSourceVerified);

// Shared by the approved installation inspector and the managed launch path.
// Linked provider tests compile Managed/*.cs without the desktop or management service.
internal static class FlmCatalog
{
    internal static bool ValidTag(string? tag) => tag is { Length: > 2 and <= 128 } &&
        Regex.IsMatch(tag, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]*:[a-zA-Z0-9][a-zA-Z0-9._-]*\z") &&
        !tag.Contains("..", StringComparison.Ordinal);
    internal static bool IsNpuTag(string tag) => !tag.Contains("oga-hipep", StringComparison.OrdinalIgnoreCase) &&
        !tag.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) && !tag.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) &&
        !tag.EndsWith(":local", StringComparison.OrdinalIgnoreCase);
    internal static JsonDocument ParseOutput(byte[] bytes)
    {
        var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        // Known upstream v0.9.45 preamble (issue #632); no arbitrary extraction from mixed output.
        if (text.StartsWith("[FLM] Fetching models from: ", StringComparison.Ordinal))
        {
            int eol = text.IndexOf('\n');
            if (eol < 0 || eol > 4096) throw new JsonException();
            text = text[(eol + 1)..];
        }
        return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
    }
    internal static bool? Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) ?
        p.ValueKind == JsonValueKind.True ? true : p.ValueKind == JsonValueKind.False ? false : null : null;
    internal static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    internal static bool TryModels(byte[] bytes, out FlmModel[] models)
    {
        models = [];
        try
        {
            using var doc = ParseOutput(bytes);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.EnumerateObject().Count(p => p.NameEquals("models")) != 1) return false;
                root = root.GetProperty("models");
            }
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 4096) return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parsed = new List<FlmModel>();
            foreach (var row in root.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) return false;
                if (row.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != row.EnumerateObject().Count()) return false;
                var key = new[] {"tag", "model_tag", "model", "id", "name"}.FirstOrDefault(k => row.TryGetProperty(k, out _));
                var tag = key == null ? null : Str(row, key);
                if (!ValidTag(tag) || !seen.Add(tag!)) return false;
                var present = Bool(row, "installed") ?? Bool(row, "downloaded");
                if (row.TryGetProperty("installed", out _) && Bool(row, "installed") == null ||
                    row.TryGetProperty("downloaded", out _) && Bool(row, "downloaded") == null ||
                    Bool(row, "installed") is bool i && Bool(row, "downloaded") is bool d && i != d) return false;
                var outdated = Bool(row, "outdated");
                if (row.TryGetProperty("outdated", out _) && outdated == null || outdated == true && present == false)
                    return false;
                // An outdated hint alone does not prove that a package is installed. Unknown stays
                // unknown and cannot authorize a pull through PullAsync.
                var state = present == true ? outdated == true ? FlmModelState.Outdated : FlmModelState.Downloaded :
                    present == false ? FlmModelState.NotDownloaded : FlmModelState.Unknown;
                parsed.Add(new(tag!, state, IsNpuTag(tag!), false));
            }
            models = parsed.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException) { return false; }
    }
}
