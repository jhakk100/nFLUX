using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Flux.Core.Connections;
using Flux.Core.Models;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private enum ModelPage { Explore, Library, Instances, LocalApi, Defaults, Runtimes, Flm, Remote, External }
    private IModelCatalog? _catalog;
    internal MainWindow(IModelCatalog catalog) : this() => _catalog = catalog;
    private IManagedEngineCommands EngineCommands =>
        _dialogCommands ?? new ManagedEngineCommands(_engine ??= new ManagedLocalEngine());
    private static string ProfilePath(string name) => Program.ProfileFile(name) ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", name);
    private ManagedModelDefaults? _modelOptions;
    private ManagedModelDefaults ModelOptions => _modelOptions ??= new(ProfilePath("model-load-options.json"));
    private readonly Dictionary<ManagedEngineKind, string> _runtimePaths = new();

    private sealed partial class ModelCenter
    {
        private readonly MainWindow _main;
        private readonly ApiRegistryWindow _win;
        private readonly Control _defaults, _external, _endpoint;
        private readonly Action<string> _apply;
        private readonly FeatureUi _ui = new(UiLocale.Instance.English);
        private readonly Dictionary<ModelPage,Button> _links = new();
        private readonly ContentControl _content = new()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        private readonly TextBlock _notice;
        private ModelPage _page;
        private Control? _explore, _library, _runtimes;
        private readonly StackPanel _apiStatus = new() { Spacing = 8 };
        private Control? _api;
        private bool _closed;
        private string T(string ko, string en) => _ui.T(ko,en);
        public ModelCenter(MainWindow main, ApiRegistryWindow win, Control defaults, Control external,
            Control endpoint, Action<string> apply)
        {
            (_main, _win, _defaults, _external, _endpoint, _apply) = (main, win, defaults, external, endpoint, apply);
            _notice = _ui.Text("", 12, "#E6B77D");
            _notice.Margin = new Thickness(22,0,22,8);
            _notice.IsVisible = false;
            void OpenFlm(string? draft)
            {
                if (_closed || _main._engineClosing || _main.FlmBusy) return;
                Navigate(ModelPage.Flm);
                if (!string.IsNullOrWhiteSpace(draft)) _stageFlm?.Invoke(draft);
            }
            _main._openFlmManager = OpenFlm;
            _win.Closed += (_,_) =>
            {
                if (_main._openFlmManager == OpenFlm) _main._openFlmManager = null;
                _closed = true;
                _operation?.Cancel();
            };
            _win.Closing += (_,args) =>
            {
                if (_operation == null) return;
                args.Cancel = true;
                _operation.Cancel();
                Message(T("진행 중인 작업을 취소하는 중입니다. 완료 후 닫으세요.",
                    "Canceling the active operation. Close when it finishes."));
            };
        }

        private void Message(string value)
        {
            _notice.Text = value;
            _notice.IsVisible = value.Length > 0;
        }

        private Button ActionButton(string name, string caption, Action action, string style = "subtle")
        {
            var button = _ui.Button(caption,style);
            button.Name = name;
            button.Click += (_,_) => action();
            return button;
        }

        private Button AsyncButton(string name, string caption, Func<Task> action, string style = "subtle")
        {
            var button = _ui.Button(caption,style);
            button.Name = name;
            button.Click += async (_,_) =>
            {
                try { await action(); }
                catch { Message(T("작업을 완료할 수 없습니다. 설정과 파일 접근 권한을 확인하세요.",
                    "Could not finish. Check settings and file access.")); }
            };
            return button;
        }

        private static Grid Row(string columns, params Control[] controls)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 8 };
            for (var i = 0; i < controls.Length; ++i)
            {
                Grid.SetColumn(controls[i],i);
                grid.Children.Add(controls[i]);
            }
            return grid;
        }

        private static ComboBox Choice(string name, params string[] values) => new()
        {
            Name = name, ItemsSource = values, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        private static string Size(long? bytes) => bytes switch
        {
            null or < 0 => "—",
            >= 1073741824 => $"{bytes / 1073741824d:0.00} GiB",
            >= 1048576 => $"{bytes / 1048576d:0.0} MiB",
            >= 1024 => $"{bytes / 1024d:0.0} KiB",
            _ => $"{bytes} B"
        };
        private StackPanel Section(string title, string subtitle) => new()
        {
            Margin = new Thickness(24,22), Spacing = 12,
            Children = { _ui.Text(title,22,bold:true), _ui.Note(subtitle) }
        };

        public Control Build(ModelPage initial)
        {
            var nav = new StackPanel { Spacing = 4, Margin = new Thickness(12,24) };
            void Group(string caption)
            {
                var text = _ui.Text(caption,12,"#9D9DAA",true);
                text.Margin = new Thickness(10,nav.Children.Count == 0 ? 0 : 17,0,6);
                nav.Children.Add(text);
            }
            void Link(ModelPage page, string label, string geometry)
            {
                var link = ActionButton("Model"+page,label,() => Navigate(page),"session");
                var icon = new Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse(geometry), Stroke = Brush("#B8BFCE"), StrokeThickness = 1.4,
                    Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center
                };
                link.Content = Row("18,*",icon,_ui.Text(label));
                link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                link.Padding = new Thickness(10,9);
                nav.Children.Add(link);
                _links.Add(page,link);
            }
            Group(T("로컬 모델","Local models"));
            Link(ModelPage.Explore,T("탐색","Explore"),"M13,7.5 A5.5,5.5 0 1 0 2,7.5 A5.5,5.5 0 1 0 13,7.5 M11.5,11.5 L16,16");
            Link(ModelPage.Library,T("보관함","Library"),"M2,3 V16 M6,3 V16 M10,3 L15,16");
            Link(ModelPage.Instances,T("로드된 인스턴스","Loaded instances"),"M2,3 H16 V15 H2 Z M4,10 H7 L9,6 L11,12 L13,10 H15");
            Link(ModelPage.LocalApi,T("로컬 모델 API","Local model API"),"M6,5 L2,9 L6,13 M12,5 L16,9 L12,13 M10,3 L8,15");
            Link(ModelPage.Defaults,T("모델 기본값","Model defaults"),"M2,5 H7 M11,5 H16 M2,13 H5 M9,13 H16 M7,3 H11 V7 H7 Z M5,11 H9 V15 H5 Z");
            Link(ModelPage.Runtimes,T("엔진 관리","Manage engines"),"M4,4 H14 V14 H4 Z M7,1 V4 M11,1 V4 M7,14 V17 M11,14 V17 M1,7 H4 M1,11 H4 M14,7 H17 M14,11 H17");
            Link(ModelPage.Flm,T("FLM 관리","FLM manager"),"M3,3 H15 V15 H3 Z M6,6 H12 V12 H6 Z M1,9 H3 M15,9 H17 M9,1 V3 M9,15 V17");
            Group(T("연결","Connections"));
            Link(ModelPage.Remote,T("원격 기기","Remote devices"),"M2,3 H16 V12 H2 Z M9,12 V15 M5,15 H13");
            Link(ModelPage.External,T("외부 API","External APIs"),"M8,4 H3 V15 H14 V10 M9,2 H16 V9 M16,2 L7,11");
            var sidebar = new Border { Background = Brush("#171719"), Child = new ScrollViewer { Content = nav } };
            var right = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
            right.Children.Add(_content);
            Grid.SetRow(_notice,1); right.Children.Add(_notice);
            Navigate(initial);
            return Row("200,*",sidebar,right);
        }

        private void Navigate(ModelPage page)
        {
            try
            {
                if (_operation == null) Message(_flmActive && page != ModelPage.Flm
                    ? T("FLM 작업 중 · FLM 관리에서 취소할 수 있습니다.","FLM running. Cancel in FLM manager.") : "");
                var view = page switch
                {
                    ModelPage.Flm => FlmPage(),
                    ModelPage.Defaults => _defaults,
                    ModelPage.Remote => _remotePage ??= RemotePage(),
                    ModelPage.External => _external,
                    ModelPage.Instances => Instances(),
                    ModelPage.LocalApi => LocalApi(),
                    ModelPage.Runtimes => RuntimePage(),
                    ModelPage.Explore => _explore ??= Explore(),
                    _ => _library ??= Library()
                };
                _content.Content = view;
                _page = page;
                foreach (var pair in _links) pair.Value.Classes.Set("selected",pair.Key == page);
            }
            catch { Message(T("설정을 열 수 없습니다. 모델 폴더를 확인하세요.","Could not open settings. Check the model folder.")); }
        }

        private async Task Manage(ManagedEngineConfig? seed = null, bool reviewFlm = false, MlxLaunch? reference = null)
        {
            var picked = await _main.ShowEngineAsync(_win, EngineUse.Both, seed, reviewFlm, reference);
            if (_closed) return;
            if (picked != null) { _apply(picked); Navigate(ModelPage.Defaults); }
            else if (_page is ModelPage.Instances or ModelPage.LocalApi) Navigate(_page);
        }

        private Control Instances()
        {
            var panel = Section(T("로드된 인스턴스","Loaded instances"),
                T("이 앱에서 시작한 엔진만 표시합니다. 한 번에 하나만 로드할 수 있습니다.",
                  "Only engines started by this app appear here. One model can run at a time."));
            var commands = _main.EngineCommands;
            var current = commands.Status();
            var status = _ui.Text(current == null ? T("실행 중인 모델 없음","No model running") :
                T("실행 중","Running") + $"   ·   {current.Kind}   ·   {EngineAddress(current)}",16,bold:true);
            status.Name = "InstanceStatus";
            var card = new StackPanel { Spacing = 9, Children = { status } };
            if (commands.MlxDiagnostic() is { } report)
            {
                var diagnostic = _ui.Note(MlxDiagnosticText(_ui,report));
                diagnostic.Name = "InstanceMlxDiagnostic";
                card.Children.Add(diagnostic);
            }
            if (current != null)
            {
                var model = _main._engineConfig?.Model;
                card.Children.Add(_ui.Text(string.IsNullOrEmpty(model) ? current.ModelId : Path.GetFileName(model)));
                if (_main._engineConfig is { } config)
                    card.Children.Add(_ui.Note(T("컨텍스트","Context") + $"  {config.ContextSize:N0}"));
            }
            var workload = _ui.Note("");
            workload.Name = "InstanceWorkload";
            ObserveWorkload(workload, () => _main.LocalWorkloadText(_ui,commands));
            card.Children.Add(workload);
            var capacity = _ui.Note("");
            capacity.Name = "InstanceCapacity";
            ObserveCapacity(capacity,_ui,_main._readCapacity);
            card.Children.Add(capacity);
            panel.Children.Add(_ui.Card(card));
            panel.Children.Add(Buttons(ActionButton("InstanceRefresh",T("새로고침","Refresh"),() => Navigate(ModelPage.Instances)),
                AsyncButton("InstanceManage",current == null ? T("모델 로드","Load model") :
                    T("선택 또는 정지","Select or stop"),() => Manage(),"primary")));
            return new ScrollViewer { Content = panel };
        }

        private Control LocalApi()
        {
            _apiStatus.Children.Clear();
            var current = _main.EngineCommands.Status();
            var endpoint = current == null ? T("내부 엔진 정지됨","Internal engine stopped") :
                EngineAddress(current,api:true);
            var endpointLabel = _ui.Text(endpoint,15,bold:true);
            endpointLabel.Name = "LocalApiEndpoint";
            _apiStatus.Children.Add(endpointLabel);
            _apiStatus.Children.Add(_ui.Note(T("별도 nflux API 서버 및 외부 공개는 지원하지 않습니다.",
                "A standalone nflux API server and public access are unavailable.")));
            if (_api != null) return _api;
            var panel = Section(T("로컬 모델 API","Local model API"),
                T("GGUF·FLM은 내부 포트, MLX는 비공개 표준 입출력을 사용합니다. 별도 서버 공개와 포트 변경은 지원하지 않습니다.",
                    "GGUF and FLM use loopback. MLX uses private stdio. Publishing a server and changing the port are unavailable."));
            panel.Children.Add(_ui.Card(_apiStatus));
            panel.Children.Add(ActionButton("LocalApiRefresh",T("상태 새로고침","Refresh status"),() => Navigate(ModelPage.LocalApi)));
            panel.Children.Add(_ui.Text(T("기존 로컬 서버 연결","Connect an existing local server"),16,bold:true));
            panel.Children.Add(_ui.Note(T("모델 기본값에서 선택한 범위에 적용됩니다. 모델을 선택한 뒤 기본값에서 저장하세요.",
                "Uses the scope selected in Model defaults. Return there to save after choosing models.")));
            panel.Children.Add(_endpoint);
            panel.Children.Add(ActionButton("LocalApiDefaults",T("기본값 확인 및 저장 · 이동","Review and save defaults"),() => Navigate(ModelPage.Defaults),"primary"));
            return _api = new ScrollViewer { Content = panel };
        }
    }
}
