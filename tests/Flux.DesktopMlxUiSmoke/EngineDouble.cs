using Flux.Core.Connections;
using Flux.Core.Rooms;

internal sealed class EngineDouble(bool appleSilicon) : IManagedEngineCommands
{
    internal readonly List<(ManagedEngineConfig Config, bool Approved)> Starts = new();
    internal readonly List<string> Stops = new();
    internal int Runs;
    internal bool FailStart;
    internal readonly ManagedEngineInfo Instance = new(ManagedEngineKind.MlxLm, "nflux-mlx-fixture",
        $"managed:{Guid.NewGuid():N}", 0);
    private ManagedEngineInfo? _active;
    private MlxWorkerDiagnostic? _diagnostic;

    public IReadOnlyList<ManagedEngineDescriptor> List() => new[]
    {
        new ManagedEngineDescriptor(ManagedEngineKind.LlamaCpp, true),
        new ManagedEngineDescriptor(ManagedEngineKind.Flm, !appleSilicon),
        new ManagedEngineDescriptor(ManagedEngineKind.MlxLm, appleSilicon)
    };

    public ManagedEngineInfo? Status() => _active;
    public MlxWorkerDiagnostic? MlxDiagnostic()=>_diagnostic;

    public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default)
    {
        Starts.Add((config, approved));
        ct.ThrowIfCancellationRequested();
        if (!approved || !appleSilicon || config.Kind != ManagedEngineKind.MlxLm)
            throw new UnauthorizedAccessException();
        if (FailStart)
        {
            _diagnostic=new(MlxWorkerPhase.Ready,MlxWorkerOutcome.UnexpectedExit,71,false);
            throw new InvalidOperationException("internal-fixture-error");
        }
        _diagnostic=null;
        _active = Instance;
        return Task.FromResult(Instance);
    }

    public Task StopAsync(string expectedRoomModel)
    {
        Stops.Add(expectedRoomModel);
        if (_active?.RoomModel != expectedRoomModel) throw new InvalidOperationException();
        _active = null;
        _diagnostic=new(MlxWorkerPhase.Stop,MlxWorkerOutcome.Stopped,0,true);
        return Task.CompletedTask;
    }

    public Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default)
    {
        Runs++;
        throw new InvalidOperationException("Unexpected inference");
    }
}
