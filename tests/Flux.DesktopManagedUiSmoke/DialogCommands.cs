using Flux.Core.Connections;
using Flux.Core.Rooms;

sealed class DialogCommands : IManagedEngineCommands
{
    public const string Tag = "fixture:1b";
    public int Starts, Stops, Runs;
    public bool Approved;
    public ManagedEngineConfig? Config;
    public ManagedEngineInfo? Current;
    public ManagedEngineInfo Launched { get; private set; } = null!;
    public string? StopTarget;
    public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<ManagedEngineDescriptor> List() =>
        new[] { new ManagedEngineDescriptor(ManagedEngineKind.Flm, true) };
    public ManagedEngineInfo? Status() => Current;

    public async Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default)
    {
        Starts++;
        Approved = approved;
        Config = config;
        await Ready.Task.WaitAsync(ct);
        Launched = new ManagedEngineInfo(config.Kind, config.Model, $"managed:{Guid.NewGuid():N}", 41235);
        Current = Launched;
        return Launched;
    }

    public Task StopAsync(string expectedRoomModel)
    {
        Stops++;
        StopTarget = expectedRoomModel;
        Current = null;
        return Task.CompletedTask;
    }

    public Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default)
    {
        Runs++;
        throw new InvalidOperationException("The engine dialog must never infer");
    }
}
