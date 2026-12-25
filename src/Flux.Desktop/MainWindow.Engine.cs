using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Flux.Core.Connections;
using Flux.Core.Connections.Flm;
using Flux.Core.Models;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

internal enum EngineUse { Manage, Single, Both }

public sealed partial class MainWindow
{
    private ManagedLocalEngine? _engine;
    private readonly IManagedEngineCommands? _dialogCommands;

    // Keep UI simulations isolated from the production LIVE route.
    internal MainWindow(IManagedEngineCommands commands) : this() =>
        _dialogCommands = commands ?? throw new ArgumentNullException(nameof(commands));
    private Window? _engineWindow;
    private ManagedEngineConfig? _engineConfig;
    private ManagedEngineKind? _lastEngineKind;

    private static bool LocalNpuTag(string tag) =>
        tag.Length is > 0 and <= 128 &&
        System.Text.RegularExpressions.Regex.IsMatch(tag,@"\A[a-zA-Z0-9][a-zA-Z0-9._-]*:[a-zA-Z0-9][a-zA-Z0-9._-]*\z") &&
        !tag.Contains("..",StringComparison.Ordinal) && !tag.EndsWith(":local",StringComparison.OrdinalIgnoreCase) &&
        !tag.Contains("oga-hipep",StringComparison.OrdinalIgnoreCase) &&
        !tag.EndsWith(":cloud",StringComparison.OrdinalIgnoreCase) &&
        !tag.EndsWith("-cloud",StringComparison.OrdinalIgnoreCase);
    private bool _engineClosing, _engineDisposed, _needsCleanup;

    private static string ExpiredEngine() => UiLocale.F(
        "로컬 엔진 선택이 만료되었습니다. 엔진을 시작하고 기본 모델 또는 참여자 모델을 다시 선택하세요.",
        "Local engine selection expired. Start the engine and reselect the default or participant model.");

    private async void OnEngineClosing(object? sender, WindowClosingEventArgs e)
    {
        if ((_engine == null && _flm == null) || _engineDisposed || e.Cancel) return;
        if (_engineClosing) { e.Cancel = true; return; }
        _engineClosing = true;
        var disposal = DisposeModelServicesAsync();
        // Keep the desktop lifetime alive until the app-owned child has exited.
        if (!disposal.IsCompletedSuccessfully) e.Cancel = true;
        try
        {
            await disposal;
            _engineDisposed = true;
            if (e.Cancel) Avalonia.Threading.Dispatcher.UIThread.Post(() => Close());
        }
        catch
        {
            _engineClosing = false;
            _needsCleanup = true;
            e.Cancel = true;
            SetNotice(UiLocale.F("엔진 종료를 확인하지 못했습니다. 다시 창을 닫아 주세요.",
                "Engine shutdown was not confirmed. Close the window again to retry."));
        }
    }

    private static string MlxDiagnosticText(FeatureUi ui, MlxWorkerDiagnostic report)
    {
        var phase = report.Phase switch
        {
            MlxWorkerPhase.Start => ui.T("프로세스 시작", "Process start"),
            MlxWorkerPhase.Ready => ui.T("모델 준비", "Readiness"),
            MlxWorkerPhase.Turn => ui.T("추론 요청", "Inference turn"),
            MlxWorkerPhase.Idle => ui.T("준비 후 대기", "After readiness"),
            _ => ui.T("정지", "Stop")
        };
        var outcome = report.Outcome switch
        {
            MlxWorkerOutcome.StartFailed or MlxWorkerOutcome.ReadyFailed => ui.T("실패 · Python 환경과 모델 구성을 확인하세요.", "Failed · check Python environment and model layout."),
            MlxWorkerOutcome.PipeFailure => ui.T("통신 중단 · 엔진 상태를 확인하세요.", "Pipe interrupted · check engine status."),
            MlxWorkerOutcome.FrameRejected => ui.T("응답 프레임 검증 실패 · 엔진 상태를 확인하세요.", "Frame validation failed · check engine status."),
            MlxWorkerOutcome.UnexpectedExit => ui.T("예기치 않은 종료 · 필요하면 직접 다시 시작하세요.", "Unexpected exit · restart manually if needed."),
            MlxWorkerOutcome.Timeout => ui.T("시간 초과 · 엔진 상태를 확인하세요.", "Timed out · check engine status."),
            MlxWorkerOutcome.Cancelled => ui.T("취소됨", "Canceled"),
            MlxWorkerOutcome.Stopped => ui.T("정지 요청에 따라 중단됨", "Stopped by app request"),
            _ => ui.T("종료 확인 실패 · 다시 정지하세요.", "Shutdown unconfirmed · retry Stop.")
        };
        var exit = report.ExitCode is int code
            ? " · " + ui.T("확인된 종료 코드", "Observed exit code") + $" {code}" + " (" +
                (report.ExitObservedAfterTerminationRequest == true ? ui.T("앱 종료 요청 후", "after app termination request")
                  : report.ExitObservedAfterTerminationRequest == false ? ui.T("앱 종료 요청 전", "before app termination request")
                  : ui.T("시점 미확인", "timing unknown")) + ")"
            : "";
        return ui.T("최근 MLX 작업 상태", "Last MLX worker event") + $" · {phase} · {outcome}{exit}";
    }

