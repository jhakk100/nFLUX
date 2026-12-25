using System.Text.Json;

namespace Flux.Desktop;

/// <summary>Backward-compatible, token-free desktop settings DTO.</summary>
public sealed record ProviderSettings
{
    public bool Live { get; init; }
    public string BaseUrl { get; init; } = "http://127.0.0.1:1234/v1";
    public string MainModel { get; init; } = "";
    public string WorkerModel { get; init; } = "";
}

/// <summary>Immutable route including an in-memory-only legacy local API token.</summary>
public sealed class ResolvedModelPreferences
{
    internal ResolvedModelPreferences(Guid? scopeId, ProviderSettings settings, string token)
    { ScopeId = scopeId; Settings = settings; LegacyToken = token; }
    public Guid? ScopeId { get; }
    public ProviderSettings Settings { get; }
    public string LegacyToken { get; }
    public override string ToString() => ScopeId.HasValue ? "Session defaults" : "Global defaults";
}

public sealed class SessionModelPreferences
{
    private readonly object _gate = new();
    private readonly string _globalPath, _sessionPath;
    private ProviderSettings _global;
    private Dictionary<Guid,ProviderSettings> _scoped;
    private readonly Dictionary<Guid,string> _tokens = new();
    private string _globalToken = "";

    public SessionModelPreferences(string? globalPath = null, string? sessionPath = null)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2");
        _globalPath = Path.GetFullPath(globalPath ?? Path.Combine(folder, "desktop-settings.json"));
        _sessionPath = Path.GetFullPath(sessionPath ?? Path.Combine(folder, "session-model-defaults.json"));
        _global = Read<ProviderSettings>(_globalPath) ?? new();
        _scoped = Read<Dictionary<Guid,ProviderSettings>>(_sessionPath) ?? new();
        _scoped = _scoped.Where(x => x.Key != Guid.Empty && x.Value is not null).ToDictionary();
    }

    public ProviderSettings Global { get { lock (_gate) return _global; } }
    public bool HasCustom(Guid sessionId) { lock (_gate) return _scoped.ContainsKey(sessionId); }

    public ResolvedModelPreferences Resolve(Guid? sessionId)
    {
        lock (_gate)
        {
            if (sessionId is Guid id && id != Guid.Empty && _scoped.TryGetValue(id, out var settings))
                return new(id, settings, _tokens.GetValueOrDefault(id, ""));
            return new(null, _global, _globalToken);
        }
    }

    public bool IsCurrent(Guid? intendedSessionId, ResolvedModelPreferences snapshot)
    {
        var now = Resolve(intendedSessionId);
        return now.ScopeId == snapshot.ScopeId && ReferenceEquals(now.Settings, snapshot.Settings)
            && string.Equals(now.LegacyToken, snapshot.LegacyToken, StringComparison.Ordinal);
    }

    public void SetGlobal(ProviderSettings settings, string? newToken = null, bool clearToken = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            // Preserve the legacy settings path/schema; no token is serialized.
            if (settings != _global) Write(_globalPath, settings);
            var token = clearToken || !SameEndpoint(_global, settings) ? "" : _globalToken;
            if (newToken is not null) token = newToken;
            if (settings != _global) _global = settings;
            _globalToken = token;
        }
    }

    public void SetCustom(Guid sessionId, ProviderSettings settings, string? newToken = null, bool clearToken = false)
    {
        if (sessionId == Guid.Empty) throw new ArgumentException("Session required.");
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            _scoped.TryGetValue(sessionId, out var prior);
            if (prior != settings)
            {
                var next = new Dictionary<Guid,ProviderSettings>(_scoped) { [sessionId] = settings };
                if (next.Count > 4096) throw new InvalidOperationException("Too many session overrides.");
                Write(_sessionPath, next);
                _scoped = next;
            }
            // A new session override never inherits the global key implicitly, even at the same host.
            var token = prior is not null && SameEndpoint(prior, settings) && !clearToken
                ? _tokens.GetValueOrDefault(sessionId, "") : "";
            if (newToken is not null) token = newToken;
            if (token.Length == 0) _tokens.Remove(sessionId); else _tokens[sessionId] = token;
        }
    }

    public void UseGlobal(Guid sessionId)
    {
        lock (_gate)
        {
            if (!_scoped.ContainsKey(sessionId)) return;
            var next = new Dictionary<Guid,ProviderSettings>(_scoped);
            next.Remove(sessionId);
            Write(_sessionPath, next);
            _scoped = next;
            _tokens.Remove(sessionId);
        }
    }

    public static bool SameEndpoint(ProviderSettings left, ProviderSettings right) =>
        string.Equals(left.BaseUrl?.Trim().TrimEnd('/'), right.BaseUrl?.Trim().TrimEnd('/'), StringComparison.Ordinal);

    public static string ModelFor(string? explicitModel, bool moderator, ProviderSettings settings) =>
        string.IsNullOrWhiteSpace(explicitModel) || explicitModel.Equals("demo", StringComparison.OrdinalIgnoreCase)
            ? (moderator ? settings.MainModel : settings.WorkerModel) : explicitModel;

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            if (new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
