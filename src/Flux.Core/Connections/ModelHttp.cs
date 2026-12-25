using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Flux.Core.Connections;

public enum ModelOutputFailure { TokenLimit, EmptyFinalContent }

/// <summary>Safe for display. The message contains no model response, private reasoning or credentials.</summary>
public sealed class ModelOutputException : InvalidOperationException
{
    public ModelOutputFailure Reason { get; }
    public int RequestedMaxTokens { get; }

    internal ModelOutputException(ModelOutputFailure reason, int maxTokens)
        : base(reason == ModelOutputFailure.TokenLimit
            ? $"출력 토큰 한도에 도달해 답변이 완성되지 않았습니다. 요청한 한도는 {maxTokens}토큰입니다. " +
              "짧은 답변을 요청하거나 출력 한도를 조정하세요. 지원하는 모델에서는 추론 강도를 낮추거나 끌 수 있습니다."
            : $"모델이 최종 답변을 보내지 않았습니다. 요청한 출력 한도는 {maxTokens}토큰입니다. " +
              "짧은 답변을 요청하거나 모델의 채팅 형식, 추론 설정과 출력 한도를 확인하세요.")
    {
        Reason = reason;
        RequestedMaxTokens = maxTokens;
    }
}

/// <summary>Only model discovery is replayable. A POST failure cannot prove that billing or inference did not start.</summary>
internal static class ModelHttp
{
    internal static readonly TimeSpan LocalInferenceTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Backoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(2);

