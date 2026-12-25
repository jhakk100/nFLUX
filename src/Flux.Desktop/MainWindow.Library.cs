using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Flux.Core.Models;
using Flux.Core.Connections;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private sealed partial class ModelCenter
    {
        private TextBlock _libraryPath = null!, _libraryInfo = null!;
        private ListBox _items = null!;
        private TextBox _filter = null!;
        private ComboBox _librarySort = null!;
        private Button _libraryRefresh = null!, _libraryLoad = null!, _change = null!, _edit = null!;
        private LocalModel? SelectedLocal => MlxLibraryView ? null : _filtered.ElementAtOrDefault(_items.SelectedIndex);
        private LocalModel? _editing;
        private bool _libraryScanPending;

        private void ReadFreeSpace()
        {
            _free = null;
            try
            {
                var current = new DirectoryInfo(Catalog.ModelsDirectory);
                while (current != null && !current.Exists) current = current.Parent;
                if (current != null) _free = new DriveInfo(OperatingSystem.IsWindows() ?
                    current.Root.FullName : current.FullName).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        private Control Library()
        {
            var head = new StackPanel { Spacing = 10 };
            _importMlx = AsyncButton("LibraryMlxImport",T("기존 모델 가져오기","Import existing"),() => ImportMlx(),"primary");
            _removeMlx = AsyncButton("LibraryMlxRemove",T("참조 해제","Remove reference"),RemoveMlx);
            _rememberFolder = new CheckBox { Name="LibraryMlxRemember", Content=T("가져올 경로 기억","Remember import path") };
            head.Children.Add(Row("*,Auto,Auto",_ui.Text(T("보관함","Library"),22,bold:true),_rememberFolder,_importMlx));
            head.Children.Add(SavedFolders());
            _libraryPath = _ui.Text(Catalog.ModelsDirectory); _libraryPath.Name = "LibraryPath";
            _change = AsyncButton("LibraryChange",T("변경","Change"),ChangeDirectory);
            var open = AsyncButton("LibraryOpen",T("폴더 열기","Open folder"),OpenDirectory);
            head.Children.Add(_ui.Card(Row("*,Auto,Auto",_libraryPath,_change,open)));
            head.Children.Add(_ui.Note(T("보관함을 열면 GGUF 파일과 MLX 폴더를 자동 확인합니다. 새로고침도 가능합니다. 폴더를 변경해도 기존 파일은 이동하지 않습니다.",
                "Opening Library automatically scans GGUF files and MLX folders. Refresh is also available. Changing directories leaves existing files in place.")));
            _filter = _ui.Entry(watermark:T("이름 또는 양자화 필터","Filter by name or quantization"));
            _filter.Name = "LibraryFilter";
            _librarySort = Choice("LibrarySort",T("최근순","Recent"),T("작은 파일순","Smallest"),T("이름순","Name"));
            _libraryRefresh = AsyncButton("LibraryRefresh",T("새로고침","Refresh"),RefreshLibrary);
            _libraryFormat = Choice("LibraryFormat","GGUF","MLX");
            _libraryFormat.IsEnabled = Catalog is IMlxCatalog;
            _cancelValidation = ActionButton("LibraryCancel",T("취소","Cancel"),() => _operation?.Cancel());
            _validateMlx = AsyncButton("LibraryMlxValidate",T("로컬 검사","Validate locally"),ValidateBundle);
            head.Children.Add(Row("98,*,125,Auto,Auto",_libraryFormat,_filter,_librarySort,_libraryRefresh,_cancelValidation));
            _items = new ListBox { Name = "LibraryItems" };
            _libraryInfo = _ui.Note("");
            _libraryLoad = AsyncButton("LibraryLoad",T("로드 설정","Load model"),async () =>
            {
                var selected = MlxLibraryView ? SelectedBundle?.FullPath : SelectedLocal?.FullPath;
                if (selected == null || _operation != null || (MlxLibraryView &&
                    (!MlxSupported || SelectedBundle?.State != MlxBundleState.Complete))) return;
                if (_main.EngineCommands.Status() != null)
                {
                    Navigate(ModelPage.Instances);
                    Message(T("다른 모델을 로드하려면 현재 엔진을 먼저 정지하세요.","Stop the running engine before loading another model."));
                    return;
                }
                var kind = MlxLibraryView ? ManagedEngineKind.MlxLm : ManagedEngineKind.LlamaCpp;
                var source = MlxLibraryView ? SelectedBundle : null;
                MlxLaunch? link = null;
                if (source?.ReferenceId is Guid id)
                {
                    if (!CanReference || Catalog is not IMlxReferenceCatalog references) return;
                    link = new MlxLaunch(source,references,() => !_closed && _page == ModelPage.Library &&
                        MlxLibraryView && SelectedBundle?.ReferenceId == id && SelectedBundle.FullPath == selected &&
                        SelectedBundle.State == MlxBundleState.Complete, () =>
                        {
                            if (_closed || SelectedBundle?.ReferenceId != id) return;
                            _bundles = _bundles.Select(b => b.ReferenceId == id ? b with { State = MlxBundleState.Invalid } : b).ToArray();
                            FilterLibrary();
                            _items.SelectedIndex = Array.FindIndex(_shownBundles,b => b.ReferenceId == id);
                        });
                }
                await Manage(new ManagedEngineConfig(kind,_main._runtimePaths.GetValueOrDefault(kind) ?? "",selected),reference:link);
            },"primary");
            _edit = ActionButton("LibraryDefaults",T("기본 구성","Configure"),() =>
            {
                if (SelectedLocal is not { } selected) return;
                EditDefaults(selected);
                Navigate(ModelPage.Defaults);
                _optionsPanel.BringIntoView();
            });
            var footer = new StackPanel { Spacing = 8, Children = { _libraryInfo, Buttons(
                ActionButton("LibraryExplore",T("탐색","Explore"),() => Navigate(ModelPage.Explore),"ghost"),_edit,_removeMlx,_validateMlx,_libraryLoad) } };
            var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(22), RowSpacing = 12 };
            layout.Children.Add(head);
            Grid.SetRow(_items,1); layout.Children.Add(_items);
            Grid.SetRow(footer,2); layout.Children.Add(footer);
            _libraryFormat.SelectionChanged += (_,_) =>
            {
                _librarySort.ItemsSource = MlxLibraryView ?
                    new[] { T("폴더순","Folder"),T("작은 순","Smallest") } :
                    new[] { T("최근순","Recent"),T("작은 파일순","Smallest"),T("이름순","Name") };
                _librarySort.SelectedIndex = 0;
                _filter.Text = "";
                FilterLibrary();
            };
            _filter.TextChanged += (_,_) => FilterLibrary();
            _librarySort.SelectionChanged += (_,_) => FilterLibrary();
            _items.SelectionChanged += (_,_) => UpdateLibraryActions();
            FilterLibrary();
            layout.AttachedToVisualTree += async (_,_) =>
            {
                if (_closed) return;
                if (_operation != null) { _libraryScanPending = true; return; }
                _libraryScanPending = false;
                await RefreshLibrary();
            };
            layout.DetachedFromVisualTree += (_,_) => _libraryScanPending = false;
            return layout;
        }

        private void FilterLibrary()
        {
            if (_items == null) return;
            var query = _filter.Text?.Trim() ?? "";
            if (MlxLibraryView) { FilterBundles(query); return; }
            var source = _local.Where(x => x.FileName.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                (x.Quantization?.Contains(query,StringComparison.OrdinalIgnoreCase) ?? false));
            _filtered = (_librarySort.SelectedIndex switch
            {
                1 => source.OrderBy(x => x.SizeBytes),
                2 => source.OrderBy(x => x.FileName,StringComparer.OrdinalIgnoreCase),
                _ => source.OrderByDescending(x => x.LastModified)
            }).ToArray();
            _items.ItemsSource = _filtered.Select(x => x.FileName+"\nGGUF    ·    "+(x.Quantization ?? "—")+"    ·    "+Size(x.SizeBytes)).ToArray();
            _items.SelectedIndex = _filtered.Length > 0 ? 0 : -1;
            UpdateLibraryActions();
        }

        private void UpdateLibraryActions()
        {
            var selected = SelectedLocal;
            _libraryRefresh.IsEnabled = _change.IsEnabled = _operation == null;
            _cancelValidation.IsVisible = _operation != null;
            _items.IsEnabled = _librarySort.IsEnabled = _filter.IsEnabled = _operation == null;
            _libraryFormat.IsEnabled = _operation == null && Catalog is IMlxCatalog;
            _importMlx.IsVisible = MlxLibraryView && CanReference;
            _importMlx.IsEnabled = _operation == null && _importMlx.IsVisible;
            _rememberFolder.IsVisible = _importMlx.IsVisible;
            _rememberFolder.IsEnabled = _importMlx.IsEnabled;
            _previousFolders.IsVisible = _importMlx.IsVisible && _folders.ItemCount > 0;
            _previousFolders.IsEnabled = _operation == null;
            _removeMlx.IsVisible = MlxLibraryView && SelectedBundle?.ReferenceId != null && CanReference;
            _removeMlx.IsEnabled = _operation == null && _removeMlx.IsVisible;
            _validateMlx.IsVisible = MlxLibraryView;
            _edit.IsVisible = !MlxLibraryView;
            if (MlxLibraryView)
            {
                var bundle = SelectedBundle;
                _validateMlx.IsEnabled = _operation == null && bundle != null && bundle.State != MlxBundleState.Partial && (bundle.ReferenceId == null || CanReference);
                _libraryLoad.IsEnabled = _operation == null && bundle?.State == MlxBundleState.Complete && MlxSupported && (bundle.ReferenceId == null || CanReference);
                _libraryInfo.Text = bundle == null ? (_shownBundles.Length > 0
                    ? T("모델을 선택하세요.","Select a model.")
                    : CanReference ? T("기존 모델 가져오기에서 config.json이 있는 폴더를 선택하세요.","Use Import existing and select the folder containing config.json.")
                    : T("표시할 MLX 폴더 없음","No MLX folders shown.")) :
                    (bundle.ReferenceId == null ? "" : T("외부 · 읽기 전용 · 앱을 닫으면 참조가 해제됩니다.\n",
                        "External · Read-only · Reference expires on exit.\n")) + bundle.FullPath+"\n"+BundleState(bundle.State)+$" · {bundle.Files.Count} "+
                    T("개 파일 · 원본 해시 미검증","files · Source hashes unverified")+"\n"+MlxSupport;
                return;
            }
            _edit.IsEnabled = selected != null && _operation == null;
            _libraryLoad.IsEnabled = _edit.IsEnabled && _main.EngineCommands.List().Any(x =>
                x.Kind == ManagedEngineKind.LlamaCpp && x.PlatformSupported);
            _libraryInfo.Text = selected == null ? T("표시할 모델 없음 · 폴더를 확인하고 새로고침하세요.",
                "No models to show. Check the folder and refresh.") :
                selected.FullPath+"\n"+FitText(selected.SizeBytes) +
                (_edit.IsEnabled && !_libraryLoad.IsEnabled ? "\n"+T("이 기기에서 GGUF 실행 미지원","GGUF runtime unsupported here") : "");
        }

        private Task RefreshLibrary() => RunCatalog(ReadLibrary);

        private async Task ReadLibrary(CancellationToken ct)
        {
            Message(T("보관함 확인 중…","Reading library…"));
            var files = await Catalog.ListLocalAsync(ct);
            ct.ThrowIfCancellationRequested();
            _local = files;
            _bundles = [];
            if (Catalog is IMlxCatalog mlx)
            {
                try { _bundles = await mlx.ListLocalMlxAsync(ct); }
                catch { if (!_closed) FilterLibrary(); throw; }
                ct.ThrowIfCancellationRequested();
            }
            foreach (var (key,value) in _downloaded.ToArray())
                if (!files.Any(x => x.FullPath == value.FullPath)) _downloaded.Remove(key);
            _hardware = _main._readCapacity();
            FilterLibrary();
            if (_explore != null) RefreshMemory();
            Message(T("GGUF 파일 수","GGUF files") + $"  {files.Length}  ·  MLX  {_bundles.Length}");
            ReloadFolders();
        }

        private async Task OpenDirectory()
        {
            var path = Catalog.ModelsDirectory;
            if (!Directory.Exists(path))
            {
                if (!await _ui.ConfirmAsync(_win,T("보관함 폴더 만들기","Create library directory"),path,
                    T("만들고 열기","Create and open"))) return;
                Catalog.SetModelsDirectory(path,true);
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
                else Directory.CreateDirectory(path,UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (!await _win.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path)))
                Message(T("폴더를 열 수 없습니다.","Could not open the folder."));
        }

        private Task ChangeDirectory() => RunCatalog(async ct =>
        {
            var folders = await _win.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = T("모델 보관함 선택","Choose a model library") });
            if (folders.Count == 0) return;
            using var folder = folders[0];
            var path = folder.TryGetLocalPath() ?? throw new IOException();
            if (!await _ui.ConfirmAsync(_win,T("보관함 위치 변경","Change model library"),
                path+"\n\n"+T("이 위치를 기억합니다. 기존 파일은 이동하거나 삭제하지 않습니다.",
                    "Remember this folder. Existing files will not be moved or deleted."),T("변경","Change"))) return;
            ct.ThrowIfCancellationRequested();
            Catalog.SetModelsDirectory(path,true);
            _main._directoryUnavailable = false;
            _libraryPath.Text = Catalog.ModelsDirectory;
            _local = Array.Empty<LocalModel>();
            _details.Clear(); _downloaded.Clear(); _manifests.Clear(); _bundles = []; EditDefaults(null);
            FilterLibrary();
            if (_explore != null) RefreshMemory();
            var settings = ProfilePath("models-directory.txt");
            var temp = settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
                await File.WriteAllTextAsync(temp,Catalog.ModelsDirectory,ct);
                File.Move(temp,settings,true);
                Message(T("보관함 위치를 변경했습니다.","Model library location updated."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ReadLibrary(ct);
                Message(T("현재 앱에서만 변경되었습니다. 위치를 저장하지 못했습니다.",
                    "Folder changed for this run only. The preference could not be saved."));
                return;
            }
            await ReadLibrary(ct);
        });

        private StackPanel _optionsPanel = null!;
        private TextBlock _target = null!, _optionsMessage = null!;
        private ComboBox _context = null!, _effort = null!;
        private TextBox _tokens = null!, _ceiling = null!;
        private Button _saveOptions = null!, _reset = null!;
        public Control LoadDefaults()
        {
            _optionsPanel = new StackPanel { Spacing = 9 };
            _optionsPanel.Children.Add(_ui.Text(T("모델별 로드 설정","Per-model load settings"),16,bold:true));
            _target = _ui.Note("");
            _optionsPanel.Children.Add(_target);
            _context = Choice("LoadContext","4096","8192","16384");
            _effort = Choice("LoadEffort",T("기본값","Default"),"none","minimal","low","medium","high","xhigh","max");
            _tokens = _ui.Entry(watermark:"128–4096",maxLength:4);
            _ceiling = _ui.Entry(watermark:T("제한 없음","No limit"),maxLength:8);
            _optionsPanel.Children.Add(Row("*,*",_ui.Field(T("컨텍스트","Context"),_context),
                _ui.Field(T("추론 강도","Reasoning effort"),_effort)));
            _optionsPanel.Children.Add(Row("*,*",_ui.Field(T("최대 출력 토큰","Max output tokens"),_tokens),
                _ui.Field(T("GGUF 파일 한도 (MiB)","GGUF size limit (MiB)"),_ceiling)));
            _optionsMessage = _ui.Note("");
            _optionsPanel.Children.Add(_optionsMessage);
            _saveOptions = ActionButton("LoadOptionsSave",T("로드 설정 저장","Save load settings"),() => SaveOptions(false));
            _reset = ActionButton("LoadOptionsReset",T("초기화","Reset"),() => SaveOptions(true),"ghost");
            _optionsPanel.Children.Add(Buttons(ActionButton("LoadOptionsLibrary",T("보관함에서 선택","Choose in library"),
                () => Navigate(ModelPage.Library),"ghost"),_reset,_saveOptions));
            EditDefaults(null);
            return _ui.Card(_optionsPanel);
        }

        private void EditDefaults(LocalModel? selected)
        {
            _editing = selected;
            _target.Text = selected?.FileName ?? T("보관함에서 GGUF 모델을 선택하면 다음 로드 설정을 저장할 수 있습니다.",
                "Choose a GGUF model in Library to configure its next load.");
            var options = selected == null ? null : _main.ModelOptions.Get(ManagedEngineKind.LlamaCpp,selected.FullPath);
            _context.SelectedIndex = options?.ContextSize switch { 8192 => 1, 16384 => 2, _ => 0 };
            _effort.SelectedIndex = 0;
            if (options?.ReasoningEffort is string effort) _effort.SelectedItem = effort;
            _tokens.Text = options?.MaxTokens?.ToString() ?? "";
            _ceiling.Text = (options?.MaxModelBytes / 1048576)?.ToString() ?? "";
            _optionsMessage.Text = "";
            _context.IsEnabled = _effort.IsEnabled = _tokens.IsEnabled = _ceiling.IsEnabled =
                _saveOptions.IsEnabled = _reset.IsEnabled = selected != null;
        }

        private void SaveOptions(bool clear)
        {
            if (_editing == null) return;
            try
            {
                var options = clear ? null : new ManagedModelOptions(int.Parse((string)_context.SelectedItem!),
                    _effort.SelectedIndex == 0 ? null : (string?)_effort.SelectedItem,
                    string.IsNullOrWhiteSpace(_tokens.Text) ? null : int.Parse(_tokens.Text),
                    string.IsNullOrWhiteSpace(_ceiling.Text) ? null : checked(long.Parse(_ceiling.Text) * 1048576));
                _main.ModelOptions.Set(ManagedEngineKind.LlamaCpp,_editing.FullPath,options);
                EditDefaults(_editing);
                _optionsMessage.Text = T("다음 로드부터 적용됩니다.","Applies on next load.");
            }
            catch { _optionsMessage.Text = T("출력은 128~4096이며 컨텍스트보다 작아야 합니다. 파일 한도와 저장 권한도 확인하세요.",
                "Output must be 128–4096 and below context size. Check the size limit and write access."); }
        }
    }
}
