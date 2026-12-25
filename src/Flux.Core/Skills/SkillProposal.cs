using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flux.Core.Rooms;

namespace Flux.Core.Skills;

public enum SkillProposalStatus { None, Rejected, Unavailable, Ready }

/// <summary>
/// Untrusted model suggestion, not an execution request. There is deliberately no method that
/// converts a proposal into an approved SkillRequest. Suggested local settings can prefill a
/// review form; destinations, paths and credentials must come from the person using that form.
/// </summary>
public sealed record SkillProposal(
    Guid SourceMessageId, int Revision, Guid MemberId, string SourceSha256,
    string SkillId, string Description, SkillRisk Risk, bool Available,
    string? Requirement, ImmutableDictionary<string, string> Prefill,
    ImmutableDictionary<string, string> DisplayOnly, ImmutableArray<string> RequiredUserFields)
{
    public bool UserApproved => false;
}

public sealed record SkillProposalParseResult(
    SkillProposalStatus Status, SkillProposal? Proposal = null, string? ReasonCode = null);

/// <summary>Pure, bounded parser. No file reads, DNS, HTTP, tool calls, credentials or execution.</summary>
public static class SkillProposalParser
{
    public const int MaxMessageChars = 8192;
    public const int MaxJsonChars = 6000;
    public const int MaxDescriptionChars = 500;
    private const string Fence = "\x60\x60\x60nflux-skill";
    private const string EndFence = "\x60\x60\x60";

    /// <summary>Append once to a public model-turn instruction. Never expose execution or approval APIs to models.</summary>
    public const string PublicModelPrompt =
        "\nIf genuinely needed, suggest ONE skill for the user to review; never claim it was executed. " +
        "Use a top-level fenced block exactly \x60\x60\x60nflux-skill on its own line, followed by JSON " +
        "{\"skill\":\"pdf.read\",\"description\":\"why needed\",\"args\":{\"startPage\":\"1\"}} and \x60\x60\x60 on its own line. " +
        "All args must be strings. Allowed: pdf.read(startPage,endPage), pdf.create(title,text), " +
        "image.inspect(), image.create(title,format,width,height,background,accent), web.read(url: public HTTP(S), no query/auth), mcp.tools.list(). " +
        "args may be {}. Do not include paths, endpoints, keys, file contents from private sources, commands, or approval fields. " +
        "User chooses files/destinations and approves in the skill UI; a room decision is never permission to run a skill. " +
        "Omit the block if no skill is needed or the action is unsupported.";

    public static SkillProposalParseResult Parse(RoomMessage message, int currentRevision, IReadOnlyCollection<SkillInfo> registry)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(registry);
        // Final decisions, user/system text, and older model history never become tool proposals.
        if (message.Kind is not (RoomMessageKind.Member or RoomMessageKind.ModeratorProposal) ||
            message.MemberId is not Guid member || member == Guid.Empty || message.Id == Guid.Empty)
            return new(SkillProposalStatus.None);
        if (message.Revision <= 0 || message.Revision != currentRevision)
            return new(SkillProposalStatus.None, ReasonCode: "stale-revision");
        var content = message.Content;
        if (string.IsNullOrEmpty(content)) return new(SkillProposalStatus.None);
        if (content.Length > MaxMessageChars) return Reject("message-too-large");

