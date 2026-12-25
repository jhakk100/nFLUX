using Flux.Core.Rooms;

namespace Flux.Core.Connections;

public sealed record ManagedEngineUsage(string RoomModel, int ActiveRequests, int QueuedRequests);

public sealed record ManagedEngineDescriptor(ManagedEngineKind Kind, bool PlatformSupported);

/// <summary>Typed commands for one process. The host decides consent and owns engine disposal.</summary>
public interface IManagedEngineCommands
{
    IReadOnlyList<ManagedEngineDescriptor> List();
    ManagedEngineInfo? Status();
    ManagedEngineUsage? Usage() => null;
    MlxWorkerDiagnostic? MlxDiagnostic() => null;
    ModelCompletionDiagnostic? LatestCompletion() => null;
    Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default);
    Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default);
    Task StopAsync(string expectedRoomModel);
}

public sealed class ManagedEngineCommands(ManagedLocalEngine engine) : IManagedEngineCommands
{
    public IReadOnlyList<ManagedEngineDescriptor> List() => engine.DescribeAdapters();
    public ManagedEngineInfo? Status() => engine.Current;
    public ManagedEngineUsage? Usage() => engine.Usage;
    public MlxWorkerDiagnostic? MlxDiagnostic() => engine.LastMlxDiagnostic;
    public ModelCompletionDiagnostic? LatestCompletion() => engine.GetRecentDiagnostics().FirstOrDefault();

    public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!approved) throw new UnauthorizedAccessException("선택한 실행 파일과 모델 시작 승인이 필요합니다.");
        return engine.StartAsync(config, ct);
    }

    public Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!approved) throw new UnauthorizedAccessException("이번 모델 요청 승인이 필요합니다.");
        ArgumentNullException.ThrowIfNull(turn);
        RoomTurnContext.Validate(turn);
        return engine.RespondAsync(turn, ct);
    }

    public Task StopAsync(string expectedRoomModel) => engine.StopIfCurrentAsync(expectedRoomModel);
}
