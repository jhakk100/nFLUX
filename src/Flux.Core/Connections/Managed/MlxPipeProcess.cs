using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace Flux.Core.Connections;

internal interface IMlxEngineProcess : IEngineProcess
{
    bool Ready { get; }
    Task PrepareAsync(string alias, CancellationToken ct);
    Task<byte[]> ExchangeAsync(byte[] request, CancellationToken ct);
    void Invalidate();
    void InvalidateProtocol() => Invalidate();
    MlxWorkerDiagnostic? Diagnostic() => null;
    MlxExitObservation? ExitObservation() => null;
}

/// <summary>Owns exactly the selected Python child; no listener, process lookup, or unrelated process kill.</summary>
internal sealed class MlxPipeProcess : IMlxEngineProcess
{
    internal const int FrameLimit = 256 * 1024;
    private readonly Process _child;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _ready;
    private readonly object _diagnosticGate = new();
    private MlxWorkerDiagnostic? _diagnostic;
    private MlxExitObservation? _exit;
    private bool _terminationRequested;
    public MlxPipeProcess(ProcessStartInfo start)
    {
        _child = Process.Start(start) ?? throw new InvalidOperationException();
        _ = DrainErrorsAsync();
    }
    public bool HasExited => _child.HasExited;
    public bool Ready => _ready && !HasExited;
    public bool OwnsListener(int port) => false;
    public Task<byte[]> ReadCatalogAsync(CancellationToken ct) => throw new NotSupportedException();

    private async Task DrainErrorsAsync()
    {
        try { await _child.StandardError.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception) { }
    }

    public async Task PrepareAsync(string alias, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException();
        try
        {
            if (_ready || HasExited) throw new InvalidOperationException();
            using var cancelling = ct.Register(Invalidate);
            var bytes = await ReadFrameAsync(_child.StandardOutput.BaseStream, ct).WaitAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (!MlxPipeTransport.Exact(root, "kind", "alias", "context") ||
                root.GetProperty("kind").GetString() != "ready" || root.GetProperty("alias").GetString() != alias ||
                !root.GetProperty("context").TryGetInt32(out var context) || context is < 2 or > 16384)
                throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            _ready = true;
        }
        catch (Exception ex) { RecordFailure(MlxWorkerPhase.Ready, ex, ct); Invalidate(); throw; }
        finally { _gate.Release(); }
    }
    public async Task<byte[]> ExchangeAsync(byte[] request, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException();
        try
        {
            if (!Ready) throw new InvalidOperationException();
            using var cancelling = ct.Register(Invalidate);
            await WriteFrameAsync(_child.StandardInput.BaseStream, request, ct).WaitAsync(ct).ConfigureAwait(false);
            return await ReadFrameAsync(_child.StandardOutput.BaseStream, ct).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Never reuse an uncertain frame stream or retry a POST. Cancellation kills only our child.
            RecordFailure(MlxWorkerPhase.Turn, ex, ct);
            Invalidate();
            throw;
        }
        finally { _gate.Release(); }
    }

    // A process exit code is reported only after the OS process handle confirms exit.
    // Record whether a termination was already requested: that is not evidence of a crash cause.
    private MlxExitObservation? ObserveExitLocked()
    {
        if (_exit != null) return _exit;
        try
        {
            if (_child.HasExited) _exit = new(_child.ExitCode, _terminationRequested);
        }
        catch (Exception) { /* Diagnostics cannot alter cleanup or inference behavior. */ }
        return _exit;
    }

    public MlxExitObservation? ExitObservation()
    { lock (_diagnosticGate) return ObserveExitLocked(); }

    public MlxWorkerDiagnostic? Diagnostic()
    {
        lock (_diagnosticGate)
        {
            var exit = ObserveExitLocked();
            if (_diagnostic == null && _ready && exit is { AfterTerminationRequest:false })
                _diagnostic = new(MlxWorkerPhase.Idle, MlxWorkerOutcome.UnexpectedExit);
            if (_diagnostic != null && exit != null)
                _diagnostic = _diagnostic with { ExitCode = exit.Code, ExitObservedAfterTerminationRequest = exit.AfterTerminationRequest };
            return _diagnostic;
        }
    }