        var extraction = Extract(content);
        if (extraction.Error is not null) return Reject(extraction.Error);
        if (extraction.Payload is null) return new(SkillProposalStatus.None);
        try
        {
            using var doc = JsonDocument.Parse(extraction.Payload, new JsonDocumentOptions
            { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Reject("root-not-object");
            var names = new HashSet<string>(StringComparer.Ordinal);
            string? id = null, description = null;
            JsonElement args = default;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!names.Add(prop.Name)) return Reject("duplicate-field");
                switch (prop.Name)
                {
                    case "skill" when prop.Value.ValueKind == JsonValueKind.String: id = prop.Value.GetString(); break;
                    case "description" when prop.Value.ValueKind == JsonValueKind.String: description = prop.Value.GetString(); break;
                    case "args" when prop.Value.ValueKind == JsonValueKind.Object: args = prop.Value; break;
                    default: return Reject("unknown-or-invalid-field");
                }
            }
            if (names.Count != 3 || string.IsNullOrEmpty(id) || args.ValueKind != JsonValueKind.Object ||
                !AllowedText(description, MaxDescriptionChars)) return Reject("missing-or-invalid-field");

            var expectedRisk = ExpectedRisk(id);
            if (!expectedRisk.HasValue) return Reject("unknown-skill");
            var matches = registry.Where(s => s is not null && string.Equals(s.Id, id, StringComparison.Ordinal)).Take(2).ToArray();
            if (matches.Length != 1) return Reject(matches.Length == 0 ? "skill-not-registered" : "ambiguous-registration");
            var info = matches[0];
            if (info.Risk != expectedRisk.Value) return Reject("skill-risk-mismatch");

            var prefill = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            var display = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            var required = ImmutableArray.CreateBuilder<string>();
            var argNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in args.EnumerateObject())
            {
                if (!argNames.Add(prop.Name) || argNames.Count > 6) return Reject("duplicate-or-too-many-args");
                if (prop.Value.ValueKind != JsonValueKind.String) return Reject("arg-must-be-string");
                var value = prop.Value.GetString();
                if (value is null) return Reject("invalid-arg");
                // Fail closed on every unsupported argument; never silently drop an unsafe field.
                // A path/endpoint/secret/approval/destination key is not a proposal field.
                switch (id, prop.Name)
                {
                    case ("pdf.read", "startPage" or "endPage"):
                        if (!PositiveInt(value, 1, 100_000, out var page)) return Reject("invalid-page");
                        prefill.Add(prop.Name, Number(page));
                        break;
                    case ("pdf.create", "title"):
                        if (!AllowedText(value, 160)) return Reject("invalid-title");
                        prefill.Add(prop.Name, value.Trim());
                        break;
                    case ("pdf.create", "text"):
                        if (!AllowedText(value, 3000, multiline: true)) return Reject("invalid-document-text");
                        prefill.Add(prop.Name, value);
                        break;
                    case ("image.create", "title"):
                        if (!AllowedText(value, 120)) return Reject("invalid-title");
                        prefill.Add(prop.Name, value.Trim());
                        break;
                    case ("image.create", "format"):
                        if (value is not ("svg" or "png")) return Reject("invalid-image-format");
                        prefill.Add(prop.Name, value);
                        break;
                    case ("image.create", "width" or "height"):
                        if (!PositiveInt(value, 64, 2048, out var dimension)) return Reject("invalid-image-size");
                        prefill.Add(prop.Name, Number(dimension));
                        break;
                    case ("image.create", "background" or "accent"):
                        if (!HexColor(value)) return Reject("invalid-image-color");
                        prefill.Add(prop.Name, value.ToUpperInvariant());
                        break;
                    case ("web.read", "url"):
                        if (!PublicUrlSuggestion(value)) return Reject("invalid-public-url-suggestion");
                        // A remote destination is never placed into the actual executable form.
                        display.Add("url", value);
                        break;
                    default: return Reject("unsupported-arg");
                }
            }

            switch (id)
            {
                case "pdf.read":
                    required.Add("path");
                    var start = prefill.TryGetValue("startPage", out var first) ? int.Parse(first, CultureInfo.InvariantCulture) : 1;
                    if (prefill.TryGetValue("endPage", out var last))
                    {
                        var end = int.Parse(last, CultureInfo.InvariantCulture);
                        if (end < start || end - start + 1 > 30) return Reject("invalid-page-range");
                    }
                    break;
                case "pdf.create":
                    if (!prefill.ContainsKey("title")) required.Add("title");
                    if (!prefill.ContainsKey("text")) required.Add("text");
                    break;
                case "image.inspect":
                    required.Add("path");
                    break;
                case "image.create":
                    if (!prefill.ContainsKey("title")) required.Add("title");
                    break;
                case "web.read":
                    required.Add("url"); // Even a displayed URL must be supplied/confirmed manually.
                    break;
                case "mcp.tools.list":
                    required.Add("endpoint"); // Only the user chooses a local endpoint.
                    break;
            }

