using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Flux.Core.Connections;
using Flux.Core.Models;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private readonly Func<HardwareCapacity> _readCapacity = HardwareCapacity.Read;
    internal MainWindow(IModelCatalog catalog, Func<HardwareCapacity> readCapacity) : this(catalog) =>
        _readCapacity = readCapacity;

    private sealed partial class ModelCenter
    {
        private Action? _resumeFlmRuntime;
        private Control RuntimePage()
        {
            _runtimes ??= Runtimes();
            _resumeFlmRuntime?.Invoke();
            return _runtimes;
        }
        private Control Runtimes()
        {
            var panel = Section(T("엔진 관리","Manage engines"),
                T("경로 확인만으로 설치하거나 실행하지 않습니다.",
                    "Checking a path does not install or start an engine."));
            var supportedKinds = _main.EngineCommands.List().Where(x=>x.PlatformSupported).Select(x=>x.Kind).ToHashSet();
            var kinds = new[] { ManagedEngineKind.MlxLm, ManagedEngineKind.Flm, ManagedEngineKind.LlamaCpp };
            foreach (var kind in kinds.OrderByDescending(supportedKinds.Contains))
            {
                var isMlx = kind == ManagedEngineKind.MlxLm;
                var suffix = isMlx ? "Mlx" : kind.ToString();
                var title = kind switch
                {
                    ManagedEngineKind.LlamaCpp => "GGUF  ·  llama.cpp",
                    ManagedEngineKind.MlxLm => "MLX-LM  ·  Apple Silicon",
                    _ => "FLM  ·  Windows NPU"
                };
                var entry = _ui.Entry((kind == ManagedEngineKind.Flm ? _main._flmDraft : null) ?? _main._runtimePaths.GetValueOrDefault(kind),
                    kind == ManagedEngineKind.LlamaCpp ? (OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server") :
                    isMlx ? "python3" : "flm.exe",4096);
                entry.Name = "RuntimePath"+suffix;
                var status = _ui.Note("");
                status.Name = "RuntimeStatus"+suffix;
                bool flm = kind == ManagedEngineKind.Flm;
                bool syncing = false, edited = false;
                var detected = _ui.Note("");
                detected.Name = "RuntimeDetected"+suffix;
                Button? install = null;
                var remember = _ui.Button(T("경로 기억","Remember path"),"ghost");
                remember.Name = "RuntimeRemember"+suffix;
                var forget = _ui.Button(T("저장 경로 해제","Forget saved path"),"ghost");
                forget.Name = "RuntimeForget"+suffix;
                void Options()
                {
                    var info = _main._probes.GetValueOrDefault(kind);
                    bool idle = !_main.FlmBusy && !_main._needsCleanup && _main.EngineCommands.Status() == null;
                    var executable = entry.Text?.Trim();
                    detected.IsVisible = isMlx || flm;
                    detected.Text = SetupCaption(info);
                    if (flm && info is {Hardware: Flux.Core.Connections.Flm.FlmHardwareState.Unknown,
                        State: RuntimeSetupState.Found or RuntimeSetupState.Approved})
                        detected.Text += T(" · NPU 미확인"," · NPU unknown");
                    if (install != null)
                        install.IsEnabled = install.IsVisible = idle && supportedKinds.Contains(kind) &&
                            _main.CanOfferInstall(kind) && string.IsNullOrEmpty(executable) &&
                            (!isMlx || MlxSupported && MlxRuntimeInstaller.PlatformSupported && MlxRuntimePlan.Available);
                    bool saved = info?.MatchesSaved == true;
                    forget.IsVisible = saved || info?.State is RuntimeSetupState.ReviewRequired or RuntimeSetupState.Invalid;
                    forget.IsEnabled = idle;
                    remember.IsVisible = (isMlx || flm) && info?.State != RuntimeSetupState.Unsupported && supportedKinds.Contains(kind) && !string.IsNullOrEmpty(executable) &&
                        !(info?.Path == executable && (saved || info?.State == RuntimeSetupState.PrivateReady));
                    remember.IsEnabled = remember.IsVisible && idle;
                }
                string? checkedFile = null;
                int checkVersion = 0;
                bool checkingFlm = false;
                bool Blocked() => flm && (checkingFlm || _main._probes.GetValueOrDefault(kind)?.State is
                    RuntimeSetupState.Unsupported or RuntimeSetupState.ReviewRequired or
                    RuntimeSetupState.Invalid or RuntimeSetupState.Failed or RuntimeSetupState.Cancelled);
                Button manage = null!;
                manage = AsyncButton("RuntimeLoad"+suffix,T("로드 설정","Load model"),async () =>
                {
                    var selected = entry.Text?.Trim();
                    if (selected == null || selected != checkedFile || !manage.IsEnabled || Blocked()) return;
                    if (flm && (_main.FlmBusy ||
                        _main._flmReviewRequired && !_main.VerifiedFlm(selected))) return;
                    await Manage(new ManagedEngineConfig(kind,selected ?? "",""));
                });
                void Inspect(bool newManualPath = false)
                {
                    var path = entry.Text?.Trim();
                    var supported = isMlx ? MlxSupported : _main.EngineCommands.List().Any(x => x.Kind == kind && x.PlatformSupported);
                    var expected = kind == ManagedEngineKind.Flm ? "flm.exe" : OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
                    var found = !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) &&
                        !path.StartsWith(@"\\",StringComparison.Ordinal) && !path.StartsWith("//",StringComparison.Ordinal) &&
                        (isMlx ? supported && IsPythonBinary(path) :
                            string.Equals(Path.GetFileName(path),expected,StringComparison.OrdinalIgnoreCase) && File.Exists(path));
                    checkedFile = supported && found ? path : null;
                    bool needsReview = flm && (_main._flmReviewRequired || (!newManualPath && path == _main.RuntimeHint(kind))) && !_main.VerifiedFlm(path);
                    Options();
                    if (Blocked())
                    {
                        manage.IsEnabled = false;
                        if (!checkingFlm && !_main.VerifiedFlm(path)) _main._runtimePaths.Remove(kind);
                        status.Text = SetupCaption(checkingFlm ? null : _main._probes.GetValueOrDefault(kind));
                        return;
                    }
                    manage.IsEnabled = supported && found && !needsReview && (!flm || !_main.FlmBusy && _main.EngineCommands.Status() == null);
                    status.Text = isMlx && !supported ? MlxSupport : !supported ? T("이 플랫폼 미지원","Unsupported on this platform") :
                        string.IsNullOrEmpty(path) ? "" :
                        found && needsReview ? T("FLM 관리에서 승인 후 모델을 조회하세요.","Approve and list models in FLM manager.") :
                        found ? isMlx && path == _main.PrivateMlxPython() ? T("앱 전용 MLX 준비됨 · 모델 미실행","App-owned MLX ready · no model launched") : T("실행 파일 확인됨 · 게시자 미검증","Executable found · publisher not verified") :
                        T("실행 파일을 확인하지 못했습니다.","Executable not found or unsupported.");
                    if (!syncing && manage.IsEnabled && path != null) _main._runtimePaths[kind] = path;
                }
                var browse = AsyncButton("RuntimeBrowse"+suffix,T("찾기","Browse"),async () =>
                {
                    var selection = await _win.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title });
                    if (selection.Count == 0) return;
                    using var file = selection[0];
                    entry.Text = file.TryGetLocalPath();
                    Inspect();
                });
                entry.PropertyChanged += (_,e) =>
                {
                    if (syncing || e.Property != TextBox.TextProperty) return;
                    ++checkVersion;
                    checkingFlm = false;
                    edited = true;
                    checkedFile = null;
                    manage.IsEnabled = false;
                    if (flm && (_main.FlmBusy || _main.EngineCommands.Status() != null))
                    {
                        status.Text = T("FLM 작업이 끝난 뒤 변경하세요.","Wait for FLM to stop before editing.");
                        return;
                    }
                    _main._runtimePaths.Remove(kind);
                    Options();
                    if (flm && _main._flmReviewRequired)
                    {
                        var draft = entry.Text?.Trim() ?? "";
                        _main._flmDraft = draft == _main._flmPath ? null : draft;
                        if (_main._flmDraft == null) _main._runtimePaths[kind] = draft;
                        syncing = true;
                        try { _stageFlm?.Invoke(draft); }
                        finally { syncing = false; }
                    }
                    status.Text = T("확인을 눌러 경로를 적용하세요.","Check to apply the path.");
                };
                var verify = AsyncButton("RuntimeCheck"+suffix,T("확인","Check"),async () =>
                {
                    var version = ++checkVersion;
                    checkingFlm = flm;
                    Inspect();
                    if (!flm && !isMlx) return;
                    var path = entry.Text?.Trim();
                    var info = await _main.ReadSetupAsync(kind,string.IsNullOrEmpty(path) ? null : path);
                    if (version != checkVersion) return;
                    checkingFlm = false;
                    if (_closed || path != entry.Text?.Trim()) return;
                    if (string.IsNullOrEmpty(path)) edited = false;
                    // A newly entered path may open configuration, never restore a saved or revoked approval.
                    bool newManualPath = flm && edited && info.State == RuntimeSetupState.Found && !info.MatchesSaved &&
                        info.Path == path && path != _main.RuntimeHint(kind);
                    if (info.State is RuntimeSetupState.Invalid or RuntimeSetupState.ReviewRequired or RuntimeSetupState.Failed or RuntimeSetupState.Cancelled)
                    {
                        manage.IsEnabled = false;
                        _main._runtimePaths.Remove(kind);
                        status.Text = SetupCaption(info);
                    }
                    _main.PublishSetup(info);
                    if (flm) Inspect(newManualPath);
                });
                remember.Click += async (_,_) =>
                {
                    if (_closed || !remember.IsEnabled || entry.Text?.Trim() is not {Length:>0} path) return;
                    remember.IsEnabled = false;
                    try
                    {
                        var info = await _main.ReadSetupAsync(kind,path);
                        if (_closed || _page != ModelPage.Runtimes || entry.Text?.Trim()!=path) return;
                        if (info.Path != path || info.State is not (RuntimeSetupState.Found or RuntimeSetupState.ReviewRequired or RuntimeSetupState.Approved))
                        { status.Text=T("경로를 다시 확인하세요.","Recheck the executable path."); return; }
                        if (!await _ui.ConfirmAsync(_win,T("경로 기억","Remember path"),path+"\n"+
                            T("다음 실행에 이 경로를 표시합니다. 게시자 미검증 · 실행은 별도 승인합니다.",
                              "Show this path next time. Publisher unverified. Launch requires separate approval."),T("기억","Remember"))
                            || _closed || entry.Text?.Trim()!=path || _main.FlmBusy || _main.EngineCommands.Status()!=null) return;
                        var saved = await _main.SetupService.RememberAsync(info,true,_main._probeLifetime.Token);
                        if (_closed) return;
                        _main.PublishSetup(saved);
                        if (saved.State == RuntimeSetupState.Approved && entry.Text?.Trim()==path) Inspect();
                        if (!saved.MatchesSaved && saved.State!=RuntimeSetupState.Approved)
                            status.Text=T("저장하지 못했습니다. 파일을 다시 확인하세요.","Not saved. Check the file again.");
                    }
                    catch { status.Text=T("경로를 기억할 수 없습니다.","Could not remember this path."); }
                    finally { Options(); }
                };
                forget.Click += async (_,_) =>
                {
                    try
                    {
                        if (!forget.IsEnabled || !await _ui.ConfirmAsync(_win,T("저장 경로 해제","Forget saved path"),
                            T("다음 실행의 경로 제안만 삭제합니다. 파일과 현재 엔진 승인은 유지됩니다.",
                              "Remove the saved suggestion only. Files and current engine permissions stay unchanged."),T("해제","Forget"))
                            || _closed || !forget.IsEnabled) return;
                        _main.SetupService.Forget(kind,true);
                        edited = true;
                        if (!(flm && _main._flmPath != null)) entry.Text="";
                        _main.PublishSetup(await _main.ReadSetupAsync(kind));
                        status.Text=T("저장 경로를 해제했습니다.","Saved path removed.");
                    }
                    catch { status.Text=T("저장 경로를 해제할 수 없습니다.","Could not forget the saved path."); }
                };
                var stack = new StackPanel { Spacing = 9, Children =
                {
                    Row("*,Auto",_ui.Text(title,15,bold:true),detected), Row("*,Auto,Auto",entry,browse,verify),
                    status, Buttons(remember,forget,manage)
                } };
                if (isMlx)
                {
                    install = AsyncButton("RuntimePrepareMlx",T("MLX 설치","Install MLX"),async () =>
                    {
                        if (_operation != null || _closed || !_main.CanOfferInstall(kind) || !string.IsNullOrWhiteSpace(entry.Text)) return;
                        var path=await _main.PreparePrivateMlxAsync(_win,_ui);
                        if(path!=null && !_closed) { entry.Text=path; Inspect(); }
                    },"primary");
                    stack.Children.Add(install);
                    if (MlxSupported) stack.Children.Add(ActionButton("RuntimeLibraryMlx",T("보관함에서 선택","Choose from library"),() =>
                    {
                        Navigate(ModelPage.Library);
                        if (_page == ModelPage.Library && Catalog is IMlxCatalog) _libraryFormat.SelectedIndex = 1;
                    }));
                    browse.IsEnabled = verify.IsEnabled = entry.IsEnabled = MlxSupported;
                }
                if (flm)
                {
                    install = AsyncButton("RuntimeInstallFlm",T("FLM 공식 설치 안내","FLM installation guide"),async () =>
                    {
                        var info = await _main.ReadSetupAsync(kind);
                        if (_closed || _page!=ModelPage.Runtimes) return;
                        _main.PublishSetup(info);
                        if (!_main.CanOfferInstall(kind) || !string.IsNullOrWhiteSpace(entry.Text)) return;
                        var url=RuntimeSetupService.FlmReleases;
                        if (await _ui.ConfirmAsync(_win,T("공식 설치 안내","Official installation guide"),url+"\n"+
                            T("브라우저에서 열어 직접 설치하세요.","Open in browser to install manually."),T("열기","Open")) && !_closed)
                            await _win.Launcher.LaunchUriAsync(new Uri(url));
                    },"primary");
                    stack.Children.Add(install);
                    _refreshFlmRuntime = selected =>
                    {
                        if (syncing) return;
                        ++checkVersion;
                        checkingFlm = false;
                        edited = true;
                        syncing = true;
                        try
                        {
                            entry.Text = selected ?? "";
                            Inspect();
                        }
                        finally { syncing = false; }
                    };
                    _resumeFlmRuntime = () =>
                    {
                        bool idle = !_main.FlmBusy && _main.EngineCommands.Status() == null && !_main._needsCleanup;
                        entry.IsEnabled = verify.IsEnabled = browse.IsEnabled = idle;
                        Options();
                        if (!idle) manage.IsEnabled = false;
                        else if (checkedFile != null) Inspect();
                    };
                    stack.Children.Add(ActionButton("RuntimeFlmManager",T("FLM 관리 열기","Open FLM manager"),
                        () =>
                        {
                            Navigate(ModelPage.Flm);
                            if (checkedFile != null && entry.Text?.Trim() == checkedFile)
                                _stageFlm?.Invoke(checkedFile);
                        },"ghost"));
                }
                void SyncSetup()
                {
                    if (_closed) return;
                    if (!edited && string.IsNullOrWhiteSpace(entry.Text) &&
                        (_main.RuntimeHint(kind) ?? (_main._probes.GetValueOrDefault(kind) is {State:RuntimeSetupState.ReviewRequired} review ? review.Path : null)) is {} hint)
                    {
                        syncing = true;
                        try
                        {
                            entry.Text = hint;
                            Inspect();
                            if (_main._probes[kind].State == RuntimeSetupState.ReviewRequired)
                            {
                                manage.IsEnabled = false;
                                status.Text = T("저장 이후 변경됨 · 경로를 다시 검토하세요.","Changed since saving · Review path again.");
                            }
                        }
                        finally { syncing = false; }
                    }
                    if (Blocked() && checkedFile != null) Inspect();
                    else Options();
                }
                _main.ProbeChanged += SyncSetup;
                _win.Closed += (_,_) => _main.ProbeChanged -= SyncSetup;
                panel.Children.Add(_ui.Card(stack));
                Inspect();
                SyncSetup();
            }
            return new ScrollViewer { Content = panel };
        }

        private void RefreshMemory()
        {
            _hardware = _main._readCapacity();
            ReadFreeSpace();
            _memory.Text = T("총 메모리","Total memory")+" "+Size(_hardware.TotalBytes)+"   ·   "+
                T("가용 RAM","Available RAM")+" "+Size(_hardware.AvailableBytes)+
                (_hardware.AvailableIsEstimate ? T(" (추정)"," (estimate)") : "");
            if (OperatingSystem.IsWindows() || _hardware.AvailableDedicatedGpuBytes.HasValue)
                _memory.Text += "\n" + T("가용 전용 VRAM","Free dedicated VRAM")+" "+
                    (_hardware.AvailableDedicatedGpuBytes.HasValue ? Size(_hardware.AvailableDedicatedGpuBytes) : T("미확인","Unknown"))+
                    "    ·    "+T("가용 합계","Combined")+" "+Size(_hardware.Combined)+T(" (공유 메모리 제외)"," (shared memory excluded)");
            FilterModels();
        }

        private bool TooLarge(HubModelFile file) =>
            file is { Format:ModelFormat.Gguf, CanDownload:true } && _hardware != null &&
            FitEstimator.Estimate(_hardware,file.SizeBytes).Fit == ModelFit.TooLarge;

        private string FitText(long? size)
        {
            _hardware ??= _main._readCapacity();
            return EstimateText(_ui,FitEstimator.Estimate(_hardware,size));
        }

        public static string EstimateText(FeatureUi ui, ModelFitEstimate estimate)
        {
            var label = estimate.Fit switch
            {
                ModelFit.Likely => ui.T("실행 가능 예상","Likely to fit"),
                ModelFit.Caution => ui.T("추정 주의 · 실제 사용량은 다를 수 있습니다.","Caution · actual usage may differ."),
                ModelFit.TooLarge => ui.T("메모리 부족 예상","Insufficient memory expected"),
                _ => ui.T("메모리 적합성 미확인","Memory fit unknown")
            };
            label = estimate.Placement switch
            {
                Placement.Gpu => ui.T("GPU 전체 적재 예상","Estimated full GPU fit")+" · "+label,
                Placement.Split => ui.T("CPU/GPU 분할 예상","Estimated CPU/GPU split")+" · "+label,
                Placement.Unified => ui.T("통합 메모리","Unified memory")+" · "+label,
                Placement.Cpu => ui.T("RAM 기준","RAM only")+" · "+label,
                _ => label
            };
            return label + "   ·   "+ui.T("필요량 추정","Estimated need")+" "+Size(estimate.RequiredBytes);
        }
    }
}
