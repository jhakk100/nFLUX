using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flux.Core.Connections;

public sealed record ApiConnection(Guid Id, string Name, string BaseUrl, bool AllowExternalHttps, bool RequiresToken);

public sealed record ModelCompletionOptions(Guid ConnectionId, string ModelId, string? ReasoningEffort, int? MaxTokens);

public static class ModelReference
{
    private const string Prefix = "api:";
    private const int MaxRawModelLength = 219;
    public static string Encode(Guid connectionId, string modelId)
    {
        if (connectionId == Guid.Empty) throw new ArgumentException("API 연결 ID가 없습니다.");
        return $"{Prefix}{connectionId:N}:{ValidateRawModel(modelId)}";
    }
    public static bool TryDecode(string? value, out Guid connectionId, out string modelId)
    {
        connectionId = Guid.Empty;
        modelId = "";
        if (value is null || value.Length > 256 || !value.StartsWith(Prefix, StringComparison.Ordinal)
            || value.Length <= 37 || value[36] != ':' || !Guid.TryParseExact(value.AsSpan(4, 32), "N", out connectionId)
            || connectionId == Guid.Empty) return false;
        var raw = value[37..];
        if (!IsRawModelValid(raw)) { connectionId = Guid.Empty; return false; }
        modelId = raw;
        return true;
    }
    public static string Display(string value) => TryDecode(value, out _, out var raw) ? raw : value;
    internal static bool IsRawModelValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxRawModelLength &&
        !value.Any(char.IsControl) && value == value.Trim() && !value.StartsWith(Prefix, StringComparison.Ordinal);
    internal static string ValidateRawModel(string value)
    {
        var raw = value?.Trim();
        if (!IsRawModelValid(raw)) throw new ArgumentException("모델 ID를 최대 219자로 입력하세요.");
        return raw!;
    }
}

