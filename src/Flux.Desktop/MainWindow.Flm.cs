using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Flux.Core.Connections;
using Flux.Core.Connections.Flm;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    internal MainWindow(IManagedEngineCommands engine, IFlmManager manager) : this(engine) =>
        _flm = manager ?? throw new ArgumentNullException(nameof(manager));

    private IFlmManager? _flm;
    private string? _flmPath;
    // Once the user has selected or revoked an installation, a path alone cannot restore trust.
    private bool _flmReviewRequired;
    private string? _flmDraft;
    private bool VerifiedFlm(string? candidate) =>
        _flmPath != null && candidate == _flmPath &&
        _runtimePaths.GetValueOrDefault(ManagedEngineKind.Flm) == _flmPath &&
        _flmState is { Installation:FlmInstallationState.Verified, Result:FlmResult.Success,
            Hardware:FlmHardwareState.Ready };
    private string? _lastFlmTag;
    private Action<string?>? _openFlmManager;
    private FlmSnapshot? _flmState;
    private FlmReleaseInfo? _flmRelease;
    private bool _flmCleanupFailed;
    private CancellationTokenSource? _flmCancellation;
    private TaskCompletionSource? _flmFinished;
    private bool FlmBusy => _flmCancellation != null || _flm?.OperationInProgress == true;

    private async ValueTask DisposeModelServicesAsync()
    {
        var pending = _flmFinished?.Task;
        _flmCancellation?.Cancel();
        try
        {
            if (_flm != null) await _flm.DisposeAsync();
            if (pending != null) await pending;
        }
        finally
        {
            if (_engine != null) await _engine.DisposeAsync();
        }
    }

    private sealed partial class ModelCenter
    {
        private bool _flmActive;
        private Control? _flmPage;
        private Action? _renderFlm;
        private Action<string>? _stageFlm;
        private Action<string?>? _refreshFlmRuntime;
        private Action? _syncInstalled;
        private const string Releases = "https://github.com/ROCm/FastFlowLM/releases";

        private string HardwareLabel(FlmHardwareState state) => state switch
        {
            FlmHardwareState.Ready => T("AMD NPU 준비됨","AMD NPU ready"),
            FlmHardwareState.Detected => T("AMD XDNA2 장치 기록 감지 · 준비 여부 미확인","AMD XDNA2 registry hint · readiness unknown"),
            FlmHardwareState.NotDetected => T("호환 NPU를 찾지 못했습니다.","No compatible NPU detected."),
            FlmHardwareState.DriverNotReady => T("NPU 드라이버를 확인하세요.","NPU driver not ready."),
            FlmHardwareState.Busy => T("NPU 사용 중","NPU busy"),
            FlmHardwareState.UnsupportedPlatform => T("이 플랫폼은 지원하지 않습니다. Windows와 호환 AMD NPU가 필요합니다.",
                "Unsupported platform. Requires Windows and a compatible AMD NPU."),
            _ => T("AMD NPU 준비 여부 미확인","AMD NPU readiness unknown")
        };

        private string ResultLabel(FlmResult result) => result switch
        {
            FlmResult.Cancelled => T("취소했습니다. 일부 파일이 남을 수 있습니다. 상태를 다시 확인하세요.",
                "Canceled. Partial downloads may remain. Inspect again."),
            FlmResult.TimedOut => T("시간을 초과했습니다. 상태를 다시 확인하세요.","Timed out. Check status again."),
            FlmResult.InvalidSelection => T("공식 설치 폴더의 flm.exe를 다시 선택하세요.","Reselect flm.exe from the official installation."),
            FlmResult.CatalogMismatch => T("카탈로그 또는 다운로드 출처를 확인할 수 없습니다.",
                "Catalog or download source could not be verified."),
            FlmResult.Busy => T("사용 중입니다. 엔진을 정지하거나 다른 작업이 끝날 때까지 기다리세요.",
                "Busy. Stop the engine or wait for the active operation."),
            FlmResult.AlreadyInstalled => T("이미 설치된 모델입니다. 상태를 다시 확인하세요.","Already installed. Inspect again."),
            FlmResult.NotReady => T("NPU와 드라이버 상태를 다시 확인하세요.","Recheck the NPU and driver."),
            FlmResult.Unsupported => HardwareLabel(FlmHardwareState.UnsupportedPlatform),
            FlmResult.OutputLimit => T("FLM 응답이 허용 크기를 초과했습니다.","FLM response exceeded the size limit."),
            FlmResult.CleanupFailed => T("FLM 종료를 확인하지 못해 작업을 차단했습니다. 프로세스를 확인한 뒤 앱을 다시 시작하세요.",
                "FLM shutdown was not confirmed. Operations blocked. Check processes before restarting the app."),
            FlmResult.ApprovalRequired => T("사용자 승인이 필요합니다.","Approval required."),
            _ => T("FLM 실패 · 문제 해결을 확인하세요.","FLM failed. See troubleshooting.")
        };

        private Control FlmPage()
        {
            if (_flmPage != null) { _syncInstalled?.Invoke(); _renderFlm?.Invoke(); return _flmPage; }
            var commands = _main.EngineCommands;
            var manager = _main._flm ??= new FlmManager(commands);
            var state = _main._flmState ??= manager.UnselectedState();
            var panel = Section(T("FLM 관리","FLM manager"),
                T("AMD NPU · FastFlowLM 전용 저장소","AMD NPU · FastFlowLM storage"));
            var hardware = _ui.Text("",14,"#B3CDFF",true); hardware.Name = "FlmHardware";
            var version = _ui.Note(""); version.Name = "FlmVersion";
            var path = _ui.Entry(_main._flmDraft ?? _main._flmPath ?? _main._runtimePaths.GetValueOrDefault(ManagedEngineKind.Flm) ?? _main.RuntimeHint(ManagedEngineKind.Flm),"flm.exe",4096); path.Name = "FlmExecutable";
            var status = _ui.Text("",12,"#E6B77D"); status.Name = "FlmStatus";
            var release = _ui.Note(""); release.Name = "FlmRelease";
            var progress = new ProgressBar { Name = "FlmProgress", Height = 5, IsVisible = false };
            var installed = new ListBox { Name = "FlmInstalled", Height = 128 };
            var supported = new ListBox { Name = "FlmSupported", Height = 128 };
            var description = _ui.Note("");
            var installedRows = Array.Empty<FlmModel>();
            var catalogRows = Array.Empty<FlmModel>();
            FlmModel? Local() => installedRows.ElementAtOrDefault(installed.SelectedIndex);
            FlmModel? Choice() => catalogRows.ElementAtOrDefault(supported.SelectedIndex);
            string? ApprovedPath() => string.Equals(path.Text?.Trim(),_main._flmPath,StringComparison.Ordinal)
                ? _main._flmPath : null;
            bool Ready() => state is { Hardware:FlmHardwareState.Ready, Installation:FlmInstallationState.Verified,
                Result:FlmResult.Success } && ApprovedPath() != null;
            bool CanPull(FlmModel? model) => Ready() && model is { NpuTag:true, DownloadSourceVerified:true,
                State:FlmModelState.NotDownloaded or FlmModelState.Outdated };
            bool EngineBusy() => _main._engineWindow != null || _main._needsCleanup || commands.Status() != null;
            bool Supported() => state.Installation != FlmInstallationState.UnsupportedPlatform &&
                state.Hardware != FlmHardwareState.UnsupportedPlatform;
            string Label(FlmModel m) => m.Tag + "  ·  " + (m.State switch
            {
                FlmModelState.Downloaded => T("설치됨","Installed"),
                FlmModelState.NotDownloaded => T("미설치","Not installed"),
                FlmModelState.Outdated => T("갱신 필요","Outdated"),
                _ => T("미확인","Unknown")
            });

            void Store(FlmSnapshot snapshot)
            {
                var previous = Local()?.Tag ?? _main._lastFlmTag;
                _main._flmState = state = snapshot;
                installedRows = state.Models.Where(m => m.State is FlmModelState.Downloaded or FlmModelState.Outdated).ToArray();
                catalogRows = state.Models.ToArray();
                installed.ItemsSource = installedRows.Select(Label).ToArray();
                supported.ItemsSource = catalogRows.Select(m => Label(m) +
                    (!m.NpuTag ? T(" · NPU 대상 아님"," · Not NPU") : "")).ToArray();
                bool Usable(FlmModel row) => row.NpuTag && row.State == FlmModelState.Downloaded;
                var index = Array.FindIndex(installedRows,m => m.Tag == previous && Usable(m));
                if (index < 0) index = Array.FindIndex(installedRows,Usable);
                installed.SelectedIndex = index;
                supported.SelectedIndex = catalogRows.Length == 0 ? -1 : Math.Max(0,Array.FindIndex(catalogRows,CanPull));
            }

            void SyncFlmPath()
            {
                var selected = ApprovedPath();
                _main._flmDraft = selected == null ? path.Text?.Trim() : null;
                if (selected == null) _main._runtimePaths.Remove(ManagedEngineKind.Flm);
                else _main._runtimePaths[ManagedEngineKind.Flm] = selected;
                _refreshFlmRuntime?.Invoke(selected);
            }

            void Forget()
            {
                _main._flmReviewRequired = true;
                _main._flmPath = null;
                _main._flmRelease = null;
                SyncFlmPath();
                if (_main._engineConfig?.Kind == ManagedEngineKind.Flm && commands.Status() == null)
                    _main._engineConfig = null;
                Store(manager.UnselectedState());
                _main._lastFlmTag = null;
            }

            async Task Run(string caption, Func<CancellationToken,Task<FlmResult>> work, string success)
            {
                if (_closed || _main._engineClosing || _main._flmCleanupFailed || _main.FlmBusy || EngineBusy() || !Supported())
                { status.Text = ResultLabel(FlmResult.Busy); return; }
                using var source = new CancellationTokenSource();
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _main._flmFinished = finished;
                _main._flmCancellation = source;
                _flmActive = true;
                try
                {
                    status.Text = caption;
                    _renderFlm?.Invoke();
                    var result = await work(source.Token);
                    if (result == FlmResult.CleanupFailed) _main._flmCleanupFailed = true;
                    status.Text = result == FlmResult.Success ? success : ResultLabel(result);
                }
                catch (OperationCanceledException) { status.Text = ResultLabel(FlmResult.Cancelled); }
                catch { status.Text = ResultLabel(FlmResult.Failed); }
                finally
                {
                    _flmActive = false;
                    if (!_closed && _page != ModelPage.Flm) Message("FLM · " + status.Text);
                    _main._flmCancellation = null;
                    _main._flmFinished = null;
                    finished.TrySetResult();
                    if (!_closed && !_main._engineClosing)
                    {
                        if (_main._flmReviewRequired) SyncFlmPath();
                        if (_page == ModelPage.Runtimes) _resumeFlmRuntime?.Invoke();
                        _renderFlm?.Invoke();
                    }
                }
            }

            bool Candidate() => path.Text?.Trim() is { Length: > 0 } file &&
                Path.IsPathFullyQualified(file) && !file.StartsWith(@"\\",StringComparison.Ordinal) &&
                !file.StartsWith("//",StringComparison.Ordinal) && !file.Any(char.IsControl) &&
                string.Equals(Path.GetFileName(file),"flm.exe",StringComparison.OrdinalIgnoreCase);
            _stageFlm = file =>
            {
                if (!_main.FlmBusy && !EngineBusy() && Supported()) path.Text = file;
            };
            var browse = AsyncButton("FlmBrowse",T("flm.exe 선택","Choose flm.exe"),async () =>
            {
                var files = await _win.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = T("공식 설치 폴더에서 flm.exe 선택","Choose flm.exe from the official installation"),
                    FileTypeFilter = new[] { new FilePickerFileType("flm.exe") { Patterns = new[] { "flm.exe" } } }
                });
                if (files.Count == 0 || _closed) return;
                using var file = files[0];
                var local = file.TryGetLocalPath();
                if (local == null) { status.Text = ResultLabel(FlmResult.InvalidSelection); return; }
                path.Text = local;
            });
            async Task<FlmResult> Inspect(CancellationToken ct)
            {
                FlmSnapshot snapshot;
                try { snapshot = await manager.InspectAsync(ct); }
                catch
                {
                    Store(state with { Result = FlmResult.Failed, Models = Array.Empty<FlmModel>() });
                    throw;
                }
                if (state.Version != snapshot.Version) _main._flmRelease = null;
                if (snapshot.Installation == FlmInstallationState.ChangedOrMissing) { Forget(); path.Text = ""; }
                Store(snapshot);
                return snapshot.Result;
            }
            var trust = _ui.Note("");
            trust.Name = "FlmTrust";
            Task Approve(bool inspectNow)
            {
                if (_page != ModelPage.Flm || !Candidate() || ApprovedPath() != null) return Task.CompletedTask;
                var candidate = path.Text!.Trim();
                return Run(T("설치 파일 확인 중…","Checking files…"),async ct =>
                {
                    Forget();
                    var result = await manager.SelectAsync(candidate,true,ct);
                    if (result != FlmResult.Success) return result;
                    _main._flmPath = candidate;
                    _main._lastEngineKind = ManagedEngineKind.Flm;
                    _main._runtimePaths[ManagedEngineKind.Flm] = candidate;
                    Store(state with { Installation = FlmInstallationState.Selected });
                    if (!inspectNow) return result;
                    ct.ThrowIfCancellationRequested();
                    if (ApprovedPath() != candidate) return FlmResult.InvalidSelection;
                    status.Text = T("설치 모델 조회 중…","Listing installed models…");
                    return await Inspect(ct);
                },inspectNow ? T("조회 완료","Inspection complete") : T("승인됨 · 모델을 조회하세요.","Approved. Inspect to list models."));
            }
            var select = AsyncButton("FlmSelect",T("경로만 승인","Approve path only"),() => Approve(false),"ghost");
            var connect = AsyncButton("FlmConnect",T("신뢰하고 모델 조회","Trust and list models"),() => Approve(true),"primary");
            var discard = ActionButton("FlmDiscard",T("취소","Cancel"),() =>
            {
                path.Text = _main._flmPath ?? "";
                status.Text = "";
            },"ghost");
            var clear = AsyncButton("FlmClear",T("선택 해제","Forget"),() =>
                Run(T("선택 해제 중…","Forgetting…"),async ct =>
                {
                    var result = await manager.ClearAsync(ct);
                    if (result == FlmResult.Success) { Forget(); path.Text = ""; }
                    return result;
                },T("승인한 경로를 잊었습니다.","Selection cleared.")),"ghost");
            var inspect = AsyncButton("FlmInspect",T("상태 확인","Inspect"),async () =>
            {
                if (ApprovedPath() is not { } executable ||
                    !await _ui.ConfirmAsync(_win,T("FLM 상태 확인","Inspect FLM"),
                        executable+"\n\n"+T("선택한 프로그램으로 버전, 장치 준비 상태 및 설치 모델 목록을 조회합니다. 모델은 로드하지 않습니다.",
                            "Run the selected program to check its version, device readiness and model catalog. No model is loaded."),
                        T("확인","Inspect"))) return;
                if (ApprovedPath() != executable) return;
                await Run(T("설치 모델 조회 중…","Listing installed models…"),Inspect,T("조회 완료","Inspection complete"));
            },"primary");
            var cancel = ActionButton("FlmCancel",T("취소","Cancel"),() =>
            {
                status.Text = T("취소하고 종료를 확인하는 중…","Canceling and waiting for cleanup…");
                _main._flmCancellation?.Cancel();
            });
            var download = AsyncButton("FlmDownload",T("다운로드","Download"),async () =>
            {
                if (Choice() is not { } model || !CanPull(model)) return;
                if (!await _ui.ConfirmAsync(_win,T("FLM 모델 받기","Download FLM model"),
                    $"{model.Tag}\n{ApprovedPath()}\n\n"+T(
                    "외부 FLM 세션도 먼저 종료하세요. FLM이 네트워크를 통해 기본 저장소에 수 GB를 기록할 수 있습니다. 취소해도 일부 파일이 남을 수 있습니다. 출처 검사는 게시자 인증이 아닙니다.",
                    "Stop external FLM sessions first. FLM may download several GB to its own default store. Partial data may remain after cancellation. Source checks do not verify the publisher."),
                    model.State == FlmModelState.Outdated ? T("모델 갱신","Refresh model") : T("다운로드","Download"))) return;
                if (Choice() != model || !CanPull(model)) return;
                await Run(T("모델을 받고 설치 상태를 확인하는 중…","Downloading and verifying installation…"),async ct =>
                {
                    FlmResult result;
                    try { result = await manager.PullAsync(model.Tag,true,ct); }
                    catch
                    {
                        Store(state with { Result = FlmResult.Failed, Models = Array.Empty<FlmModel>() });
                        throw;
                    }
                    if (result == FlmResult.Success)
                    {
                        Store(state with { Models = state.Models.Select(m => m.Tag == model.Tag
                            ? m with { State = FlmModelState.Downloaded } : m).ToArray() });
                        installed.SelectedIndex = Array.FindIndex(installedRows,m => m.Tag == model.Tag);
                    }
                    else Store(state with { Result = result, Models = Array.Empty<FlmModel>() });
                    return result;
                },T("설치 확인 완료","Installation verified")+" · "+model.Tag);
            },"primary");
            async Task Load(bool quick)
            {
                if (!Ready() || Local() is not { NpuTag:true, State:FlmModelState.Downloaded } model || EngineBusy()) return;
                await Manage(new ManagedEngineConfig(ManagedEngineKind.Flm,ApprovedPath()!,model.Tag),quick);
                _renderFlm?.Invoke();
            }
            var load = AsyncButton("FlmLoad",T("설정","Configure"),() => Load(false));
            var quickLoad = AsyncButton("FlmQuickLoad",T("로드","Load"),() => Load(true),"primary");
            var running = ActionButton("FlmRunning",T("실행 중인 모델 관리","Manage running model"),() => Navigate(ModelPage.Instances));
            var actions = Buttons(discard,select,connect);
            var approvedActions = Buttons(clear,inspect);
            var check = AsyncButton("FlmCheckUpdate",T("업데이트 확인","Check for updates"),async () =>
            {
                if (!await _ui.ConfirmAsync(_win,T("공식 버전 확인","Check official version"),
                    T("GitHub에서 ROCm/FastFlowLM의 최신 정식 릴리스 정보만 조회합니다. 설치는 하지 않습니다.",
                        "Request the latest stable ROCm/FastFlowLM release metadata from GitHub. Nothing is installed."),
                    T("버전 확인","Check version"))) return;
                await Run(T("최신 버전 조회 중…","Checking latest version…"),async ct =>
                {
                    var info = await manager.CheckReleaseAsync(state.Version,true,ct);
                    ct.ThrowIfCancellationRequested();
                    _main._flmRelease = info;
                    return FlmResult.Success;
                },"");
                if (_main._flmRelease?.LatestVersion == null && string.IsNullOrEmpty(status.Text))
                    status.Text = T("공식 버전을 확인하지 못했습니다. 네트워크 상태를 확인하세요.",
                        "Could not retrieve the official release. Check your network.");
            });
            var page = AsyncButton("FlmReleasePage",T("공식 릴리스 열기","Open official releases"),async () =>
            {
                if (!await _ui.ConfirmAsync(_win,T("브라우저에서 열기","Open in browser"),Releases+
                    "\n"+T("공식 설치 안내를 확인하고 직접 설치하세요.","Review official instructions and install manually."),T("열기","Open"))) return;
                if (!await _win.Launcher.LaunchUriAsync(new Uri(Releases))) status.Text = Releases;
            },"ghost");
            var inventory = new StackPanel { Spacing = 8 };
            var empty = _ui.Note("");
            empty.Name = "FlmEmpty";
            void Render()
            {
                if (_main._flmState is { Installation: FlmInstallationState.ChangedOrMissing } invalid &&
                    !ReferenceEquals(state, invalid))
                {
                    Store(invalid);
                    SyncFlmPath();
                }
                var active = _main.FlmBusy;
                var available = Supported() && !active && !_main._engineClosing && !_main._flmCleanupFailed && !EngineBusy();
                hardware.Text = HardwareLabel(state.Hardware);
                version.Text = state.Installation switch
                {
                    FlmInstallationState.NotSelected => T("실행 파일 미선택","No executable selected"),
                    FlmInstallationState.Selected => T("경로 승인됨 · 버전 미확인","Path approved · version unknown"),
                    FlmInstallationState.ChangedOrMissing => T("파일이 변경되었거나 없습니다. 다시 선택하세요.","File changed or missing. Reselect it."),
                    FlmInstallationState.Verified => "FLM  "+state.Version,
                    _ => T("버전 미확인","Version unknown")
                };
                var info = _main._flmRelease;
                release.Text = (info == null ? T("최신 버전 미조회","Latest version not checked") :
                    T("최신 정식 버전","Latest stable")+"  "+(info.LatestVersion ?? "—")+" · "+(info.State switch
                    {
                        FlmReleaseState.Current => T("최신 버전 사용 중","Up to date"),
                        FlmReleaseState.InstalledNewer => T("설치 버전이 더 최신입니다.","Installed version is newer."),
                        FlmReleaseState.UpdateAvailable => T("새 버전 있음","Update available"),
                        _ => T("버전 비교 미확인","Comparison unavailable")
                    }))+"\n"+T("수동 업데이트는 공식 릴리스에서 직접 설치하세요.","Install updates manually from official releases.")+"\n"+Releases;
                if (_main._flmCleanupFailed) status.Text = ResultLabel(FlmResult.CleanupFailed);
                else if (!active && EngineBusy()) status.Text = ResultLabel(FlmResult.Busy);
                else if (!active && status.Text == ResultLabel(FlmResult.Busy)) status.Text = "";
                bool draft = Supported() && ApprovedPath() == null;
                bool valid = draft && Candidate();
                inventory.IsVisible = !draft && catalogRows.Length != 0;
                empty.IsVisible = Supported() && !draft && !_flmActive && state.Installation == FlmInstallationState.Verified &&
                    state.Result == FlmResult.Success && installed.SelectedIndex < 0;
                empty.Text = catalogRows.Length == 0 ? T("목록이 비었습니다. 상태를 다시 확인하세요.","Empty catalog. Inspect again.") :
                    T("사용할 수 있는 설치 모델이 없습니다. NPU 모델을 선택하세요.","No installed model is ready. Choose an NPU model.");
                if (draft && !string.IsNullOrWhiteSpace(path.Text))
                    version.Text = valid ? T("승인 대기","Awaiting approval") : ResultLabel(FlmResult.InvalidSelection);
                else if (draft && _main._flmPath != null)
                    version.Text = T("취소하면 승인한 경로로 돌아갑니다.","Cancel to restore the approved path.");
                else if (draft && state.Installation == FlmInstallationState.NotSelected)
                    version.Text += T(" · flm.exe를 선택하세요."," · Choose flm.exe.");
                trust.IsVisible = valid;
                trust.Text = valid ? path.Text!.Trim() + "\n" +
                    T("공식 실행 파일과 같은 폴더의 라이브러리·카탈로그를 확인하세요. 게시자 미검증 · 앱 종료 시 승인 해제. 모델 조회는 FLM을 실행해 버전·장치·목록만 확인합니다.",
                      "Trust only the official executable, adjacent libraries and catalog. Publisher unverified. Trust expires on exit. Listing runs FLM to check version, device and models only.") : "";
                actions.IsVisible = draft && (valid || _main._flmPath != null || !string.IsNullOrEmpty(path.Text));
                discard.IsEnabled = available;
                approvedActions.IsVisible = ApprovedPath() != null;
                running.IsVisible = commands.Status() != null;
                cancel.IsVisible = _flmActive;
                page.IsEnabled = !active;
                path.IsEnabled = browse.IsEnabled = check.IsEnabled = available;
                select.IsEnabled = connect.IsEnabled = available && valid;
                select.IsVisible = connect.IsVisible = valid;
                clear.IsEnabled = available && _main._flmPath != null;
                inspect.IsEnabled = available && ApprovedPath() != null;
                cancel.IsEnabled = progress.IsIndeterminate = progress.IsVisible = _flmActive;
                installed.IsEnabled = supported.IsEnabled = !active;
                quickLoad.IsEnabled = load.IsEnabled = available && Ready() && Local() is { NpuTag:true, State:FlmModelState.Downloaded };
                var model = Choice();
                download.IsEnabled = available && CanPull(model);
                download.Content = model?.State == FlmModelState.Outdated ? T("모델 갱신","Refresh model") : T("다운로드","Download");
                description.Text = model == null ? "" :
                    !model.NpuTag ? T("이 태그는 NPU 관리 대상이 아닙니다.","This tag is not an NPU candidate.") :
                    !model.DownloadSourceVerified ? T("NPU 후보 · 다운로드 출처 미확인","NPU candidate · download source unverified") :
                    T("NPU · 다운로드 출처 확인됨","NPU · Source checked");
            }
            _syncInstalled = () =>
            {
                if (!Ready() || _main.FlmBusy) return;
                int index = Array.FindIndex(installedRows,x => x.Tag == _main._lastFlmTag &&
                    x.NpuTag && x.State == FlmModelState.Downloaded);
                if (index >= 0) installed.SelectedIndex = index;
            };
            _renderFlm = Render;
            path.PropertyChanged += (_,e) =>
            {
                if (e.Property != TextBox.TextProperty) return;
                status.Text = "";
                if (_main._flmReviewRequired) SyncFlmPath();
                Render();
            };
            installed.SelectionChanged += (_,_) => { if (Local() is { NpuTag:true, State:FlmModelState.Downloaded } row) _main._lastFlmTag = row.Tag; Render(); };
            supported.SelectionChanged += (_,_) => Render();
            _win.Closing += (sender,args) =>
            {
                if (!_flmActive || _main._engineClosing) return;
                _main._flmCancellation?.Cancel();
                // Keep the owner responsive while the service reaps its own command.
                if (_main._flmFinished is not { } completion) return;
                args.Cancel = true;
                _ = CloseAfterCleanupAsync(completion.Task);
            };
            async Task CloseAfterCleanupAsync(Task completion)
            {
                await completion;
                if (!_closed && !_main._engineClosing) _win.Close();
            }
            _win.Closed += (_,_) => { if (_flmActive) _main._flmCancellation?.Cancel(); };
            panel.Children.Add(_ui.Card(new StackPanel { Spacing = 8, Children =
            {
                hardware, version, Row("*,Auto",path,browse), trust, actions, approvedActions, running
            }}));
            panel.Children.Add(Row("*,Auto",status,cancel));
            panel.Children.Add(progress);
            panel.Children.Add(empty);
            panel.Children.Add(inventory);
            inventory.Children.Add(Row("*,*",_ui.Field(T("설치된 모델","Installed models"),installed),
                _ui.Field(T("런타임 카탈로그","Runtime catalog"),supported)));
            inventory.Children.Add(Row("*,*",Buttons(load,quickLoad),download));
            inventory.Children.Add(description);
            var detail = new Expander
            {
                Name = "FlmDetails", Header = T("업데이트 및 문제 해결","Updates and troubleshooting"),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 9, Children = {
                    _ui.Note(T("실패하면 다른 FLM 세션을 닫고 NPU 드라이버와 저장 공간을 확인하세요.",
                        "If a step fails, close other FLM sessions and check the NPU driver and free space.")), release } }
            };
            check.Click += (_,_) => detail.IsExpanded = true;
            panel.Children.Add(detail);
            panel.Children.Add(Buttons(page,check));
            Store(state);
            Render();
            return _flmPage = new ScrollViewer { Content = panel };
        }
    }
}
