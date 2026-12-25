using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Flux.Core.Skills;
using Flux.Core.Connections;

namespace Flux.Desktop;

/// <summary>Explicitly selected successful skill text for a user-reviewable draft only.
/// The recipient must not send this to a model automatically.</summary>
public sealed record SkillDraftHandoff(string SkillId, string Text);

/// <summary>Explicit, user-initiated skill runner. Model output cannot execute skills.</summary>
public sealed class SkillWindow : Window
{
    private readonly SkillService _service;
    private readonly ApiConnectionRegistry? _registry;
    private readonly string? _proposedSkillId;
    private readonly IReadOnlyDictionary<string,string> _prefill;
    private readonly IReadOnlyDictionary<string,string> _displayOnly;
    private readonly FeatureUi _ui;
    private readonly ComboBox _skills = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Name = "SkillSelector" };
    private readonly StackPanel _fields = new() { Spacing = 12 };
    private readonly TextBlock _description, _risk, _resultStatus, _availability;
    private readonly TextBox _result, _outputPath;
    private readonly Button _run, _cancel, _selectResult, _copyResult, _draftResult;
    private readonly TextBlock _handoffStatus;
    private readonly Func<SkillDraftHandoff,bool>? _onDraft;
    private string? _successfulSkillId;
    private string[] _knownLocalPaths = [];
    private const int MaxHandoffChars = 12_000;
    private readonly Dictionary<string, Func<string>> _values = new(StringComparer.Ordinal);
    private SkillInfo? _selected;
    private CancellationTokenSource? _active;
    private bool _closed;
    private bool _approvalInProgress;
    private bool _selectedSupported;

    public SkillWindow(SkillService service, bool english = false, ApiConnectionRegistry? registry = null,
        string? proposedSkillId = null, IReadOnlyDictionary<string,string>? safePrefill = null,
        IReadOnlyDictionary<string,string>? displayOnly = null, Func<SkillDraftHandoff,bool>? onDraft = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _registry = registry;
        _onDraft = onDraft;
        _proposedSkillId = proposedSkillId;
        _prefill = safePrefill is null ? new Dictionary<string,string>() : new Dictionary<string,string>(safePrefill, StringComparer.Ordinal);
        _displayOnly = displayOnly is null ? new Dictionary<string,string>() : new Dictionary<string,string>(displayOnly, StringComparer.Ordinal);
        _ui = new FeatureUi(english);
        Title = _ui.T("스킬 실행 · nflux", "Skills · nflux");
        Width = 840; Height = 700; MinWidth = 710; MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(23) };
        var header = new StackPanel { Spacing = 7, Margin = new Thickness(0, 0, 0, 17) };
        header.Children.Add(_ui.Text(_ui.T("스킬", "Skills"), 24, bold: true));
        header.Children.Add(_ui.Note(_ui.T("파일·공개 웹·로컬 MCP 등 명시적으로 선택한 작업만 실행합니다. 채팅 모델의 응답으로 자동 실행되거나 외부 API로 전달되지 않습니다.",
            "Run only explicitly selected file, public web or local MCP actions. Chat/model responses never trigger execution or forward results automatically.")));
        if (_proposedSkillId is not null)
            header.Children.Add(_ui.Text(_ui.T("모델 제안 · 자동 실행하지 않습니다. 입력을 검토하고 직접 승인해야 합니다.", "Model suggestion · never runs automatically. Review the fields and approve yourself."), 12, "#E6B77D"));
        root.Children.Add(header);

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        Grid.SetRow(split, 1);
        root.Children.Add(split);

        _description = _ui.Text("");
        _risk = _ui.Text("", 12, "#E6B77D", true);
        _availability = _ui.Note("");
        var inputs = new StackPanel { Spacing = 11 };
        inputs.Children.Add(_ui.Field(_ui.T("기능", "Capability"), _skills));
        inputs.Children.Add(_description);
        inputs.Children.Add(_risk);
        inputs.Children.Add(_availability);
        inputs.Children.Add(_fields);

        var left = new ScrollViewer { Content = inputs, Padding = new Thickness(0, 0, 9, 0) };
        split.Children.Add(left);

        _resultStatus = _ui.Text(_ui.T("대기 중", "Waiting"), 12, "#9BA6B3", true);
        _result = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 110, HorizontalAlignment = HorizontalAlignment.Stretch, Name = "SkillResult"
        };
        _outputPath = _ui.Entry(readOnly: true, maxLength: 4096);
        var output = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto,Auto") };
        output.Children.Add(_ui.Text(_ui.T("실행 결과", "Result"), 16, bold: true));
        Grid.SetRow(_resultStatus, 1);
        _resultStatus.Margin = new Thickness(0, 8, 0, 8);
        output.Children.Add(_resultStatus);
        Grid.SetRow(_result, 2);
        output.Children.Add(_result);
        _selectResult = _ui.Button(_ui.T("전체 결과 선택", "Select result"), "ghost");
        _selectResult.Name = "SkillSelectResult";
        _selectResult.Click += (_, _) => { _result.Focus(); _result.SelectAll(); UpdateHandoff(); };
        _copyResult = _ui.Button(_ui.T("선택 텍스트 복사", "Copy selection"));
        _copyResult.Name = "SkillCopyResult";
        _copyResult.Click += async (_, _) => await CopyResultAsync();
        _draftResult = _ui.Button(_ui.T("현재 대화에 결과 초안으로 넣기", "Put selection in current chat draft"), "primary");
        _draftResult.Name = "SkillDraftResult";
        _draftResult.IsVisible = _onDraft is not null;
        _draftResult.Click += (_, _) => DraftResult();
        _handoffStatus = _ui.Note("");
        var handoff = new StackPanel { Spacing = 5, Margin = new Thickness(0, 8, 0, 0) };
        var handoffButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        _selectResult.Margin = _copyResult.Margin = new Thickness(0, 0, 5, 4);
        _draftResult.Margin = new Thickness(0, 0, 0, 4);
        handoffButtons.Children.Add(_selectResult); handoffButtons.Children.Add(_copyResult); handoffButtons.Children.Add(_draftResult);
        handoff.Children.Add(handoffButtons); handoff.Children.Add(_handoffStatus);
        Grid.SetRow(handoff, 3); output.Children.Add(handoff);

        var outputLabel = _ui.Field(_ui.T("생성 결과 경로 (앱의 출력 폴더)", "Generated output path (app staging folder)"), _outputPath);
        outputLabel.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(outputLabel, 4); output.Children.Add(outputLabel);
        var note = _ui.Text(_ui.T("웹·문서·모델 결과는 신뢰하지 않는 참고 자료입니다. 비밀정보를 제외하고 검토하세요. 초안 삽입은 전송이 아니며 파일/경로/내용을 자동 첨부하지 않습니다.",
            "Web, document and model output is untrusted reference material. Review and exclude secrets. Draft insertion is not sending; files, paths and file contents are not attached automatically."), 11, "#E6B77D");
        note.Margin = new Thickness(0, 9, 0, 0); Grid.SetRow(note, 5); output.Children.Add(note);
        var right = _ui.Card(output); right.Margin = new Thickness(14, 0, 0, 0);
        Grid.SetColumn(right, 1); split.Children.Add(right);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        _cancel = _ui.Button(_ui.T("실행 중지", "Cancel run"), "ghost"); _cancel.IsEnabled = false;
        _cancel.Click += (_, _) => _active?.Cancel();
        var close = _ui.Button(_ui.T("닫기", "Close"), "ghost"); close.Click += (_, _) => Close();
        _run = _ui.Button(_ui.T("검토 후 실행", "Review and run"), "primary");
        _run.Name = "SkillRun";
        _run.Click += async (_, _) => await RunAsync();
        footer.Children.Add(close); footer.Children.Add(_cancel); footer.Children.Add(_run);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        Content = root;

        _result.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
                UpdateHandoff();
        };
        UpdateHandoff();
        _skills.ItemsSource = _service.List().Select(s => new ComboBoxItem { Content = SkillName(s), Tag = s }).ToArray();
        _skills.SelectionChanged += (_, _) => Select();
        if (_skills.ItemCount > 0)
        {
            var proposed = (_skills.ItemsSource as ComboBoxItem[])?.FirstOrDefault(x => (x.Tag as SkillInfo)?.Id == _proposedSkillId);
            if (proposed is not null) _skills.SelectedItem = proposed; else _skills.SelectedIndex = 0;
        }
        else Select();
        Closed += (_, _) => { _closed = true; _active?.Cancel(); };
    }

    private string SkillName(SkillInfo s) => s.Id switch
    {
        "pdf.read" => _ui.T("PDF 읽기", "Read PDF"),
        "pdf.create" => _ui.T("PDF 만들기", "Create PDF"),
        "image.inspect" => _ui.T("이미지 확인", "Inspect image metadata"),
        "image.create" => _ui.T("간단한 이미지 만들기", "Create simple graphic"),
        "image.describe.ai" => _ui.T("AI 이미지 분석", "AI image description"),
        "image.generate.ai" => _ui.T("AI 이미지 생성", "AI image generation"),
        "web.read" => _ui.T("공개 URL 읽기", "Read a public URL"),
        "mcp.tools.list" => _ui.T("로컬 MCP 도구 목록", "List local MCP tools"),
        _ => s.Name
    };

    private string Help(SkillInfo s) => s.Id switch
    {
        "pdf.read" => _ui.T("선택한 PDF의 텍스트를 지정한 페이지 범위만 읽습니다.", "Extract text from specified pages of an explicitly selected PDF."),
        "pdf.create" => _ui.T("입력한 제목과 텍스트로 PDF를 앱의 출력 폴더에 생성합니다.", "Create a PDF from your title and text in the app output folder."),
        "image.inspect" => _ui.T("선택한 이미지의 형식·크기 등 메타데이터만 확인합니다.", "Inspect metadata such as dimensions and format of a selected image."),
        "image.create" => _ui.T("제목과 색상을 적용한 단순 기하학 그래픽을 생성합니다. 실사 생성이나 AI 편집은 제공하지 않습니다.",
            "Create a simple geometric graphic. This is not photorealistic AI image generation or editing."),
        "image.describe.ai" => _ui.T("등록한 비전 모델에 사용자가 선택한 이미지 파일과 질문을 전달합니다. 해당 API가 이미지 입력을 지원해야 합니다.",
            "Send the explicitly selected image and question to a registered vision model. The selected API must support image input."),
        "image.generate.ai" => _ui.T("등록한 이미지 생성 API에 프롬프트를 전달하고 결과 이미지를 앱의 출력 폴더에 저장합니다.",
            "Send the prompt to a registered image-generation API and stage the resulting image in the app output folder."),
        "web.read" => _ui.T("사용자가 직접 입력한 공개 URL 한 곳만 읽습니다. 로그인·인증·리디렉션은 지원하지 않습니다.",
            "Read one explicitly provided public URL. Authentication and redirects are not supported."),
        "mcp.tools.list" => _ui.T("이 컴퓨터의 로컬 MCP 서버를 초기화하고 사용 가능한 도구 목록만 조회합니다. 도구 호출은 하지 않습니다.",
            "Initialize and list tools from a local MCP server on this computer. Tools are never invoked."),
        _ => s.Description
    };

    private string RiskText(SkillRisk risk) => risk switch
    {
        SkillRisk.LocalRead => _ui.T("위험 수준 · 로컬 읽기", "Permission · local read"),
        SkillRisk.LocalCreate => _ui.T("위험 수준 · 로컬 파일 생성", "Permission · local file creation"),
        SkillRisk.InternetRead => _ui.T("위험 수준 · 공개 인터넷 요청", "Permission · public internet request"),
        SkillRisk.ExternalService => _ui.T("위험 수준 · 외부 서비스", "Permission · external service"),
        SkillRisk.EngineCall => _ui.T("위험 수준 · 엔진 호출", "Permission · engine call"),
        _ => risk.ToString()
    };

    private void Select()
    {
        _selected = (_skills.SelectedItem as ComboBoxItem)?.Tag as SkillInfo;
        _selectedSupported = false;
        _fields.Children.Clear(); _values.Clear();
        _successfulSkillId = null; _knownLocalPaths = [];
        _result.Text = ""; _outputPath.Text = ""; UpdateHandoff();
        _resultStatus.Text = _ui.T("대기 중", "Waiting");
        if (_selected is not { } skill)
        {
            _description.Text = _ui.T("등록된 스킬이 없습니다.", "No skills registered.");
            _risk.Text = ""; _availability.Text = ""; _run.IsEnabled = false; return;
        }

        _description.Text = Help(skill);
        _risk.Text = RiskText(skill.Risk);
        _availability.Text = skill.Available
            ? _ui.T("사용 가능 · 실행 전 승인 필요", "Available · approval required before execution")
            : _ui.T("사용 불가: ", "Unavailable: ") + (skill.Requirement ?? _ui.T("런타임 미구성", "Runtime not configured"));
        var supported = true;
        if (skill.Id == _proposedSkillId && skill.Id == "web.read" && _displayOnly.TryGetValue("url", out var suggestedUrl))
            _fields.Children.Add(_ui.Field(_ui.T("모델이 추천한 주소 (참고용 · 직접 입력 필요)", "Suggested address (reference only · type the target yourself)"),
                _ui.Note(FeatureUi.Limited(suggestedUrl, 2048))));
        switch (skill.Id)
        {
            case "pdf.read":
                PickFile("path", _ui.T("PDF 파일", "PDF file"), ["*.pdf"]);
                Entry("startPage", _ui.T("시작 페이지", "Start page"), "1", max: 8);
                Entry("endPage", _ui.T("종료 페이지 (비워두면 기본 범위)", "End page (blank for default)"), "",
                    _ui.T("최대 30쪽", "At most 30 pages"), max: 8);
                break;
            case "pdf.create":
                Entry("title", _ui.T("문서 제목", "Document title"), "", max: 200);
                Entry("text", _ui.T("문서 내용", "Document text"), "", multi: true, max: 30_000);
                break;
            case "image.inspect":
                PickFile("path", _ui.T("이미지 파일", "Image file"), ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.svg"]);
                break;
            case "image.create":
                Entry("title", _ui.T("제목", "Title"), "", max: 200);
                var format = new ComboBox { ItemsSource = new[] { "svg", "png" }, SelectedIndex = Prefill("format", "svg", 3) == "png" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                _values["format"] = () => (format.SelectedItem as string) ?? "svg";
                _fields.Children.Add(_ui.Field(_ui.T("형식", "Format"), format));
                Entry("width", _ui.T("너비 (64–2048)", "Width (64–2048)"), "800", max: 8);
                Entry("height", _ui.T("높이 (64–2048)", "Height (64–2048)"), "450", max: 8);
                Entry("background", _ui.T("배경색 (#RRGGBB)", "Background color (#RRGGBB)"), "#182235", max: 7);
                Entry("accent", _ui.T("강조색 (#RRGGBB)", "Accent color (#RRGGBB)"), "#67D8B1", max: 7);
                break;
            case "image.describe.ai":
                supported = ConnectionFields();
                PickFile("path", _ui.T("전송할 PNG/JPEG 파일", "PNG/JPEG file to send"), ["*.png", "*.jpg", "*.jpeg"]);
                Entry("prompt", _ui.T("질문 (선택, 최대 4,000자)", "Question (optional, max 4,000 characters)"), "", multi: true, max: 4000);
                break;
            case "image.generate.ai":
                supported = ConnectionFields();
                Entry("prompt", _ui.T("이미지 생성 프롬프트 (최대 4,000자)", "Image generation prompt (max 4,000 characters)"), "", multi: true, max: 4000);
                var sizes = new ComboBox { ItemsSource = new[] { "512x512", "1024x1024", "1024x1536", "1536x1024" }, SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
                int proposedSize = Array.IndexOf(new[] { "512x512", "1024x1024", "1024x1536", "1536x1024" }, Prefill("size", "1024x1024", 12));
                if (proposedSize >= 0) sizes.SelectedIndex = proposedSize;
                _values["size"] = () => (sizes.SelectedItem as string) ?? "1024x1024";
                _fields.Children.Add(_ui.Field(_ui.T("이미지 크기", "Image size"), sizes));
                break;
            case "web.read":
                Entry("url", _ui.T("공개 URL", "Public URL"), "", "https://example.org/", max: 2048);
                break;
            case "mcp.tools.list":
                Entry("endpoint", _ui.T("로컬 HTTP MCP 주소", "Local HTTP MCP endpoint"), "", "http://127.0.0.1:8000/mcp", max: 2048);
                break;
            default:
                supported = false;
                _fields.Children.Add(_ui.Note(_ui.T("이 기능의 실행 양식은 아직 구현되지 않았습니다.", "This skill's input form is not implemented.")));
                break;
        }

        _selectedSupported = supported;
        _run.IsEnabled = skill.Available && supported;
    }

    private bool ConnectionFields()
    {
        var entries = _registry?.List() ?? Array.Empty<ApiConnection>();
        if (entries.Count == 0)
        {
            _fields.Children.Add(_ui.Note(_ui.T("API 등록 창에서 호환 연결을 먼저 등록하세요.", "Register a compatible connection in the API registry first.")));
            return false;
        }
        var choices = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        choices.ItemsSource = entries.Select(x => new ComboBoxItem
        {
            Tag = x, Content = new StackPanel { Spacing = 2, Children = { _ui.Text(x.Name, bold: true), _ui.Note(x.BaseUrl) } }
        }).ToArray();
        choices.SelectedIndex = -1;
        _values["connectionId"] = () => (choices.SelectedItem as ComboBoxItem)?.Tag is ApiConnection c ? c.Id.ToString() : "";
        _fields.Children.Add(_ui.Field(_ui.T("등록 API 연결 (직접 선택)", "Registered API connection (choose explicitly)"), choices));
        Entry("modelId", _ui.T("이 서비스의 모델 ID", "Model ID for this connection"), "", _ui.T("예: 비전/이미지 전용 모델 ID", "e.g. compatible vision/image model ID"), max: 256);
        _fields.Children.Add(_ui.Note(_ui.T("등록된 주소와 해당 모델의 이미지 기능은 별도로 확인해야 합니다. 자동 모델 선택이나 네트워크 요청은 하지 않습니다.",
            "The selected address and model's image capabilities must be verified separately. No automatic model selection or network request is made.")));
        return true;
    }

    private string Prefill(string key, string fallback, int max)
    {
        // The proposal parser is not an authorization boundary. Re-allow only ordinary
        // form values here, never a model-suggested file, URL, endpoint, model or key.
        if (_selected is not { } selected || selected.Id != _proposedSkillId) return fallback;
        bool allowed = selected.Id switch
        {
            "pdf.read" => key is "startPage" or "endPage",
            "pdf.create" => key is "title" or "text",
            "image.create" => key is "title" or "format" or "width" or "height" or "background" or "accent",
            _ => false
        };
        return allowed && _prefill.TryGetValue(key, out var value) && value.Length <= max ? value : fallback;
    }

    private void Entry(string key, string label, string defaultValue, string? hint = null, bool multi = false, int max = 512)
    {
        var field = _ui.Entry(Prefill(key, defaultValue, max), hint, max, multi);
        _values[key] = () => multi ? field.Text ?? "" : (field.Text ?? "").Trim();
        _fields.Children.Add(_ui.Field(label, field));
    }

    private void PickFile(string key, string label, string[] patterns)
    {
        var field = _ui.Entry(readOnly: true, maxLength: 4096);
        var button = _ui.Button(_ui.T("파일 선택…", "Choose file…"));
        button.Click += async (_, _) =>
        {
            try
            {
                if (!StorageProvider.CanOpen)
                {
                    _resultStatus.Text = _ui.T("이 환경은 파일 선택기를 지원하지 않습니다.", "A file picker is not available.");
                    return;
                }
                var choices = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = label, AllowMultiple = false, FileTypeFilter = [new FilePickerFileType(label) { Patterns = patterns }]
                });
                if (choices.Count == 0) return;
                string? path = choices[0].TryGetLocalPath();
                if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
                {
                    _resultStatus.Text = _ui.T("로컬 파일만 선택할 수 있습니다.", "Choose a local file.");
                    return;
                }
                field.Text = path;
            }
            catch { _resultStatus.Text = _ui.T("파일 선택에 실패했습니다.", "File selection failed."); }
        };
        var pair = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        pair.Children.Add(field);
        button.Margin = new Thickness(7, 0, 0, 0); Grid.SetColumn(button, 1); pair.Children.Add(button);
        _values[key] = () => field.Text ?? "";
        _fields.Children.Add(_ui.Field(label, pair));
    }

    private string? SelectedResultText()
    {
        if (_closed || _active is not null || _successfulSkillId is null) return null;
        var selected = _result.SelectedText;
        return !string.IsNullOrWhiteSpace(selected) && selected.Length <= MaxHandoffChars ? selected : null;
    }

    private void UpdateHandoff()
    {
        if (_closed) return;
        bool ready = _successfulSkillId is not null && _active is null && !string.IsNullOrWhiteSpace(_result.Text);
        string? selected = ready ? _result.SelectedText : null;
        var length = selected?.Length ?? 0;
        bool valid = SelectedResultText() is not null;
        _selectResult.IsEnabled = ready;
        _copyResult.IsEnabled = valid;
        _draftResult.IsEnabled = valid && _onDraft is not null;
        _handoffStatus.Text = !ready ? _ui.T("성공한 결과만 선택 및 전달할 수 있습니다.", "Only successful results may be selected and shared.")
            : length > MaxHandoffChars ? _ui.T($"선택 {length:N0}자 · 최대 {MaxHandoffChars:N0}자로 줄이세요.",
                $"Selection {length:N0} characters · reduce to {MaxHandoffChars:N0}.")
            : valid ? _ui.T($"선택한 {length:N0}자만 전달합니다.", $"Only the selected {length:N0} characters will be shared.")
            : _ui.T("검토 후 전달할 텍스트를 직접 선택하세요.", "Review and select the text you want to share.");
    }

    private async Task CopyResultAsync()
    {
        var selected = SelectedResultText();
        if (selected is null) return;
        try
        {
            if (Clipboard is not { } clipboard)
            {
                _handoffStatus.Text = _ui.T("이 환경에서는 클립보드를 사용할 수 없습니다.", "Clipboard unavailable in this environment.");
                return;
            }
            await clipboard.SetTextAsync(selected);
            if (!_closed) _handoffStatus.Text = _ui.T("선택한 결과 텍스트만 복사했습니다.", "Copied only the selected result text.");
        }
        catch { if (!_closed) _handoffStatus.Text = _ui.T("텍스트 복사 실패", "Could not copy text"); }
    }

    private void DraftResult()
    {
        var selected = SelectedResultText();
        if (selected is null || _successfulSkillId is not { } id || _onDraft is null) return;
        // OutputPath and selected input file paths are never attached or forwarded.
        // If the backend echoes one inside the selected message text, remove that exact path.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string path in _knownLocalPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct())
            selected = selected.Replace(path, "[local path omitted]", comparison);
        if (selected.Length > MaxHandoffChars) return;
        try
        {
            if (_onDraft(new SkillDraftHandoff(id, selected))) { Close(); return; }
            _handoffStatus.Text = _ui.T("대화가 변경되었거나 초안에 넣을 수 없습니다. 선택한 텍스트를 복사할 수 있습니다.",
                "Chat changed or the draft could not be applied. You can still copy the selected text.");
        }
        catch { _handoffStatus.Text = _ui.T("초안을 삽입할 수 없습니다.", "Could not insert draft text."); }
    }

    private async Task RunAsync()
    {
        if (_active != null || _approvalInProgress || !_selectedSupported || _selected is not { Available: true } skill) return;
        _approvalInProgress = true;
        var args = _values.Select(p => (Key: p.Key, Value: p.Value()))
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        // Do not pass a default or empty target to the service; invalid entries cannot prompt broad permission.
        var targetKey = skill.Id switch { "pdf.read" or "image.inspect" or "image.describe.ai" => "path", "image.generate.ai" => "prompt", "web.read" => "url", "mcp.tools.list" => "endpoint", _ => "title" };
        if (!args.TryGetValue(targetKey, out string? target) || string.IsNullOrWhiteSpace(target))
        {
            _resultStatus.Text = _ui.T("필수 입력을 먼저 선택하세요.", "Provide the required input.");
            _approvalInProgress = false;
            return;
        }
        ApiConnection? destination = null;
        if (skill.Id is "image.describe.ai" or "image.generate.ai")
        {
            if (_registry is null || !args.TryGetValue("connectionId", out var pickedId) || !Guid.TryParse(pickedId, out var picked)
                || (destination = _registry.List().FirstOrDefault(c => c.Id == picked)) is null
                || !args.TryGetValue("modelId", out var modelId) || string.IsNullOrWhiteSpace(modelId))
            {
                _resultStatus.Text = _ui.T("등록 API 연결과 모델 ID를 먼저 선택하세요.", "Choose a registered API connection and model ID first.");
                _approvalInProgress = false; return;
            }
        }
        var preview = string.Join("\n", args.Select(p => p.Key == "text"
            ? _ui.T($"내용: {p.Value.Length:N0}자", $"Text: {p.Value.Length:N0} characters")
            : $"{p.Key}: {FeatureUi.Limited(p.Value, 4096)}"));
        try
        {
            string follow = skill.Risk switch
            {
                SkillRisk.InternetRead => _ui.T("\n\n이 주소로 공개 네트워크 요청 1회를 보냅니다. 인증 정보는 전송하지 않습니다.",
                    "\n\nSend a public network request to this address. No auth credentials are sent."),
                SkillRisk.ExternalService or SkillRisk.EngineCall => _ui.T("\n\n선택한 대상에 제한된 호출만 보냅니다. 모델 응답으로 도구를 자동 실행하지 않습니다.",
                    "\n\nSend only the bounded request to this destination. Model responses do not invoke tools."),
                _ => _ui.T("\n\n입력 또는 생성 결과를 다른 앱이나 외부 서비스에 자동 전달하지 않습니다.",
                    "\n\nInput and generated output are not sent to other applications or external services automatically.")
            };
            if (destination is not null)
                follow = $"\n\n{destination.Name}\n{destination.BaseUrl}\nID: {destination.Id}" +
                    (skill.Id == "image.describe.ai"
                        ? _ui.T("\n선택한 이미지 파일의 데이터와 입력한 질문을 이 API에 전송합니다.", "\nThe selected image file data and question will be sent to this API.")
                        : _ui.T("\n입력한 이미지 생성 프롬프트를 이 API에 전송합니다. 과금될 수 있습니다.", "\nThe image-generation prompt will be sent to this API. It may incur charges."));
            if (!await _ui.ConfirmAsync(this, _ui.T("스킬 실행 승인", "Approve skill execution"),
                $"{SkillName(skill)}\n{RiskText(skill.Risk)}\n\n{preview}{follow}", _ui.T("이 작업 실행", "Run this action")))
                return;
            if (_closed) return;
            if (destination is not null && _registry?.List().FirstOrDefault(x => x.Id == destination.Id) != destination)
            {
                _resultStatus.Text = _ui.T("연결 정보가 변경됐습니다. 새 주소를 다시 검토하세요.", "Connection changed. Review the new destination.");
                return;
            }
            _active = new CancellationTokenSource();
            _run.IsEnabled = false; _skills.IsEnabled = _fields.IsEnabled = false; _cancel.IsEnabled = true;
            _successfulSkillId = null; _knownLocalPaths = [];
            _result.Text = ""; _outputPath.Text = ""; UpdateHandoff();
            _resultStatus.Text = _ui.T("실행 중…", "Running…");
            var result = await _service.ExecuteAsync(new SkillRequest(skill.Id, args, UserApproved: true), _active.Token);
            if (_closed) return;
            _resultStatus.Text = _active.IsCancellationRequested ? _ui.T("중지됨", "Cancelled")
                : result.Success ? _ui.T("완료", "Complete") : _ui.T("실행 실패", "Action failed");
            _resultStatus.Foreground = Brush.Parse(result.Success ? "#A4F1BC" : "#FFB5A9");
            _result.Text = FeatureUi.Limited(result.Message);
            _result.SelectionStart = _result.SelectionEnd = 0;
            _outputPath.Text = result.OutputPath ?? "";
            if (result.Success && !_active.IsCancellationRequested)
            {
                _successfulSkillId = skill.Id;
                _knownLocalPaths = new[] { args.GetValueOrDefault("path"), result.OutputPath }
                    .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToArray();
            }
        }
        catch (OperationCanceledException) { if (!_closed) _resultStatus.Text = _ui.T("중지됨", "Cancelled"); }
        catch { if (!_closed) _resultStatus.Text = _ui.T("실행 중 오류가 발생했습니다.", "The action encountered an error."); }
        finally
        {
            _active?.Dispose(); _active = null; _approvalInProgress = false;
            if (!_closed) { _skills.IsEnabled = _fields.IsEnabled = true; _cancel.IsEnabled = false; _run.IsEnabled = _selected?.Available == true && _selectedSupported; UpdateHandoff(); }
        }
    }
}
