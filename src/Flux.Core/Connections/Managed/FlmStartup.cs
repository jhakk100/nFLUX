namespace Flux.Core.Connections.Flm;

/// <summary>Only the failing stage is public. Never attach process output, file paths or inner exceptions.</summary>
public enum FlmStartupStage { Configuration, Port, Catalog, Installation, Check, Capability, Server, Readiness, Device, UpdateRequired, ApprovalRequired }

public sealed class FlmStartupException : InvalidOperationException
{
    public FlmStartupStage Stage { get; }
    internal FlmStartupException(FlmStartupStage stage) : base(stage switch
    {
        FlmStartupStage.ApprovalRequired => "FLM 실행 파일과 카탈로그의 기존 승인을 확인할 수 없습니다. FLM 관리에서 다시 승인하고 모델을 조회하세요.",
        FlmStartupStage.Configuration => "Windows의 원본 flm.exe, NPU 모델 태그와 컨텍스트 설정을 확인하세요.",
        FlmStartupStage.Port => "로컬 루프백 포트를 확보하지 못했습니다. 다른 엔진의 실행 상태를 확인하세요.",
        FlmStartupStage.Catalog => "FLM 설치 목록을 확인할 수 없습니다. FLM 버전과 모델 목록을 다시 확인하세요.",
        FlmStartupStage.Installation => "선택한 NPU 모델의 설치를 확인하지 못했습니다. 설치 목록에서 정확한 태그를 다시 선택하세요.",
        FlmStartupStage.UpdateRequired => "선택한 NPU 모델은 갱신이 필요합니다. FLM 관리에서 모델 갱신을 직접 승인하고 설치 상태를 다시 확인한 후 시작하세요.",
        FlmStartupStage.Check => "FLM 모델 파일 검사가 실패했습니다. 설치 상태와 파일 무결성을 확인하세요.",
        FlmStartupStage.Capability => "FLM 버전 확인 프로세스의 종료 상태를 확인하세요.",
        FlmStartupStage.Server => "FLM 서버를 시작할 수 없습니다. 다른 FLM 세션과 NPU 사용 상태를 확인하세요.",
        FlmStartupStage.Device => "선택한 모델이 다른 장치로 보고되었습니다. FLM NPU 모델과 드라이버를 확인하세요.",
        _ => "FLM 서버의 모델 준비 상태를 확인하지 못했습니다. 설치 태그와 NPU 상태를 다시 확인하세요."
    }) => Stage = stage;
}

public sealed class FlmStartupTimeoutException : TimeoutException
{
    public FlmStartupStage Stage { get; }
    internal FlmStartupTimeoutException(FlmStartupStage stage)
        : base("FLM 준비 시간이 초과되었습니다. 모델 설치 상태, 장치 점유와 NPU 드라이버를 확인하세요.") => Stage = stage;
}

internal sealed class FlmLaunchGuard(Action verify, Action release) : IDisposable
{
    private Action? _release = release;
    internal void Verify()
    {
        ObjectDisposedException.ThrowIf(_release == null, this);
        verify();
    }
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