    private void RecordFailure(MlxWorkerPhase phase, Exception error, CancellationToken ct)
    {
        lock (_diagnosticGate)
        {
            if (_diagnostic != null) return;
            var exit = ObserveExitLocked();
            var outcome = ct.IsCancellationRequested ? MlxWorkerOutcome.Cancelled :
                error is InvalidDataException or JsonException ? MlxWorkerOutcome.FrameRejected :
                exit is { AfterTerminationRequest:false } ? MlxWorkerOutcome.UnexpectedExit :
                error is IOException ? MlxWorkerOutcome.PipeFailure :
                phase == MlxWorkerPhase.Ready ? MlxWorkerOutcome.ReadyFailed : MlxWorkerOutcome.PipeFailure;
            _diagnostic = new(phase, outcome, exit?.Code, exit?.AfterTerminationRequest);
        }
    }

    public void InvalidateProtocol()
    {
        RecordFailure(MlxWorkerPhase.Turn, new InvalidDataException(), default);
        Invalidate();
    }

    public void Invalidate()
    {
        _ready = false;
        try { Kill(); }
        catch (Exception) { /* ManagedLocalEngine retains handle/lease for explicit Stop retry. */ }
    }
    public void Kill()
    {
        _ready = false;
        lock (_diagnosticGate)
        {
            ObserveExitLocked();
            try
            {
                if (!HasExited)
                {
                    // If natural exit races this request we still label the later
                    // observation only as after-request, never as a proven kill cause.
                    _terminationRequested = true;
                    _child.Kill(entireProcessTree: false);
                }
            }
            catch (InvalidOperationException) when (HasExited) { }
        }
    }
    public async Task<int> WaitAsync(CancellationToken ct)
    {
        await _child.WaitForExitAsync(ct).ConfigureAwait(false);
        return _child.ExitCode;
    }
    public void Dispose() { _ready = false; _child.Dispose(); _gate.Dispose(); }

