using System.Net;
using System.Text;
using System.Text.Json;

internal enum Mode { Normal, Offline, Redirect, WrongNode, WrongClient, Replay, Oversized, BadAlias,
    TokenLimit, Stall, IgnoreCancellation, UnexpectedAction, WrongModel, BadMemory, OldHost, ProbeStall, IgnoreStatusCancellation, LegacyBusy,
    TlsFailure, Timeout, Unavailable, Denied, RedirectUsage, UsageBusy, HoldUsage, StallUsage }

/// <summary>No socket, listener or real TLS session. The factory supplies the simulated TLS identity.</summary>
internal sealed class MockNode(Guid nodeId, string host, string alias)
{
    internal string? ApprovedClient;
    internal Mode Behavior;
    internal Mode? UsageOnly;
    internal Guid? OtherPeer;
    internal int StatusCalls, Inferences, TelemetryCalls;
    internal List<int> Histories { get; } = [];
    internal List<string> Goals { get; } = [];
    internal HashSet<Guid> RequestIds { get; } = [];
    internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal HttpMessageHandler Connect(string client) => new Handler(this, client);

    private sealed class Handler(MockNode owner, string client) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            owner.HandleAsync(client, request, ct);
    }

    private async Task<HttpResponseMessage> HandleAsync(string client, HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        if (request.Method != HttpMethod.Post || uri.Scheme != "https" || uri.Host != host || uri.Port != 9443 ||
            uri.Query != "" || request.Headers.Authorization != null ||
            uri.AbsolutePath is not ("/nflux/v1/status" or "/nflux/v1/infer" or "/nflux/v1/telemetry"))
            throw new Exception("unexpected transport");
        using var input = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
        var body = input.RootElement;
        var id = body.GetProperty("requestId").GetGuid();
        if (body.GetProperty("nodeId").GetGuid() != nodeId || !RequestIds.Add(id)) throw new Exception("wrong request");
        bool status = uri.AbsolutePath.EndsWith("/status", StringComparison.Ordinal);
        bool telemetry = uri.AbsolutePath.EndsWith("/telemetry", StringComparison.Ordinal);
        var mode = telemetry ? UsageOnly ?? Behavior : Behavior;
        if (telemetry)
        {
            TelemetryCalls++;
            if (body.EnumerateObject().Count() != 2) throw new Exception("prompt leaked to telemetry");
            if (Behavior is Mode.OldHost or Mode.ProbeStall or Mode.IgnoreStatusCancellation or Mode.LegacyBusy) return new(HttpStatusCode.NotFound);
            if (mode == Mode.TlsFailure)
                throw new HttpRequestException(HttpRequestError.SecureConnectionError, "private-tls-detail",
                    new System.Security.Authentication.AuthenticationException());
            if (mode == Mode.Timeout) return new(HttpStatusCode.GatewayTimeout);
            if (mode == Mode.Unavailable) return new(HttpStatusCode.ServiceUnavailable);
            if (mode == Mode.Denied) return new(HttpStatusCode.Forbidden);
            if (mode == Mode.RedirectUsage) return new(HttpStatusCode.TemporaryRedirect);
            if (mode == Mode.UsageBusy) return new(HttpStatusCode.Conflict);
            if (mode == Mode.StallUsage) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (mode == Mode.HoldUsage)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
        }
        else if (status)
        {
            StatusCalls++;
            if (body.EnumerateObject().Count() != 2) throw new Exception("prompt leaked to status");
            if (Behavior == Mode.LegacyBusy) return new(HttpStatusCode.Conflict);
            if (Behavior == Mode.ProbeStall)
            {
                Stalled.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            if (Behavior == Mode.IgnoreStatusCancellation)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
        }
        else
        {
            Inferences++;
            Goals.Add(body.GetProperty("goal").GetString()!);
            Histories.Add(body.GetProperty("history").GetArrayLength());
            if (body.GetProperty("model").GetString() != alias || body.GetProperty("maxTokens").GetInt32() !=
                (body.GetProperty("isModerator").GetBoolean() ? 1280 : 768)) throw new Exception("bad model selection");
        }
        if (client != ApprovedClient) return new(HttpStatusCode.Forbidden);
        if (mode == Mode.Offline) throw new HttpRequestException("private-detail");
        if (Behavior == Mode.Redirect)
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            redirect.Headers.Location = new Uri("https://192.168.1.66:9443/");
            return redirect;
        }
        if (Behavior == Mode.Oversized) return Json(new string('x', 70000));
        var reply = new Dictionary<string, object?>
        {
            ["nodeId"] = mode == Mode.WrongNode ? OtherPeer ?? Guid.NewGuid() : nodeId,
            ["requestId"] = mode == Mode.Replay ? Guid.Empty : id,
            ["clientSha256"] = mode == Mode.WrongClient ? "mismatch" : client,
            ["approved"] = true
        };
        if (telemetry)
        {
            reply["model"] = alias;
            reply["activeRequests"] = 1;
            reply["queuedRequests"] = 0;
            reply["totalBytes"] = 32L << 30;
            reply["availableBytes"] = (Behavior == Mode.BadMemory ? 64L : 15L) << 30;
            reply["unifiedMemory"] = true;
            reply["availableIsEstimate"] = true;
            reply["dedicatedGpuBytes"] = null;
            reply["availableDedicatedGpuBytes"] = null;
        }
        else if (status) reply["models"] = new[] { Behavior == Mode.BadAlias ? "../private.gguf" : alias };
        else
        {
            if (Behavior == Mode.Stall)
            {
                Stalled.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            if (Behavior == Mode.IgnoreCancellation)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            if (Behavior == Mode.UnexpectedAction) reply["tool_calls"] = new[] { "forbidden" };
            reply["model"] = Behavior == Mode.WrongModel ? "other" : alias;
            reply["finishReason"] = Behavior == Mode.TokenLimit ? "length" : "stop";
            reply["content"] = Behavior == Mode.TokenLimit ? "private-partial" : "public " + alias;
        }
        return Json(reply);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
