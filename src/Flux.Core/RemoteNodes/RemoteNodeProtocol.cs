using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;

namespace Flux.Core.RemoteNodes;

internal sealed class NodeFailure(RemoteNodeState state) : InvalidOperationException(state switch
{
    RemoteNodeState.ApprovalRequired => "상대 기기에서 이 클라이언트의 추론 권한을 확인하세요.",
    RemoteNodeState.Offline => "선택한 기기에 연결할 수 없습니다.",
    _ => "원격 기기의 응답을 확인할 수 없습니다."
})
{
    internal RemoteNodeState State { get; } = state;
}

// Status can be temporarily unavailable while an older host is processing inference.
internal sealed class NodeBusy : InvalidOperationException { }

// Only an absent or occupied telemetry endpoint permits a status-only refresh.
internal sealed class TelemetryUnavailable : InvalidOperationException { }

internal static class RemoteNodeProtocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static bool ValidAlias(string? name) =>
        name is { Length: >= 1 and <= 80 } && char.IsAsciiLetterOrDigit(name[0]) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static async Task<string[]> StatusAsync(HttpClient client, Guid nodeId, string clientHash,
        CancellationToken ct)
    {
        var requestId = Guid.NewGuid();
        using var doc = await SendAsync(client, "status", new { nodeId, requestId }, 16 * 1024, ct).ConfigureAwait(false);
        var root = Verify(doc, nodeId, requestId, clientHash, "models");
        var models = root.GetProperty("models");
        if (models.GetArrayLength() > 64) throw new JsonException();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in models.EnumerateArray())
        {
            var name = item.GetString();
            if (!ValidAlias(name) || !names.Add(name!)) throw new JsonException();
        }
        return names.ToArray();
    }

    internal static async Task<RemoteDeviceTelemetry> TelemetryAsync(HttpClient client, Guid nodeId,
        string clientHash, CancellationToken ct)
    {
        var requestId = Guid.NewGuid();
        using var doc = await SendAsync(client, "telemetry", new { nodeId, requestId }, 16 * 1024, ct).ConfigureAwait(false);
        var root = Verify(doc, nodeId, requestId, clientHash, "model", "activeRequests", "queuedRequests",
            "totalBytes", "availableBytes", "unifiedMemory", "availableIsEstimate", "dedicatedGpuBytes", "availableDedicatedGpuBytes");
        var model = root.GetProperty("model").GetString();
        if (!ValidAlias(model)) throw new JsonException();
        long? Bounded(string name, long max)
        {
            var item = root.GetProperty(name);
            if (item.ValueKind == JsonValueKind.Null) return null;
            if (!item.TryGetInt64(out long value) || value < 0 || value > max) throw new JsonException();
            return value;
        }
        int? active = (int?)Bounded("activeRequests", 1);
        int? queued = (int?)Bounded("queuedRequests", 4096);
        var total = Bounded("totalBytes", 1L << 50);
        var available = Bounded("availableBytes", 1L << 50);
        var gpu = Bounded("dedicatedGpuBytes", 1L << 50);
        var freeGpu = Bounded("availableDedicatedGpuBytes", 1L << 50);
        bool unified = root.GetProperty("unifiedMemory").GetBoolean();
        if (available != null && (total == null || available > total) ||
            freeGpu != null && (gpu == null || freeGpu > gpu) ||
            unified && (gpu != null || freeGpu != null) ||
            (active == null) != (queued == null)) throw new JsonException();
        return new(model!, active, queued, new(total, available, unified, gpu,
            root.GetProperty("availableIsEstimate").GetBoolean(), freeGpu), DateTimeOffset.UtcNow);
    }

    internal const int SessionResponseLimit = ((SessionHandoffCodec.MaxBytes + 2) / 3) * 4 + 4096;

    internal static async Task<SessionHandoff> SessionAsync(HttpClient client,Guid nodeId,string clientHash,
        Guid sessionId,string headSha256,CancellationToken ct)
    {
        if (sessionId==Guid.Empty || headSha256 is not { Length:64 } || !headSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Select the exact session ID and revision hash.");
        headSha256=headSha256.ToUpperInvariant();
        var requestId=Guid.NewGuid();
        using var doc=await SendAsync(client,"session",new { nodeId,requestId,sessionId,headSha256 },SessionResponseLimit,ct)
            .ConfigureAwait(false);
        var root=Verify(doc,nodeId,requestId,clientHash,"snapshot");
        var encoded=root.GetProperty("snapshot").GetString() ?? throw new JsonException();
        if (encoded.Length>((SessionHandoffCodec.MaxBytes + 2)/3)*4) throw new JsonException();
        var value=SessionHandoffCodec.Decode(Convert.FromBase64String(encoded));
        if (value.SessionId!=sessionId || value.HeadSha256!=headSha256) throw new JsonException();
        return value;
    }

    internal static async Task<string> InferAsync(HttpClient client, Guid nodeId, string clientHash, RoomTurnRequest turn,
        CancellationToken ct)
    {
        if (turn.Dialogue != null)
            throw new InvalidOperationException("역할 간 직접 질문은 현재 원격 프로토콜에서 지원하지 않습니다.");
        var requestId = Guid.NewGuid();
        var model = turn.Speaker.Model;
        int maxTokens = turn.IsModerator ? 1280 : 768;
        // No client paths, project/session IDs, API keys, tools or executable instructions.
        var body = new
        {
            nodeId, requestId, model, maxTokens, turn.Goal, turn.Round, turn.IsModerator, turn.Speaker.Name,
            turn.Speaker.Role, decisionMode = turn.DecisionMode.ToString(),
            history = RoomTurnContext.History(turn).Where(m => m.Kind == RoomMessageKind.Member)
                .TakeLast(6).Select(m => new { m.Author, m.Content }),
            sessionContext = RoomTurnContext.Completed(turn).Select(p => new { p.Goal, p.FinalDecision })
        };
        using var doc = await SendAsync(client, "infer", body, 64 * 1024, ct).ConfigureAwait(false);
        var root = Verify(doc, nodeId, requestId, clientHash, "model", "finishReason", "content");
        if (root.GetProperty("model").GetString() != model) throw new JsonException();
        var finish = root.GetProperty("finishReason").GetString();
        if (finish == "length") throw new ModelOutputException(ModelOutputFailure.TokenLimit, maxTokens);
        if (finish != "stop") throw new JsonException();
        var answer = root.GetProperty("content").GetString()?.Trim();
        if (string.IsNullOrEmpty(answer) || ModelHttp.OnlyThinkingBlocks(answer))
            throw new ModelOutputException(ModelOutputFailure.EmptyFinalContent, maxTokens);
        if (answer.Length > (turn.IsModerator ? RoomService.MaxProposal : RoomService.MaxSpeech)) throw new JsonException();
        return answer;
    }

    private static JsonElement Verify(JsonDocument doc, Guid nodeId, Guid requestId, string clientHash, params string[] fields)
    {
        var root = doc.RootElement;
        var required = new HashSet<string>(fields, StringComparer.Ordinal) { "nodeId", "requestId", "clientSha256", "approved" };
        foreach (var field in root.EnumerateObject())
            if (!required.Remove(field.Name)) throw new JsonException();
        if (required.Count != 0 || root.GetProperty("nodeId").GetGuid() != nodeId ||
            root.GetProperty("requestId").GetGuid() != requestId || root.GetProperty("clientSha256").GetString() != clientHash)
            throw new JsonException();
        if (!root.GetProperty("approved").GetBoolean()) throw new NodeFailure(RemoteNodeState.ApprovalRequired);
        return root;
    }

    private static async Task<JsonDocument> SendAsync(HttpClient client, string operation, object body, int limit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        if (bytes.Length > 128 * 1024) throw new JsonException();
        using var request = new HttpRequestMessage(HttpMethod.Post, "nflux/v1/" + operation)
        {
            Content = new ByteArrayContent(bytes),
            Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (operation == "status" && response.StatusCode == HttpStatusCode.Conflict) throw new NodeBusy();
        if (operation == "telemetry" && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            throw new TelemetryUnavailable();
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new NodeFailure(RemoteNodeState.ApprovalRequired);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            throw new NodeFailure(RemoteNodeState.Offline);
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
            throw new TimeoutException();
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentType?.MediaType != "application/json" ||
            headers.ContentEncoding.Count != 0 || headers.ContentLength > limit)
            throw new JsonException();
        var data = await NetworkGuard.ReadBoundedAsync(response.Content, limit, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (headers.ContentLength is long expected && expected != data.Length) throw new JsonException();
        return JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 5 });
    }
}
