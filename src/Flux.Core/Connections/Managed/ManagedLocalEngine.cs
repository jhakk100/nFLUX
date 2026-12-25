using Flux.Core.Connections.Flm;
using System.Net;
using System.Text.Json;
using Flux.Core.Rooms;

namespace Flux.Core.Connections;

/// <summary>One app-owned server, shared by independent room turns. No automatic start or model download.</summary>
public sealed class ManagedLocalEngine : IChatRoomProvider, IAsyncDisposable
{
    private static int _serverLease;
    private readonly IEngineRuntime _runtime;
    private readonly TimeSpan _startupTimeout;
    private readonly TimeSpan _poll;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly object _state = new();
    private CancellationTokenSource _lifetime = new();
    private Task _stop = Task.CompletedTask;
    private bool _disposed, _closed, _leased;
    private ManagedEngineInfo? _current;
    private MlxWorkerDiagnostic? _mlxDiagnostic;
    private readonly Dictionary<ManagedEngineInfo, (int Active, int Queued)> _usage = new();
    private ManagedEngineConfig? _config;
    private EngineAdapter? _adapter;
    private IEngineProcess? _child;
    private ApiConnectionRegistry? _registry;
    private ApiConnection? _connection;
    private HttpClient? _http;

    public ManagedLocalEngine() : this(new EngineRuntime(), TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(500)) { }
    internal ManagedLocalEngine(IEngineRuntime runtime, TimeSpan startupTimeout, TimeSpan poll)
        => (_runtime, _startupTimeout, _poll) = (runtime, startupTimeout, poll);

    public string Name => "nflux · 관리형 로컬 모델";
    public static bool IsManagedModel(string? model) => model?.StartsWith("managed:", StringComparison.Ordinal) == true;

    public ManagedEngineInfo? Current
    {
        get { lock (_state) return _current != null && _child is { HasExited: false } && (_child is not IMlxEngineProcess pipe || pipe.Ready) ? _current : null; }
    }

    // Only one last report for the owned MLX worker, never persisted. Explicit
    // status/cleanup reads can enrich it with a subsequently verified exit code.
    public MlxWorkerDiagnostic? LastMlxDiagnostic
    {
        get { lock (_state) return CaptureMlxDiagnosticLocked(); }
    }

    private MlxWorkerDiagnostic? CaptureMlxDiagnosticLocked()
    {
        if (_child is IMlxEngineProcess pipe)
        {
            var native = pipe.Diagnostic();
            if (_mlxDiagnostic == null || (native?.Phase == MlxWorkerPhase.Idle &&
                _mlxDiagnostic.Phase != MlxWorkerPhase.Stop && _mlxDiagnostic.ExitCode == null))
                _mlxDiagnostic = native;
            if (_mlxDiagnostic is { ExitCode:null } && pipe.ExitObservation() is { } exit)
                _mlxDiagnostic = _mlxDiagnostic with { ExitCode = exit.Code,
                    ExitObservedAfterTerminationRequest = exit.AfterTerminationRequest };
        }
        return _mlxDiagnostic;
    }

    private void NoteMlx(MlxWorkerPhase phase, MlxWorkerOutcome outcome, bool preserve = false)
    {
        lock (_state)
        {
            var existing = CaptureMlxDiagnosticLocked();
            if (preserve && existing != null) return;
            var exit = (_child as IMlxEngineProcess)?.ExitObservation();
            _mlxDiagnostic = new(phase, outcome, exit?.Code, exit?.AfterTerminationRequest);
        }
    }

    public ManagedEngineUsage? Usage
    {
        get
        {
            lock (_state)
            {
                if (Current is not { } info) return null;
                var counts = _usage.GetValueOrDefault(info);
                return new(info.RoomModel, counts.Active, counts.Queued);
            }
        }
    }