public sealed partial class ApiConnectionRegistry : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };
    private const int MaxConnections = 64;
    private const int MaxMetadataBytes = 256 * 1024;
    private readonly object _gate = new();
    private readonly string _file;
    private readonly HttpClient? _testClient;
    private readonly (Guid ConnectionId, string ModelId)? _managedSeedRoute;
    private readonly Dictionary<Guid, string> _tokens = new();
    private readonly Dictionary<Guid, ModelDiagnosticHistory> _diagnostics = new();
    private ModelCompletionOptions[] _modelOptions = [];
    private List<ApiConnection> _connections;
    private bool _disposed;

    public ApiConnectionRegistry(string? filePath = null, HttpMessageHandler? testHandler = null)
    {
        _file = Path.GetFullPath(filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "connections.json"));
        _connections = Load();
        _testClient = testHandler is null ? null : NetworkGuard.NewClient(testHandler);
    }

    public IReadOnlyList<ApiConnection> List()
    {
        lock (_gate) { ThrowIfDisposed(); return _connections.ToArray(); }
    }

    public ApiConnection Register(string name, string baseUrl, bool allowExternalHttps = false, bool requiresToken = false)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_connections.Count >= MaxConnections) throw new InvalidOperationException("API 연결은 최대 64개까지 저장할 수 있습니다.");
            var entry = Validate(new(Guid.NewGuid(), name, baseUrl, allowExternalHttps, requiresToken));
            var next = new List<ApiConnection>(_connections) { entry };
            Save(next);
            _connections = next;
            return entry;
        }
    }

    public ApiConnection Update(Guid id, string name, string baseUrl, bool allowExternalHttps = false, bool requiresToken = false)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var old = Find(id);
            var entry = Validate(new(id, name, baseUrl, allowExternalHttps, requiresToken));
            var next = _connections.Select(c => c.Id == id ? entry : c).ToList();
            bool reset = old.BaseUrl != entry.BaseUrl || old.AllowExternalHttps != entry.AllowExternalHttps ||
                old.RequiresToken != entry.RequiresToken;
            Save(next, reset ? _modelOptions.Where(e => e.ConnectionId != id).ToArray() : _modelOptions);
            _connections = next;
            if (reset)
            {
                _tokens.Remove(id);
                _diagnostics.Remove(id);
            }
            return entry;
        }
    }

    public bool Remove(Guid id)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var next = _connections.Where(c => c.Id != id).ToList();
            if (next.Count == _connections.Count) return false;
            Save(next, _modelOptions.Where(e => e.ConnectionId != id).ToArray());
            _connections = next;
            _tokens.Remove(id);
            _diagnostics.Remove(id);
            return true;
        }
    }

    public void SetToken(Guid id, string? token)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _ = Find(id);
            if (string.IsNullOrWhiteSpace(token))
            {
                _tokens.Remove(id);
                _diagnostics.Remove(id);
                return;
            }
            if (token.Length > 2048 || token.Any(c => c < '!' || c > '~'))
                throw new ArgumentException("API 인증값 형식을 확인하세요. 공백이나 제어 문자는 허용되지 않습니다.");
            if (_tokens.GetValueOrDefault(id) != token) _diagnostics.Remove(id);
            _tokens[id] = token;
        }
    }

    public bool HasToken(Guid id)
    {
        lock (_gate) { ThrowIfDisposed(); _ = Find(id); return _tokens.ContainsKey(id); }
    }

    /// <summary>Completed chat attempts for one raw model ID, newest first. The connection retains at most 64 in RAM.</summary>
    public IReadOnlyList<ModelCompletionDiagnostic> GetRecentDiagnostics(Guid id, string modelId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _ = Find(id);
            var model = ModelReference.ValidateRawModel(modelId);
            return _diagnostics.GetValueOrDefault(id)?.Read(model) ?? Array.Empty<ModelCompletionDiagnostic>();
        }
    }

    // No inference from service names, port numbers or model prefixes. Null restores provider defaults.
    private static bool AllowedEffort(string? value) =>
        value is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max";

    private static bool AllowedBudget(int? value) => value is null or (>= 128 and <= 4096);

    public ModelCompletionOptions? GetModelOptions(Guid id, string modelId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _ = Find(id);
            var model = ModelReference.ValidateRawModel(modelId);
            return _modelOptions.FirstOrDefault(e => e.ConnectionId == id && e.ModelId == model);
        }
    }

    /// <summary>Replace both overrides for one registration and raw model ID. Null restores each default.</summary>
    public void SetModelOptions(Guid id, string modelId, string? reasoningEffort = null, int? maxTokens = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = Find(id);
            var model = ModelReference.ValidateRawModel(modelId);
            if (reasoningEffort != null && !AllowedEffort(reasoningEffort))
                throw new ArgumentException("허용된 추론 강도를 선택하거나 설정을 해제하세요.", nameof(reasoningEffort));
            if (!AllowedBudget(maxTokens))
                throw new ArgumentOutOfRangeException(nameof(maxTokens), "출력 한도는 128~4096토큰으로 설정하세요.");
            var next = _modelOptions.Where(e => e.ConnectionId != id || e.ModelId != model).ToList();
            if (reasoningEffort != null || maxTokens != null)
            {
                if (ContainsKnownToken(model) || (NetworkGuard.IsLoopback(new Uri(entry.BaseUrl)) && IsCloudAlias(model)))
                    throw new ArgumentException("모델 ID를 확인하세요.", nameof(modelId));
                next.Add(new ModelCompletionOptions(id, model, reasoningEffort, maxTokens));
            }
            Save(_connections, next.ToArray());
        }
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(Guid id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (entry, token) = GetReady(id);
        var root = NetworkGuard.ApiBase(entry.BaseUrl, entry.AllowExternalHttps);
        var local = NetworkGuard.IsLoopback(root);
        using var reply = await ModelHttp.ModelsAsync(Client(root), root, token, TimeSpan.FromSeconds(20), ct,
            () => VerifyConnection(entry, token)).ConfigureAwait(false);
        VerifyConnection(entry, token);
        if (reply.RootElement.ValueKind != JsonValueKind.Object ||
            !reply.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("OpenAI 호환 모델 목록 형식이 아닙니다.");
        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in data.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("id", out var field) || field.ValueKind != JsonValueKind.String) continue;
            var value = field.GetString();
            if (ModelReference.IsRawModelValid(value) && !ContainsToken(value!, token) && !ContainsKnownToken(value!) &&
                (!local || !IsCloudAlias(value!)))
                models.Add(value!);
            if (models.Count >= 500) break;
        }
        ct.ThrowIfCancellationRequested();
        return models.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }

    public async Task<string> TestAsync(Guid id, string modelId, CancellationToken ct = default)
    {
        var answer = await CompleteAsync(id, modelId, "Answer briefly.", "Reply only with the word OK.",
            64, 2000, TimeSpan.FromMinutes(2), ct, ModelOperation.ConnectionTest).ConfigureAwait(false);
        return "연결 테스트 성공 · 실제 응답: " + answer;
    }

    // One explicit active room turn; credentials are attached only to the connection's exact origin.
    internal async Task<string> CompleteAsync(Guid id, string modelId, string instruction, string input,
        int maxTokens, int maxChars, TimeSpan timeout, CancellationToken ct, ModelOperation operation,
        ApiConnection? expectedConnection = null, int? managedSeed = null,int? hardTokenCap=null)
    {
        ct.ThrowIfCancellationRequested();
        if (managedSeed is < 0) throw new ArgumentOutOfRangeException(nameof(managedSeed));
        var (entry, token) = GetReady(id, expectedConnection);
        var model = ModelReference.ValidateRawModel(modelId);
        if (NetworkGuard.IsLoopback(new Uri(entry.BaseUrl)) && IsCloudAlias(model))
            throw new InvalidOperationException("로컬 연결에서 클라우드 위임 모델은 지원되지 않습니다.");
        if (ContainsToken(model, token) || ContainsToken(instruction, token) || ContainsToken(input, token) ||
            ContainsKnownToken(model) || ContainsKnownToken(instruction) || ContainsKnownToken(input))
            throw new InvalidOperationException("인증값을 모델 이름이나 대화에 넣지 마세요.");
        var (payload, requestedTokens) = ChatPayload(id, model,
            new[] { new { role = "system", content = instruction }, new { role = "user", content = input } }, maxTokens, managedSeed,hardTokenCap);
        if (payload.Length > 128 * 1024) throw new InvalidOperationException("모델 요청이 너무 큽니다. 목표를 줄여 주세요.");
        return await SendChatAsync(entry, token, model, operation, payload, requestedTokens, maxChars, timeout, ct)
            .ConfigureAwait(false);
    }

    private Task<string> SendChatAsync(ApiConnection entry, string? token, string model, ModelOperation operation,
        byte[] payload, int budget, int maxChars, TimeSpan timeout, CancellationToken ct)
    {
        ModelDiagnosticHistory history;
        lock (_gate)
        {
            VerifyConnection(entry, token);
            // A revoked destination drops this history, including any late results recorded into it.
            if (!_diagnostics.ContainsKey(entry.Id)) _diagnostics.Add(entry.Id, new ModelDiagnosticHistory());
            history = _diagnostics[entry.Id];
        }
        return history.CompleteAsync(model, operation, budget,
            status => PostAsync(entry, token, "chat/completions", payload, timeout, ct, onStatus: status),
            answer =>
            {
                if (answer.Length > maxChars)
                    throw new ModelHttp.Failure("응답 길이 제한을 초과했습니다.", ModelOutcome.ResponseTooLarge);
                if (ContainsToken(answer, token) || ContainsKnownToken(answer))
                    throw new InvalidOperationException("인증값을 포함한 응답은 기록할 수 없습니다.");
            }, ct);
    }

    private HttpClient Client(Uri root) => _testClient ??
        (NetworkGuard.IsLoopback(root) ? NetworkGuard.LocalClient : NetworkGuard.PublicClient);

    private (byte[] Payload, int RequestedTokens) ChatPayload(Guid id, string model, object messages, int defaultTokens, int? managedSeed = null,int? hardTokenCap=null)
    {
        var options = GetModelOptions(id, model);
        var budget = options?.MaxTokens ?? defaultTokens;
        if(hardTokenCap is int cap)budget=Math.Min(budget,cap);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model, messages, max_tokens = budget, temperature = 0.2, stream = false,
            reasoning_effort = options?.ReasoningEffort,
            seed = _managedSeedRoute == (id, model) ? managedSeed : null
        }, Json);
        return (payload, budget);
    }

    // A delayed catalog retry must not reuse revoked credentials or follow an edited registration.
    private void VerifyConnection(ApiConnection entry, string? token)
    {
        lock (_gate)
        {
            if (_disposed || !_connections.Contains(entry) || _tokens.GetValueOrDefault(entry.Id) != token)
                throw new ModelHttp.Failure("연결 또는 인증 설정이 변경되었습니다. 다시 확인하세요.", ModelOutcome.Rejected);
        }
    }

    private Task<JsonDocument> PostAsync(ApiConnection entry, string? token, string path, byte[] payload,
        TimeSpan timeout, CancellationToken ct, int maxResponseBytes = NetworkGuard.MaxApiBytes,
        Action<int>? onStatus = null)
    {
        var root = NetworkGuard.ApiBase(entry.BaseUrl, entry.AllowExternalHttps);
        // Cold local model loads can exceed a normal API budget. The caller can still cancel at any time.
        if (NetworkGuard.IsLoopback(root)) timeout = ModelHttp.LocalInferenceTimeout;
        return ModelHttp.PostAsync(Client(root), new Uri(root, path), token, payload, maxResponseBytes,
            timeout, ct, () => VerifyConnection(entry, token), onStatus);
    }

    private (ApiConnection, string?) GetReady(Guid id, ApiConnection? expectedConnection = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var entry = Find(id);
            if (expectedConnection is not null && entry != expectedConnection)
                throw new InvalidOperationException("승인한 API 연결이 변경되었습니다. 현재 주소와 모델을 다시 확인하세요.");
            _tokens.TryGetValue(id, out var token);
            if (entry.RequiresToken && string.IsNullOrEmpty(token))
                throw new InvalidOperationException("연결의 API 인증값을 다시 입력해야 합니다. 인증값은 저장되지 않습니다.");
            return (entry, token);
        }
    }

    private ApiConnection Find(Guid id) => _connections.FirstOrDefault(c => c.Id == id)
        ?? throw new InvalidOperationException("등록된 API 연결을 찾을 수 없습니다. 참여자의 연결을 다시 선택하세요.");

    private static ApiConnection Validate(ApiConnection value)
    {
        if (value.Id == Guid.Empty || string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 80 || value.Name.Any(char.IsControl))
            throw new ArgumentException("연결 이름을 1~80자로 입력하세요.");
        var root = NetworkGuard.ApiBase(value.BaseUrl, value.AllowExternalHttps);
        return value with { Name = value.Name.Trim(), BaseUrl = root.AbsoluteUri.TrimEnd('/') };
    }

    private List<ApiConnection> Load()
    {
        if (!File.Exists(_file)) return new();
        try
        {
            var info = new FileInfo(_file);
            if (info.Length > MaxMetadataBytes) throw new InvalidDataException();
            var data = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(_file), Json);
            if (data is null || data.Version != 1 || data.Connections == null || data.Connections.Length > MaxConnections)
                throw new InvalidDataException();
            var entries = data.Connections.Select(Validate).ToList();
            if (entries.Select(c => c.Id).Distinct().Count() != entries.Count) throw new InvalidDataException();
            var seen = new HashSet<(Guid, string)>();
            foreach (var setting in data.ModelOptions ?? [])
            {
                if (setting is null || !entries.Any(c => c.Id == setting.ConnectionId) ||
                    !ModelReference.IsRawModelValid(setting.ModelId) || !AllowedBudget(setting.MaxTokens) ||
                    (setting.ReasoningEffort is null ? setting.MaxTokens is null : !AllowedEffort(setting.ReasoningEffort)) ||
                    !seen.Add((setting.ConnectionId, setting.ModelId))) throw new InvalidDataException();
            }
            _modelOptions = data.ModelOptions ?? [];
            return entries;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or ArgumentException)
        {
            throw new InvalidOperationException("저장된 API 연결 목록을 읽을 수 없습니다. 원본은 변경되지 않았습니다.");
        }
    }

    private void Save(List<ApiConnection> entries, ModelCompletionOptions[]? options = null)
    {
        options ??= _modelOptions;
        var data = JsonSerializer.SerializeToUtf8Bytes(new Stored(1, entries.ToArray(),
            options.Length == 0 ? null : options), Json);
        if (data.Length > MaxMetadataBytes) throw new InvalidOperationException("API 연결 목록이 너무 큽니다.");
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Registration metadata (including private endpoint paths and model IDs) is user-private.
            // Match the state-store's exclusive temporary write and private Unix permissions.
            var mode = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) mode.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(tmp, mode))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(tmp, _file, overwrite: true);
            _modelOptions = options;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // API keys are never persisted or copied into prompts. Guard against malicious echo.
    private static bool IsCloudAlias(string model) =>
        model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);

    private bool ContainsKnownToken(string value)
    {
        lock (_gate) return _tokens.Values.Any(token => ContainsToken(value, token));
    }

    private static bool ContainsToken(string value, string? token) =>
        !string.IsNullOrEmpty(token) && value.Contains(token, StringComparison.Ordinal);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _tokens.Clear();
            _diagnostics.Clear();
            _testClient?.Dispose();
        }
    }
    private sealed record Stored(int Version, ApiConnection[] Connections, ModelCompletionOptions[]? ModelOptions = null);
}