            var proposal = new SkillProposal(message.Id, message.Revision, member,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant(),
                info.Id, description!.Trim(), info.Risk, info.Available, info.Requirement,
                prefill.ToImmutable(), display.ToImmutable(), required.ToImmutable());
            return new(info.Available ? SkillProposalStatus.Ready : SkillProposalStatus.Unavailable,
                proposal, info.Available ? null : "skill-unavailable");
        }
        catch (JsonException) { return Reject("invalid-json"); }
        catch (InvalidOperationException) { return Reject("invalid-json-value"); }
        catch (ArgumentException) { return Reject("invalid-json-value"); }
    }

    private static SkillProposalParseResult Reject(string reason) => new(SkillProposalStatus.Rejected, ReasonCode: reason);

    private static SkillRisk? ExpectedRisk(string id) => id switch
    {
        "pdf.read" or "image.inspect" => SkillRisk.LocalRead,
        "pdf.create" or "image.create" => SkillRisk.LocalCreate,
        "web.read" => SkillRisk.InternetRead,
        "mcp.tools.list" => SkillRisk.EngineCall,
        _ => null
    };

    // Exact standalone proposal fence, outside generic fenced code blocks. No recursive scan,
    // inline code, blockquotes, alternate markers, indentation or markdown example extraction.
    private static (string? Payload, string? Error) Extract(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        char genericMarker = '\0';
        var genericLength = 0;
        StringBuilder? capture = null;
        string? payload = null;
        int openings = 0;
        foreach (var line in lines)
        {
            if (capture is not null)
            {
                if (line == EndFence)
                {
                    payload = capture.ToString();
                    capture = null;
                    continue;
                }
                if (capture.Length + line.Length + 1 > MaxJsonChars) return (null, "proposal-too-large");
                if (FenceLine(line, out _, out _, out _)) return (null, "nested-or-malformed-fence");
                capture.Append(line).Append('\n');
                continue;
            }
            if (genericMarker != '\0')
            {
                if (FenceLine(line, out var marker, out var length, out var tail) &&
                    marker == genericMarker && length >= genericLength && tail.Trim().Length == 0)
                { genericMarker = '\0'; genericLength = 0; }
                continue;
            }
            if (line == Fence)
            {
                if (++openings > 1) return (null, "multiple-proposals");
                capture = new StringBuilder();
                continue;
            }
            if (FenceLine(line, out var startMarker, out var startLength, out _))
            { genericMarker = startMarker; genericLength = startLength; }
        }
        if (capture is not null) return (null, "unclosed-proposal");
        return (payload, null);
    }

    private static bool FenceLine(string line, out char marker, out int count, out string tail)
    {
        marker = '\0'; count = 0; tail = "";
        var start = 0;
        while (start < line.Length && line[start] == ' ' && start < 4) start++;
        if (start >= line.Length || start == 4 || line[start] is not ('\x60' or '~')) return false;
        marker = line[start];
        var end = start;
        while (end < line.Length && line[end] == marker) end++;
        count = end - start;
        if (count < 3) return false;
        tail = line[end..];
        return true;
    }

    private static bool AllowedText(string? value, int limit, bool multiline = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit) return false;
        foreach (var rune in value.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                rune.Value == 0xfffd) return false;
            if (cat == UnicodeCategory.Control &&
                (!multiline || rune.Value is not ('\t' or '\r' or '\n'))) return false;
        }
        return true;
    }
    private static bool PositiveInt(string value, int min, int max, out int number)
    {
        number = 0;
        return value.Length is > 0 and <= 6 && value.All(c => c is >= '0' and <= '9') &&
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= min && number <= max;
    }
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool HexColor(string value) => value.Length == 7 && value[0] == '#' &&
        value.Skip(1).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    // Pure syntactic screening, not authorization or DNS verification. The user must choose the
    // final address manually and the actual approved skill still runs its own public-network guard.
    private static bool PublicUrlSuggestion(string value)
    {
        if (!AllowedText(value, 1024) || value.Any(char.IsWhiteSpace) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) || value.Contains('?') || value.Contains('#') ||
            uri.HostNameType != UriHostNameType.Dns || uri.Host.Any(c => c > 127)) return false;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length > 253 || !host.Contains('.') || host.StartsWith("xn--", StringComparison.Ordinal) ||
            host.Contains(".xn--", StringComparison.Ordinal) || IPAddress.TryParse(host, out _)) return false;
        var labels = host.Split('.');
        if (labels.Any(label => label.Length is 0 or > 63 ||
            label[0] == '-' || label[^1] == '-' ||
            label.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))) return false;
        if (labels[^1] is "localhost" or "local" or "internal" or "lan" or "home" or "onion" or "invalid" or "test" or "localdomain") return false;
        return true;
    }
}