    // Inspect finish_reason before looking for text. Even a non-empty prefix is unusable after length.
    // Only the public content field can supply an answer. Never read reasoning_content.
    internal static string FinalText(JsonDocument reply, int maxTokens, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = reply.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
            choices[0].ValueKind != JsonValueKind.Object)
            throw new Failure("호환되는 채팅 응답 형식이 아닙니다.");
        var choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out var finish))
        {
            if (finish.ValueKind == JsonValueKind.String && finish.ValueEquals("length"))
                throw new ModelOutputException(ModelOutputFailure.TokenLimit, maxTokens);
            if (finish.ValueKind != JsonValueKind.String || !finish.ValueEquals("stop"))
                throw new Failure("완료된 텍스트 답변만 지원합니다. 도구 요청은 실행하지 않습니다.");
        }
        if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind != JsonValueKind.Null &&
                (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() > 0)) ||
            (message.TryGetProperty("function_call", out var function) && function.ValueKind != JsonValueKind.Null))
            throw new Failure("지원되는 텍스트 메시지를 받지 못했습니다.");
        if (!message.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null)
            throw new ModelOutputException(ModelOutputFailure.EmptyFinalContent, maxTokens);
        if (content.ValueKind != JsonValueKind.String)
            throw new Failure("모델의 최종 답변이 텍스트 형식이 아닙니다.");
        var answer = content.GetString()?.Trim();
        if (string.IsNullOrEmpty(answer) || OnlyThinkingBlocks(answer))
            throw new ModelOutputException(ModelOutputFailure.EmptyFinalContent, maxTokens);
        return answer;
    }

    // Match the entire trimmed response only. Never strip tags from prose, code or mixed answers.
    internal static bool OnlyThinkingBlocks(ReadOnlySpan<char> text)
    {
        const string open = "<think>", close = "</think>";
        while (text.StartsWith(open, StringComparison.Ordinal))
        {
            text = text[open.Length..];
            int end = text.IndexOf(close, StringComparison.Ordinal);
            if (end < 0) return false;
            text = text[(end + close.Length)..].TrimStart();
            if (text.IsEmpty) return true;
        }
        return false;
    }

    internal static Task<JsonDocument> ModelsAsync(HttpClient client, Uri root, string? token,
        TimeSpan timeout, CancellationToken ct, Action? verify = null) =>
        SendAsync(client, new Uri(root, "models"), token, null, NetworkGuard.MaxApiBytes, timeout, ct, verify);

    internal static Task<JsonDocument> PostAsync(HttpClient client, Uri endpoint, string? token, byte[] body,
        int limit, TimeSpan timeout, CancellationToken ct, Action? verify = null, Action<int>? onStatus = null) =>
        SendAsync(client, endpoint, token, body ?? throw new ArgumentNullException(nameof(body)), limit, timeout, ct, verify, onStatus);

    // A single budget covers connection, headers, backoff and the entire bounded body.
    // Await the actual operation: detaching it would let the room start another inference prematurely.
    private static async Task<JsonDocument> SendAsync(HttpClient client, Uri endpoint, string? token,
        byte[]? body, int limit, TimeSpan timeout, CancellationToken ct, Action? verify, Action<int>? onStatus = null)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var pending = deadline.Token;
        bool local = NetworkGuard.IsLoopback(endpoint);
        string service = local ? "로컬 모델" : "등록 API";
        bool discovery = body is null;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                pending.ThrowIfCancellationRequested();
                verify?.Invoke();
                using var request = new HttpRequestMessage(discovery ? HttpMethod.Get : HttpMethod.Post, endpoint);
                if (body != null)
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                }
                if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                bool mayRetry = discovery && attempt == 0;
                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, pending)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (mayRetry && ex.StatusCode is null &&
                    ex.InnerException is not TimeoutException &&
                    ex.HttpRequestError is (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                        or HttpRequestError.ResponseEnded))
                {
                    await Task.Delay(Backoff, pending).ConfigureAwait(false);
                    continue;
                }

                TimeSpan delay = default;
                using (response)
                {
                    pending.ThrowIfCancellationRequested();
                    if (!mayRetry || !CanRetry(response, out delay))
                    {
                        onStatus?.Invoke((int)response.StatusCode);
                        if (!response.IsSuccessStatusCode) throw StatusError(response.StatusCode, service, discovery);
                        var expected = response.Content.Headers.ContentLength;
                        var bytes = await NetworkGuard.ReadBoundedAsync(response.Content, limit, pending).ConfigureAwait(false);
                        pending.ThrowIfCancellationRequested();
                        if (expected.HasValue && expected.Value != bytes.Length)
                            throw new IOException();
                        // A connection or its credentials may be revoked while a model is generating.
                        // Revalidate before accepting the delayed body (no automatic resend).
                        verify?.Invoke();
                        var result = JsonDocument.Parse(bytes);
                        if (!pending.IsCancellationRequested) return result;
                        result.Dispose();
                        throw new OperationCanceledException(pending);
                    }
                }
                await Task.Delay(delay, pending).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (ServerTimeout) { throw; }
        catch (Exception ex) when (pending.IsCancellationRequested || ex is TimeoutException ||
            ex.InnerException is TimeoutException)
        {
            throw new TimeoutException($"{service} 응답 제한 시간이 지났습니다. 서버 부하와 모델 로딩 상태를 확인하세요." +
                (discovery ? "" : " 서버에서 처리 중일 수 있어 자동으로 재전송하지 않았습니다."));
        }
        catch (Failure) { throw; }
        catch (NetworkGuard.ResponseTooLargeException) { throw new Failure($"{service} 응답이 너무 큽니다.", ModelOutcome.ResponseTooLarge); }
        catch (JsonException) { throw new Failure($"{service} 응답 JSON 형식이 올바르지 않습니다."); }
        catch (OperationCanceledException) { throw new Failure($"{service} 연결이 전송 중 중단되었습니다.", ModelOutcome.TransportError); }
        catch (Exception)
        {
            // Transport exceptions and nested errors can include credentials, response fragments or private URLs.
            throw new Failure($"{service} 연결 또는 응답 수신에 실패했습니다." +
                (discovery ? " 서버 상태와 주소를 확인하세요." : " 자동 재전송하지 않았습니다. 다시 요청하기 전에 처리 여부를 확인하세요."), ModelOutcome.TransportError);
        }
    }

    private static bool CanRetry(HttpResponseMessage response, out TimeSpan delay)
    {
        delay = Backoff;
        if (response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
            return false;
        if (!response.Headers.Contains("Retry-After")) return true;
        var hint = response.Headers.RetryAfter;
        var wait = hint?.Delta ?? (hint?.Date - DateTimeOffset.UtcNow);
        if (wait is null || wait > MaxBackoff) return false;
        if (wait > Backoff) delay = wait.Value;
        return true;
    }

    private static Exception StatusError(HttpStatusCode status, string service, bool discovery)
    {
        var hint = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "인증값과 접근 권한을 확인하세요.",
            HttpStatusCode.NotFound => "서버 경로와 모델 ID를 확인하세요.",
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => "모델이 지원하는 옵션과 입력 길이를 확인하세요.",
            HttpStatusCode.RequestEntityTooLarge => "요청 크기를 줄여 주세요.",
            HttpStatusCode.TooManyRequests => "서비스 요청 한도에 도달했습니다.",
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => "서버 응답 제한 시간이 지났습니다. 서버 부하와 모델 로딩 상태를 확인하세요.",
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable => "서버 준비 상태를 확인하세요.",
            _ => "서비스 상태를 확인하세요."
        };
        var message = $"{service} 오류 (HTTP {(int)status}). {hint}" +
            (discovery ? "" : " 자동 재전송하지 않았습니다.");
        return status is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout
            ? new ServerTimeout(message) : new Failure(message, ModelOutcome.HttpError);
    }

    private sealed class ServerTimeout(string message) : TimeoutException(message) { }
    internal sealed class Failure(string message, ModelOutcome outcome = ModelOutcome.InvalidResponse)
        : InvalidOperationException(message)
    {
        internal ModelOutcome Outcome { get; } = outcome;
    }
}
