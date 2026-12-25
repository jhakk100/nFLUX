namespace Flux.Core.Connections;

/// <summary>Bounded, in-memory observation of the app-owned MLX worker only. Not a crash diagnosis.</summary>
public enum MlxWorkerPhase { Start, Ready, Turn, Idle, Stop }
public enum MlxWorkerOutcome { StartFailed, ReadyFailed, PipeFailure, FrameRejected, UnexpectedExit, Timeout, Cancelled, Stopped, StopUnconfirmed }
public sealed record MlxWorkerDiagnostic(MlxWorkerPhase Phase, MlxWorkerOutcome Outcome,
    int? ExitCode = null, bool? ExitObservedAfterTerminationRequest = null);
internal sealed record MlxExitObservation(int Code, bool AfterTerminationRequest);
