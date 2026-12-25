using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Flux.Core.Connections;
using Flux.Core.Models;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    internal MainWindow(IModelCatalog catalog, Func<HardwareCapacity> readCapacity, IManagedEngineCommands commands)
        : this(catalog,readCapacity) => _dialogCommands = commands;

    private sealed record MlxLaunch(LocalMlxBundle Bundle, IMlxReferenceCatalog Catalog, Func<bool> StillSelected, Action Invalidate);
    private readonly Func<Task<string?>>? _pickMlxFolder;
    internal MainWindow(IModelCatalog catalog, Func<HardwareCapacity> capacity, IManagedEngineCommands commands,
        Func<Task<string?>> picker) : this(catalog,capacity,commands) => _pickMlxFolder = picker;

    private static bool InternalMlxPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//",StringComparison.Ordinal) ||
            path.StartsWith(@"\",StringComparison.Ordinal) || path.Any(char.IsControl)) return false;
        var full = Path.GetFullPath(path);
        return !full.StartsWith("/Volumes/",StringComparison.OrdinalIgnoreCase) &&
               !full.StartsWith("/Network/",StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPythonBinary(string path)
    {
        try
        {
            return InternalMlxPath(path) &&
                System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),@"\Apython(3(\.[0-9]{1,2})?)?\z") &&
                File.Exists(path) && new FileInfo(path).LinkTarget == null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string EngineAddress(ManagedEngineInfo info, bool api = false) =>
        info.Port == 0 ? UiLocale.F("비공개 표준 입출력 · HTTP 없음","Private stdio · No HTTP") :
        api ? $"http://127.0.0.1:{info.Port}/v1" : $"127.0.0.1:{info.Port}";

    private sealed partial class ModelCenter
    {
        private readonly Dictionary<string,MlxManifest> _manifests = new(StringComparer.Ordinal);
        private LocalMlxBundle[] _bundles = [], _shownBundles = [];
        private TextBlock _manifestInfo = null!;
        private Control _variantField = null!;
        private Button _validateMlx = null!, _cancelValidation = null!;
        private ComboBox _libraryFormat = null!;
        private bool MlxLibraryView => _libraryFormat.SelectedIndex == 1;
        private LocalMlxBundle? SelectedBundle => _shownBundles.ElementAtOrDefault(_items.SelectedIndex);
        private bool MlxSupported => Catalog is IMlxCatalog && _main.EngineCommands.List()
            .Any(x => x.Kind == ManagedEngineKind.MlxLm && x.PlatformSupported);
        private string MlxSupport => MlxSupported
            ? T("MLX-LM · 텍스트 전용 · 실행 호환성 미검증","MLX-LM · Text only · Runtime compatibility unverified")
            : T("이 환경은 MLX 실행을 지원하지 않습니다. Apple Silicon Mac이 필요합니다.",
                "MLX execution unsupported here. Requires an Apple Silicon Mac.");
        private MlxManifest? Manifest => Format == ModelFormat.Mlx && Repository is { Gated:false } repo &&
            _manifests.TryGetValue(repo.RepoId,out var plan) && _details.GetValueOrDefault(repo.RepoId)?.Revision == plan.Revision
            ? plan : null;
        private bool MlxSpaceShort(MlxManifest plan) => _free is long free && plan.TotalBytes > free - (64L << 20);
        private bool CanDownloadMlx(MlxManifest plan) => !MlxSpaceShort(plan) &&
            !_bundles.Any(b => b.FullPath == Path.Combine(Catalog.ModelsDirectory,plan.DirectoryName));

        private string ReviewManifest(MlxManifest plan)
        {
            var destination = Path.Combine(Catalog.ModelsDirectory,plan.DirectoryName);
            var license = _details[plan.RepoId].License ?? T("미확인","Unknown");
            return $"{plan.RepoId} · {plan.ModelType}\nCommit · {plan.Revision}\n" +
                T("라이선스","License") + $" · {license}\n{destination}\n" +
                $"{plan.Files.Count} " + T("개 파일","files") + $" · {Size(plan.TotalBytes)} ({plan.TotalBytes:N0} B)\n" +
                T("추가 여유 공간 64 MiB 필요 · 취소하면 .part 폴더가 남을 수 있습니다.",
                    "Allow 64 MiB spare space. Cancellation may leave a .part folder.") + "\n\n" +
                string.Join("\n\n",plan.Files.Select(f => $"{f.Path} · {f.SizeBytes:N0} B\n" +
                    (f.Sha256 == null ? T("크기만 확인 · 해시 없음","Size only · No hash") : $"SHA-256 · {f.Sha256}")));
        }

        private void ShowMlx()
        {
            var plan = Manifest;
            _support.Text = MlxSupport;
            _fit.Text = plan == null ? Repository is { Gated:true } ?
                T("접근 제한 저장소는 로그인 없이 다운로드할 수 없습니다.","Gated repositories cannot be downloaded without login.") :
                T("파일 구성 미검증 · 저장소를 선택하거나 HF 파일 조회를 누르세요.","Unverified layout · choose a repository or Fetch HF files.") :
                $"{Size(plan.TotalBytes)} · {plan.ModelType}\n" +
                (MlxSpaceShort(plan) ? T("저장 공간 부족","Insufficient disk space") :
                 !CanDownloadMlx(plan) ? T("보관함에 같은 폴더가 있습니다.","Folder already in library.") :
                 T("다운로드 가능 · 실행 메모리 미확인","Available to download · runtime memory unknown"));
            _manifestInfo.Text = plan == null ? "" : ReviewManifest(plan);
            UpdateButtons();
        }

        private async Task DownloadMlx(CancellationToken ct)
        {
            if (Catalog is not IMlxCatalog mlx || Manifest is not {} plan || !CanDownloadMlx(plan)) return;
            var folder = Catalog.ModelsDirectory;
            if (!await _ui.ConfirmAsync(_win,T("MLX 전체 파일 다운로드","Download MLX bundle"),
                    ReviewManifest(plan),T("다운로드","Download"))) return;
            ct.ThrowIfCancellationRequested();
            ReadFreeSpace();
            if (folder != Catalog.ModelsDirectory || !ReferenceEquals(Manifest,plan) || !CanDownloadMlx(plan))
                throw new IOException();
            var bundle = await mlx.DownloadMlxAsync(plan,true,BeginTransfer(ct),ct);
            // A returned Complete bundle means the atomic directory move succeeded.
            // Late cancellation cannot undo the commit; publish the result just as GGUF does.
            _progress.IsVisible = false;
            if (bundle.State != MlxBundleState.Complete) throw new InvalidDataException();
            _bundles = _bundles.Where(x => x.FullPath != bundle.FullPath).Append(bundle).ToArray();
            FilterLibrary();
            ReadFreeSpace();
            ShowFile();
            ReportCatalog(T("다운로드 완료 · SHA-256 확인","Download complete · SHA-256 verified") +
                $" {bundle.Files.Count(x => x.Sha256 != null)}/{bundle.Files.Count} · " +
                T("실행 미검증","Execution unverified"));
        }

        private Button _importMlx = null!, _removeMlx = null!;
        private bool CanReference => OperatingSystem.IsMacOS() && MlxSupported && Catalog is IMlxReferenceCatalog;

        private async Task<string?> PickFolder()
        {
            if (_main._pickMlxFolder != null) return await _main._pickMlxFolder();
            var result = await _win.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = T("config.json이 있는 MLX 모델 폴더 선택","Choose the MLX folder containing config.json"),
                AllowMultiple = false
            });
            if (result.Count == 0) return null;
            using var folder = result[0];
            return folder.TryGetLocalPath() ?? throw new IOException();
        }

        private CheckBox _rememberFolder = null!;
        private ComboBox _folders = null!;
        private Control _previousFolders = null!;

        private Control SavedFolders()
        {
            _folders = Choice("LibraryMlxFolders");
            var connect = AsyncButton("LibraryMlxReconnect",T("다시 확인하고 연결","Review and reconnect"),
                () => _folders.SelectedItem is string path ? ImportMlx(path) : Task.CompletedTask);
            var forget = AsyncButton("LibraryMlxForget",T("경로 해제","Forget path"),async () =>
            {
                if (_folders.SelectedItem is not string path || _operation != null ||
                    !await _ui.ConfirmAsync(_win,T("저장 경로 해제","Forget saved path"),path+"\n"+
                        T("저장된 경로만 삭제합니다. 모델 파일은 유지됩니다.","Remove the saved hint only. Keep all model files."),
                        T("해제","Forget")) || _closed || (_folders.SelectedItem as string) != path) return;
                try { _main.SetupService.ForgetMlxFolder(path,true); ReloadFolders(); }
                catch { Message(T("경로를 해제할 수 없습니다.","Could not forget this path.")); }
            },"ghost");
            return _previousFolders = Row("*,Auto,Auto",_folders,connect,forget);
        }

        private void ReloadFolders()
        {
            if (!CanReference) return;
            try
            {
                // Settings contain hints only. Never stat or open an external folder here.
                var hints = _main.SetupService.SavedMlxFolders();
                _folders.ItemsSource = hints.Where(path => !_bundles.Any(b => b.ReferenceId != null && b.FullPath == path)).ToArray();
                _folders.SelectedIndex = _folders.ItemCount == 0 ? -1 : 0;
                _previousFolders.IsVisible = MlxLibraryView && _folders.ItemCount > 0;
            }
            catch { _folders.ItemsSource = null; _previousFolders.IsVisible = false; Message(T("저장 경로를 읽을 수 없습니다.","Cannot read saved paths.")); }
        }

        private Task ImportMlx(string? hint = null) => RunCatalog(async ct =>
        {
            if (!MlxLibraryView || !CanReference || Catalog is not IMlxReferenceCatalog refs ||
                Catalog is not IMlxCatalog mlx) return;
            var remember = hint == null && _rememberFolder.IsChecked == true;
            var folder = hint ?? await PickFolder();
            if (string.IsNullOrWhiteSpace(folder) || _closed || _page != ModelPage.Library) return;
            if (!InternalMlxPath(folder)) throw new ArgumentException();
            if (!await _ui.ConfirmAsync(_win,T("기존 MLX 모델 가져오기","Import existing MLX model"),
                folder+"\n\n"+T("변경 감지를 위해 폴더의 모델 파일 전체를 로컬에서 읽어 해시를 계산합니다. 복사하거나 다운로드하지 않습니다. 이 앱 세션에서만 읽기 전용으로 연결합니다.",
                    "Read all model files locally and hash them to detect changes. No copy or download. This read-only reference lasts until you quit.") +
                (remember ? "\n"+T("다음에 다시 확인할 수 있도록 폴더 경로만 저장합니다.",
                    "Save only the folder path for future review.") : ""),
                T("읽고 연결","Read and link"))) return;
            ct.ThrowIfCancellationRequested();
            Message(T("파일 검사 중 · 전체 크기에 따라 시간이 걸립니다.","Checking files · Large models may take time."));
            try
            {
                var imported = await refs.ImportLocalMlxAsync(folder,true,ct);
                if (imported.ReferenceId is not Guid id) throw new InvalidDataException();
                _bundles = await mlx.ListLocalMlxAsync(ct);
                ct.ThrowIfCancellationRequested();
                _filter.Text = "";
                FilterLibrary();
                _items.SelectedIndex = Array.FindIndex(_shownBundles,b => b.ReferenceId == id);
                if (SelectedBundle?.State != MlxBundleState.Complete) throw new InvalidDataException();
                _items.ScrollIntoView(_items.SelectedIndex);
                if (remember)
                {
                    _rememberFolder.IsChecked = false;
                    try { _main.SetupService.RememberMlxFolder(imported.FullPath,true); }
                    catch { Message(T("연결됨 · 경로는 저장하지 못했습니다.","Linked · Could not save the path.")); return; }
                }
                ReloadFolders();
                Message(T("읽기 전용으로 연결했습니다. 실행하려면 로드를 선택하세요.","Linked read-only. Choose Load to continue."));
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                Message(T("연결할 수 없습니다. config.json과 모든 가중치가 있는 로컬 MLX 폴더를 선택하세요.",
                    "Cannot link. Choose a local MLX folder with config.json and all weight files."));
            }
        });

        private Task RemoveMlx() => RunCatalog(async ct =>
        {
            if (!MlxLibraryView || !CanReference || Catalog is not IMlxReferenceCatalog refs ||
                Catalog is not IMlxCatalog mlx || SelectedBundle is not { ReferenceId: Guid id } item) return;
            if (!await _ui.ConfirmAsync(_win,T("참조 해제","Remove reference"),item.FullPath+"\n\n"+
                T("참조와 저장한 경로를 해제합니다. 원본과 실행 중인 모델은 유지됩니다.",
                    "Remove the reference and saved path. Keep files and running models."),
                T("참조 해제","Remove reference"))) return;
            ct.ThrowIfCancellationRequested();
            if (SelectedBundle?.ReferenceId != id) return;
            bool removed = refs.RemoveLocalMlxReference(id,true);
            bool forgotten = true;
            try { _main.SetupService.ForgetMlxFolder(item.FullPath,true); }
            catch { forgotten = false; }
            _bundles = _bundles.Where(b => b.ReferenceId != id).ToArray();
            FilterLibrary();
            _items.SelectedIndex = -1;
            _bundles = await mlx.ListLocalMlxAsync(ct);
            FilterLibrary();
            _items.SelectedIndex = -1;
            ReloadFolders();
            if (!forgotten) { Message(T("참조 해제됨 · 저장 경로를 다시 확인하세요.","Unlinked · Check the saved path.")); return; }
            Message(removed ? T("참조를 해제했습니다. 원본은 그대로입니다.","Reference removed. Files unchanged.") :
                T("이미 해제된 참조입니다.","Reference already removed."));
        });

        private string BundleState(MlxBundleState state) => state switch
        {
            MlxBundleState.Complete => T("구성 완료","Complete"),
            MlxBundleState.Partial => T("미완료","Partial"),
            _ => T("유효하지 않음","Invalid")
        };

        private void FilterBundles(string query)
        {
            var source = _bundles.Where(b => Path.GetFileName(b.FullPath).Contains(query,StringComparison.OrdinalIgnoreCase)
                || (b.ModelType?.Contains(query,StringComparison.OrdinalIgnoreCase) ?? false));
            _shownBundles = (_librarySort.SelectedIndex == 1 ? source.OrderBy(b => b.SizeBytes) :
                source.OrderBy(b => b.FullPath,StringComparer.OrdinalIgnoreCase)).ToArray();
            _items.ItemsSource = _shownBundles.Select(b => Path.GetFileName(b.FullPath) +
                (b.ReferenceId != null ? T(" · 외부 · 읽기 전용"," · External · Read-only") : T(" · 관리됨"," · Managed")) +
                $"\nMLX · {BundleState(b.State)} · {b.ModelType ?? "—"} · {Size(b.SizeBytes)}").ToArray();
            _items.SelectedIndex = _shownBundles.Length == 0 ? -1 : 0;
            UpdateLibraryActions();
        }

        private Task ValidateBundle() => RunCatalog(async ct =>
        {
            if (Catalog is not IMlxCatalog mlx || SelectedBundle is not {} selected ||
                selected.State == MlxBundleState.Partial) return;
            if (!await _ui.ConfirmAsync(_win,T("로컬 폴더 검사","Review local folder"),
                selected.FullPath+"\n"+(selected.ReferenceId != null ?
                    T("모든 파일을 읽고 등록 시 해시와 비교합니다. 실행하지 않습니다.","Read all files and compare with the original hashes. No launch.") :
                    T("파일 구조와 크기를 검사합니다. 모델은 실행하지 않습니다.","Check layout and sizes without running the model.")),T("검사","Validate"))) return;
            ct.ThrowIfCancellationRequested();
            Message(T("검사 중…","Validating…"));
            LocalMlxBundle result;
            try
            {
                if (selected.ReferenceId is Guid id)
                {
                    if (Catalog is not IMlxReferenceCatalog refs || !CanReference) return;
                    result = await refs.ResolveLocalMlxAsync(id,true,ct);
                    if (result.ReferenceId != id || result.FullPath != selected.FullPath) throw new InvalidDataException();
                }
                else result = await mlx.ValidateLocalMlxAsync(selected.FullPath,true,ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = selected with { State=MlxBundleState.Invalid, Files=Array.Empty<MlxBundleFile>(), ModelType=null };
            }
            ct.ThrowIfCancellationRequested();
            _bundles = _bundles.Select(x => x.FullPath == selected.FullPath ? result : x).ToArray();
            FilterLibrary();
            _items.SelectedIndex = Array.IndexOf(_shownBundles,result);
            Message(BundleState(result.State) + " · " + (result.ReferenceId != null && result.State == MlxBundleState.Complete
                ? T("등록 시 해시 일치 · 실행 미검증","Hashes match registration · Execution unverified")
                : T("원본 해시 및 실행 미검증","Source hashes and execution unverified")));
        });
    }
}
