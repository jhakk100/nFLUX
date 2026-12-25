using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Flux.Core.Rooms;
using Flux.Core.Sandbox;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

/// <summary>Review model-proposed new source text; only approved bytes become private input.</summary>
public sealed class ArtifactReviewWindow : Window
{
    private readonly RoomService _rooms;
    private readonly Guid _project;
    private readonly ArtifactProposal _proposal;
    private readonly Func<string?>? _getWorkspaceFolder;
    private readonly Func<IReadOnlyList<SandboxRuntimeAvailability>> _discover;
    private readonly FeatureUi _ui;
    private readonly Dictionary<string,CheckBox> _checks = new(StringComparer.Ordinal);
    private readonly ComboBox _runtime = new() { Name = "ArtifactRuntime", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _image, _python;
    private readonly Button _prepare;
    private readonly TextBlock _status;
    private bool _busy;
    private bool _closed;

    public ArtifactReviewWindow(RoomService rooms, Guid projectId, ArtifactProposal proposal,
        Func<string?>? getWorkspaceFolder = null,
        Func<IReadOnlyList<SandboxRuntimeAvailability>>? runtimeDiscovery = null)
    {
        _rooms = rooms; _project = projectId; _proposal = proposal;
        _getWorkspaceFolder = getWorkspaceFolder;
        _discover = runtimeDiscovery ?? SandboxWorkflow.DetectRuntimes;
        _ui = new FeatureUi(UiLocale.Instance.English);
        Title = _ui.T("새 파일 제안 검토", "Review new-file proposal");
        Width = 900; Height = 750; MinWidth = 690; MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(20) };
        var header = new StackPanel { Spacing = 7, Margin = new Thickness(0,0,0,12) };
        header.Children.Add(_ui.Text(_ui.T("파일 생성 제안", "Proposed new files"), 23, bold:true));
        header.Children.Add(_ui.Text(_proposal.Description, 14));
        header.Children.Add(_ui.Note(_ui.T("모델의 텍스트 제안입니다. 아직 생성되거나 실행된 파일이 없습니다. 새 파일만 선택하며, 생성과 검증은 별도 승인된 컨테이너 안에서 수행합니다.",
            "Model-proposed text only. No files have been generated or run. Select new files; generation and verification take place in a separately approved container.")));
        root.Children.Add(header);
        var body = new StackPanel { Spacing = 12 };
        foreach(var file in _proposal.Files)
        {
            var check = new CheckBox { Content = _ui.Text(file.RelativePath, 14, bold:true), IsChecked=false };
            check.IsCheckedChanged += (_,_)=> Update();
            _checks.Add(file.RelativePath, check);
            var source = new TextBox { Text=file.Text, IsReadOnly=true, AcceptsReturn=true, TextWrapping=Avalonia.Media.TextWrapping.Wrap,
                MinHeight=112, MaxHeight=230, FontFamily=new Avalonia.Media.FontFamily("monospace") };
            var panel = new StackPanel { Spacing=6 };
            panel.Children.Add(check);
            panel.Children.Add(_ui.Note($"{file.Size:N0} B · SHA-256 {file.Sha256}"));
            panel.Children.Add(source);
            body.Children.Add(_ui.Card(panel));
        }
        var runtimeSection = new StackPanel { Spacing=7 };
        runtimeSection.Children.Add(_ui.Text(_ui.T("격리 환경", "Isolated environment"), 16, bold:true));
        runtimeSection.Children.Add(_ui.Note(_ui.T("설치된 로컬 Linux 컨테이너 이미지의 SHA-256 ID를 입력하세요. Python은 그 컨테이너 안에 이미 설치되어 있어야 합니다. 런타임/이미지/패키지는 자동 설치하지 않습니다.",
            "Enter the SHA-256 ID of a trusted locally installed Linux image with Python already inside. No runtime, image or package is installed automatically.")));
        runtimeSection.Children.Add(_ui.Field(_ui.T("런타임", "Runtime"), _runtime));
        _image = _ui.Entry(watermark:"sha256:"+new string('0',64),maxLength:300); _image.Name="ArtifactImage";
        _python = _ui.Entry("/usr/bin/python3",maxLength:240); _python.Name="ArtifactPython";
        _image.TextChanged += (_,_) => Update(); _python.TextChanged += (_,_) => Update();
        _runtime.SelectionChanged += (_,_) => Update();
        runtimeSection.Children.Add(_ui.Field(_ui.T("로컬 이미지 digest/ID", "Local image digest/ID"), _image));
        runtimeSection.Children.Add(_ui.Field(_ui.T("컨테이너 내부 Python 경로", "Python executable inside image"), _python));
        var refresh = _ui.Button(_ui.T("CLI 다시 확인", "Check CLI again")); refresh.Click += (_,_) => Detect();
        runtimeSection.Children.Add(refresh);
        body.Children.Add(_ui.Card(runtimeSection));
        var scroll = new ScrollViewer { Content=body, VerticalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Grid.SetRow(scroll,1); root.Children.Add(scroll);
        var footer = new StackPanel { Spacing=8, Margin=new Thickness(0,10,0,0) };
        _status = _ui.Note(""); _status.Name="ArtifactReviewStatus"; footer.Children.Add(_status);
        var actions = new StackPanel { Orientation=Orientation.Horizontal, HorizontalAlignment=HorizontalAlignment.Right, Spacing=8 };
        var close = _ui.Button(_ui.T("닫기", "Close"),"ghost"); close.Click += (_,_)=>Close();
        _prepare = _ui.Button(_ui.T("선택 파일 및 계획 검토", "Review selected files and plan"),"primary");
        _prepare.Name="ArtifactPrepare"; _prepare.Click += async (_,_)=> await PrepareAsync();
        actions.Children.Add(close); actions.Children.Add(_prepare); footer.Children.Add(actions);
        Grid.SetRow(footer,2); root.Children.Add(footer); Content=root;
        Closing += (_,e)=> { if(_busy) e.Cancel=true; };
        Closed += (_,_)=>_closed=true;
        Detect();
    }

    private void Detect()
    {
        if(_busy) return;
        try
        {
            _runtime.ItemsSource = _discover().Where(x=>x.Installed &&
                (x.Runtime != SandboxRuntimeKind.Podman || OperatingSystem.IsLinux())).Select(x=>x.Runtime).Distinct().ToArray();
            _runtime.SelectedIndex = _runtime.ItemCount > 0 ? 0 : -1;
        }
        catch { _runtime.ItemsSource = Array.Empty<SandboxRuntimeKind>(); _runtime.SelectedIndex=-1; }
        Update();
    }

    private bool IsCurrent()
    {
        try { _ = FreshSource(); return true; } catch { return false; }
    }

    private RoomMessage FreshSource()
    {
        var current = _rooms.Snapshot(_project);
        if (current.Revision != _proposal.Revision)
            throw new InvalidOperationException(_ui.T("협업 목표가 변경되었습니다. 최신 제안을 확인하세요.", "Room goal changed. Review a current proposal."));
        var message = current.Messages.SingleOrDefault(m=>m.Id == _proposal.SourceMessageId)
            ?? throw new InvalidOperationException(_ui.T("원본 발언을 찾을 수 없습니다.", "Original message not found."));
        var parse = ArtifactProposalParser.Parse(message, current.Revision);
        if (parse.Proposal is not { } fresh || fresh.SourceSha256 != _proposal.SourceSha256)
            throw new InvalidOperationException(_ui.T("원본 제안이 일치하지 않습니다.", "Original proposal no longer matches."));
        return message;
    }

    private void Update()
    {
        if(_closed || _prepare is null) return;
        if(_busy) { _prepare.IsEnabled=false; return; }
        var current = IsCurrent();
        var selected = _checks.Values.Count(c=>c.IsChecked == true);
        bool available = _runtime.SelectedItem is SandboxRuntimeKind;
        _prepare.IsEnabled = current && available && selected > 0 &&
            !string.IsNullOrWhiteSpace(_image.Text) && !string.IsNullOrWhiteSpace(_python.Text);
        _status.Text = !current ? _ui.T("이전 목표의 제안입니다. 실행할 수 없습니다.", "Stale goal proposal. Execution is blocked.")
            : !available ? _ui.T("사용 가능한 컨테이너 CLI가 없습니다. 내용을 검토할 수 있지만 생성할 수 없습니다.",
                "Container CLI unavailable. You can review the proposed text, but cannot generate it.")
            : _ui.T($"선택한 파일 {selected}개. 검토 전에는 아무 파일도 준비하지 않습니다.",
                $"{selected} selected file(s). Nothing is staged before review.");
    }

    private async Task PrepareAsync()
    {
        if(_busy || !_prepare.IsEnabled || _runtime.SelectedItem is not SandboxRuntimeKind runtime) return;
        _busy=true; _prepare.IsEnabled=false;
        string? failure = null;
        try
        {
            var message=FreshSource();
            var selected=_checks.Where(x=>x.Value.IsChecked == true).Select(x=>x.Key).ToArray();
            var preview=ArtifactSandboxPreparation.Preview(message,_proposal.Revision,selected,runtime,
                (_image.Text ?? "").Trim(),(_python.Text ?? "").Trim());
            var detail = _ui.T("선택된 제안 텍스트를 비공개 입력 manifest로 준비합니다. 호스트에서 코드를 실행하거나 실제 프로젝트를 수정하지 않습니다.",
                "Prepare a private input manifest containing the selected proposal text. Do not run code on the host or modify the actual project.")
                + "\n\n" + string.Join("\n",preview.Files.Select(f=>$"{f.RelativePath} · {f.Size} B · SHA-256 {f.Sha256}"))
                + "\n\n" + runtime + " · " + preview.Generation.Image
                + "\n" + preview.Generation.Executable
                + "\n\n" + _ui.T("생성 · 고정 계획", "Generation · fixed plan") + "\n" + System.Text.Json.JsonSerializer.Serialize(preview.Generation.Arguments)
                + "\n\n" + _ui.T("검증 · 고정 계획", "Verification · fixed plan") + "\n" + System.Text.Json.JsonSerializer.Serialize(preview.Validation.Arguments)
                + "\n\n" + preview.Fingerprint
                + "\n\n" + _ui.T("검증은 파일명·해시와 지원되는 기본 구문 검사입니다. 코드의 기능·안전성을 보증하지 않습니다.", "Verification checks paths, hashes and supported basic syntax only. It does not prove code functionality or safety.");
            if(!await _ui.ConfirmAsync(this,_ui.T("선택한 새 파일 제안 확인","Confirm selected file proposal"),
                detail,_ui.T("승인된 입력 준비","Prepare approved inputs"))) return;
            var fresh=FreshSource();
            using var plan = ArtifactSandboxPreparation.Prepare(fresh,_proposal.Revision,
                new ArtifactPreparationConsent(preview,true), Program.ProfileFile("ArtifactProposals"));
            var locked=new SandboxProposal(plan.Generation,plan.Validation,[plan.Input],_getWorkspaceFolder?.Invoke(),
                new Dictionary<string,string>(StringComparer.Ordinal){{plan.Input.RelativePath,plan.ExpectedInputSha256}},
                IsCurrent, plan.VerifyCandidate, plan.VerifyCopiedInput);
            await new SandboxWindow(proposal:locked,english:UiLocale.Instance.English,runtimeDiscovery:_discover).ShowDialog(this);
        }
        catch(Exception ex) { failure=ex.Message; }
        finally { _busy=false; if(!_closed) { _prepare.IsEnabled=true; Update(); if(failure is not null) _status.Text=failure; } }
    }
}