    internal static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] head = new byte[4];
        await stream.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (length is 0 or > FrameLimit) throw new InvalidDataException();
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }
    internal static async Task WriteFrameAsync(Stream stream, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length is 0 or > FrameLimit) throw new InvalidDataException();
        byte[] head = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(head, (uint)bytes.Length);
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Only a synthetic OpenAI request/response adapter. No socket is opened.</summary>
internal sealed class MlxPipeTransport(IMlxEngineProcess pipe, MlxLmAdapter adapter) : HttpMessageHandler
{
    internal const string BaseAddress = "http://127.0.0.1:1/v1";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!pipe.Ready || pipe.HasExited) return new(HttpStatusCode.ServiceUnavailable);
        if (request.RequestUri != new Uri(BaseAddress + "/chat/completions") || request.Method != HttpMethod.Post ||
            request.Headers.Authorization != null || request.Content is not { } content ||
            content.Headers.ContentType?.MediaType != "application/json" || content.Headers.ContentEncoding.Count != 0)
            return new(HttpStatusCode.BadRequest);
        byte[] body;
        try { body = await NetworkGuard.ReadBoundedAsync(content, 128 * 1024, ct).ConfigureAwait(false); }
        catch (NetworkGuard.ResponseTooLargeException) { return new(HttpStatusCode.RequestEntityTooLarge); }
        using var parsed = ParseRequest(body, out var budget);
        if (parsed == null || budget > adapter.OutputLimit || budget >= adapter.ContextLimit ||
            parsed.RootElement.GetProperty("model").GetString() != adapter.ModelId)
            return new(HttpStatusCode.BadRequest);
        var id = Guid.NewGuid().ToString("N");
        var envelope = JsonSerializer.SerializeToUtf8Bytes(new { kind = "chat", id, request = parsed.RootElement });
        if (envelope.Length > MlxPipeProcess.FrameLimit) return new(HttpStatusCode.RequestEntityTooLarge);
        bool exchanged = false;
        try
        {
            var answer = await pipe.ExchangeAsync(envelope, ct).ConfigureAwait(false);
            exchanged = true;
            ct.ThrowIfCancellationRequested();
            return ParseReply(answer, id, adapter.ModelId, budget, adapter.ContextLimit);
        }
        catch
        {
            if (exchanged && !ct.IsCancellationRequested) pipe.InvalidateProtocol();
            else pipe.Invalidate();
            throw;
        }
    }

    internal static bool Exact(JsonElement obj, params string[] keys)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var set = new HashSet<string>(keys, StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject())
            if (!set.Remove(p.Name)) return false;
        return set.Count == 0;
    }

    private static JsonDocument? ParseRequest(byte[] bytes, out int budget)
    {
        budget = 0;
        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            bool effort = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("reasoning_effort", out _);
            bool hasSeed = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("seed", out _);
            var expected = new List<string> { "model", "messages", "max_tokens", "temperature", "stream" };
            if (effort) expected.Add("reasoning_effort");
            if (hasSeed) expected.Add("seed");
            if (!Exact(root, expected.ToArray()) ||
                (hasSeed && (root.GetProperty("seed").ValueKind != JsonValueKind.Number ||
                    !root.GetProperty("seed").TryGetInt32(out var seed) || seed < 0)) ||
                root.GetProperty("model").ValueKind != JsonValueKind.String ||
                !root.GetProperty("max_tokens").TryGetInt32(out budget) || budget < 1 ||
                !root.GetProperty("temperature").TryGetDouble(out var temp) || temp is < 0 or > 1 ||
                root.GetProperty("stream").ValueKind != JsonValueKind.False)
                throw new InvalidDataException();
            if (effort && root.GetProperty("reasoning_effort").ValueKind != JsonValueKind.Null &&
                !root.GetProperty("reasoning_effort").ValueEquals("none")) throw new InvalidDataException();
            var msgs = root.GetProperty("messages");
            if (msgs.ValueKind != JsonValueKind.Array || msgs.GetArrayLength() is < 1 or > 64) throw new InvalidDataException();
            foreach (var msg in msgs.EnumerateArray())
                if (!Exact(msg,"role","content") || msg.GetProperty("role").ValueKind != JsonValueKind.String ||
                    msg.GetProperty("role").GetString() is not ("system" or "user" or "assistant") ||
                    msg.GetProperty("content").ValueKind != JsonValueKind.String) throw new InvalidDataException();
            return doc;
        }
        catch { doc?.Dispose(); return null; }
    }

    internal static HttpResponseMessage ParseReply(byte[] bytes, string id, string alias, int budget, int context)
    {
        if (bytes.Length > MlxPipeProcess.FrameLimit) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;
        if (root.GetProperty("kind").GetString() != "reply" || root.GetProperty("id").GetString() != id ||
            root.GetProperty("alias").GetString() != alias || !root.GetProperty("status").TryGetInt32(out int status))
            throw new InvalidDataException();
        if (status == 400 && Exact(root, "kind","id","alias","status")) return new(HttpStatusCode.BadRequest);
        if (status != 200 || !Exact(root,"kind","id","alias","status","result","prompt_tokens","generated_tokens") ||
            root.GetProperty("prompt_tokens").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("prompt_tokens").TryGetInt32(out int prompt) || prompt <= 0 || prompt > context - budget ||
            root.GetProperty("generated_tokens").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("generated_tokens").TryGetInt32(out int generated) || generated < 1 || generated > budget)
            throw new InvalidDataException();
        var result = root.GetProperty("result");
        if (!Exact(result, "choices") || result.GetProperty("choices").ValueKind != JsonValueKind.Array ||
            result.GetProperty("choices").GetArrayLength() != 1) throw new InvalidDataException();
        var choice = result.GetProperty("choices")[0];
        if (!Exact(choice,"finish_reason","message") || choice.GetProperty("finish_reason").GetString() is not ("stop" or "length") ||
            !Exact(choice.GetProperty("message"), "content") || choice.GetProperty("message").GetProperty("content").ValueKind != JsonValueKind.String)
            throw new InvalidDataException();
        // The worker reports these counts separately; they have already passed the
        // exact identity, shape and context/budget guards above. Do not infer a
        // reasoning count or inspect the answer text for diagnostics.
        var total = (long)prompt + generated;
        if (total < 0 || total > int.MaxValue || total > context)
            throw new InvalidDataException();
        var response = JsonSerializer.Serialize(new
        {
            choices = result.GetProperty("choices"),
            usage = new { prompt_tokens = prompt, completion_tokens = generated, total_tokens = (int)total }
        });
        return new(HttpStatusCode.OK)
        { Content = new StringContent(response, System.Text.Encoding.UTF8, "application/json") };
    }
}
