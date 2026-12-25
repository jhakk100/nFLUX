using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Flux.Core.Connections;

namespace Flux.Desktop;

/// <summary>Connection metadata is persisted by the registry; credentials are explicitly RAM-only.</summary>
public sealed class ApiRegistryWindow : Window
{
    private readonly ApiConnectionRegistry _registry;
    private readonly FeatureUi _ui;
    private readonly bool _selectionMode;
    private readonly ListBox _connections = new() { Name = "ApiConnections" };
    private readonly TextBox _name, _url, _token, _manualModel, _output;
    private readonly CheckBox _allowExternal, _requiresToken;
    private readonly ComboBox _models = new() { Name = "ApiModels", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _status, _tokenStatus, _saveStatus, _listDisclosure;
    private readonly Button _save, _delete, _applyToken, _clearToken, _listModels, _test, _reference, _cancel, _new;
    private readonly StackPanel _form;
    private static readonly string[] Efforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    private readonly ComboBox _effort = new() { Name = "ApiReasoningEffort", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _budget;
    private readonly Button _saveOptions, _resetOptions;
    private readonly TextBlock _optionsStatus;
    private (Guid Id, string Model)? _optionsTarget;
    private Guid? _selected;
    private bool _reloading, _closed, _approvalInProgress;
    private CancellationTokenSource? _active;

    /// <summary>Only set when the user explicitly chooses/copies a registered model reference.</summary>
    public string? SelectedModelReference { get; private set; }

    public ApiRegistryWindow(ApiConnectionRegistry registry, bool english = false, bool selectionMode = false)
        : this(registry, english, null, selectionMode) { }

    internal ApiRegistryWindow(ApiConnectionRegistry registry, bool english,
        Func<Window, EngineUse, Task<string?>>? engineDialog, bool selectionMode = false)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _ui = new FeatureUi(english);
        _selectionMode = selectionMode;
        Title = _ui.T("API 등록 · nflux", "API registry · nflux");
        Width = 950; Height = 760; MinWidth = 740; MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(22) };
        var header = new StackPanel { Spacing = 7, Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(_ui.Text(_ui.T("외부 API", "External APIs"), 22, bold: true));
        header.Children.Add(_ui.Note(_ui.T("연결 정보와 모델별 옵션은 이 기기에 저장합니다. 외부 HTTPS는 직접 허용해야 하며 키는 앱을 닫으면 지워집니다.",
            "Connections and model options are saved locally. External HTTPS requires opt-in. Keys stay in memory until you quit.")));
        root.Children.Add(header);

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("240,*") };
        Grid.SetRow(layout, 1); root.Children.Add(layout);
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto") };
        left.Children.Add(_ui.Text(_ui.T("등록된 연결", "Registered connections"), 14, bold: true));
        _connections.SelectionChanged += (_, _) => OnSelection();
        _connections.Margin = new Thickness(0, 9, 0, 9); Grid.SetRow(_connections, 1); left.Children.Add(_connections);
        _new = _ui.Button(_ui.T("+ 새 연결", "+ New connection"), "primary");
        _new.HorizontalAlignment = HorizontalAlignment.Stretch;
        _new.Click += (_, _) => NewConnection(); Grid.SetRow(_new, 2); left.Children.Add(_new);
        if (engineDialog != null)
        {
            var engine = _ui.Button(_ui.T("로컬 엔진 · GGUF / FLM", "Local engine · GGUF / FLM"));
            engine.Name = "ApiEngine";
            engine.Margin = new Thickness(0, 8, 0, 0);
            engine.HorizontalAlignment = HorizontalAlignment.Stretch;
            engine.Click += async (_, _) =>
            {
                if (_closed || _active != null || _approvalInProgress) return;
                var picked = await engineDialog(this, selectionMode ? EngineUse.Single : EngineUse.Manage);
                if (!_closed && selectionMode && picked != null) { SelectedModelReference = picked; Close(); }
            };
            Grid.SetRow(engine, 3);
            left.Children.Add(engine);
        }
        layout.Children.Add(_ui.Card(left));

        _form = new StackPanel { Spacing = 12 };
        _name = _ui.Entry(watermark: _ui.T("예: Mac LM Studio", "e.g. Mac LM Studio"), maxLength: 80);
        _name.Name = "ApiName";
        _url = _ui.Entry("http://127.0.0.1:1234/v1", maxLength: 2048); _url.Name = "ApiUrl";
        _allowExternal = new CheckBox { Content = _ui.T("외부 HTTPS 연결 허용", "Allow external HTTPS"), IsChecked = false };
        _requiresToken = new CheckBox { Content = _ui.T("API 키가 필요한 연결", "Requires API key"), IsChecked = false };
        var metadata = new StackPanel { Spacing = 9 };
        metadata.Children.Add(_ui.Text(_ui.T("연결 정보", "Connection details"), 15, bold: true));
        metadata.Children.Add(_ui.Field(_ui.T("표시 이름", "Display name"), _name));
        metadata.Children.Add(_ui.Field(_ui.T("OpenAI 호환 기본 URL", "OpenAI-compatible base URL"), _url,
            _ui.T("로컬 HTTP는 루프백 주소만. 외부 서비스는 HTTPS 주소만 입력하며 주소에 API 키를 넣지 마세요.",
                "Local HTTP must use loopback. External connections require HTTPS. Never put API keys in the URL.")));
        metadata.Children.Add(_allowExternal); metadata.Children.Add(_requiresToken);
        metadata.Children.Add(_ui.Note(_ui.T("외부 모델을 실제 작업에 사용하면 그 요청의 내용이 등록한 서비스로 전송됩니다.",
            "Live work routed to an external provider sends the request contents to the registered service.")));
        _saveStatus = _ui.Note(""); metadata.Children.Add(_saveStatus);
        var metadataActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        _delete = _ui.Button(_ui.T("연결 삭제", "Remove"), "ghost");
        _delete.Click += async (_, _) => await RemoveAsync();
        _save = _ui.Button(_ui.T("연결 저장", "Save connection"), "primary");
        _save.Name = "ApiSave"; _save.Click += (_, _) => Save();
        metadataActions.Children.Add(_delete); metadataActions.Children.Add(_save); metadata.Children.Add(metadataActions);
        var metadataCard = _ui.Card(metadata);
        _form.Children.Add(metadataCard);

        _token = _ui.Entry(watermark: _ui.T("키 입력 (기존 키 표시하지 않음)", "Enter key (stored key is not shown)"), maxLength: 2048);
        _token.PasswordChar = '●';
        _token.Name = "ApiKey";
        _tokenStatus = _ui.Note("");
        var credential = new StackPanel { Spacing = 8 };
        credential.Children.Add(_ui.Text(_ui.T("API 키 · 메모리 전용", "API key · RAM only"), 15, bold: true));
        credential.Children.Add(_token);
        credential.Children.Add(_tokenStatus);
        var credActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        _clearToken = _ui.Button(_ui.T("메모리 키 지우기", "Clear key from RAM"), "ghost");
        _clearToken.Click += (_, _) => SetToken(clear: true);
        _applyToken = _ui.Button(_ui.T("키 적용", "Apply key"));
        _applyToken.Click += (_, _) => SetToken(clear: false);
        credActions.Children.Add(_clearToken); credActions.Children.Add(_applyToken); credential.Children.Add(credActions);
        var credentialCard = _ui.Card(credential);
        _form.Children.Add(credentialCard);

        _manualModel = _ui.Entry(watermark: _ui.T("모델 ID 직접 입력", "Enter model ID"), maxLength: 256);
        _manualModel.Name = "ApiModelId";
        _models.SelectionChanged += (_, _) =>
        {
            if (_models.SelectedItem is string model) _manualModel.Text = model;
        };
        var check = new StackPanel { Spacing = 8 };
        check.Children.Add(_ui.Text(_ui.T("모델 확인 · 사용자가 요청한 경우만 네트워크 사용", "Model verification · network only on request"), 15, bold: true));
        _listDisclosure = _ui.Note("");
        _listDisclosure.Name = "ApiListDisclosure";
        check.Children.Add(_listDisclosure);
        _listModels = _ui.Button(_ui.T("모델 목록 요청", "Request model list"));
        _listModels.Name = "ApiListModels";
        _listModels.Click += async (_, _) => await NetworkActionAsync(false);
        check.Children.Add(_listModels); check.Children.Add(_models);
        check.Children.Add(_manualModel);
        _form.Children.Add(_ui.Card(check));

        var options = new StackPanel { Spacing = 8 };
        options.Children.Add(_ui.Text(_ui.T("모델별 응답 설정", "Model response settings"), 15, bold: true));
        options.Children.Add(_ui.Note(_ui.T("이 연결과 위 모델 ID에만 적용됩니다. 미설정은 기본값을 사용하며 none은 명시적으로 전송합니다.",
            "Applies only to this connection and model ID. Default omits the override. Selecting none explicitly sends none.")));
        _effort.ItemsSource = new[] { _ui.T("미설정", "Default") }.Concat(Efforts).ToArray();
        _effort.SelectedIndex = 0;
        _budget = _ui.Entry(watermark: _ui.T("미설정 · 128~4096", "Default · 128–4096"), maxLength: 16);
        _budget.Name = "ApiMaxTokens";
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        fields.Children.Add(_ui.Field(_ui.T("추론 강도", "Reasoning effort"), _effort, "reasoning_effort"));
        var budgetField = _ui.Field(_ui.T("최대 출력 토큰", "Max output tokens"), _budget, "max_tokens");
        Grid.SetColumn(budgetField, 1);
        fields.Children.Add(budgetField);
        options.Children.Add(fields);
        _optionsStatus = _ui.Note("");
        _optionsStatus.Name = "ApiOptionsStatus";
        options.Children.Add(_optionsStatus);
        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        _resetOptions = _ui.Button(_ui.T("기본값 복원", "Restore defaults"), "ghost");
        _resetOptions.Name = "ApiResetOptions";
        _resetOptions.Click += (_, _) => SaveOptions(true);
        _saveOptions = _ui.Button(_ui.T("모델 설정 저장", "Save model settings"), "primary");
        _saveOptions.Name = "ApiSaveOptions";
        _saveOptions.Click += (_, _) => SaveOptions(false);
        actions.Children.Add(_resetOptions);
        actions.Children.Add(_saveOptions);
        options.Children.Add(actions);
        _effort.SelectionChanged += (_, _) => ShowOptionsDraft();
        _budget.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ShowOptionsDraft(); };
        var checkButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Right };
        _reference = _ui.Button(_selectionMode ? _ui.T("이 모델 선택", "Choose this model") : _ui.T("모델 참조 복사", "Copy model reference"), _selectionMode ? "primary" : "ghost");
        _reference.Name = "ApiChooseModel";
        _reference.Click += async (_, _) => await CopyReferenceAsync();
        _test = _ui.Button(_ui.T("이 모델 연결 테스트", "Test this model"), "primary");
        _test.Name = "ApiTest";
        _test.Click += async (_, _) => await NetworkActionAsync(true);
        checkButtons.Children.Add(_reference); checkButtons.Children.Add(_test);
        _form.Children.Add(_ui.Card(options));
        var requests = new StackPanel { Spacing = 8 };
        requests.Children.Add(checkButtons);
        requests.Children.Add(_ui.Note(_ui.T("연결 테스트는 짧은 테스트 요청을 보냅니다. 실제 채팅·파일 내용은 전송하지 않습니다.",
            "Testing sends one short synthetic request, not your conversations or files.")));
        _status = _ui.Text(_ui.T("아직 요청하지 않았습니다.", "Not requested yet."), 12, "#9BA6B3", true);
        requests.Children.Add(_status);
        _output = _ui.Entry(multi: true, readOnly: true, maxLength: 8000);
        _output.Name = "ApiResult";
        _output.IsVisible = false;
        _output.TextChanged += (_, _) => _output.IsVisible = !string.IsNullOrEmpty(_output.Text);
        requests.Children.Add(_output);
        _form.Children.Add(_ui.Card(requests));
        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(16, 0, 0, 0) };
        var shortcuts = new WrapPanel { ItemSpacing = 5, Margin = new Thickness(0, 0, 0, 8) };
        var scroller = new ScrollViewer { Content = _form };
        void AddShortcut(string text, Control target)
        {
            var link = _ui.Button(text, "ghost");
            link.Click += (_, _) => target.BringIntoView();
            shortcuts.Children.Add(link);
        }
        AddShortcut(_ui.T("연결", "Connection"), metadataCard);
        AddShortcut(_ui.T("API 키", "API key"), credentialCard);
        AddShortcut(_ui.T("모델 설정", "Model settings"), _manualModel);
        AddShortcut(_ui.T("테스트 및 선택", "Test & select"), checkButtons);
        right.Children.Add(shortcuts);
        Grid.SetRow(scroller, 1);
        right.Children.Add(scroller);
        Grid.SetColumn(right, 1);
        layout.Children.Add(right);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 7, Margin = new Thickness(0, 14, 0, 0) };
        _cancel = _ui.Button(_ui.T("요청 중지", "Cancel request"), "ghost"); _cancel.Click += (_, _) => _active?.Cancel();
        var close = _ui.Button(_ui.T("닫기", "Close"), "ghost"); close.Click += (_, _) => Close();
        footer.Children.Add(_cancel); footer.Children.Add(close);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        Content = root;

        _name.TextChanged += (_, _) => UpdateButtons();
        _url.TextChanged += (_, _) => UpdateButtons();
        _token.TextChanged += (_, _) => UpdateButtons();
        _manualModel.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) UpdateButtons();
        };
        _allowExternal.PropertyChanged += (_, e) => { if (e.Property == ToggleButton.IsCheckedProperty) UpdateButtons(); };
        _requiresToken.PropertyChanged += (_, e) => { if (e.Property == ToggleButton.IsCheckedProperty) UpdateButtons(); };
        Reload(_registry.List().FirstOrDefault()?.Id);
        Closed += (_, _) => { _closed = true; _active?.Cancel(); _token.Text = ""; };
    }

    private ApiConnection? Current() => _selected is Guid id ? _registry.List().FirstOrDefault(x => x.Id == id) : null;

    private bool IsSaved(ApiConnection? current) => current is not null
        && current.Name == (_name.Text ?? "").Trim()
        && current.BaseUrl.TrimEnd('/') == (_url.Text ?? "").Trim().TrimEnd('/')
        && current.AllowExternalHttps == (_allowExternal.IsChecked == true)
        && current.RequiresToken == (_requiresToken.IsChecked == true);

    private void Reload(Guid? select)
    {
        _reloading = true;
        var items = _registry.List().Select(x => new ListBoxItem
        {
            Content = new StackPanel
            {
                Spacing = 3, Children =
                {
                    _ui.Text(x.Name, bold: true),
                    _ui.Note(x.AllowExternalHttps ? _ui.T("외부 허용", "External allowed") : _ui.T("로컬", "Local"))
                }
            },
            Tag = x.Id
        }).ToArray();
        _connections.ItemsSource = items;
        _connections.SelectedItem = items.FirstOrDefault(i => i.Tag is Guid id && id == select);
        _reloading = false;
        OnSelection();
    }

    private void OnSelection()
    {
        if (_reloading) return;
        _optionsTarget = null;
        _selected = (_connections.SelectedItem as ListBoxItem)?.Tag is Guid id ? id : null;
        var current = Current();
        _token.Text = ""; _models.ItemsSource = Array.Empty<string>(); _manualModel.Text = ""; _output.Text = "";
        _status.Text = _ui.T("아직 요청하지 않았습니다.", "Not requested yet.");
        _name.Text = current?.Name ?? "";
        _url.Text = current?.BaseUrl ?? "http://127.0.0.1:1234/v1";
        _allowExternal.IsChecked = current?.AllowExternalHttps ?? false;
        _requiresToken.IsChecked = current?.RequiresToken ?? false;
        UpdateButtons();
    }

    private void NewConnection()
    {
        _connections.SelectedItem = null;
        OnSelection();
        _name.Focus();
    }

    private void UpdateButtons()
    {
        if (_reloading || _closed) return;
        var current = Current();
        var saved = IsSaved(current);
        bool busy = _active != null || _approvalInProgress;
        var raw = _manualModel.Text?.Trim() ?? "";
        if (_optionsTarget?.Id != _selected || _optionsTarget?.Model != raw)
            LoadOptions(current, raw);
        _effort.IsEnabled = _budget.IsEnabled = _resetOptions.IsEnabled = _saveOptions.IsEnabled =
            !busy && saved && _optionsTarget.HasValue;
        _save.IsEnabled = !busy && !saved && !string.IsNullOrWhiteSpace(_name.Text) && !string.IsNullOrWhiteSpace(_url.Text);
        _delete.IsEnabled = !busy && current is not null;
        _applyToken.IsEnabled = !busy && saved && !string.IsNullOrWhiteSpace(_token.Text);
        _clearToken.IsEnabled = !busy && saved && current is not null && _registry.HasToken(current.Id);
        _listModels.IsEnabled = !busy && saved;
        _listDisclosure.Text = current == null || !saved ?
            _ui.T("연결 저장 후 목록 요청을 사용할 수 있습니다.", "Save the connection before requesting models.") :
            current.BaseUrl + "\n" + _ui.T("목록 요청 버튼은 이 주소에 모델 목록을 요청하고, 메모리 키가 있으면 인증에만 사용합니다. 채팅·파일은 보내지 않습니다.",
                "The list button requests model names from this address, using a RAM key only for authentication if present. No chat or files are sent.");
        _test.IsEnabled = _reference.IsEnabled = !busy && saved && !string.IsNullOrWhiteSpace(_manualModel.Text);
        _saveStatus.Text = saved ? _ui.T("저장됨", "Saved") : _ui.T("저장 후 키나 네트워크 기능을 사용할 수 있습니다.", "Save before applying keys or making a network request.");
        _tokenStatus.Text = current is not null && _registry.HasToken(current.Id)
            ? _ui.T("현재 메모리에 키가 있습니다. 내용은 표시하지 않습니다.", "A key exists in RAM; its value is never displayed.")
            : _ui.T("메모리 키 없음", "No key in RAM");
        _cancel.IsEnabled = _active != null;
        _connections.IsEnabled = _new.IsEnabled = !busy;
        // Prevent endpoint/model changes while the consent dialog or request uses a captured connection.
        _name.IsReadOnly = _url.IsReadOnly = _manualModel.IsReadOnly = busy;
        _token.IsReadOnly = busy;
        _allowExternal.IsEnabled = _requiresToken.IsEnabled = _models.IsEnabled = !busy;
    }

    private void ShowOptionsDraft()
    {
        if (_optionsTarget.HasValue)
            _optionsStatus.Text = _ui.T("변경 사항을 저장해야 적용됩니다.", "Save changes to apply them.");
    }

    private void LoadOptions(ApiConnection? connection, string model)
    {
        _optionsTarget = null;
        _effort.SelectedIndex = 0;
        _budget.Text = "";
        _optionsStatus.Text = _ui.T("연결을 저장하고 모델 ID를 선택하거나 입력하세요.",
            "Save a connection and select or enter a model ID.");
        if (connection is null || model.Length == 0) return;
        try
        {
            var saved = _registry.GetModelOptions(connection.Id, model);
            _effort.SelectedIndex = saved?.ReasoningEffort is string effort ? Array.IndexOf(Efforts, effort) + 1 : 0;
            _budget.Text = saved?.MaxTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            _optionsTarget = (connection.Id, model);
            _optionsStatus.Text = saved is null ? _ui.T("기본값 사용 중", "Using defaults")
                : _ui.T("저장된 모델 설정을 불러왔습니다.", "Saved model settings loaded.");
        }
        catch (ArgumentException)
        {
            _optionsStatus.Text = _ui.T("모델 ID를 확인하세요.", "Check the model ID.");
        }
    }

    private void SaveOptions(bool reset)
    {
        if (_closed || _active != null || _approvalInProgress || _optionsTarget is not { } target ||
            Current() is not { } current || target.Id != current.Id || !IsSaved(current) ||
            target.Model != _manualModel.Text?.Trim()) return;
        var raw = _budget.Text?.Trim();
        int? budget = null;
        if (!reset && !string.IsNullOrEmpty(raw))
        {
            if (!int.TryParse(raw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int value) || value is < 128 or > 4096)
            {
                _optionsStatus.Text = _ui.T("128~4096 사이의 정수를 입력하거나 비워 두세요.",
                    "Enter a whole number from 128 to 4096, or leave it blank.");
                _budget.Focus();
                return;
            }
            budget = value;
        }
        try
        {
            var effort = reset || _effort.SelectedIndex <= 0 ? null : Efforts[_effort.SelectedIndex - 1];
            _registry.SetModelOptions(current.Id, target.Model, effort, budget);
            LoadOptions(current, target.Model);
            _optionsStatus.Text = effort == null && budget == null
                ? _ui.T("기본값을 복원했습니다.", "Defaults restored.")
                : _ui.T("모델 설정을 저장했습니다.", "Model settings saved.");
        }
        catch
        {
            _optionsStatus.Text = _ui.T("저장할 수 없습니다. 연결과 모델 ID를 확인하세요.",
                "Unable to save. Check the connection and model ID.");
        }
    }

    private void Save()
    {
        if (_active != null || _approvalInProgress) return;
        try
        {
            string name = (_name.Text ?? "").Trim(), url = (_url.Text ?? "").Trim();
            var external = _allowExternal.IsChecked == true;
            var auth = _requiresToken.IsChecked == true;
            ApiConnection updated = _selected is Guid id
                ? _registry.Update(id, name, url, external, auth)
                : _registry.Register(name, url, external, auth);
            Reload(updated.Id);
            _saveStatus.Text = _ui.T("저장됨 · 네트워크 요청 없음", "Saved · no network request made");
        }
        catch
        {
            _saveStatus.Text = _ui.T("저장 실패: 이름, 주소, 로컬/HTTPS 옵션을 확인하세요.", "Could not save. Check name, URL, and local/HTTPS options.");
        }
    }

    private async Task RemoveAsync()
    {
        if (_active != null || _approvalInProgress || Current() is not { } current) return;
        _approvalInProgress = true; UpdateButtons();
        try
        {
            if (await _ui.ConfirmAsync(this, _ui.T("등록된 연결 삭제", "Remove connection"),
                _ui.T($"{current.Name}\n{current.BaseUrl}\n\n이 연결의 설정과 메모리 키를 제거합니다. 이미 저장된 채팅은 삭제하지 않습니다.",
                      $"{current.Name}\n{current.BaseUrl}\n\nRemove this connection metadata and key from RAM. Existing chats are not deleted."),
                _ui.T("연결 삭제", "Remove connection")) && !_closed)
            {
                _registry.Remove(current.Id);
                Reload(_registry.List().FirstOrDefault()?.Id);
            }
        }
        catch { if (!_closed) _saveStatus.Text = _ui.T("연결을 삭제할 수 없습니다.", "Could not remove connection."); }
        finally { _approvalInProgress = false; UpdateButtons(); }
    }

    private void SetToken(bool clear)
    {
        if (_active != null || _approvalInProgress || Current() is not { } current || !IsSaved(current)) return;
        try
        {
            if (!clear && string.IsNullOrWhiteSpace(_token.Text)) return;
            _registry.SetToken(current.Id, clear ? null : _token.Text);
            _token.Text = "";
            UpdateButtons();
        }
        catch { _token.Text = ""; _tokenStatus.Text = _ui.T("키 적용 실패", "Could not apply key"); }
    }

    private async Task NetworkActionAsync(bool test)
    {
        if (_active != null || _approvalInProgress || Current() is not { } current || !IsSaved(current)) return;
        string modelId = (_manualModel.Text ?? "").Trim();
        if (test && modelId.Length == 0) return;
        if (current.RequiresToken && !_registry.HasToken(current.Id))
        {
            _status.Text = _ui.T("API 키를 적용하세요.", "Apply an API key first.");
            return;
        }
        _approvalInProgress = true; UpdateButtons();
        try
        {
            string type = test ? _ui.T("짧은 모델 테스트 요청", "One short model test") : _ui.T("모델 목록 요청", "List models request");
            string detail = $"{current.Name}\n{current.BaseUrl}\n{type}" + (test ? $"\nModel: {modelId}" : "")
                + _ui.T("\n\n저장된 API 키가 있으면 이 주소에만 인증용으로 사용됩니다. 채팅·파일 내용은 보내지 않습니다.",
                    "\n\nIf a key is present it is used only for authentication at this destination. No conversation or file content is sent.");
            // A list request is read-only and the button's inline destination disclosure
            // makes the click the explicit request. A model test still needs review.
            if ((test && !await _ui.ConfirmAsync(this, _ui.T("API 네트워크 요청 승인", "Approve API request"), detail,
                _ui.T("요청 보내기", "Send request"))) || _closed) return;
            if (Current() != current)
            {
                _status.Text = _ui.T("연결 정보가 변경됐습니다. 새 주소를 다시 검토하세요.", "Connection changed. Review the new destination.");
                return;
            }
            _active = new CancellationTokenSource();
            UpdateButtons();
            _output.Text = ""; _status.Text = _ui.T("요청 중…", "Requesting…");
            if (!test) _models.ItemsSource = Array.Empty<string>();
            _status.Foreground = Brush.Parse("#9BA6B3");
            if (test)
            {
                var reply = await _registry.TestAsync(current.Id, modelId, _active.Token);
                if (!_closed) _output.Text = Redact(FeatureUi.Limited(reply, 8000));
            }
            else
            {
                var models = await _registry.ListModelsAsync(current.Id, _active.Token);
                _active.Token.ThrowIfCancellationRequested();
                if (!_closed)
                {
                    _models.ItemsSource = models;
                    _models.SelectedIndex = models.Count > 0 ? 0 : -1;
                    _output.Text = _ui.T($"서버가 반환한 모델 {models.Count}개", $"Server returned {models.Count} model(s)");
                }
            }
            if (!_closed) { _status.Text = _ui.T("요청 완료", "Request complete"); _status.Foreground = Brush.Parse("#A4F1BC"); }
        }
        catch (OperationCanceledException) { if (!_closed) _status.Text = _ui.T("요청 중지됨", "Request cancelled"); }
        catch
        {
            // Do not surface HTTP bodies or arbitrary exception details that may contain credentials.
            if (!_closed) { _status.Text = _ui.T("요청 실패: 연결 상태·키·모델 ID를 확인하세요.", "Request failed. Check connection, key and model ID."); _status.Foreground = Brush.Parse("#FFB5A9"); }
        }
        finally { _active?.Dispose(); _active = null; _approvalInProgress = false; UpdateButtons(); }
    }

    private string Redact(string output)
    {
        // The core registry is responsible for stripping stored secrets from a response.
        // Additionally avoid echoing the currently entered unsaved key.
        string? draft = _token.Text;
        return string.IsNullOrEmpty(draft) ? output : output.Replace(draft, "[REDACTED]", StringComparison.Ordinal);
    }

    private async Task CopyReferenceAsync()
    {
        if (_active != null || _approvalInProgress || Current() is not { } current || !IsSaved(current)) return;
        try
        {
            string model = (_manualModel.Text ?? "").Trim();
            string reference = ModelReference.Encode(current.Id, model);
            SelectedModelReference = reference;
            if (_selectionMode) { Close(); return; }
            var clipboard = Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(reference);
                _status.Text = _ui.T("모델 참조를 복사했습니다.", "Model reference copied.");
            }
            else _status.Text = _ui.T("클립보드 미지원 · 결과란의 참조를 복사하세요.", "Clipboard unavailable. Copy the reference from the result field.");
            _output.Text = reference;
        }
        catch { _status.Text = _ui.T("모델 참조를 만들 수 없습니다.", "Could not create model reference."); }
    }
}
