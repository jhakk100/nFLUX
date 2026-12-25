using System.Diagnostics;
using System.Text.Json;

namespace Flux.Core.Connections;

public enum ModelOperation { ConnectionTest, Participant, Moderator, ImageDescription, Plan, Worker, Synthesis }
public enum ModelOutcome
{
    Success, TokenLimit, EmptyFinalContent, Timeout, Cancelled, HttpError, TransportError,
    InvalidResponse, ResponseTooLarge, Rejected
}
public enum ModelFinishReason { Missing, Stop, Length, ContentFilter, ToolCalls, FunctionCall, Other }

/// <summary>One completed chat request. No request, response text, identifiers, headers or exception objects.</summary>
public sealed record ModelCompletionDiagnostic(
    DateTimeOffset CompletedAtUtc, TimeSpan Elapsed, ModelOperation Operation, ModelOutcome Outcome,
    int? HttpStatusCode, ModelFinishReason FinishReason, int RequestedMaxTokens,
    int? PromptTokens, int? CompletionTokens, int? TotalTokens, int? ReasoningTokens);

/// <summary>Bounded in-memory history for one destination. Only the caller's validated model ID indexes it.</summary>
internal sealed class ModelDiagnosticHistory
{
    private const int Capacity = 64;
    private readonly List<(string Model, ModelCompletionDiagnostic Diagnostic)> _recent = new(Capacity);

    internal IReadOnlyList<ModelCompletionDiagnostic> Read(string model)
    {
        lock (_recent)
            return _recent.Where(row => row.Model == model).Select(row => row.Diagnostic).ToArray();
    }

    internal async Task<string> CompleteAsync(string model, ModelOperation operation, int budget,
        Func<Action<int>, Task<JsonDocument>> send, Action<string> validate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        var finish = ModelFinishReason.Missing;
        int? prompt = null, completion = null, total = null, reasoning = null;
        var outcome = ModelOutcome.TransportError;
        try
        {
            using var reply = await send(code => status = code).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            outcome = ModelOutcome.InvalidResponse;
            var root = reply.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    prompt = Count(usage, "prompt_tokens");
                    completion = Count(usage, "completion_tokens");
                    total = Count(usage, "total_tokens");
                    if (usage.TryGetProperty("completion_tokens_details", out var details) &&
                        details.ValueKind == JsonValueKind.Object)
                        reasoning = Count(details, "reasoning_tokens");
                    reasoning ??= Count(usage, "reasoning_tokens");
                }
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0 && choices[0].ValueKind == JsonValueKind.Object &&
                    choices[0].TryGetProperty("finish_reason", out var reason))
                    finish = Finish(reason);
            }
            var answer = ModelHttp.FinalText(reply, budget, ct);
            outcome = ModelOutcome.Rejected;
            validate(answer);
            ct.ThrowIfCancellationRequested();
            outcome = ModelOutcome.Success;
            return answer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = ModelOutcome.Cancelled;
            throw;
        }
        catch (TimeoutException) { outcome = ModelOutcome.Timeout; throw; }
        catch (ModelOutputException ex)
        {
            outcome = ex.Reason == ModelOutputFailure.TokenLimit ? ModelOutcome.TokenLimit : ModelOutcome.EmptyFinalContent;
            throw;
        }
        catch (ModelHttp.Failure ex) { outcome = ex.Outcome; throw; }
        finally
        {
            var diagnostic = new ModelCompletionDiagnostic(DateTimeOffset.UtcNow, Stopwatch.GetElapsedTime(started),
                operation, outcome, status, finish, budget, prompt, completion, total, reasoning);
            lock (_recent)
            {
                if (_recent.Count == Capacity) _recent.RemoveAt(Capacity - 1);
                _recent.Insert(0, (model, diagnostic));
            }
        }
    }

    private static int? Count(JsonElement source, string name) =>
        source.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number &&
        field.TryGetInt32(out int value) && value >= 0 ? value : null;

    private static ModelFinishReason Finish(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.String) return ModelFinishReason.Other;
        if (field.ValueEquals("stop")) return ModelFinishReason.Stop;
        if (field.ValueEquals("length")) return ModelFinishReason.Length;
        if (field.ValueEquals("content_filter")) return ModelFinishReason.ContentFilter;
        if (field.ValueEquals("tool_calls")) return ModelFinishReason.ToolCalls;
        if (field.ValueEquals("function_call")) return ModelFinishReason.FunctionCall;
        return ModelFinishReason.Other;
    }
}
