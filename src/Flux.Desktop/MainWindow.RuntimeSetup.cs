using Avalonia.Controls;
using Flux.Core.Connections;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private IRuntimeSetupService? _setupService;
    private IRuntimeSetupService SetupService => _setupService ??=
        new RuntimeSetupService(ProfilePath("mlx-runtime"), ProfilePath("runtime-choices.json"));
    internal MainWindow(IRuntimeSetupService setup, IManagedEngineCommands commands, IFlmManager manager)
        : this(commands,manager) => _setupService = setup;

    private readonly CancellationTokenSource _probeLifetime = new();
    private readonly Dictionary<ManagedEngineKind,RuntimeSetupInfo> _probes = new();
    private Task? _initialProbe;
    private event Action? ProbeChanged;

    private static string SetupCaption(RuntimeSetupInfo? info) => info?.State switch
    {
        null => UiLocale.F("확인 중…","Checking…"),
        RuntimeSetupState.Unsupported => UiLocale.F("미지원","Unsupported"),
        RuntimeSetupState.HardwareUnknown => UiLocale.F("NPU 확인 필요","Check NPU support"),
        RuntimeSetupState.Missing => info.CanInstall ? UiLocale.F("설치 가능","Install available") :
            UiLocale.F("경로 선택 필요","Choose a path"),
        RuntimeSetupState.PrivateReady => UiLocale.F("앱 전용 엔진 준비됨","App runtime ready"),
        RuntimeSetupState.Approved when info.Kind == ManagedEngineKind.Flm => UiLocale.F("경로 저장됨","Path saved"),
        RuntimeSetupState.Approved => UiLocale.F("경로 승인됨","Path approved"),
        RuntimeSetupState.Found when info.MatchesSaved => UiLocale.F("저장 경로 일치","Saved path matches"),
        RuntimeSetupState.Found => UiLocale.F("발견 · 확인 필요","Found · Review required"),
        RuntimeSetupState.ReviewRequired => UiLocale.F("경로 재확인 필요","Review path again"),
        RuntimeSetupState.Invalid => UiLocale.F("경로 또는 파일 확인 필요","Check path or file"),
        RuntimeSetupState.Cancelled => UiLocale.F("확인 취소됨","Check canceled"),
        _ => UiLocale.F("확인 실패 · 다시 확인하세요.","Check failed · Retry.")
    };

    private string? RuntimeHint(ManagedEngineKind kind) =>
        _probes.GetValueOrDefault(kind) is {State: RuntimeSetupState.Found or RuntimeSetupState.PrivateReady or
            RuntimeSetupState.Approved} info ? info.Path : null;

    private bool CanOfferInstall(ManagedEngineKind kind) =>
        _probes.GetValueOrDefault(kind) is {State: RuntimeSetupState.Missing, CanInstall:true} &&
        !_runtimePaths.ContainsKey(kind) && !_needsCleanup && !FlmBusy && !_engineClosing &&
        (_dialogCommands?.Status() ?? _engine?.Current) == null;

    private async Task<RuntimeSetupInfo> ReadSetupAsync(ManagedEngineKind kind,string? path=null)
    {
        try { return await SetupService.ProbeAsync(kind,path,_probeLifetime.Token); }
        catch (OperationCanceledException) { return new(kind,RuntimeSetupState.Cancelled); }
        catch { return new(kind,RuntimeSetupState.Failed); }
    }

    private void PublishSetup(RuntimeSetupInfo info)
    {
        if (_closed) return;
        _probes[info.Kind] = info;
        RenderSetup();
        ProbeChanged?.Invoke();
    }

    private async Task ProbeOnOpenAsync()
    {
        foreach (var kind in new[] { ManagedEngineKind.MlxLm, ManagedEngineKind.Flm })
        {
            if (_closed) return;
            var result = await ReadSetupAsync(kind);
            if (!_probes.ContainsKey(kind)) PublishSetup(result);
        }
    }

    private void RenderSetup()
    {
        var summary = C<TextBlock>("StartupEngineStatus");
        var current = _dialogCommands?.Status() ?? _engine?.Current;
        var parts = new List<string>();
        if (current != null) parts.Add(current.Kind+" · "+UiLocale.F("실행 중","Running"));
        foreach (var (kind,name) in new[]{(ManagedEngineKind.MlxLm,"MLX"),(ManagedEngineKind.Flm,"FLM")})
        {
            if (current?.Kind == kind || !_probes.TryGetValue(kind,out var info) ||
                info.State == RuntimeSetupState.Unsupported) continue;
            parts.Add(name+" · "+SetupCaption(info));
        }
        summary.Text = parts.Count > 0 ? string.Join("    ",parts) :
            _probes.Count < 2 ? UiLocale.F("로컬 엔진 확인 중…","Checking local engines…") :
            UiLocale.F("이 기기는 MLX·FLM 미지원","MLX and FLM unsupported here");
        C<Button>("StartupEngines").Content = UiLocale.F("엔진 관리","Manage engines");
    }
}
