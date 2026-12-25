using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;

namespace Flux.Core.RemoteNodes;

internal static class RemoteHostProtocol
{
    internal const int Limit = 128 * 1024;
    internal const string Status = "/nflux/v1/status";
    internal const string Telemetry = "/nflux/v1/telemetry";
    internal const string Infer = "/nflux/v1/infer";
    internal const string Session = "/nflux/v1/session";

    internal static async Task<JsonDocument> ReadAsync(HttpContent content, CancellationToken ct)
    {
        var bytes = await NetworkGuard.ReadBoundedAsync(content, Limit, ct).ConfigureAwait(false);
        if (content.Headers.ContentLength is long length && bytes.Length != length) throw new JsonException();
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 5 });
    }

    internal static void Fields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException();
        var missing = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!missing.Remove(property.Name)) throw new JsonException();
        if (missing.Count != 0) throw new JsonException();
    }

    private static string Text(JsonElement root, string key, int max, bool name = false)
    {
        var value = root.GetProperty(key).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || (name && value.Any(char.IsControl)))
            throw new JsonException();
        return value;
    }

    // Context is reconstructed per call. Neither the remote identity nor a previous
    // request's conversation becomes model input. Synthetic IDs never leave this turn.
    internal static RoomTurnRequest Turn(JsonElement root, string roomModel)
    {
        var moderator = root.GetProperty("isModerator").GetBoolean();
        int round = root.GetProperty("round").GetInt32();
        if (round is < 1 or > 2 || root.GetProperty("maxTokens").GetInt32() != (moderator ? 1280 : 768))
            throw new JsonException();
        var mode = root.GetProperty("decisionMode").GetString() switch
        {
            "UserApproval" => RoomDecisionMode.UserApproval,
            "ModeratorAutonomy" => RoomDecisionMode.ModeratorAutonomy,
            _ => throw new JsonException()
        };
        var speaker = new RoomMember(Guid.NewGuid(), Text(root, "name", 80, true), roomModel, Text(root, "role", 512));
        var history = root.GetProperty("history");
        var session = root.GetProperty("sessionContext");
        if (history.GetArrayLength() > 6 || session.GetArrayLength() > 2) throw new JsonException();
        var messages = history.EnumerateArray().Select(item =>
        {
            Fields(item, "author", "content");
            return new RoomMessage(Guid.NewGuid(), 1, Text(item, "author", 80, true), RoomMessageKind.Member,
                Text(item, "content", 1500), DateTimeOffset.UtcNow);
        }).ToArray();
        var pairs = session.EnumerateArray().Select((item, i) =>
        {
            Fields(item, "goal", "finalDecision");
            return new RoomContextPair(i + 1, Text(item, "goal", 240), Text(item, "finalDecision", 360));
        }).ToArray();
        return new RoomTurnRequest(Text(root, "goal", RoomService.MaxGoal), speaker, messages, moderator, round, mode)
            { SessionContext = pairs };
    }

    internal static HttpResponseMessage Reply(object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > 64 * 1024) return new(HttpStatusCode.BadGateway);
        var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        reply.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        reply.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        return reply;
    }
}
