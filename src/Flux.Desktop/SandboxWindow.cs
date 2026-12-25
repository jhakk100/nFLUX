using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Flux.Core.Sandbox;

namespace Flux.Desktop;

/// <summary>Proposed settings only; creating or opening the window does not run, stage or approve anything.</summary>
public sealed record SandboxProposal(SandboxRunSpec Generation, SandboxRunSpec Validation,
    IReadOnlyList<SandboxInputFile> Inputs, string? SuggestedDestination = null,
    IReadOnlyDictionary<string,string>? ExpectedInputHashes = null, Func<bool>? StillCurrent = null,
    Action<SandboxSnapshot>? VerifyCandidate = null, Action<SandboxSnapshot>? VerifyInput = null);

/// <summary>Separate, explicitly user-driven generation, validation and promotion workflow.</summary>
public sealed class SandboxWindow : Window
{
    private readonly SandboxWorkflow _workflow;
    private readonly Func<IReadOnlyList<SandboxRuntimeAvailability>> _discover;
    private readonly bool _english;
    private readonly ISandboxRuntimeSetup _runtimeSetup;
    private SandboxSetupOffer? _setupOffer;
    private bool _runtimeInstalling;
    private readonly TextBlock _setupStatus = new() { Name = "SandboxInstallStatus", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _setupResult = new() { Name = "SandboxInstallResult", TextWrapping = TextWrapping.Wrap };
    private readonly Button _installRuntime, _runtimeGuide, _runtimeTerms;
    private readonly string? _suggestedDestination;
    private readonly SandboxProposal? _fixedProposal;
    private bool _artifactRejected;
    private IReadOnlyList<SandboxRuntimeAvailability> _runtimes = Array.Empty<SandboxRuntimeAvailability>();
    private readonly List<SandboxInputFile> _inputs = new();
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _reviewed = new(StringComparer.Ordinal);
    private SandboxJob? _job;
    private SandboxSnapshot? _snapshot;
    private string? _destination;
    private bool _busy;
    private CancellationTokenSource? _running;
    private readonly SpecEditor _generation;
    private readonly SpecEditor _validation;
    private readonly StackPanel _inputRows = new() { Spacing = 6 };
    private readonly StackPanel _candidateRows = new() { Spacing = 8 };
    private readonly StackPanel _runtimeRows = new() { Spacing = 5 };
    private readonly StackPanel _details = new() { Spacing = 8 };
    private readonly TextBlock _status = new() { Name = "SandboxState", TextWrapping = TextWrapping.Wrap };
    private readonly SelectableTextBlock _error = new()
    { Name = "SandboxError", TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#FFB5A9") };
    private readonly TextBlock _destinationText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _refreshRuntime, _addInput, _stage, _generate, _validate, _selectDestination,
        _useSuggestedDestination, _promote, _cancel;

    public SandboxWindow(SandboxWorkflow? workflow = null, SandboxProposal? proposal = null,
        bool english = false, Func<IReadOnlyList<SandboxRuntimeAvailability>>? runtimeDiscovery = null,
        string? suggestedDestination = null, ISandboxRuntimeSetup? runtimeSetup = null)
    {
        _workflow = workflow ?? new SandboxWorkflow(Program.ProfileFile("Sandbox"));
        _discover = runtimeDiscovery ?? SandboxWorkflow.DetectRuntimes;
        _runtimeSetup = runtimeSetup ?? new SandboxRuntimeSetup();
        _english = english;
        _suggestedDestination = proposal?.SuggestedDestination ?? suggestedDestination;
        if (proposal?.ExpectedInputHashes is not null)
            _fixedProposal = proposal with { Inputs = proposal.Inputs.ToArray(),
                ExpectedInputHashes = proposal.ExpectedInputHashes.ToImmutableDictionary(StringComparer.Ordinal) };
        if (proposal is not null) _inputs.AddRange((_fixedProposal ?? proposal).Inputs);
        Title = L("nflux · 격리 작업", "nflux · Sandbox workflow");
        Width = 1150; Height = 810; MinWidth = 880; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _generation = new SpecEditor(this, L("생성 계획", "Generation plan"), proposal?.Generation);
        _validation = new SpecEditor(this, L("검증 계획", "Validation plan"), proposal?.Validation);
        _refreshRuntime = Button("SandboxDetect", L("CLI 다시 확인", "Check CLI again"));
        _installRuntime = Button("SandboxInstallRuntime", L("Docker Desktop 자동 설치", "Install Docker Desktop"), primary: true);
        _runtimeGuide = Button("SandboxRuntimeGuide", L("공식 설치 안내", "Official installation guide"));
        _runtimeTerms = Button("SandboxRuntimeTerms", L("Docker 사용 조건 보기", "View Docker terms"));
        _addInput = Button("SandboxAddInput", L("＋ 입력 파일 선택", "＋ Select input files"));
        _stage = Button("SandboxStage", L("계획 검토 및 준비", "Review and stage"), primary: true);
        _generate = Button("SandboxGenerate", L("생성 검토 및 실행", "Review and generate"), primary: true);
        _validate = Button("SandboxValidate", L("검증 검토 및 실행", "Review and validate"), primary: true);
        _selectDestination = Button("SandboxDestination", L("기존 프로젝트 폴더 선택", "Choose existing project folder"));
        _useSuggestedDestination = Button("SandboxSuggestedDestination", L("제안된 폴더 선택", "Select suggested folder"));
        _promote = Button("SandboxPromote", L("선택 파일 반영 검토", "Review selected files for promotion"), primary: true);
        _cancel = Button("SandboxCancel", L("중지 요청", "Request cancellation"));

        _refreshRuntime.Click += (_, _) => Detect();
        _installRuntime.Click += async (_, _) => await InstallRuntimeAsync();
        _runtimeGuide.Click += (_, _) => OpenOfficialGuide(_setupOffer?.GuideUrl);
        _runtimeTerms.Click += (_, _) => OpenOfficialGuide(SandboxRuntimeSetup.TermsUrl);
        _addInput.Click += async (_, _) => await PickInputsAsync();
        _stage.Click += async (_, _) => await StageAsync();
        _generate.Click += async (_, _) => await RunAsync(SandboxStage.Generation);
        _validate.Click += async (_, _) => await RunAsync(SandboxStage.Validation);
        _selectDestination.Click += async (_, _) => await PickDestinationAsync();
        _useSuggestedDestination.Click += (_, _) =>
        {
            if (_busy || _snapshot?.State != SandboxJobState.Validated || _suggestedDestination is null) return;
            _destination = _suggestedDestination; UpdateControls();
        };
        _promote.Click += async (_, _) => await PromoteAsync();
        _cancel.Click += (_, _) =>
        {
            if (_running is null) return;
            _running.Cancel();
            _cancel.IsEnabled = false;
            _status.Text = L("중지를 요청했습니다. 런타임의 종료 확인을 기다립니다.", "Cancellation requested. Waiting for runtime stop verification.");
        };
        _generation.Runtime.SelectionChanged += (_, _) => UpdateControls();
        _validation.Runtime.SelectionChanged += (_, _) => UpdateControls();
        Closing += (_, e) =>
        {
            if (!_busy) return;
            e.Cancel = true;
            _error.Text = _runtimeInstalling
                ? L("설치 프로그램에서 완료 또는 취소한 뒤 창을 닫으세요.", "Finish or cancel in the installer before closing.")
                : L("진행 중인 작업을 완료하거나 중지한 뒤 창을 닫으세요.", "Wait for the task to finish or request cancellation before closing.");
        };
        Content = BuildLayout();
        Detect();
        RenderInputs();
        RefreshSnapshot();
    }

    private string L(string korean, string english) => _english ? english : korean;
    private static TextBlock Label(string value, double size = 13, string color = "#DBDFE4", bool strong = false) =>
        new() { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size, Foreground = Brush.Parse(color),
            FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal };
    private static SelectableTextBlock Selectable(string value, double size = 12) =>
        new() { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size, Foreground = Brush.Parse("#B1BAC4") };
    private static Border Card(Control child) => new()
    { Background = Brush.Parse("#1B1F24"), BorderBrush = Brush.Parse("#31363E"), BorderThickness = new Thickness(1),
      CornerRadius = new CornerRadius(9), Padding = new Thickness(13), Child = child };
    private static Button Button(string name, string value, bool primary = false)
    {
        var b = new Button { Name = name, Content = value, HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Classes.Add(primary ? "primary" : "subtle");
        return b;
    }
    private static StackPanel Stack(params Control[] children)
    {
        var s = new StackPanel { Spacing = 8 };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }
    private static StackPanel Row(params Control[] children)
    {
        var s = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    private Control BuildLayout()
    {
        var header = Stack(Label(L("격리 생성 → 검증 → 승인 후 반영", "Isolated generation → validation → approved promotion"), 21, "#E5E8EC", true),
            Label(L("모든 단계는 개별 승인이 필요합니다. 런타임 설치는 별도 선택·승인만 가능하며 이미지 자동 다운로드·호스트 실행 대체는 없습니다.",
                "Every stage needs separate approval. Runtime setup is separate and opt-in; no automatic image download or host execution fallback."), 12, "#9CA7B4"));
        if (_fixedProposal is not null)
            header.Children.Add(Label(L("모델이 제안한 파일을 검토하여 가져온 고정 계획입니다. 명령과 입력은 편집할 수 없으며 새 작업을 위해서는 다시 검토해야 합니다.",
                "Fixed plan from a reviewed model file proposal. Commands and inputs are locked; review a new proposal to make changes."), 12, "#E6B77D"));
        var left = Stack(Card(Stack(Label(L("런타임 상태", "Runtime status"), 16, "#E5E8EC", true),
                _runtimeRows, _refreshRuntime, _setupStatus, _installRuntime, _runtimeGuide, _runtimeTerms, _setupResult,
                Label(L("CLI 발견은 엔진 또는 이미지 실행 가능성을 보장하지 않습니다. 실제 확인은 승인 후 컨테이너 실행 단계에서 합니다.",
                    "Finding a CLI does not verify the engine or image. Those are checked within an approved container run."), 12, "#E6B77D"))),
            Card(_generation.Body), Card(_validation.Body),
            Card(Stack(Label(L("선택한 입력만 읽기 전용으로 제공", "Only selected inputs are mounted read-only"), 15, "#E5E8EC", true),
                Label(L("프로젝트 폴더 전체는 마운트하지 않습니다. 입력은 전용 작업 저장소로 복사됩니다.",
                    "The project folder is never mounted wholesale. Selected files are copied to a job-specific staging area."), 12, "#9CA7B4"),
                _inputRows, _addInput)), _stage);
        var right = Stack(Card(Stack(Label(L("작업 상태", "Job status"), 16, "#E5E8EC", true), _status, _error,
                _details, _generate, _validate)),
            Card(Stack(Label(L("후보 파일 · SHA-256", "Candidate files · SHA-256"), 16, "#E5E8EC", true),
                Label(L("생성 결과는 아직 프로젝트 파일이 아닙니다. 각 파일을 검토한 후 선택하세요.",
                    "Generated files are not project files yet. Review and select each candidate."), 12, "#9CA7B4"), _candidateRows)),
            Card(Stack(Label(L("반영 대상", "Promotion destination"), 16, "#E5E8EC", true),
                _destinationText, _selectDestination, _useSuggestedDestination, _promote,
                Label(L("검증된 후보 중 승인된 파일만 새 파일로 복사합니다. 기존 파일을 덮어쓰거나 실행하지 않습니다.",
                    "Only approved, validated candidates are copied as new files. Existing files are not overwritten and code is not executed."),
                    12, "#9CA7B4"))));
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,1*"), ColumnSpacing = 14 };
        body.Children.Add(new ScrollViewer { Content = left, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 0, 8, 0) });
        var scroll = new ScrollViewer { Content = right, Padding = new Thickness(0, 0, 8, 0),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Grid.SetColumn(scroll, 1); body.Children.Add(scroll);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        footer.Children.Add(Label(L("검증 명령 성공 ≠ 코드의 정확성·보안 보장. 전용 저장소 용량 제한과 신뢰할 수 있는 이미지를 사용하세요.",
            "A successful validation command does not prove correctness or security. Use a trusted image and storage quotas."), 11, "#E6B77D"));
        Grid.SetColumn(_cancel, 1); footer.Children.Add(_cancel);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 13, Margin = new Thickness(16) };
        grid.Children.Add(header); Grid.SetRow(body, 1); grid.Children.Add(body);
        Grid.SetRow(footer, 2); grid.Children.Add(footer);
        return grid;
    }

    // Discovery scans known CLI paths only. It never starts a process, daemon or image pull.
    private void Detect()
    {
        if (_busy) return;
        _runtimeRows.Children.Clear();
        try
        {
            _runtimes = _discover();
            foreach (var entry in _runtimes)
            {
                var supported = UsableCli(entry.Runtime);
                var status = !entry.Installed ? L("설치된 CLI 없음", "CLI not installed") :
                    supported ? L("CLI 발견 · 엔진/이미지 미확인", "CLI found · engine/image unverified") :
                    L("현재 OS에서 미지원", "Unsupported on this OS");
                var box = Stack(Label($"{entry.Runtime}: {status}", 13, supported ? "#A4F1BC" : "#E6B77D", true),
                    Selectable(entry.ExecutablePath ?? entry.Description));
                if (!supported) box.Children.Add(Label(entry.Description, 12, "#E6B77D"));
                _runtimeRows.Children.Add(box);
            }
            if (_runtimes.Count == 0)
                _runtimeRows.Children.Add(Label(L("발견한 런타임이 없습니다.", "No runtime found."), 12, "#E6B77D"));
        }
        catch (Exception ex)
        {
            _runtimes = Array.Empty<SandboxRuntimeAvailability>();
            _runtimeRows.Children.Add(Label(L("런타임 확인 실패: ", "Runtime check failed: ") + ex.Message, 12, "#FFB5A9"));
        }
        DetectSetup();
        UpdateControls();
    }

    private void DetectSetup()
    {
        try
        {
            _setupOffer = _runtimeSetup.Inspect();
            var offer = _setupOffer;
            _setupStatus.Text = offer.State switch
            {
                SandboxSetupState.Ready => L($"{offer.Manager} 확인됨 · 설치는 선택 사항입니다.",
                    $"{offer.Manager} found · installation is optional."),
                SandboxSetupState.AlreadyInstalled => L("Docker CLI 발견 · 다시 설치하지 않습니다.",
                    "Docker CLI found · no reinstall."),
                SandboxSetupState.ManagerUnavailable => L($"{offer.Manager}를 찾지 못했습니다. 공식 설치 안내를 이용하세요.",
                    $"{offer.Manager} not found. Use the official installation guide."),
                _ => L("자동 설치는 Windows/macOS Docker Desktop만 지원합니다.",
                    "Automatic setup is only available for Docker Desktop on Windows/macOS.")
            };
            if (offer.Platform is SandboxSetupPlatform.Windows or SandboxSetupPlatform.MacOS)
                _setupStatus.Text += "\n" + L("Podman은 현재 Linux 네이티브 격리 실행만 지원합니다.",
                    "Podman currently supports native Linux sandbox execution only.");
        }
        catch
        {
            _setupOffer = null;
            _setupStatus.Text = L("설치 도구 상태 확인 실패. 실제 설치하지 않았습니다.",
                "Package manager check failed. Nothing was installed.");
        }
    }

    private void OpenOfficialGuide(string? url)
    {
        if (_busy || url is not (SandboxRuntimeSetup.TermsUrl or SandboxRuntimeSetup.WindowsGuide or
            SandboxRuntimeSetup.MacGuide or SandboxRuntimeSetup.OtherGuide)) return;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
                { UseShellExecute = true });
        }
        catch { _setupResult.Text = L("공식 페이지를 열지 못했습니다: ", "Unable to open official page: ") + url; }
    }

    private async Task InstallRuntimeAsync()
    {
        if (_busy || _job is not null || _setupOffer is not { State: SandboxSetupState.Ready } offer ||
            UsableCli(SandboxRuntimeKind.Docker)) return;
        BeginBusy();
        _setupResult.Text = "";
        try
        {
            var detail = L(
                "이 기기에만 Docker Desktop을 설치합니다. 기존 패키지 관리자의 공식 등록 패키지를 사용하고 해시 검증을 유지합니다. 일반 채팅·추론에는 필요하지 않습니다.",
                "Install Docker Desktop on this device only. Use the existing package manager's official catalog package with checksum verification. Not required for chat or inference.") +
                "\n\n" + offer.ManagerPath + "\n" + offer.Command + "\n\n" +
                L("인터넷 연결과 저장 공간이 필요합니다. 설치 중 관리자 승인, WSL2 또는 가상화 설정, 재시작이 필요할 수 있으나 nflux가 자동 승인하거나 재시작하지 않습니다. 설치 후 Docker를 직접 실행·설정하세요. 이미지 다운로드, 엔진 실행, 격리 작업 실행 권한은 이 승인에 포함되지 않습니다.",
                    "Internet access and disk space are required. The installer may need administrator approval, WSL2/virtualization setup, or a restart; nflux does not approve prompts or reboot. Start/configure Docker yourself afterwards. This consent does not authorize image downloads, engine startup or sandbox jobs.") +
                "\n\n" + L("Docker 사용 조건을 먼저 검토하세요 (WinGet 패키지 정의는 설치 시 Docker 조건을 수락할 수 있습니다). 직접 설치하려면 취소하고 공식 설치 안내를 선택하세요.",
                    "Review Docker's terms first (the WinGet package manifest can accept Docker terms during installation). For manual setup, cancel and choose the official installation guide.") +
                "\n" + SandboxRuntimeSetup.TermsUrl + "\n" + offer.GuideUrl;
            if (!await ConfirmAsync(L("Docker Desktop 설치 검토", "Review Docker Desktop installation"), detail,
                L("승인 및 설치", "Approve and install"),
                L("설치 위치·패키지와 Docker 사용 조건을 검토했고 이 기기 설치 및 해당 조건을 승인합니다.",
                    "I reviewed the package, target and Docker terms, and approve this local installation and those terms."))) return;

            _runtimeInstalling = true;
            _setupResult.Text = L("설치 프로그램 실행 중 · 설치 프로그램의 창과 요청을 확인하세요.",
                "Installer running · check installer windows and prompts.");
            var result = await _runtimeSetup.InstallAsync(offer, approved: true);
            _setupResult.Text = result.ExitCode == 0
                ? result.CliDetected
                    ? L("설치 프로그램 완료 · CLI 발견. Docker를 직접 실행하고 초기 설정하세요.",
                        "Installer completed · CLI found. Start Docker and complete first-run setup yourself.")
                    : L("설치 프로그램 완료 · CLI 미확인. 공식 안내에 따라 초기 설정 후 다시 확인하세요.",
                        "Installer completed · CLI not detected. Follow the official setup guide and check again.")
                : L($"설치 프로그램 종료 코드 {result.ExitCode}. 공식 안내 또는 설치 프로그램에서 상태를 확인하세요.",
                    $"Installer exited with code {result.ExitCode}. Check its status or use the official guide.");
        }
        catch (Exception ex)
        {
            _setupResult.Text = L("설치 확인 또는 실행 실패. 공식 안내를 이용하세요. ", "Install verification or launch failed. Use the official guide. ") + ex.Message;
        }
        finally
        {
            _runtimeInstalling = false;
            EndBusy();
            Detect(); // File discovery only; never start the engine or pull images.
        }
    }

    private bool UsableCli(SandboxRuntimeKind kind) =>
        _runtimes.Any(x => x.Runtime == kind && x.Installed) &&
        (kind != SandboxRuntimeKind.Podman || OperatingSystem.IsLinux());

    private async Task PickInputsAsync()
    {
        if (_busy || _job is not null || _fixedProposal is not null) return;
        try
        {
            var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = L("이 작업에 복사할 입력 파일 선택", "Choose input files to copy for this job"), AllowMultiple = true });
            var rejected = new List<string>();
            foreach (var item in items)
            {
                var source = item.TryGetLocalPath();
                if (source is null || _inputs.Count >= 64) { rejected.Add(item.Name); continue; }
                var relative = Path.GetFileName(source);
                if (_inputs.Any(x => string.Equals(x.RelativePath, relative, StringComparison.OrdinalIgnoreCase)))
                { rejected.Add(item.Name); continue; }
                _inputs.Add(new SandboxInputFile(source, relative));
            }
            _error.Text = rejected.Count == 0 ? "" : L("선택하지 않은 파일 (중복/로컬 경로/64개 제한): ", "Files not added (duplicate, nonlocal, or 64-file limit): ") + string.Join(", ", rejected);
            RenderInputs();
        }
        catch (Exception ex) { _error.Text = ex.Message; }
    }

    private void RenderInputs()
    {
        _inputRows.Children.Clear();
        if (_inputs.Count == 0) _inputRows.Children.Add(Label(L("선택한 파일 없음", "No input files selected"), 12, "#97A0AC"));
        foreach (var input in _inputs)
        {
            var saved = input;
            var remove = Button("SandboxRemoveInput", L("제거", "Remove"));
            remove.IsEnabled = !_busy && _job is null && _fixedProposal is null;
            remove.Click += (_, _) => { if (!_busy && _job is null && _fixedProposal is null) { _inputs.Remove(saved); RenderInputs(); } };
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
            line.Children.Add(Stack(Label(input.RelativePath, 12, "#E5E8EC", true), Selectable(input.SourcePath, 11)));
            Grid.SetColumn(remove, 1); line.Children.Add(remove); _inputRows.Children.Add(line);
        }
    }

    private async Task<bool> ConfirmAsync(string title, string detail, string action, string question)
    {
        var dialog = new Window { Title = title, Width = 780, Height = 580, MinWidth = 560, MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var confirm = Button("SandboxConfirm", action, primary: true);
        var cancel = Button("SandboxDecline", L("취소", "Cancel"));
        confirm.IsEnabled = false;
        var check = new CheckBox { Name = "SandboxApprovalCheckbox", Content = Label(question, 13, "#E5E8EC") };
        check.IsCheckedChanged += (_, _) => confirm.IsEnabled = check.IsChecked == true;
        confirm.Click += (_, _) => { if (check.IsChecked == true) dialog.Close(true); };
        cancel.Click += (_, _) => dialog.Close(false);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(18), RowSpacing = 12 };
        grid.Children.Add(Label(title, 19, "#E5E8EC", true));
        var preview = new ScrollViewer { Content = Selectable(detail, 13) };
        Grid.SetRow(preview, 1); grid.Children.Add(preview);
        var bottom = Stack(check, Row(cancel, confirm));
        Grid.SetRow(bottom, 2); grid.Children.Add(bottom); dialog.Content = grid;
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(false); };
        return await dialog.ShowDialog<bool>(this);
    }

    private string FormatSpec(SandboxRunSpec spec)
    {
        var lim = spec.Limits;
        var cmd = JsonSerializer.Serialize(spec.Arguments);
        return $"""
            {L("런타임", "Runtime")}: {spec.Runtime}
            {L("이미지 digest/ID", "Image digest/ID")}: {spec.Image}
            {L("컨테이너 내부 실행 파일", "Container executable")}: {spec.Executable}
            argv JSON: {cmd}
            CPU: {lim.Cpu.ToString(CultureInfo.InvariantCulture)} · RAM: {lim.MemoryMiB} MiB · PIDs: {lim.Pids} · Timeout: {lim.TimeoutSeconds}s
            {L("네트워크 차단 · 읽기 전용 /input · 별도 /output · non-root · 로컬 이미지 전용",
                "No network · read-only /input · separate /output · non-root · local image only")}
            """;
    }

    private static string FormatManifest(SandboxManifest input) => $"SHA-256 manifest: {input.Digest}\n" +
        $"{input.Files.Length} files · {input.TotalBytes:N0} B\n\n" +
        string.Join("\n\n", input.Files.Select(f => $"{f.RelativePath} · {f.Size:N0} B · {f.Type}\nSHA-256: {f.Sha256}"));

    private void EnsureProposalCurrent()
    {
        if (_fixedProposal?.StillCurrent is { } current && !current())
            throw new InvalidOperationException(L("제안의 협업 목표가 변경되었습니다. 현재 목표에서 다시 파일을 검토하세요.",
                "The proposal's room goal has changed. Review a file proposal from the current goal."));
    }

    private void VerifyArtifactCandidate(SandboxSnapshot snapshot)
    {
        if (_artifactRejected) throw new InvalidOperationException(L("파일 제안 검증에 실패한 작업입니다.", "This file proposal failed verification."));
        if (_fixedProposal?.VerifyCandidate is { } check)
        {
            try { check(snapshot); }
            catch { _artifactRejected = true; throw; }
        }
    }

    internal static bool ExactInputs(SandboxManifest actual, IReadOnlyDictionary<string,string> expected)
        => actual.Files.Length == expected.Count && actual.Files.All(file =>
            expected.TryGetValue(file.RelativePath, out var sha) &&
            string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase));

    private async Task StageAsync()
    {
        if (_busy || _job is not null) return;
        BeginBusy();
        try
        {
            EnsureProposalCurrent();
            var generation = _fixedProposal?.Generation ?? _generation.Read();
            var validation = _fixedProposal?.Validation ?? _validation.Read();
            var inputs = _fixedProposal?.Inputs.ToArray() ?? _inputs.ToArray();
            if (!UsableCli(generation.Runtime) || !UsableCli(validation.Runtime))
                throw new InvalidOperationException(L("선택한 런타임을 찾지 못했거나 이 OS에서 미지원입니다.",
                    "The selected CLI is missing or unsupported on this OS."));
            var details = L("다음 입력을 작업별 staging 폴더로 복사합니다. 이 단계에는 컨테이너 실행이나 프로젝트 변경이 없습니다.",
                "The following files will be copied into a job-specific staging directory. No container or project modification at this step.") +
                "\n\n" + L("생성 계획", "Generation plan") + "\n" + FormatSpec(generation) + "\n\n" +
                L("검증 계획", "Validation plan") + "\n" + FormatSpec(validation) + "\n\n" +
                L("입력 파일", "Input files") + ":\n" + (inputs.Length == 0 ? L("없음", "None") :
                    string.Join("\n", inputs.Select(i => $"{i.SourcePath} → /input/{i.RelativePath}")));
            if (!await ConfirmAsync(L("입력 및 실행 계획 준비", "Review staging proposal"), details,
                L("입력 복사 및 준비", "Stage inputs"), L("입력 파일과 두 실행 계획을 확인했습니다.", "I have reviewed the inputs and both execution plans."))) return;
            EnsureProposalCurrent();
            var staged = await Task.Run(() => _workflow.CreateJob(generation, validation, inputs));
            EnsureProposalCurrent();
            if (_fixedProposal?.ExpectedInputHashes is { } expected && !ExactInputs(staged.Snapshot().Input, expected))
                throw new InvalidOperationException(L("승인한 입력 해시가 일치하지 않아 실행할 수 없습니다.",
                    "Approved input hashes differ. Execution is blocked."));
            _fixedProposal?.VerifyInput?.Invoke(staged.Snapshot());
            _job = staged;
        }
        catch (Exception ex) { _error.Text = ex.Message; }
        finally { EndBusy(); RenderInputs(); }
    }

    private async Task RunAsync(SandboxStage stage)
    {
        if (_busy || _job is null) return;
        var job = _job;
        BeginBusy();
        try
        {
            EnsureProposalCurrent();
            if (_artifactRejected) throw new InvalidOperationException(L("파일 제안 검증에 실패한 작업입니다.", "This file proposal failed verification."));
            if (_fixedProposal?.ExpectedInputHashes is { } expected && !ExactInputs(job.Snapshot().Input, expected))
                throw new InvalidOperationException(L("승인한 입력 해시가 일치하지 않습니다.", "Approved input hashes differ."));
            _fixedProposal?.VerifyInput?.Invoke(job.Snapshot());
            if (stage == SandboxStage.Validation) VerifyArtifactCandidate(job.Snapshot());
            var preview = await Task.Run(() => _workflow.PreviewRun(job, stage));
            if (!UsableCli(preview.Spec.Runtime))
                throw new InvalidOperationException(L("선택한 런타임 CLI가 없습니다. 호스트 대체 실행을 하지 않습니다.",
                    "Selected runtime CLI missing. Host execution fallback is disabled."));
            var title = stage == SandboxStage.Generation ? L("생성 실행 승인", "Approve generation") : L("검증 실행 승인", "Approve validation");
            var text = FormatSpec(preview.Spec) + "\n\n" + FormatManifest(preview.Input) + "\n\n" +
                "Approval fingerprint: " + preview.Fingerprint + "\n\n" +
                L("이미지는 이미 설치된 신뢰 가능한 Linux 이미지여야 합니다. 로컬 데몬/이미지가 없으면 실패합니다. 실행 결과는 staging에만 저장됩니다.",
                    "Use only trusted Linux images already installed locally. Missing daemon or image causes failure. Results remain in staging.");
            if (!await ConfirmAsync(title, text, L("이 실행 승인", "Approve this run"),
                L("표시된 명령, 이미지, 제한, 입력 해시를 확인했고 이 단계의 실행을 승인합니다.",
                    "I reviewed the exact command, image, limits and input hashes, and approve this stage."))) return;
            EnsureProposalCurrent();
            if (stage == SandboxStage.Validation) VerifyArtifactCandidate(job.Snapshot());
            // Consent is constructed only here, after an explicit checkbox + confirmation action.
            var consent = new SandboxRunConsent(preview.JobId, preview.Stage, preview.Fingerprint, true);
            using var cts = new CancellationTokenSource();
            _running = cts; _status.Text = stage == SandboxStage.Generation ?
                L("격리 생성 실행 중", "Isolated generation running") : L("격리 검증 실행 중", "Isolated validation running");
            UpdateControls();
            var snapshot = await Task.Run(async () => stage == SandboxStage.Generation
                ? await _workflow.GenerateAsync(job, consent, cts.Token)
                : await _workflow.ValidateAsync(job, consent, cts.Token));
            if (snapshot.State is SandboxJobState.Generated or SandboxJobState.Validated)
                VerifyArtifactCandidate(snapshot);
            _error.Text = snapshot.Error ?? "";
        }
        catch (Exception ex) { _error.Text = ex.Message; }
        finally { _running = null; EndBusy(); }
    }

    private async Task InspectAsync(SandboxFile file)
    {
        if (_busy || _job is null || _snapshot?.State is not (SandboxJobState.Generated or SandboxJobState.Validated)) return;
        var job = _job;
        BeginBusy();
        try
        {
            var content = await Task.Run(() => _workflow.ReadCandidatePreview(job, file.RelativePath));
            var dialog = new Window { Title = L("후보 파일 검토", "Review candidate file"), Width = 810, Height = 650,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            const int size = 12000;
            int count = Math.Max(1, (content.Length + size - 1) / size), page = 0;
            var visited = new HashSet<int>();
            var pageLabel = Label("");
            var box = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("monospace"), FontSize = 12 };
            var prev = Button("SandboxPreviewPrevious", L("이전", "Previous"));
            var next = Button("SandboxPreviewNext", L("다음", "Next"));
            var accept = Button("SandboxMarkReviewed", L("검토 완료", "Mark reviewed"), primary: true);
            var cancel = Button("SandboxPreviewClose", L("닫기", "Close"));
            void ShowPage()
            {
                visited.Add(page);
                var offset = page * size;
                box.Text = content.Substring(offset, Math.Min(size, content.Length - offset));
                box.CaretIndex = 0;
                pageLabel.Text = $"{page + 1}/{count}";
                prev.IsEnabled = page > 0; next.IsEnabled = page + 1 < count;
                accept.IsEnabled = visited.Count == count;
            }
            prev.Click += (_, _) => { if (page > 0) { page--; ShowPage(); } };
            next.Click += (_, _) => { if (page + 1 < count) { page++; ShowPage(); } };
            cancel.Click += (_, _) => dialog.Close(false);
            accept.Click += (_, _) => { if (visited.Count == count) dialog.Close(true); };
            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
            grid.Children.Add(Stack(Label(file.RelativePath, 16, "#E5E8EC", true), Selectable($"SHA-256: {file.Sha256} · {file.Size:N0} B")));
            Grid.SetRow(box, 1); grid.Children.Add(box);
            var bottom = Stack(Label(L("모든 페이지를 열어본 뒤 검토 완료를 선택하세요. 내용을 실행하지 않습니다.",
                "Open every page before marking reviewed. File content is never executed."), 12, "#97A0AC"),
                Row(prev, pageLabel, next, cancel, accept));
            Grid.SetRow(bottom, 2); grid.Children.Add(bottom); dialog.Content = grid;
            ShowPage();
            if (await dialog.ShowDialog<bool>(this)) _reviewed[file.RelativePath] = file.Sha256;
        }
        catch (Exception ex) { _error.Text = ex.Message; }
        finally { EndBusy(); }
    }

    private async Task PickDestinationAsync()
    {
        if (_busy || _snapshot?.State != SandboxJobState.Validated) return;
        try
        {
            var result = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = L("기존 프로젝트 폴더 선택", "Choose an existing project folder"), AllowMultiple = false });
            if (result.Count == 0) return;
            _destination = result[0].TryGetLocalPath();
            if (_destination is null) _error.Text = L("로컬 폴더만 지원됩니다.", "Only local folders are supported.");
            UpdateControls();
        }
        catch (Exception ex) { _error.Text = ex.Message; }
    }

    private bool ReviewedSelection() =>
        _selected.Count > 0 && _snapshot?.Candidate is { } manifest &&
        _selected.All(path => manifest.Files.Any(file => file.RelativePath == path &&
            _reviewed.TryGetValue(path, out var hash) && hash == file.Sha256));

    private async Task PromoteAsync()
    {
        if (_busy || _job is null || _snapshot?.State != SandboxJobState.Validated ||
            _destination is null || !ReviewedSelection()) return;
        var job = _job;
        var destination = _destination;
        var selected = _selected.ToArray();
        BeginBusy();
        try
        {
            EnsureProposalCurrent();
            VerifyArtifactCandidate(job.Snapshot());
            var preview = await Task.Run(() => _workflow.PreviewPromotion(job, destination, selected));
            var details = L("이 위치에 다음 파일만 새 파일로 복사합니다. 이미 있는 파일은 덮어쓰지 않으며 코드나 빌드를 실행하지 않습니다.",
                "Only these new files will be copied to this location. Existing files are not overwritten. No code or build is run.") +
                "\n\n" + preview.DestinationRoot + "\n\n" + "Validated manifest SHA-256: " + preview.ManifestDigest + "\n\n" +
                string.Join("\n\n", preview.Files.Select(f => $"{f.RelativePath} · {f.Size:N0} B · {f.Type}\nSHA-256: {f.Sha256}")) +
                "\n\nApproval fingerprint: " + preview.Fingerprint;
            if (!await ConfirmAsync(L("프로젝트 반영 승인", "Approve project promotion"), details,
                L("선택 파일 반영", "Promote these files"),
                L("검증 결과, 파일 내용/해시, 대상 폴더를 확인했고 이 파일의 새 복사를 승인합니다.",
                    "I reviewed validation, file contents/hashes and the destination, and approve copying these new files."))) return;
            EnsureProposalCurrent();
            VerifyArtifactCandidate(job.Snapshot());
            // Preview object includes exact selected paths, destination, hashes and fingerprint.
            var consent = new SandboxPromotionConsent(preview, true);
            using var cts = new CancellationTokenSource();
            _running = cts; _status.Text = L("승인된 새 파일 반영 중", "Promoting approved new files"); UpdateControls();
            var snapshot = await Task.Run(async () => await _workflow.PromoteAsync(job, consent, cts.Token));
            _error.Text = snapshot.Error ?? "";
        }
        catch (Exception ex) { _error.Text = ex.Message; }
        finally { _running = null; EndBusy(); }
    }

    private void BeginBusy()
    {
        _busy = true; _error.Text = ""; UpdateControls();
    }
    private void EndBusy()
    {
        _busy = false; RefreshSnapshot();
    }

    private void RefreshSnapshot()
    {
        _snapshot = _job?.Snapshot();
        _status.Text = _snapshot?.State switch
        {
            SandboxJobState.Staged => L("준비됨 · 입력 digest 확정", "Staged · input digest recorded"),
            SandboxJobState.Generating => L("격리 생성 실행 중", "Isolated generation running"),
            SandboxJobState.Generated => L("생성 완료 · 검증 승인 필요", "Generated · validation approval required"),
            SandboxJobState.Validating => L("격리 검증 실행 중", "Isolated validation running"),
            SandboxJobState.Validated => L("검증 명령 성공 · 반영 승인 필요", "Validation command succeeded · promotion approval required"),
            SandboxJobState.Promoting => L("반영 중", "Promoting"),
            SandboxJobState.Promoted => L("선택한 새 파일 반영 완료", "Selected new files promoted"),
            SandboxJobState.Failed => L("실패 · 반영 금지", "Failed · promotion prohibited"),
            SandboxJobState.Cancelled => L("중단됨 · 반영 금지", "Cancelled · promotion prohibited"),
            _ => L("초기 계획 대기 · 아무 작업도 실행하지 않음", "Awaiting proposal · nothing has executed")
        };
        _details.Children.Clear();
        if (_snapshot is { } snap)
        {
            _details.Children.Add(Selectable($"Job: {snap.JobId}\nInput manifest SHA-256: {snap.Input.Digest}"));
            if (snap.Candidate is { } manifest)
                _details.Children.Add(Selectable($"Candidate SHA-256: {manifest.Digest}\n{manifest.Files.Length} files · {manifest.TotalBytes:N0} B"));
            if (!string.IsNullOrEmpty(snap.GenerationLog))
                _details.Children.Add(Log(L("생성 로그", "Generation log"), snap.GenerationLog));
            if (!string.IsNullOrEmpty(snap.ValidationLog))
                _details.Children.Add(Log(L("검증 로그", "Validation log"), snap.ValidationLog));
            if (!snap.PromotedPaths.IsEmpty)
                _details.Children.Add(Selectable(L("실제로 반영된 파일:", "Actually promoted files:") + "\n" + string.Join("\n", snap.PromotedPaths)));
            if (!string.IsNullOrEmpty(snap.Error)) _error.Text = snap.Error;
        }
        RebuildCandidates(); UpdateControls();
    }

    private static Expander Log(string title, string text) => new()
    {
        Header = title, HorizontalAlignment = HorizontalAlignment.Stretch,
        Content = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontSize = 12, Height = 145 }
    };

    private void RebuildCandidates()
    {
        _candidateRows.Children.Clear();
        var manifest = _snapshot?.Candidate;
        if (manifest is null || manifest.Files.IsEmpty)
        {
            _selected.Clear();
            _candidateRows.Children.Add(Label(L("후보 파일 없음", "No candidate files"), 12, "#97A0AC"));
            return;
        }
        _selected.RemoveWhere(path => !manifest.Files.Any(f => f.RelativePath == path));
        bool reviewable = _snapshot!.State is SandboxJobState.Generated or SandboxJobState.Validated;
        foreach (var file in manifest.Files)
        {
            bool reviewed = _reviewed.TryGetValue(file.RelativePath, out var sha) && sha == file.Sha256;
            var check = new CheckBox { Name = "SandboxCandidateSelect", Content = Label(file.RelativePath, 13, "#E5E8EC", true),
                IsChecked = _selected.Contains(file.RelativePath), IsEnabled = reviewable };
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) _selected.Add(file.RelativePath); else _selected.Remove(file.RelativePath);
                UpdateControls();
            };
            var inspect = Button("SandboxCandidateReview", reviewed ? L("다시 검토", "Review again") : L("내용 검토", "Review content"));
            inspect.IsEnabled = reviewable; inspect.Click += async (_, _) => await InspectAsync(file);
            _candidateRows.Children.Add(Card(Stack(check, Selectable($"SHA-256: {file.Sha256}\n{file.Size:N0} B · {file.Type}"),
                Row(inspect, Label(reviewed ? L("검토 완료", "Reviewed") : L("검토 필요", "Review required"), 11,
                    reviewed ? "#A4F1BC" : "#E6B77D")))));
        }
    }

    private void UpdateControls()
    {
        var state = _snapshot?.State;
        bool editable = !_busy && _job is null;
        bool planEditable = editable && _fixedProposal is null;
        _generation.Body.IsEnabled = planEditable; _validation.Body.IsEnabled = planEditable;
        _inputRows.IsEnabled = planEditable;
        _candidateRows.IsEnabled = !_busy;
        _addInput.IsEnabled = planEditable; _refreshRuntime.IsEnabled = !_busy;
        _installRuntime.IsEnabled = editable && !UsableCli(SandboxRuntimeKind.Docker) &&
            _setupOffer is { State: SandboxSetupState.Ready };
        _runtimeGuide.IsEnabled = !_busy && _setupOffer is not null;
        _runtimeTerms.IsEnabled = !_busy;
        _stage.IsEnabled = editable && UsableCli(_generation.SelectedRuntime) && UsableCli(_validation.SelectedRuntime);
        _generate.IsEnabled = !_busy && !_artifactRejected && state == SandboxJobState.Staged && UsableCli(_generation.SelectedRuntime);
        _validate.IsEnabled = !_busy && !_artifactRejected && state == SandboxJobState.Generated && UsableCli(_validation.SelectedRuntime);
        _selectDestination.IsEnabled = !_busy && !_artifactRejected && state == SandboxJobState.Validated;
        _useSuggestedDestination.IsVisible = !string.IsNullOrWhiteSpace(_suggestedDestination);
        _useSuggestedDestination.IsEnabled = _selectDestination.IsEnabled;
        _destinationText.Text = _destination ??
            (_suggestedDestination is null ? L("선택한 폴더 없음", "No folder selected") :
                L("미선택 제안 폴더: ", "Unselected suggested folder: ") + _suggestedDestination);
        _promote.IsEnabled = !_busy && !_artifactRejected && state == SandboxJobState.Validated && _destination is not null && ReviewedSelection();
        _cancel.IsEnabled = _running is { IsCancellationRequested: false };
    }

    private sealed class SpecEditor
    {
        private readonly SandboxWindow _owner;
        public ComboBox Runtime { get; }
        private readonly TextBox _image, _exe, _args, _memory, _cpu, _pids, _timeout;
        public StackPanel Body { get; }
        public SandboxRuntimeKind SelectedRuntime => Runtime.SelectedItem is SandboxRuntimeKind k ? k : SandboxRuntimeKind.Docker;
        public SpecEditor(SandboxWindow owner, string title, SandboxRunSpec? initial)
        {
            _owner = owner;
            Runtime = new ComboBox { ItemsSource = Enum.GetValues<SandboxRuntimeKind>(), SelectedItem = initial?.Runtime ?? SandboxRuntimeKind.Docker,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            _image = Field(initial?.Image, "sha256:" + new string('0', 64), 300);
            _exe = Field(initial?.Executable, "/usr/bin/python3", 240);
            _args = Field(initial is null ? "[]" : JsonSerializer.Serialize(initial.Arguments), "[\"/input/script.py\"]", 32768);
            _args.AcceptsReturn = true; _args.TextWrapping = TextWrapping.Wrap; _args.MinHeight = 58; _args.MaxHeight = 110;
            var limits = initial?.Limits ?? new SandboxLimits();
            _memory = Field(limits.MemoryMiB.ToString(CultureInfo.InvariantCulture), "512", 5);
            _cpu = Field(limits.Cpu.ToString(CultureInfo.InvariantCulture), "1", 5);
            _pids = Field(limits.Pids.ToString(CultureInfo.InvariantCulture), "64", 4);
            _timeout = Field(limits.TimeoutSeconds.ToString(CultureInfo.InvariantCulture), "120", 4);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,1*,1*,1*"), ColumnSpacing = 6 };
            var limitFields = new[] { Stack(Label("RAM MiB", 11), _memory), Stack(Label("CPU", 11), _cpu),
                Stack(Label("PIDs", 11), _pids), Stack(Label("Timeout s", 11), _timeout) };
            for (int i=0; i<limitFields.Length; i++) { Grid.SetColumn(limitFields[i], i); grid.Children.Add(limitFields[i]); }
            Body = Stack(Label(title, 16, "#E5E8EC", true), Label(owner.L("런타임", "Runtime"), 12), Runtime,
                Label(owner.L("기존 로컬 이미지 SHA-256 digest/ID", "Existing local image SHA-256 digest/ID"), 12), _image,
                Label(owner.L("컨테이너 내부 절대 실행 파일", "Absolute executable inside container"), 12), _exe,
                Label(owner.L("명령 인수 (JSON 문자열 배열)", "Command arguments (JSON string array)"), 12), _args, grid);
        }
        private static TextBox Field(string? value, string placeholder, int max) => new()
        { Text = value ?? "", Watermark = placeholder, MaxLength = max, HorizontalAlignment = HorizontalAlignment.Stretch };
        public SandboxRunSpec Read()
        {
            var raw = JsonSerializer.Deserialize<string[]>(_args.Text ?? "[]") ??
                throw new ArgumentException(_owner.L("명령 인수를 JSON 배열로 입력하세요.", "Enter arguments as a JSON array."));
            if (raw.Any(x => x is null)) throw new ArgumentException(_owner.L("인수에 null을 사용할 수 없습니다.", "Arguments cannot contain null."));
            var limits = new SandboxLimits(int.Parse(_memory.Text!, CultureInfo.InvariantCulture),
                double.Parse(_cpu.Text!, CultureInfo.InvariantCulture), int.Parse(_pids.Text!, CultureInfo.InvariantCulture),
                int.Parse(_timeout.Text!, CultureInfo.InvariantCulture));
            return new SandboxRunSpec(SelectedRuntime, (_image.Text ?? "").Trim(), (_exe.Text ?? "").Trim(), raw.ToImmutableArray(), limits);
        }
    }
}
