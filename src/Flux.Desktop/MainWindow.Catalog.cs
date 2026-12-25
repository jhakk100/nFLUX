using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Flux.Core.Connections;
using Flux.Core.Models;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private bool _directoryUnavailable;
    private IModelCatalog Catalog
    {
        get
        {
            if (_catalog != null) return _catalog;
            var catalog = new ModelCatalog();
            var settings = ProfilePath("models-directory.txt");
            if (File.Exists(settings))
            {
                try
                {
                    if (new FileInfo(settings).Length > 32768) throw new InvalidDataException();
                    catalog.SetModelsDirectory(File.ReadAllText(settings), userApproved:true);
                }
                catch { _directoryUnavailable = true; }
            }
            return _catalog = catalog;
        }
    }

    private sealed partial class ModelCenter
    {
        private CancellationTokenSource? _operation;
        private bool _exploreReadActive, _filteringResults;
        private IModelCatalog Catalog => _main.Catalog;
        private readonly Dictionary<string,HubModelDetails> _details = new(StringComparer.Ordinal);
        private readonly Dictionary<string,LocalModel> _downloaded = new(StringComparer.Ordinal);
        private HubModel[] _models = Array.Empty<HubModel>(), _visible = Array.Empty<HubModel>();
        private HubModelFile[] _variants = Array.Empty<HubModelFile>();
        private LocalModel[] _local = Array.Empty<LocalModel>(), _filtered = Array.Empty<LocalModel>();
        private readonly CheckBox _fitOnly = new() { Name = "ModelFitOnly", IsChecked = true };
        private readonly ListBox _results = new() { Name = "ModelResults", MinHeight = 190 };
        private readonly ComboBox _files = new() { Name = "ModelFiles", HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly ProgressBar _progress = new() { Name = "ModelProgress", Height = 5, Maximum = 1, IsVisible = false };
        private TextBlock _status = null!, _memory = null!, _fit = null!, _support = null!, _description = null!, _location = null!;
        private Button _refreshMemory = null!, _download = null!, _detailsButton = null!, _search = null!, _cancel = null!, _more = null!;
        private TextBox _query = null!;
        private ComboBox _format = null!, _sort = null!;
        private HardwareCapacity? _hardware;
        private int _resultLimit;
        private string _resultQuery = "";
        private ModelFormat _resultFormat;
        private ModelSort _resultSort;
        private ModelFormat Format => _format.SelectedIndex == 1 ? ModelFormat.Mlx : ModelFormat.Gguf;
        private bool OnlyFit => _fitOnly.IsChecked == true;
        private HubModel? Repository => _visible.ElementAtOrDefault(_results.SelectedIndex);
        private HubModelFile? Variant => _variants.ElementAtOrDefault(_files.SelectedIndex);
        private static string Count(long value) => value < 0 ? "—" : value.ToString("N0");

        private Control Explore()
        {
            _query = _ui.Entry(watermark:T("모델 이름 또는 저장소 ID","Model name or repository ID"),maxLength:193);
            _query.Name = "ModelQuery";
            _format = Choice("ModelFormatFilter","GGUF","MLX");
            _sort = Choice("ModelSortFilter",T("인기순","Downloads"),T("좋아요순","Likes"),T("최신순","Recent"));
            _search = AsyncButton("ModelSearch",T("HF 검색","Search HF"),Search,"primary");
            _more = AsyncButton("ModelSearchMore",T("더 보기","More results"),
                () => Search(Math.Min(100,_resultLimit + 30),true),"ghost");
            _query.KeyDown += async (_,e) =>
            {
                if (e.Key != Avalonia.Input.Key.Enter || !_search.IsEnabled) return;
                e.Handled = true;
                await Search();
            };
            _fitOnly.Content = T("메모리 부족 예상 숨김","Hide estimated oversize");
            _memory = _ui.Text("",12,"#B3CDFF"); _memory.Name = "ModelMemory";
            _refreshMemory = ActionButton("ModelRefreshMemory",T("새로고침","Refresh"),RefreshMemory,"ghost");
            var header = new StackPanel { Spacing = 8 };
            header.Children.Add(Row("*,Auto",_ui.Text(T("탐색","Explore"),22,bold:true),_ui.Note("Hugging Face")));
            header.Children.Add(Row("*,Auto",_memory,_refreshMemory));
            header.Children.Add(Row("*,96,130,Auto",_query,_format,_sort,_search));
            var searchDisclosure = _ui.Note(T(
                "검색/Enter로 Hugging Face에 검색어와 형식·정렬을 전송합니다. 빈 검색은 여러 알려진 계열의 추천을 조회합니다(최대 7개 검색 요청). 이름이나 저장소를 입력하면 추천 목록 제한 없이 검색합니다. 저장된 키·대화는 보내지 않습니다. 검색창에 비밀을 입력하지 마세요. 첫 결과와 이후 선택한 저장소의 공개 파일 정보도 조회합니다. GGUF 메모리 필터는 최대 12개를 확인합니다.",
                "Search/Enter sends the term, format and sort to Hugging Face; an empty query requests recommendations from several known families (up to 7 search requests). A typed model/repository query is unrestricted by recommendation policy. No stored keys or conversations; do not paste secrets into search. Also fetches public file metadata for the first and subsequently selected repository. The GGUF memory filter checks up to 12 repositories."));
            searchDisclosure.Name = "ModelSearchDisclosure";
            header.Children.Add(searchDisclosure);
            header.Children.Add(Row("Auto,*,Auto",_fitOnly,_ui.Note(T("메모리 부족 예상만 숨깁니다. 미확인 모델도 표시됩니다. 해제하면 전체를 볼 수 있습니다.",
                "Hides only estimates over capacity. Unknown candidates remain visible; clear to see all.")),_more));
            var detail = new StackPanel { Spacing = 10 };
            _description = _ui.Text(""); _description.MaxLines = 6;
            _detailsButton = AsyncButton("ModelDetails",T("HF 파일 조회","Fetch HF files"),Details);
            var detailsDisclosure = _ui.Note(T("선택한 저장소의 공개 파일 정보만 Hugging Face에서 조회합니다. MLX는 고정 커밋의 구성 정보도 조회합니다.",
                "Fetches only the selected repository's public file metadata from Hugging Face; MLX also fetches the manifest at the pinned commit."));
            detailsDisclosure.Name = "ModelDetailsDisclosure";
            _support = _ui.Note(""); _support.Name = "ModelSupport";
            _fit = _ui.Text("",12,"#B3CDFF"); _fit.Name = "ModelFit";
            _location = _ui.Note("");
            _download = AsyncButton("ModelDownload",T("다운로드","Download"),Download,"primary");
            detail.Children.Add(_description);
            detail.Children.Add(detailsDisclosure);
            detail.Children.Add(_detailsButton);
            _variantField = _ui.Field(T("파일 · 양자화","File · quantization"),_files);
            detail.Children.Add(_variantField);
            _manifestInfo = _ui.Note("");
            _manifestInfo.Name = "MlxManifest";
            detail.Children.Add(_fit); detail.Children.Add(_support);
            detail.Children.Add(_location);
            detail.Children.Add(ActionButton("ModelDestination",T("보관함","Library"),() => Navigate(ModelPage.Library),"ghost"));
            detail.Children.Add(_manifestInfo);
            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(22) };
            grid.Children.Add(header);
            var split = Row("4*,5*",_results,_ui.Card(new ScrollViewer { Content = detail }));
            Grid.SetRow(split,1); grid.Children.Add(split);
            _status = _ui.Note(T("검색 버튼 또는 Enter를 누르면 바로 조회합니다. 아직 네트워크 요청 없음.",
                "Press Search or Enter to fetch results. No network request yet."));
            _status.Name = "ModelStatus";
            _cancel = ActionButton("ModelCancel",T("취소","Cancel"),() => _operation?.Cancel());
            var bottom = new StackPanel { Spacing = 5, Children = { _progress,Row("*,Auto,Auto",_status,_cancel,_download) } };
            Grid.SetRow(bottom,2); grid.Children.Add(bottom);
            _results.SelectionChanged += async (_,_) =>
            {
                if (_filteringResults) return;
                ShowRepository();
                // An explicit repository selection is a metadata request as disclosed
                // above the list. Do not turn a filter/sort change into network traffic.
                if (_operation == null && Repository is { Gated:false } selected && !MetadataReady(selected))
                    await Details();
            };
            _files.SelectionChanged += (_,_) => ShowFile();
            _fitOnly.PropertyChanged += (_,e) => { if (e.Property == ToggleButton.IsCheckedProperty) FilterModels(); };
            _format.SelectionChanged += (_,_) => { _models = Array.Empty<HubModel>(); _details.Clear(); _manifests.Clear(); FilterModels(); };
            _sort.SelectionChanged += (_,_) => FilterModels();
            _query.TextChanged += (_,_) => UpdateButtons();
            grid.DetachedFromVisualTree += (_,_) => { if (_exploreReadActive) _operation?.Cancel(); };
            RefreshMemory();
            return grid;
        }

        private void UpdateButtons()
        {
            var idle = _operation == null;
            if (_search != null)
            {
                _query.IsEnabled = _search.IsEnabled = _format.IsEnabled = _sort.IsEnabled = _fitOnly.IsEnabled = idle;
                _results.IsEnabled = _files.IsEnabled = _refreshMemory.IsEnabled = idle;
                _cancel.IsEnabled = !idle;
                _more.IsVisible = _resultLimit is > 0 and < 100 && _models.Length >= _resultLimit;
                _more.IsEnabled = idle && _more.IsVisible && _resultQuery == (_query.Text?.Trim() ?? "") &&
                    _resultFormat == Format && _resultSort == (ModelSort)_sort.SelectedIndex;
                _detailsButton.IsEnabled = idle && Repository != null &&
                    !Repository.Gated && (Format != ModelFormat.Mlx || Catalog is IMlxCatalog);
                _download.IsEnabled = idle && (Format == ModelFormat.Mlx ? Manifest is {} plan && CanDownloadMlx(plan) : Variant is { CanDownload:true, Format:ModelFormat.Gguf } v &&
                    !_downloaded.ContainsKey(v.RepoId+"/"+v.Path) && !SpaceShort(v));
            }
            if (_libraryRefresh != null) UpdateLibraryActions();
        }

        private async Task RunCatalog(Func<CancellationToken,Task> run)
        {
            if (_operation != null || _closed) return;
            using var source = new CancellationTokenSource();
            _operation = source;
            UpdateButtons();
            try { await run(source.Token); }
            catch (OperationCanceledException)
            {
                ReportCatalog(source.IsCancellationRequested && _progress.IsVisible
                    ? T("다운로드를 취소했습니다. 보관함 폴더에 .part 파일이 남을 수 있습니다.",
                        "Download canceled. A .part file may remain in the library folder.")
                    : source.IsCancellationRequested ? T("취소했습니다.","Canceled.") : T("요청 시간이 초과되었습니다.","Request timed out."));
            }
            catch (Exception ex)
            {
                ReportCatalog(ex switch
                {
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                        T("Hugging Face 파일 접근 제한(401/403). 공개 저장소 또는 접근 가능한 파일을 선택하세요.",
                          "Hugging Face file access denied (401/403). Choose a public repository or accessible file."),
                    HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                        T("고정 파일을 찾지 못했습니다(404). 저장소 파일을 다시 조회하세요.",
                          "Pinned file not found (404). Refresh the repository files."),
                    HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
                        T("Hugging Face 요청 한도(429). 잠시 뒤 다시 시도하세요.",
                          "Hugging Face rate limit (429). Retry later."),
                    HttpRequestException => T("Hugging Face 요청 실패. 네트워크와 저장소 공개 여부를 확인하세요.",
                        "Hugging Face request failed. Check connectivity and repository access."),
                    InvalidDataException => _exploreReadActive ?
                        T("지원하지 않는 공개 파일 구성 또는 응답 검증 실패입니다. 다른 저장소를 선택하거나 파일을 다시 조회하세요.",
                            "Unsupported public file layout or unverified response. Choose another repository or refresh its files.") :
                        T("파일 크기·체크섬·형식 검증 실패입니다. 보관함에는 최종 파일을 추가하지 않았습니다.",
                            "File size, hash or format verification failed. No final file was added to the library."),
                    TimeoutException => T("요청 시간이 초과됐습니다. 연결 상태를 확인하고 다시 시도하세요.","Request timed out. Check connectivity and retry."),
                    UnauthorizedAccessException => T("폴더 접근 권한을 확인하세요.","Check folder permissions."),
                    IOException => T("저장 공간, 중복 파일 및 폴더 접근 권한을 확인하세요.","Check free space, duplicate files and folder access."),
                    ArgumentException => T("검색어 또는 폴더 경로를 확인하세요.","Check your query or directory."),
                    _ => T("작업 실패. 파일 정보와 저장 위치를 다시 확인하세요.","Operation failed. Recheck file details and destination.")
                });
            }
            finally
            {
                _operation = null;
                _progress.IsVisible = false;
                if (!_closed)
                {
                    UpdateButtons();
                    if (_libraryScanPending && _page == ModelPage.Library)
                    {
                        _libraryScanPending = false;
                        await RefreshLibrary();
                    }
                }
            }
        }

        private void ReportCatalog(string text)
        {
            if (_status != null) _status.Text = text;
            if (_page != ModelPage.Explore) Message(text);
        }

        // Search and file lookup are read-only public metadata requests. The inline
        // disclosure plus this explicit click/Enter is the user's consent; no second dialog.
        private async Task ExploreRead(Func<CancellationToken,Task> read)
        {
            if (_operation != null || _closed) return;
            _exploreReadActive = true;
            try { await RunCatalog(read); }
            finally { _exploreReadActive = false; }
        }

        private Task Search() => Search(30,false);

        private Task Search(int limit, bool more) => ExploreRead(async ct =>
        {
            var query = _query.Text?.Trim() ?? "";
            var sort = (ModelSort)_sort.SelectedIndex;
            var format = Format;
            bool inspect = OnlyFit && format == ModelFormat.Gguf;
            ct.ThrowIfCancellationRequested();
            var priorDetails = more ? new Dictionary<string,HubModelDetails>(_details,StringComparer.Ordinal) :
                new Dictionary<string,HubModelDetails>(StringComparer.Ordinal);
            var priorManifests = more ? new Dictionary<string,MlxManifest>(_manifests,StringComparer.Ordinal) :
                new Dictionary<string,MlxManifest>(StringComparer.Ordinal);
            _resultLimit = 0;
            _details.Clear(); _manifests.Clear();
            _models = Array.Empty<HubModel>();
            FilterModels();
            _status.Text = T("검색 중…","Searching…");
            var models = await Catalog.SearchAsync(query,format,sort,limit,ct);
            ct.ThrowIfCancellationRequested();
            // Stage the new result and optional metadata until the operation completes.
            // A canceled/failed request cannot expose stale or partially refreshed results.
            var freshDetails = new Dictionary<string,HubModelDetails>(StringComparer.Ordinal);
            foreach (var model in models)
                if (priorDetails.TryGetValue(model.RepoId,out var cached)) freshDetails[model.RepoId] = cached;
            if (inspect)
            {
                int count = 0;
                async Task Inspect(HubModel item)
                {
                    if (item.Gated) return;
                    try { freshDetails[item.RepoId] = await Catalog.GetDetailsAsync(item.RepoId,ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { /* Leave unknown sizes visible. */ }
                    _status.Text = T("파일 확인 중","Checking files") + $"  {++count}/{models.Length}";
                }
                foreach (var batch in models.Where(m => !m.Gated && !freshDetails.ContainsKey(m.RepoId)).Take(12).ToArray().Chunk(2))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.WhenAll(batch.Select(Inspect));
                }
            }
            ct.ThrowIfCancellationRequested();
            _models = models;
            _resultLimit = limit; _resultQuery = query; _resultFormat = format; _resultSort = sort;
            foreach (var entry in freshDetails) _details[entry.Key] = entry.Value;
            foreach (var model in models)
                if (priorManifests.TryGetValue(model.RepoId,out var cached) &&
                    _details.GetValueOrDefault(model.RepoId)?.Revision == cached.Revision)
                    _manifests[model.RepoId] = cached;
            RefreshMemory();
            var summary = models.Length == 0 ? T("일치하는 모델이 없습니다.","No matching models.") :
                _visible.Length == 0 ? T("메모리 필터가 모든 결과를 숨겼습니다. 필터를 해제하면 다운로드 후보를 볼 수 있습니다.",
                    "The memory filter hid every result. Clear it to see download candidates.") :
                $"{_visible.Length} / {models.Length}  " + T("저장소 표시 · 크기 미확인 포함","repositories shown · unknown sizes included");
            _status.Text = summary;
            // The Search disclosure includes the first selection's file lookup.
            // Present a ready-to-download file or bundle without a second button.
            if (Repository is { Gated:false } selected && !MetadataReady(selected) && !inspect)
            {
                try { await FetchDetails(selected,ct); _status.Text = summary + " · " + _status.Text; }
                catch (InvalidDataException)
                {
                    _status.Text = summary+" · "+T("첫 결과의 공개 파일 구성은 지원되지 않거나 검증할 수 없습니다. 다른 저장소를 선택하세요.",
                        "The first result has an unsupported or unverified public file layout. Choose another repository.");
                }
            }
        });

        private bool MetadataReady(HubModel repo) =>
            _details.ContainsKey(repo.RepoId) && (Format != ModelFormat.Mlx || _manifests.ContainsKey(repo.RepoId));

        private Task Details() => ExploreRead(async ct =>
        {
            if (Repository is { Gated:false } repo) await FetchDetails(repo,ct);
        });

        private async Task FetchDetails(HubModel repo, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _status.Text = T("파일 정보 확인 중…","Checking files…");
            // Revoke the displayed previous plan before fetching new metadata.
            _details.Remove(repo.RepoId);
            _manifests.Remove(repo.RepoId);
            ShowRepository();
            var details = await Catalog.GetDetailsAsync(repo.RepoId,ct);
            ct.ThrowIfCancellationRequested();
            if (Format == ModelFormat.Mlx)
            {
                if (Catalog is not IMlxCatalog mlx || repo.Gated || details.Model.Gated || details.Model.RepoId != repo.RepoId)
                    throw new InvalidDataException();
                var plan = await mlx.GetMlxManifestAsync(details.Model.RepoId,details.Revision,ct);
                ct.ThrowIfCancellationRequested();
                if (plan.RepoId != repo.RepoId || plan.Revision != details.Revision || plan.TotalBytes <= 0 ||
                    plan.Files.Count == 0 || plan.Files.Any(f => f.SizeBytes <= 0) ||
                    plan.Files.Sum(f => f.SizeBytes) != plan.TotalBytes) throw new InvalidDataException();
                _manifests[repo.RepoId] = plan;
                ReadFreeSpace();
            }
            _details[repo.RepoId] = details;
            FilterModels();
            _status.Text = T("파일 수","Files") + $"  {Manifest?.Files.Count ?? details.Files.Length}";
        }

        private void FilterModels()
        {
            var id = Repository?.RepoId;
            bool Visible(HubModel m)
            {
                if (!OnlyFit || !_details.TryGetValue(m.RepoId,out var info)) return true;
                var files = info.Files.Where(x => x.Format == Format).ToArray();
                return files.Length == 0 || files.Any(x => !TooLarge(x));
            }
            var source = _models.Where(Visible);
            _visible = (_sort.SelectedIndex switch
            {
                1 => source.OrderByDescending(m => m.Likes),
                2 => source.OrderByDescending(m => m.LastModified),
                _ => source.OrderByDescending(m => m.Downloads)
            }).ToArray();
            _filteringResults = true;
            try
            {
                _results.ItemsSource = _visible.Select(m => m.RepoId+"\n↓ "+ Count(m.Downloads)+"    ♡ "+Count(m.Likes)+
                    (_details.ContainsKey(m.RepoId) ? "" : T("   · 메모리 미확인","   · Memory unchecked"))).ToArray();
                _results.SelectedIndex = _visible.Length == 0 ? -1 : Math.Max(0,Array.FindIndex(_visible,m => m.RepoId == id));
                ShowRepository();
            }
            finally { _filteringResults = false; }
        }

        private void ShowRepository()
        {
            var repo = Repository;
            var prior = Variant;
            var info = repo == null ? null : _details.GetValueOrDefault(repo.RepoId);
            _description.Text = repo == null ? T("모델을 검색한 후 저장소를 선택하세요.","Search for a model, then select a repository.") :
                repo.RepoId + "\n" + string.Join(" · ",repo.Tags.Take(5)) +
                (repo.Gated ? "\n"+T("접근 제한","Gated") : "") + (info?.License == null ? "" : "\n"+info.License);
            _variants = info?.Files.Where(f => f.Format == Format && (!OnlyFit || !TooLarge(f))).ToArray() ?? Array.Empty<HubModelFile>();
            _files.ItemsSource = _variants.Select(f => (f.Quantization ?? f.Path) + (f.QuantizationFromName ? "*" : "") + "   ·   " + Size(f.SizeBytes) +
                (!f.CanDownload ? T(" · 지원 안 함"," · Unsupported") : "")).ToArray();
            _files.SelectedIndex = _variants.Length == 0 ? -1 : Math.Max(0,Array.FindIndex(_variants,x => x == prior));
            ShowFile();
        }

        private long? _free;
        private bool SpaceShort(HubModelFile file) => _free.HasValue && file.SizeBytes > _free.Value - 64L * 1024 * 1024;
        private void ShowFile()
        {
            var file = Variant;
            _location.Text = (_main._directoryUnavailable ? T("저장한 폴더를 열 수 없어 기본 위치를 사용합니다.\n",
                "Saved directory unavailable. Using default.\n") : "") + T("저장 위치","Destination")+"\n"+Catalog.ModelsDirectory+"\n"+T("디스크 여유","Free disk")+"  "+Size(_free);
            _variantField.IsVisible = Format != ModelFormat.Mlx;
            _manifestInfo.IsVisible = !_variantField.IsVisible;
            if (Format == ModelFormat.Mlx) { ShowMlx(); return; }
            _fit.Text = file == null ? "" : file.Path+"\n"+(file.CanDownload ? FitText(file.SizeBytes) : T("적합성 미확인","Fit unknown")) +
                (file.QuantizationFromName ? "\n"+T("* 파일명 기준","* From filename") : "");
            _support.Text = file == null ? Repository is { Gated:true } ?
                T("접근 제한 저장소는 로그인 없이 다운로드할 수 없습니다.","Gated repositories cannot be downloaded without login.") :
                Repository is { } repo && _details.ContainsKey(repo.RepoId) ?
                T("선택 가능한 단일 GGUF 없음 · 메모리 필터를 해제하거나 다른 저장소를 선택하세요.",
                    "No selectable single GGUF · clear the memory filter or choose another repository.") :
                T("파일 정보 미확인 · 저장소를 선택하거나 HF 파일 조회를 누르세요.","File metadata unavailable · choose a repository or Fetch HF files.") :
                !file.CanDownload ? T(file.UnavailableReason ?? "이 파일은 다운로드할 수 없습니다.",
                    file.SizeBytes == null ? "Unverified size. Download unavailable." :
                    "Restricted, unsupported or unverified file. Choose a single public GGUF.") :
                SpaceShort(file) ? T("파일 크기 외에 디스크 여유 64 MiB가 필요합니다.","Requires the file size plus 64 MiB free.") :
                _downloaded.ContainsKey(file.RepoId+"/"+file.Path) ? T("보관함에 저장됨","Saved in Library") :
                _main.EngineCommands.List().Any(x => x.Kind == ManagedEngineKind.LlamaCpp && x.PlatformSupported)
                    ? T("GGUF · 실행하려면 llama-server가 필요합니다.","GGUF · Requires llama-server to run.")
                    : T("이 운영체제에서는 GGUF 실행 미지원","GGUF runtime unsupported on this platform");
            UpdateButtons();
        }

        private IProgress<ModelDownloadProgress> BeginTransfer(CancellationToken ct)
        {
            _progress.Value = 0; _progress.IsVisible = true;
            _status.Text = T("다운로드 준비 중…","Preparing download…");
            return new Progress<ModelDownloadProgress>(p =>
            {
                if (_closed || _operation?.Token != ct || !_progress.IsVisible || ct.IsCancellationRequested) return;
                _progress.Value = p.TotalBytes > 0 ? Math.Clamp((double)p.BytesReceived / p.TotalBytes,0,1) : 0;
                _status.Text = (p.Stage == ModelDownloadStage.Verifying ? T("파일 검증 중","Verifying") : T("다운로드 중","Downloading"))+
                    $"   {Size(p.BytesReceived)} / {Size(p.TotalBytes)}   {_progress.Value:P0}";
            });
        }

        private Task Download() => RunCatalog(async ct =>
        {
            if (Format == ModelFormat.Mlx) { await DownloadMlx(ct); return; }
            if (Variant is not { CanDownload:true, Format: ModelFormat.Gguf } file ||
                !_details.TryGetValue(file.RepoId,out var info)) return;
            var destination = Catalog.ModelsDirectory;
            var summary = $"{file.RepoId}\nCommit · {file.Revision}\n{file.Path}\n{Size(file.SizeBytes)}\n{destination}\n" +
                T("라이선스","License")+": "+(info.License ?? T("미확인","Unknown"))+"\nSHA-256 · "+
                (file.Sha256 == null ? T("미제공","Unavailable") : T("제공됨","Provided"))+"\n"+FitText(file.SizeBytes)+"\n"+
                T("여유 공간 64 MiB가 추가로 필요합니다. 중단하면 .part 파일이 남을 수 있습니다.",
                    "Keep an extra 64 MiB free. Stopping may leave a .part file.");
            if (!await _ui.ConfirmAsync(_win,T("모델 다운로드","Download model"),summary,T("다운로드","Download"))) return;
            ct.ThrowIfCancellationRequested();
            if (destination != Catalog.ModelsDirectory || Variant != file) throw new InvalidOperationException();
            var progress = BeginTransfer(ct);
            var local = await Catalog.DownloadAsync(file,true,progress,ct);
            _progress.IsVisible = false;
            _downloaded[file.RepoId+"/"+file.Path] = local;
            _local = _local.Where(x => x.FullPath != local.FullPath).Append(local).ToArray();
            FilterLibrary();
            ReportCatalog(T("다운로드 완료","Download complete")+" · "+local.FileName);
            ReadFreeSpace();
            ShowFile();
        });
    }
}