    private void Track(ManagedEngineInfo info, int active, int queued)
    {
        lock (_state)
        {
            var prior = _usage.GetValueOrDefault(info);
            var next = (prior.Active + active, prior.Queued + queued);
            if (next == (0, 0)) _usage.Remove(info);
            else _usage[info] = next;
        }
    }

    public IReadOnlyList<ModelCompletionDiagnostic> GetRecentDiagnostics()
    {
        lock (_state)
            return _current == null ? Array.Empty<ModelCompletionDiagnostic>() :
                _registry!.GetRecentDiagnostics(_connection!.Id, _current.ModelId);
    }

    public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_stop.IsCompleted) throw new InvalidOperationException("엔진 종료가 끝날 때까지 기다리세요.");
            var lifetime = _lifetime.Token;
            // Process creation, file validation and OS listener queries must not block the desktop dispatcher.
            return Task.Run(() => StartCoreAsync(config, lifetime, ct), ct);
        }
    }

    private async Task<ManagedEngineInfo> StartCoreAsync(ManagedEngineConfig config, CancellationToken lifetime, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
        timeout.CancelAfter(_startupTimeout);
        var pending = timeout.Token;
        if (!await _serial.WaitAsync(0, pending).ConfigureAwait(false))
            throw new InvalidOperationException("로컬 엔진이 시작 또는 처리 중입니다.");
        try
        {
            lifetime.ThrowIfCancellationRequested();
            if (_leased && _child is { HasExited: true })
            {
                lock (_state) _current = null;
                await ReleaseAsync().ConfigureAwait(false);
                pending.ThrowIfCancellationRequested();
            }
            if (_leased)
            {
                if (Current is { } ready && _config == config) return ready;
                throw new InvalidOperationException("모델을 변경하거나 다시 시작하려면 먼저 현재 엔진을 종료하세요.");
            }
            if (Interlocked.CompareExchange(ref _serverLease, 1, 0) != 0)
                throw new InvalidOperationException("이 앱에서 다른 관리형 엔진을 사용 중입니다.");
            _leased = true;
            var stage = FlmStartupStage.Configuration;
            lock (_state) _mlxDiagnostic = null;
            try
            {
                ApiConnectionRegistry.ValidateManagedOptions(config);
                // A launch from an inspected catalog must still own the original approval.
                // Take read handles before adapter creation and keep them through every startup command.
                using var approval = config.Kind == ManagedEngineKind.Flm
                    ? config.AcquireFlm?.Invoke(config.ExecutablePath, pending) : null;
                _adapter = EngineAdapter.Create(config, _runtime.Windows, _runtime.Mac, _runtime.MacArm64);
                var id = Guid.NewGuid();
                bool mlx = _adapter is MlxLmAdapter;
                stage = FlmStartupStage.Port;
                var port = mlx ? 0 : _runtime.ChoosePort();
                if (!mlx && (port is < 1024 or > 65535)) throw new InvalidOperationException();
                var info = new ManagedEngineInfo(config.Kind, _adapter.ModelId, $"managed:{id:N}", port) { SupportsRequestSeed = mlx };
                if (mlx)
                {
                    // The synthetic URI is never connected to a socket. Only the owned child pipe is used.
                    _connection = new ApiConnection(id, Name, MlxPipeTransport.BaseAddress, false, false);
                    pending.ThrowIfCancellationRequested();
                    var pipe = _runtime.StartMlx(_adapter.Server(0));
                    _child = pipe;
                    _http = NetworkGuard.NewClient(new MlxPipeTransport(pipe, (MlxLmAdapter)_adapter));
                    _registry = ApiConnectionRegistry.ForManaged(_connection, _http, config, info.ModelId, info.SupportsRequestSeed);
                    await pipe.PrepareAsync(info.ModelId, pending).ConfigureAwait(false);
                }
                else
                {
                    _connection = new ApiConnection(id, Name, $"http://127.0.0.1:{port}/v1", false, false);
                    _http = NetworkGuard.NewClient(_runtime.Transport());
                }
                if (_adapter is FlmAdapter flm)
                {
                    async Task RequireCurrentInstallationAsync()
                    {
                        stage = FlmStartupStage.Catalog;
                        pending.ThrowIfCancellationRequested();
                        approval?.Verify();
                        _child = _runtime.Start(flm.Installed(), true);
                        var bytes = await _child.ReadCatalogAsync(pending).WaitAsync(pending).ConfigureAwait(false);
                        await FinishCheckAsync(pending).ConfigureAwait(false);
                        pending.ThrowIfCancellationRequested();
                        if (!FlmCatalog.TryModels(bytes, out var models)) throw new InvalidDataException();
                        stage = FlmStartupStage.Installation;
                        var selected = models.FirstOrDefault(m => m.Tag == flm.ModelId && m.NpuTag);
                        if (selected?.State == FlmModelState.Outdated)
                            throw new FlmStartupException(FlmStartupStage.UpdateRequired);
                        if (selected?.State != FlmModelState.Downloaded) throw new InvalidDataException();
                    }

                    await RequireCurrentInstallationAsync().ConfigureAwait(false);
                    stage = FlmStartupStage.Check;
                    pending.ThrowIfCancellationRequested();
                    approval?.Verify();
                    _child = _runtime.Start(flm.Check(), false);
                    await FinishCheckAsync(pending).ConfigureAwait(false);
                    stage = FlmStartupStage.Capability;
                    approval?.Verify();
                    info = info with { SupportsRequestSeed = await ProbeFlmSeedAsync(flm, pending).ConfigureAwait(false) };
                    // The catalog can change during check/version. Re-read once before serve,
                    // within the same startup deadline. Never repair, pull or retry on failure.
                    await RequireCurrentInstallationAsync().ConfigureAwait(false);
                }
                pending.ThrowIfCancellationRequested();
                if (!mlx)
                {
                    _registry = ApiConnectionRegistry.ForManaged(_connection!, _http!, config, info.ModelId, info.SupportsRequestSeed);
                    stage = FlmStartupStage.Server;
                    var server = _adapter.Server(port);
                    pending.ThrowIfCancellationRequested();
                    approval?.Verify();
                    _child = _runtime.Start(server, false);
                    stage = FlmStartupStage.Readiness;
                }
                while (!await ProbeAsync(info, pending).ConfigureAwait(false))
                {
                    approval?.Verify();
                    if (_child!.HasExited) throw new InvalidOperationException();
                    await Task.Delay(_poll, pending).ConfigureAwait(false);
                }
                approval?.Verify();
                lock (_state)
                {
                    pending.ThrowIfCancellationRequested();
                    if (_lifetime.Token != lifetime) throw new OperationCanceledException(lifetime);
                    _config = config;
                    _current = info;
                }
                return info;
            }
            catch (Exception failure)
            {
                if (config.Kind == ManagedEngineKind.MlxLm)
                {
                    var phase = _child is IMlxEngineProcess ? MlxWorkerPhase.Ready : MlxWorkerPhase.Start;
                    if (ct.IsCancellationRequested) NoteMlx(phase, MlxWorkerOutcome.Cancelled);
                    else if (lifetime.IsCancellationRequested || IsStopping(lifetime)) NoteMlx(phase, MlxWorkerOutcome.Stopped);
                    else if (pending.IsCancellationRequested) NoteMlx(phase, MlxWorkerOutcome.Timeout);
                    else NoteMlx(phase, phase == MlxWorkerPhase.Start ? MlxWorkerOutcome.StartFailed : MlxWorkerOutcome.ReadyFailed,
                        preserve: true);
                }
                await ReleaseAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (lifetime.IsCancellationRequested || IsStopping(lifetime)) throw new OperationCanceledException(lifetime);
                if (config.Kind == ManagedEngineKind.Flm)
                {
                    if (pending.IsCancellationRequested) throw new FlmStartupTimeoutException(stage);
                    throw new FlmStartupException(failure is FlmStartupException known ? known.Stage : stage);
                }
                if (pending.IsCancellationRequested) throw new TimeoutException("로컬 엔진 준비 시간이 초과되었습니다.");
                throw new InvalidOperationException(config.Kind == ManagedEngineKind.MlxLm
                    ? "MLX-LM을 준비하지 못했습니다. Apple Silicon, 공식 MLX-LM을 설치한 Python 환경, 로컬 safetensors 폴더와 지원 텍스트 모델을 확인하세요."
                    : "llama.cpp를 준비하지 못했습니다. 지원 운영체제, 실행 파일, 단일 GGUF와 설정을 확인하세요.");
            }
        }
        finally { _serial.Release(); }
    }

    private bool IsStopping(CancellationToken lifetime)
    {
        lock (_state) return lifetime != _lifetime.Token;
    }

    private async Task FinishCheckAsync(CancellationToken ct)
    {
        if (await _child!.WaitAsync(ct).ConfigureAwait(false) != 0) throw new InvalidDataException();
        _child.Dispose();
        _child = null;
    }

    // Optional owned version query; unknown/old versions do not receive a seed.
    // Unconfirmed subprocess termination prevents replacement by another child.
    private async Task<bool> ProbeFlmSeedAsync(FlmAdapter flm, CancellationToken ct)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(3));
        bool supports = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            _child = _runtime.Start(flm.VersionQuery(), true);
            var bytes = await _child.ReadCatalogAsync(probe.Token).WaitAsync(probe.Token).ConfigureAwait(false);
            supports = await _child.WaitAsync(probe.Token).ConfigureAwait(false) == 0 && FlmAdapter.SupportsSeed(bytes);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { supports = false; }
        finally
        {
            if (_child != null)
            {
                if (!_child.HasExited) _child.Kill();
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _child.WaitAsync(cleanup.Token).ConfigureAwait(false);
                _child.Dispose();
                _child = null;
            }
        }
        ct.ThrowIfCancellationRequested();
        return supports;
    }

    // No inference, catalog downloads or redirects for readiness. FLM's /v1/models is not residency proof.
    private async Task<bool> ProbeAsync(ManagedEngineInfo info, CancellationToken ct)
    {
        if (_child is IMlxEngineProcess pipe)
            return info.Kind == ManagedEngineKind.MlxLm && pipe.Ready && !pipe.HasExited;
        if (_child == null || !_child.OwnsListener(info.Port)) return false;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            async Task<JsonDocument?> GetAsync(string path)
            {
                var uri = new Uri($"http://127.0.0.1:{info.Port}{path}");
                using var response = await _http!.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, attempt.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return null;
                if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
                var bytes = await NetworkGuard.ReadBoundedAsync(response.Content, NetworkGuard.MaxApiBytes, attempt.Token)
                    .ConfigureAwait(false);
                return JsonDocument.Parse(bytes);
            }
            if (_adapter is LlamaCppAdapter)
            {
                using var health = await GetAsync("/health").ConfigureAwait(false);
                if (health == null || !health.RootElement.TryGetProperty("status", out var status) ||
                    status.ValueKind != JsonValueKind.String || !status.ValueEquals("ok")) return false;
            }
            using var doc = await GetAsync(_adapter!.ReadyPath).ConfigureAwait(false);
            return doc != null && _adapter.IsReady(doc.RootElement) && _child.OwnsListener(info.Port);
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    public Task<string> TestAsync(CancellationToken ct = default) => ExecuteAsync(null, ct, null);

    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteAsync(request, cancellationToken, request.SamplingSeed);
    }

    internal Task<string> RespondSeededAsync(RoomTurnRequest request, int? seed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (seed is < 0) throw new ArgumentOutOfRangeException(nameof(seed));
        return ExecuteAsync(request, ct, seed);
    }

    private async Task<string> ExecuteAsync(RoomTurnRequest? turn, CancellationToken ct, int? seed)
    {
        ct.ThrowIfCancellationRequested();
        ManagedEngineInfo info;
        CancellationTokenSource linked;
        CancellationToken lifetime;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            info = Current ?? throw new InvalidOperationException("실행 중인 관리형 모델이 없습니다.");
            if (turn != null && turn.Speaker?.Model != info.RoomModel)
                throw new InvalidOperationException("현재 관리형 모델을 다시 선택하세요.");
            lifetime = _lifetime.Token;
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
            Track(info, 0, 1);
        }
        using (linked)
        {
            var pending = linked.Token;
            bool entered = false, running = false;
            try
            {
                entered = await _serial.WaitAsync(ModelHttp.LocalInferenceTimeout, pending).ConfigureAwait(false);
                if (!entered) throw new TimeoutException("로컬 모델 대기 시간이 초과되었습니다.");
                pending.ThrowIfCancellationRequested();
                if (Current != info) throw new InvalidOperationException("선택한 엔진이 변경되었습니다.");
                Track(info, 1, -1); running = true;
                bool ready;
                try { ready = await ProbeAsync(info, pending).ConfigureAwait(false); }
                catch (Exception) when (!pending.IsCancellationRequested) { ready = false; }
                pending.ThrowIfCancellationRequested();
                if (!ready) throw new InvalidOperationException("선택한 로컬 모델의 실행 상태를 확인할 수 없습니다.");
                if (turn == null) return await _registry!.TestAsync(_connection!.Id, info.ModelId, pending).ConfigureAwait(false);
                // Only the current turn's bounded context is sent. Never keep a shared conversation transcript.
                var model = ModelReference.Encode(_connection!.Id, info.ModelId);
                using var provider = new RegisteredRoomProvider(_registry!, new RoomDemoProvider(), true);
                return await provider.RespondWithManagedSeedAsync(turn with { Speaker = turn.Speaker with { Model = model } }, pending,
                    info.SupportsRequestSeed ? seed : null)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Never classify a queued request, token-limit result, or ordinary
                // model request rejection as a worker failure.
                if (running && info.Kind == ManagedEngineKind.MlxLm && _child is IMlxEngineProcess pipe)
                {
                    if (ex is OperationCanceledException && ct.IsCancellationRequested)
                        NoteMlx(MlxWorkerPhase.Turn, MlxWorkerOutcome.Cancelled);
                    else if (ex is OperationCanceledException && (lifetime.IsCancellationRequested || IsStopping(lifetime)))
                        NoteMlx(MlxWorkerPhase.Turn, MlxWorkerOutcome.Stopped);
                    else if (ex is TimeoutException)
                        NoteMlx(MlxWorkerPhase.Turn, MlxWorkerOutcome.Timeout);
                    else if (pipe.Diagnostic() is { } native)
                    {
                        lock (_state) _mlxDiagnostic = native;
                    }
                    else if (!pipe.Ready)
                        NoteMlx(MlxWorkerPhase.Turn, MlxWorkerOutcome.PipeFailure);
                }
                if (ex is OperationCanceledException && ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                throw;
            }
            finally { Track(info, running ? -1 : 0, running ? 0 : -1); if (entered) _serial.Release(); }
        }
    }

    internal IReadOnlyList<ManagedEngineDescriptor> DescribeAdapters() =>
    [
        new(ManagedEngineKind.LlamaCpp, _runtime.Windows || _runtime.Mac),
        new(ManagedEngineKind.Flm, _runtime.Windows),
        new(ManagedEngineKind.MlxLm, _runtime.Mac && _runtime.MacArm64)
    ];

    internal Task StopIfCurrentAsync(string expectedRoomModel)
    {
        lock (_state)
        {
            if (_current == null || _current.RoomModel != expectedRoomModel)
                throw new InvalidOperationException("지정한 엔진 실행을 찾을 수 없습니다.");
            return StopAsync();
        }
    }

    public Task StopAsync()
    {
        lock (_state)
        {
            if (_closed || !_stop.IsCompleted) return _stop;
            var previous = _lifetime;
            _lifetime = new CancellationTokenSource();
            _current = null;
            return _stop = Task.Run(async () =>
            {
                try
                {
                    await previous.CancelAsync().ConfigureAwait(false);
                    if (!await _serial.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                    {
                        if (_child is IMlxEngineProcess) NoteMlx(MlxWorkerPhase.Stop, MlxWorkerOutcome.StopUnconfirmed);
                        throw new TimeoutException("로컬 추론 취소를 기다리는 중입니다. 다시 종료하세요.");
                    }
                    try { await ReleaseAsync(explicitStop: true).ConfigureAwait(false); }
                    finally { _serial.Release(); }
                }
                finally { previous.Dispose(); }
            });
        }
    }

    private async Task ReleaseAsync(bool explicitStop = false)
    {
        try
        {
            if (_child != null)
            {
                var mlx = _child is IMlxEngineProcess;
                if (mlx) _ = LastMlxDiagnostic; // Before requesting termination.
                if (!_child.HasExited) _child.Kill();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _child.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (mlx)
                {
                    // Preserve the original failure through cleanup. For explicit stop
                    // without a previous failure, report completion only after WaitAsync.
                    if (explicitStop) NoteMlx(MlxWorkerPhase.Stop, MlxWorkerOutcome.Stopped,
                        preserve: LastMlxDiagnostic?.Outcome != MlxWorkerOutcome.StopUnconfirmed);
                    _ = LastMlxDiagnostic;
                }
                _child.Dispose();
                _child = null;
            }
        }
        catch
        {
            if (_child is IMlxEngineProcess) NoteMlx(MlxWorkerPhase.Stop, MlxWorkerOutcome.StopUnconfirmed);
            // Keep the handle and lease for an explicit second StopAsync attempt.
            throw new InvalidOperationException("앱이 시작한 엔진의 종료를 확인하지 못했습니다. 다시 종료하세요.");
        }
        _registry?.Dispose();
        _http?.Dispose();
        _http = null;
        _registry = null;
        _connection = null;
        _config = null;
        _adapter = null;
        if (_leased)
        {
            _leased = false;
            Interlocked.Exchange(ref _serverLease, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_state) _disposed = true;
        await StopAsync().ConfigureAwait(false);
        lock (_state)
        {
            if (_closed) return;
            _closed = true;
            _lifetime.Dispose();
        }
    }
}

// Never write an ephemeral port or the selected filesystem paths to the user's saved registry.
public sealed partial class ApiConnectionRegistry
{
    internal static ApiConnectionRegistry ForManaged(ApiConnection entry, HttpClient client,
        ManagedEngineConfig config, string modelId, bool supportsRequestSeed = false) => new(entry, client, config, modelId, supportsRequestSeed);

    internal static void ValidateManagedOptions(ManagedEngineConfig config)
    {
        if ((config.ReasoningEffort != null && !AllowedEffort(config.ReasoningEffort)) ||
            !AllowedBudget(config.MaxTokens) || config.MaxTokens >= config.ContextSize)
            throw new ArgumentException("관리형 로컬 모델 설정을 확인하세요.");
    }

    private ApiConnectionRegistry(ApiConnection entry, HttpClient client, ManagedEngineConfig config, string modelId, bool supportsRequestSeed)
    {
        ValidateManagedOptions(config);
        if (!NetworkGuard.IsLoopback(new Uri(entry.BaseUrl)))
            throw new ArgumentException("관리형 로컬 모델 설정을 확인하세요.");
        _file = string.Empty;
        _testClient = client;
        _connections = [Validate(entry)];
        if (supportsRequestSeed && config.Kind is ManagedEngineKind.MlxLm or ManagedEngineKind.Flm)
            _managedSeedRoute = (entry.Id, modelId);
        if (config.ReasoningEffort != null || config.MaxTokens.HasValue)
            _modelOptions = [new ModelCompletionOptions(entry.Id, modelId, config.ReasoningEffort, config.MaxTokens)];
    }
}