    private Task<string?> OpenEngineAsync(Window owner, EngineUse use) => ShowEngineAsync(owner,use,null);

    private async Task<string?> ShowEngineAsync(Window owner, EngineUse use, ManagedEngineConfig? seed, bool reviewFlm = false, MlxLaunch? reference = null)
    {
        if (_engineClosing || _closed) return null;
        if (FlmBusy || _flmCleanupFailed)
        {
            SetNotice(UiLocale.F("FLM 작업 또는 종료 상태를 확인하세요.","Check the FLM operation or shutdown status."));
            return null;
        }
        if (_engineWindow != null) { _engineWindow.Activate(); return null; }
        bool LinkCurrent() => reference is { Bundle.ReferenceId: not null, Bundle.State: MlxBundleState.Complete } &&
            ReferenceEquals(Catalog,reference.Catalog) && reference.StillSelected() &&
            seed?.Kind == ManagedEngineKind.MlxLm && seed.Model == reference.Bundle.FullPath;
        if (reference != null && !LinkCurrent()) return null;
        var ui = new FeatureUi(UiLocale.Instance.English);
        var engine = _engine ??= new ManagedLocalEngine();
        var commands = _dialogCommands ?? new ManagedEngineCommands(engine);
        var adapters = commands.List();
        var active = commands.Status();
        if (reference != null && active != null) return null;
        var initialKind = active?.Kind ?? seed?.Kind ?? _lastEngineKind ?? _engineConfig?.Kind ?? ManagedEngineKind.LlamaCpp;
        var initial = active == null && seed != null ? seed :
            _engineConfig?.Kind == initialKind ? _engineConfig : null;
        if (active == null && initialKind == ManagedEngineKind.Flm && _flmReviewRequired && seed == null)
            initial = null; // Never restore a stopped worker's executable or tag as a new selection.
        _lastEngineKind = initialKind;
        var win = new Window
        {
            Title = ui.T("로컬 엔진 · nflux", "Local engine · nflux"),
            Width = 580, Height = 570, MinWidth = 480, MinHeight = 390,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(22) };
        win.Content = new ScrollViewer { Content = panel };
        panel.Children.Add(ui.Text(ui.T("로컬 엔진", "Local engine"), 21, bold: true));
        var status = ui.Text("", 13, "#B3CDFF");
        status.Name = "EngineStatus";
        panel.Children.Add(status);
        var diagnostic = ui.Note("");
        diagnostic.Name = "EngineMlxDiagnostic";
        diagnostic.IsVisible = false;
        panel.Children.Add(diagnostic);
        var workload = ui.Note("");
        workload.Name = "EngineWorkload";
        ObserveWorkload(workload, () => LocalWorkloadText(ui,commands));
        panel.Children.Add(workload);
        var memory = ui.Note("");
        memory.Name = "EngineCapacity";
        panel.Children.Add(memory);
        var refreshCapacity = ObserveCapacity(memory,ui,_readCapacity);
        var form = new StackPanel { Spacing = 10 };
        panel.Children.Add(form);
        var kind = new ComboBox
        {
            Name = "EngineKind", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "GGUF · llama.cpp", "FLM · Windows NPU", "MLX-LM · Apple Silicon" },
            SelectedIndex = initialKind == ManagedEngineKind.MlxLm ? 2 : initialKind == ManagedEngineKind.Flm ? 1 : 0
        };
        bool Flm() => kind.SelectedIndex == 1;
        bool Mlx() => kind.SelectedIndex == 2;
        ManagedEngineKind Kind() => Mlx() ? ManagedEngineKind.MlxLm : Flm() ? ManagedEngineKind.Flm : ManagedEngineKind.LlamaCpp;
        bool Supported() => (!Mlx() || Catalog is IMlxCatalog) && adapters.Any(a => a.Kind == Kind() && a.PlatformSupported);
        form.Children.Add(ui.Field(ui.T("엔진 종류", "Engine type"), kind));
        var error = ui.Text("", 12, "#E6B77D");
        error.Name = "EngineError";
        // A detected path is only a draft. Never restore it over an edit or a revoked selection.
        var flmHint = RuntimeHint(ManagedEngineKind.Flm);
        string? FlmSuggestion() => Flm() && Supported() && active == null && !_flmReviewRequired &&
            (_flmDraft == null || _flmDraft == flmHint) ? flmHint : null;
        RuntimeSetupState? FlmSetup() => _probes.GetValueOrDefault(ManagedEngineKind.Flm)?.State;
        bool SetupBlocked() => FlmSetup() is RuntimeSetupState.Unsupported or RuntimeSetupState.ReviewRequired
            or RuntimeSetupState.Invalid or RuntimeSetupState.Cancelled or RuntimeSetupState.Failed;
        var exe = ui.Entry((seed == initial ? seed?.ExecutablePath : null) ?? _runtimePaths.GetValueOrDefault(initialKind) ?? initial?.ExecutablePath ?? (initialKind == ManagedEngineKind.MlxLm ? PrivateMlxPython() : null), maxLength: 4096);
        exe.Name = "EngineExecutable";
        if(Mlx() && string.IsNullOrWhiteSpace(exe.Text)) exe.Text=RuntimeHint(initialKind) ?? PrivateMlxPython();
        if (Flm() && string.IsNullOrWhiteSpace(exe.Text)) exe.Text = FlmSuggestion() ?? "";
        var model = ui.Entry(initial?.Model, maxLength: 4096);
        model.Name = "EngineModel";
        if (reference != null)
        {
            kind.IsEnabled = false;
            model.IsReadOnly = true;
        }
        Button Browse(TextBox target, string title)
        {
            var browse = ui.Button(ui.T("찾기", "Browse"));
            browse.Click += async (_, _) =>
            {
                try
                {
                    if (target == model && Mlx())
                    {
                        var folders = await win.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                            { Title=ui.T("완성된 MLX 모델 폴더","Complete MLX model folder") });
                        if (folders.Count == 0) return;
                        using var folder = folders[0];
                        target.Text = folder.TryGetLocalPath() ?? throw new IOException();
                        return;
                    }
                    var files = await win.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title });
                    if (files.Count > 0)
                    {
                        using var file = files[0];
                        target.Text = file.TryGetLocalPath() ?? throw new IOException();
                    }
                }
                catch { error.Text = ui.T("로컬 절대 경로를 입력하세요.", "Enter an absolute local path."); }
            };
            return browse;
        }
        Grid PathRow(TextBox target, Button browse)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(target);
            Grid.SetColumn(browse, 1);
            row.Children.Add(browse);
            return row;
        }
        var executableLabel = ui.T("엔진 실행 파일", "Engine executable");
        form.Children.Add(ui.Field(executableLabel, PathRow(exe, Browse(exe, executableLabel))));
        var modelLabel = ui.Text("", 12, bold: true);
        var modelBrowse = Browse(model, ui.T("GGUF 모델 파일", "GGUF model file"));
        var modelEntry = PathRow(model, modelBrowse);
        var choices = new ComboBox { Name="EngineFlmModels", HorizontalAlignment=HorizontalAlignment.Stretch };
        var listModels = ui.Button(ui.T("FLM 관리에서 모델 조회","List models in FLM manager"),"subtle");
        listModels.Name = "EngineFlmManager";
        var hint = ui.Note("");
        hint.Name = "EngineInputHint";
        form.Children.Add(modelLabel);
        form.Children.Add(modelEntry);
        form.Children.Add(choices);
        form.Children.Add(listModels);
        form.Children.Add(hint);
        panel.Children.Add(ui.Note(ui.T(
            "신뢰하는 실행 파일만 선택하세요. 앱 종료 시 엔진이 정지됩니다. 다시 시작하면 모델을 다시 선택해야 합니다.",
            "Choose a trusted executable. The engine stops when you quit. Reselect the model after restarting.")));
        var mlxNote = ui.Note(ui.T(
            "공식 MLX-LM이 설치된 신뢰하는 ARM64 Python 원본과 내부 디스크의 완성된 모델 폴더를 선택하세요. 심볼릭 링크, 외부 코드, 원격 저장소는 사용할 수 없습니다.",
            "Select a trusted ARM64 Python binary with official MLX-LM and a complete folder on the internal drive. No symlinks, custom code or remote repositories."));
        panel.Children.Add(mlxNote);
        var prepareMlx=ui.Button(ui.T("앱 전용 MLX 준비","Prepare app-owned MLX"),"primary");
        prepareMlx.Name="EnginePrepareMlx";
        panel.Children.Add(prepareMlx);
        var start = ui.Button(ui.T("시작", "Start"), "primary");
        var stop = ui.Button(ui.T("정지", "Stop"));
        var refresh = ui.Button(ui.T("상태 확인", "Refresh"));
        var cancel = ui.Button(ui.T("시작 취소", "Cancel start"));
        var close = ui.Button(ui.T("닫기", "Close"), "ghost");
        var select = ui.Button(use == EngineUse.Both
            ? ui.T("두 기본 모델로 선택 · LIVE", "Use for both defaults · LIVE")
            : ui.T("이 모델 선택", "Select model"), "primary");
        start.Name = "EngineStart"; stop.Name = "EngineStop"; select.Name = "EngineSelect";
        refresh.Name = "EngineRefresh"; cancel.Name = "EngineCancel";
        select.IsVisible = use != EngineUse.Manage;
        panel.Children.Add(Buttons(refresh, cancel, stop, start));
        panel.Children.Add(error);
        var selectionNote = ui.Note("");
        selectionNote.Name = "EngineSelectionNote";
        panel.Children.Add(selectionNote);
        panel.Children.Add(Buttons(close, select));
        CancellationTokenSource? starting = null;
        ManagedEngineInfo? shown = null;
        bool busy = false;
        bool updating = false;
        string[] tags = [];
        bool VerifiedPath() => Flm() && VerifiedFlm(exe.Text?.Trim());
        void UpdateChoices()
        {
            updating = true;
            try
            {
                bool linked = VerifiedPath();
                bool hadChoices = choices.IsVisible && tags.Length > 0;
                tags = linked ? _flmState!.Models
                    .Where(x => x.NpuTag && x.State == FlmModelState.Downloaded && LocalNpuTag(x.Tag))
                    .Select(x => x.Tag).Distinct(StringComparer.Ordinal).ToArray() : [];
                choices.ItemsSource = tags;
                choices.IsVisible = tags.Length > 0;
                modelEntry.IsVisible = !Flm();
                modelLabel.IsVisible = !Flm() || choices.IsVisible;
                if (linked)
                {
                    var preferred = active?.Kind == ManagedEngineKind.Flm ? initial?.Model :
                        seed?.Kind == ManagedEngineKind.Flm && seed.ExecutablePath == _flmPath && seed.Model.Length > 0
                            ? seed.Model : _lastFlmTag;
                    int index = Array.IndexOf(tags,preferred);
                    choices.SelectedIndex = tags.Length == 0 ? -1 : Math.Max(0,index);
                    model.Text = choices.SelectedItem as string ?? "";
                }
                else if (hadChoices) model.Text = "";
            }
            finally { updating = false; }
        }
        // A typed path is a draft. Only the current inspection can supply a launchable model.
        bool EligibleFlm(string file, string tag) =>
            Flm() && !SetupBlocked() && VerifiedFlm(file) && LocalNpuTag(tag) &&
            choices.SelectedItem as string == tag &&
            _flmState!.Models.Any(m => m.Tag == tag && m.NpuTag && m.State == FlmModelState.Downloaded);
        void UpdateInputs()
        {
            var file = exe.Text?.Trim() ?? "";
            var value = model.Text?.Trim() ?? "";
            bool fileValid = Path.IsPathFullyQualified(file) && !file.StartsWith("//",StringComparison.Ordinal) &&
                !file.StartsWith(@"\\",StringComparison.Ordinal) && !file.Any(char.IsControl) &&
                (!Flm() || string.Equals(Path.GetFileName(file),"flm.exe",StringComparison.OrdinalIgnoreCase));
            bool linked = VerifiedPath();
            bool modelValid = Flm() ? EligibleFlm(file, value) : Path.IsPathFullyQualified(value);
            bool idle = form.IsEnabled && Supported() && !FlmBusy && !_flmCleanupFailed && !_engineClosing;
            start.IsEnabled = idle && fileValid && modelValid && (reference == null || LinkCurrent());
            listModels.IsVisible = Flm() && Supported() && _openFlmManager != null && shown == null;
            listModels.IsEnabled = idle;
            hint.Text = !idle ? "" :
                Flm() && FlmSetup() == RuntimeSetupState.Unsupported ?
                    ui.T("호환 AMD NPU를 확인한 뒤 런타임에서 다시 확인하세요.","Check for a compatible AMD NPU, then recheck in Runtimes.") :
                Flm() && FlmSetup() == RuntimeSetupState.ReviewRequired ?
                    ui.T("런타임에서 변경된 파일을 확인하고 경로를 다시 기억하거나 해제하세요.","Review the changed file in Runtimes and remember or forget the saved path.") :
                Flm() && SetupBlocked() ? ui.T("런타임에서 FLM 경로를 다시 확인하세요.","Recheck the FLM path in Runtimes.") :
                !fileValid ? (Flm() ? ui.T("공식 설치 폴더에서 flm.exe를 선택하세요.","Choose flm.exe from the official installation.")
                                    : ui.T("실행 파일을 선택하세요.","Choose an executable.")) :
                Flm() && !linked ? ui.T("FLM 관리에서 경로를 승인하고 모델을 조회하세요.","Approve and list models in FLM manager.") :
                modelValid ? "" :
                linked ? ui.T("FLM 관리에서 NPU 상태와 설치 모델을 확인하세요.","Check NPU status and installed models in FLM manager.") :
                Mlx() ? ui.T("MLX 모델 폴더를 선택하세요.","Choose an MLX model folder.") :
                ui.T("GGUF 모델 파일을 선택하세요.","Choose a GGUF model file.");
            hint.IsVisible = !string.IsNullOrEmpty(hint.Text);
            modelLabel.Text = linked ? ui.T("설치된 NPU 모델","Installed NPU models") :
                Mlx() ? ui.T("MLX 모델 폴더","MLX model folder") : ui.T("GGUF 파일 경로","GGUF file path");
        }
        choices.SelectionChanged += (_,_) =>
        {
            if (updating || !VerifiedPath()) return;
            model.Text = choices.SelectedItem as string ?? "";
            if (choices.SelectedItem is string selected) _lastFlmTag = selected;
            UpdateInputs();
        };
        exe.PropertyChanged += (_,e) =>
        {
            if (updating || e.Property != TextBox.TextProperty) return;
            UpdateChoices();
            UpdateInputs();
        };
        model.PropertyChanged += (_,e) => { if (!updating && e.Property == TextBox.TextProperty) UpdateInputs(); };
        Action? afterClose = null;
        listModels.Click += (_,_) =>
        {
            if (busy || !listModels.IsEnabled || !Flm() || _openFlmManager is not {} open) return;
            var draft = exe.Text?.Trim();
            afterClose = () => open(draft);
            win.Close();
        };
        void Render()
        {
            shown = commands.Status();
            workload.Text = LocalWorkloadText(ui,commands);
            refreshCapacity();
            mlxNote.IsVisible = Mlx();
            prepareMlx.IsVisible = Mlx() && Supported() && string.IsNullOrWhiteSpace(exe.Text) &&
                CanOfferInstall(ManagedEngineKind.MlxLm) && MlxRuntimeInstaller.PlatformSupported && MlxRuntimePlan.Available;
            prepareMlx.IsEnabled = prepareMlx.IsVisible && !busy && shown == null && !_needsCleanup;
            modelBrowse.IsVisible = !Flm() && reference == null;
            model.Watermark = Mlx() ? ui.T("로컬 폴더 경로","Local folder path") : Flm() ? ui.T("설치된 모델 태그","Installed model tag") : "*.gguf";
            exe.Watermark = Mlx() ? "python3" : Flm() ? "flm.exe" : OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
            status.Text = shown != null ? ui.T("실행 중", "Running") + $" · {shown.Kind} · {EngineAddress(shown)}"
                : _needsCleanup ? ui.T("종료 확인 필요", "Shutdown unconfirmed")
                : Supported() ? ui.T("정지됨", "Stopped") : ui.T("이 운영체제에서 사용할 수 없습니다.", "Unavailable on this platform.");
            var report = Mlx() || shown?.Kind == ManagedEngineKind.MlxLm ? commands.MlxDiagnostic() : null;
            diagnostic.IsVisible = report != null;
            diagnostic.Text = report == null ? "" : MlxDiagnosticText(ui,report);
            form.IsEnabled = !busy && shown == null && !_needsCleanup;
            UpdateInputs();
            stop.IsEnabled = !busy && (shown != null || _needsCleanup);
            select.IsEnabled = !busy && shown != null;
            selectionNote.IsVisible = shown != null && !busy;
            selectionNote.Text = use == EngineUse.Manage
                ? ui.T("엔진 실행 중 · 채팅 기본 모델을 자동 변경하지 않습니다. 모델 기본값에서 선택하세요.",
                    "Engine running · chat defaults do not change automatically. Choose it in Model defaults.")
                : ui.T("엔진 실행 중 · 아직 채팅에 적용되지 않았습니다. 아래 모델 선택 후 설정을 저장하세요.",
                    "Engine running · not yet applied to chat. Choose the model below, then save its settings.");
            refresh.IsEnabled = close.IsEnabled = !busy;
            cancel.IsVisible = starting != null;
        }
        kind.SelectionChanged += (_, _) =>
        {
            _lastEngineKind = Kind();
            updating = true;
            exe.Text = _runtimePaths.GetValueOrDefault(Kind()) ?? (Mlx() ? RuntimeHint(Kind()) ?? PrivateMlxPython() : FlmSuggestion()) ?? "";
            model.Text = error.Text = "";
            UpdateChoices();
            Render();
        };
        prepareMlx.Click += async (_,_) =>
        {
            if(busy || !prepareMlx.IsEnabled || _engineClosing) return;
            busy=true; Render();
            try
            {
                var path=await PreparePrivateMlxAsync(win,ui);
                if(path!=null && !_engineClosing && win.IsVisible) { exe.Text=path; _runtimePaths[ManagedEngineKind.MlxLm]=path; }
            }
            finally { busy=false; Render(); }
        };
        refresh.Click += (_, _) => { error.Text = ""; Render(); };
        close.Click += (_, _) => win.Close();
        win.Closing += (_, args) => { if (busy && !_engineClosing) { args.Cancel = true; starting?.Cancel(); } };
        cancel.Click += (_, _) => starting?.Cancel();
        select.Click += (_, _) =>
        {
            if (shown != null && commands.Status()?.RoomModel == shown.RoomModel) win.Close(shown.RoomModel);
            else { error.Text = ExpiredEngine(); Render(); }
        };
        void ExpireFlmApproval()
        {
            _flmReviewRequired = true;
            _flmPath = _lastFlmTag = null;
            _flmRelease = null;
            _runtimePaths.Remove(ManagedEngineKind.Flm);
            if (_engineConfig?.Kind == ManagedEngineKind.Flm) _engineConfig = null;
            _flmState = new(FlmInstallationState.ChangedOrMissing, FlmHardwareState.Unknown, null, [], FlmResult.InvalidSelection);
            UpdateChoices();
        }
        async Task ReviewStart()
        {
            UpdateInputs();
            if (busy || !start.IsEnabled || commands.Status() != null) return;
            var config = new ManagedEngineConfig(Kind(), exe.Text?.Trim() ?? "", model.Text?.Trim() ?? "");
            if (!Path.IsPathFullyQualified(config.ExecutablePath) || config.Model.Length == 0 ||
                (!Flm() && !Path.IsPathFullyQualified(config.Model)))
            {
                error.Text = ui.T("실행 파일과 모델을 입력하세요. 파일은 절대 경로가 필요합니다.",
                    "Enter the executable and model. Use absolute file paths.");
                return;
            }
            busy = true; error.Text = ""; Render();
            bool launchRequested = false;
            try
            {
                var options = Mlx() ? new ManagedModelOptions() : ModelOptions.Get(config.Kind,config.Model) ?? new ManagedModelOptions();
                config = options.ToConfig(config.Kind,config.ExecutablePath,config.Model);
                var guard = ui.T("컨텍스트","Context") + $"  {config.ContextSize:N0}";
                if (config.Kind == ManagedEngineKind.LlamaCpp)
                {
                    if (config.Model.StartsWith(@"\\",StringComparison.Ordinal) || config.Model.StartsWith("//",StringComparison.Ordinal))
                        throw new ArgumentException();
                    var info = new FileInfo(config.Model);
                    var bytes = info.Exists ? info.Length : (long?)null;
                    var estimate = FitEstimator.Estimate(_readCapacity(),bytes,config.ContextSize);
                    guard += "\n" + ModelCenter.EstimateText(ui,estimate);
                    if (options.MaxModelBytes is long ceiling && bytes > ceiling)
                    {
                        error.Text = ui.T("설정된 GGUF 파일 한도를 초과합니다.","Exceeds the configured GGUF file limit.");
                        return;
                    }
                }
                if (reference != null)
                {
                    if (!LinkCurrent() || config.Kind != ManagedEngineKind.MlxLm ||
                        config.Model != reference.Bundle.FullPath || !IsPythonBinary(config.ExecutablePath))
                    {
                        error.Text = ui.T("Python과 보관함의 외부 참조를 확인하세요.","Check Python and the external reference in Library.");
                        return;
                    }
                    guard += $"\n{reference.Bundle.ModelType} · {reference.Bundle.SizeBytes:N0} B\n" +
                        ui.T("외부 · 읽기 전용. 승인하면 모든 파일을 읽어 등록 시 해시와 비교한 뒤 실행합니다.",
                            "External · Read-only. Approval allows a full hash check against registration before launch.");
                }
                else if (Mlx())
                {
                    if (Catalog is not IMlxCatalog mlx || !IsPythonBinary(config.ExecutablePath) ||
                        !InternalMlxPath(config.Model) || config.Model.EndsWith(".part",StringComparison.OrdinalIgnoreCase) ||
                        !Directory.Exists(config.Model) || new DirectoryInfo(config.Model).LinkTarget != null)
                    {
                        error.Text = ui.T("로컬 Python 원본과 MLX 폴더를 확인하세요.","Check the local Python binary and MLX folder.");
                        return;
                    }
                    if (!await ui.ConfirmAsync(win,ui.T("MLX 폴더 검사","Validate MLX folder"),
                        config.Model+"\n"+ui.T("로컬 파일 구성과 크기를 검사합니다. 실행은 별도로 승인합니다.",
                        "Check local layout and sizes. Launch requires separate approval."),ui.T("검사","Validate"))
                        || _engineClosing || !win.IsVisible) return;
                    starting = new CancellationTokenSource();
                    Render();
                    status.Text = ui.T("폴더 검사 중…","Validating folder…");
                    var bundle = await mlx.ValidateLocalMlxAsync(config.Model,true,starting.Token);
                    starting.Token.ThrowIfCancellationRequested();
                    starting.Dispose();
                    starting = null;
                    Render();
                    if (_engineClosing || !win.IsVisible) return;
                    if (bundle.State != MlxBundleState.Complete ||
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.Model)) != bundle.FullPath)
                    {
                        error.Text = ui.T("완성된 MLX 폴더만 실행할 수 있습니다.","Only a complete MLX folder can be started.");
                        return;
                    }
                    guard += $"\n{bundle.ModelType} · {bundle.Files.Count} "+ui.T("개 파일","files") + $" · {bundle.SizeBytes:N0} B";
                }
                var detail = $"{kind.SelectedItem}\n{config.ExecutablePath}\n{config.Model}\n{guard}\n\n" +
                    (Mlx() ? ui.T("비공개 표준 입출력 · HTTP 없음 · 텍스트 전용. Python과 설치 패키지는 사용자 권한으로 실행됩니다. 게시자와 실행 호환성은 미검증입니다.",
                        "Private stdio · No HTTP · Text only. Python and installed packages run with your permissions. Publisher and compatibility unverified.") :
                    ui.T("선택한 프로그램을 실행해 로컬 서버를 엽니다. 실행 파일의 게시자는 검증되지 않습니다.",
                        "Run the selected program as a local server. Its publisher is not verified."));
                var inspection = Flm() && VerifiedPath() ? _flmState : null;
                var reviewedSetup = _probes.GetValueOrDefault(config.Kind);
                if (Flm()) detail += "\n" + ui.T("FLM 자체 네트워크 통신은 차단되지 않습니다.", "FLM may access the network.");
                if (!await ui.ConfirmAsync(win, ui.T("엔진 실행 확인", "Review engine launch"), detail,
                        ui.T("승인 후 시작", "Approve and start")) || _engineClosing || FlmBusy || _flmCleanupFailed || !win.IsVisible) return;
                starting = new CancellationTokenSource();
                Render();
                var launchConfig = config;
                if (config.Kind == ManagedEngineKind.Flm)
                {
                    status.Text = ui.T("FLM 경로와 NPU 확인 중…","Checking FLM path and NPU…");
                    var current = await ReadSetupAsync(config.Kind, config.ExecutablePath);
                    starting.Token.ThrowIfCancellationRequested();
                    if (_engineClosing || _closed || !win.IsVisible || FlmBusy || _flmCleanupFailed || _needsCleanup ||
                        commands.Status() != null) return;
                    if (!ReferenceEquals(reviewedSetup, _probes.GetValueOrDefault(config.Kind)) ||
                        inspection == null || !ReferenceEquals(inspection, _flmState) || !VerifiedFlm(config.ExecutablePath))
                    {
                        error.Text = ui.T("런타임 상태가 변경되었습니다. 다시 확인하세요.","Runtime status changed. Review again.");
                        return;
                    }
                    if (current.Kind != config.Kind || current.State is not (RuntimeSetupState.Found or RuntimeSetupState.Approved) ||
                        current.Hardware is FlmHardwareState.NotDetected or FlmHardwareState.UnsupportedPlatform or
                            FlmHardwareState.DriverNotReady or FlmHardwareState.Busy ||
                        current.Path != config.ExecutablePath)
                    {
                        // A failed identity check must not leave an old approval usable after file restoration.
                        if (current.Kind == config.Kind && current.State is
                            (RuntimeSetupState.ReviewRequired or RuntimeSetupState.Invalid or RuntimeSetupState.Missing))
                        {
                            ExpireFlmApproval();
                            if (_flm != null && await _flm.ClearAsync(CancellationToken.None) == FlmResult.CleanupFailed)
                                _flmCleanupFailed = true;
                        }
                        if (current.Kind == config.Kind && !_closed && !_engineClosing &&
                            ReferenceEquals(reviewedSetup, _probes.GetValueOrDefault(config.Kind))) PublishSetup(current);
                        error.Text = ui.T("런타임에서 FLM 경로와 NPU 상태를 다시 확인하세요.",
                            "Recheck the FLM path and NPU in Runtimes.");
                        return;
                    }
                    if (exe.Text?.Trim() != config.ExecutablePath || model.Text?.Trim() != config.Model ||
                        !EligibleFlm(config.ExecutablePath, config.Model))
                    {
                        error.Text = ui.T("FLM 관리에서 다시 승인하고 모델을 조회하세요.",
                            "Approve the installation and refresh the model list in FLM management.");
                        return;
                    }
                    launchConfig = inspection.BindLaunch(config);
                }
                if (reference != null)
                {
                    if (!LinkCurrent() || reference.Bundle.ReferenceId is not Guid id) return;
                    status.Text = ui.T("외부 모델 변경 확인 중…","Checking external model for changes…");
                    try
                    {
                        var resolved = await reference.Catalog.ResolveLocalMlxAsync(id,true,starting.Token);
                        starting.Token.ThrowIfCancellationRequested();
                        if (!LinkCurrent() || resolved.ReferenceId != id || resolved.State != MlxBundleState.Complete ||
                            resolved.FullPath != config.Model || model.Text != config.Model || exe.Text?.Trim() != config.ExecutablePath)
                            throw new InvalidDataException();
                    }
                    catch (OperationCanceledException) when (starting.IsCancellationRequested) { throw; }
                    catch
                    {
                        reference.Invalidate();
                        error.Text = ui.T("참조가 해제됐거나 파일이 변경됐습니다. 보관함에서 다시 확인하세요.",
                            "Reference unavailable or files changed. Recheck in Library.");
                        return;
                    }
                    if (_engineClosing || !win.IsVisible || commands.Status() != null || FlmBusy || _flmCleanupFailed) return;
                }
                status.Text = ui.T("모델 준비 중…", "Preparing model…");
                launchRequested = true;
                var ready = await commands.StartAsync(launchConfig,
                    approved: true, ct: starting.Token);
                // Cancellation can race the final ready notification on the UI thread.
                if (starting.IsCancellationRequested)
                {
                    await commands.StopAsync(ready.RoomModel);
                    error.Text = ui.T("시작을 취소했습니다.", "Start canceled.");
                    return;
                }
                // Never seed a future manual launch with a reference's plain path.
                _engineConfig = reference == null ? config : config with { Model = "" };
                _externalMlxDisplay = reference == null ? null :
                    (ready.RoomModel, RouteAlias(reference.Bundle.FullPath, "MLX"));
                _runtimePaths[config.Kind] = config.ExecutablePath;
            }
            catch (Exception ex)
            {
                if (ex is FlmStartupException { Stage: FlmStartupStage.ApprovalRequired })
                {
                    ExpireFlmApproval();
                }
                error.Text = ex switch
                {
                    FlmStartupException { Stage: FlmStartupStage.ApprovalRequired } =>
                        ui.T("FLM 실행 파일 또는 카탈로그의 승인이 만료되었습니다. FLM 관리에서 다시 승인하고 모델을 조회하세요.",
                            "FLM executable or catalog approval expired. Approve again and refresh models in FLM management."),
                    OperationCanceledException => ui.T("시작을 취소했습니다.", "Start canceled."),
                    TimeoutException => ui.T("준비 시간이 초과되었습니다.", "Engine startup timed out."),
                    _ => Mlx() ? ui.T("MLX 준비 실패. ARM64 Python, MLX-LM 환경과 모델 구성을 확인하세요.",
                        "MLX preparation failed. Check ARM64 Python, MLX-LM and model layout.") : Flm() ? ui.T("FLM 시작 실패. Windows NPU, flm.exe와 설치된 모델 ID를 확인하세요.",
                        "FLM failed. Check the Windows NPU, flm.exe and installed model ID.")
                        : ui.T("시작 실패. llama-server와 단일 GGUF 파일을 확인하세요.",
                            "Start failed. Check llama-server and the single GGUF file.")
                };
                if (!_engineClosing && launchRequested && commands.Status() == null)
                {
                    try { await engine.StopAsync(); }
                    catch { _needsCleanup = true; }
                }
            }
            finally { starting?.Dispose(); starting = null; busy = false; Render(); }
        }
        start.Click += async (_,_) => await ReviewStart();
        if (reviewFlm && seed?.Kind == ManagedEngineKind.Flm && initial == seed)
        {
            win.Opened += async (_,_) =>
            {
                if (win.IsVisible && start.IsEnabled && Flm() && commands.Status() == null &&
                    exe.Text == seed.ExecutablePath && model.Text == seed.Model) await ReviewStart();
            };
        }
        stop.Click += async (_, _) =>
        {
            if (busy || _engineClosing) return;
            var expected = shown;
            busy = true; error.Text = ""; Render();
            try
            {
                if (!await ui.ConfirmAsync(win, ui.T("엔진 정지", "Stop engine"),
                        ui.T("이 엔진을 쓰는 모든 협업방의 추론이 중단됩니다.", "Inference will stop in all rooms using this engine."),
                        ui.T("정지", "Stop")) || _engineClosing) return;
                status.Text = ui.T("정지 중…", "Stopping…");
                if (expected != null) await commands.StopAsync(expected.RoomModel);
                else if (_needsCleanup) await engine.StopAsync();
                _needsCleanup = false;
            }
            catch { _needsCleanup = true; error.Text = ui.T("정지 실패. 다시 시도하세요.", "Stop failed. Retry."); }
            finally { busy = false; Render(); }
        };
        UpdateChoices();
        Render();
        ProbeChanged += UpdateInputs;
        _engineWindow = win;
        try { return await win.ShowDialog<string?>(owner); }
        catch { SetNotice(ui.T("엔진 창을 열 수 없습니다.", "Could not open the engine window.")); return null; }
        finally
        {
            ProbeChanged -= UpdateInputs;
            _engineWindow = null;
            if (!_engineClosing && !_closed) afterClose?.Invoke();
        }
    }
}
