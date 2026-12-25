using Flux.Core;
using Flux.Core.Connections;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Flux.Core.RemoteNodes;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private IRemoteDevices? _remoteDevices;
    private IRemoteDevices Devices => _remoteDevices ??= new RemoteDevices();
    private readonly Dictionary<Guid,string> _serverPins = new(), _clientPins = new();
    private long _remoteRevision;
    private readonly TimeSpan _remoteRefreshInterval = TimeSpan.FromMinutes(1);
    internal MainWindow(IRemoteDevices devices) : this() => _remoteDevices = devices;
    internal MainWindow(IRemoteDevices devices, TimeSpan refreshInterval) : this(devices) =>
        _remoteRefreshInterval = refreshInterval;

    private static bool VerifiedOnline(RemoteNodeInfo node) =>
        node.State == RemoteNodeState.Online && node.LastChecked is { } at &&
        DateTimeOffset.UtcNow - at <= TimeSpan.FromMinutes(2);

    private static string Unavailable() => UiLocale.F(
        "원격 모델을 사용할 수 없습니다. 원격 기기에서 승인과 온라인 상태, 별칭을 확인하세요.",
        "Remote model unavailable. Check approval, online status and alias in Remote devices.");

    private RemoteNodeInfo? Online(RemoteModelTarget? target) => target == null ? null :
        _remoteDevices?.List().FirstOrDefault(n => n.NodeId == target.NodeId && _clientPins.ContainsKey(n.NodeId)
            && VerifiedOnline(n) && n.Models.Contains(target.ModelId,StringComparer.Ordinal));

    private string DisplayModel(string model)
    {
        if (!RemoteReference.IsRemote(model)) return ModelReference.Display(model);
        var target = RemoteReference.Decode(model);
        var node = Online(target);
        return node == null ? UiLocale.F("원격 연결 확인 필요","Check remote connection") + " · " + target?.ModelId
            : $"{node.Name} · {target!.ModelId}";
    }

    private async Task<string?> PickRemoteModelAsync(Window owner)
    {
        var ui = new FeatureUi(UiLocale.Instance.English);
        var win = Dialog(UiLocale.F("원격 모델 선택","Choose remote model"),510,365);
        var nodes = Devices.List().Where(n => VerifiedOnline(n) && _clientPins.ContainsKey(n.NodeId)
            && n.Models.Count > 0).ToArray();
        var devices = new ComboBox { Name="RemoteTargetDevices", HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=nodes.Select(n => $"{n.Name} · {n.Endpoint}").ToArray() };
        var models = new ComboBox { Name="RemoteTargetModels", HorizontalAlignment=HorizontalAlignment.Stretch };
        var use = ui.Button(UiLocale.F("선택","Use model"),"primary");
        use.Name="RemoteTargetUse";
        use.IsEnabled=false;
        var cancel = ui.Button(UiLocale.T("취소"),"ghost");
        var note = ui.Note(nodes.Length == 0 ? Unavailable() : UiLocale.F(
            "LIVE에서만 사용합니다. 실행 전에 전송 대상을 확인합니다.",
            "LIVE only. Review destinations before sending."));
        devices.SelectionChanged += (_,_) => {
            models.ItemsSource = devices.SelectedIndex < 0 ? null : nodes[devices.SelectedIndex].Models;
            models.SelectedIndex = -1;
            use.IsEnabled = false;
        };
        models.SelectionChanged += (_,_) => use.IsEnabled = models.SelectedItem is string;
        cancel.Click += (_,_) => win.Close();
        use.Click += (_,_) => {
            if (devices.SelectedIndex < 0 || models.SelectedItem is not string alias) return;
            var target = new RemoteModelTarget(nodes[devices.SelectedIndex].NodeId,alias);
            if (Online(target) == null) { note.Text = Unavailable(); return; }
            win.Close(RemoteReference.Encode(target));
        };
        win.Content = new StackPanel { Margin=new Thickness(24), Spacing=14, Children={
            ui.Field(UiLocale.F("실행 기기","Run on"),devices),
            ui.Field(UiLocale.F("모델 별칭","Model alias"),models),note,Buttons(cancel,use) } };
        return await win.ShowDialog<string?>(owner);
    }

    private sealed partial class ModelCenter
    {
        private Control? _remotePage;
        private Expander ShareGuide()
        {
            var help = new SelectableTextBlock
            {
                Name = "RemoteShareHelp", Text = "nflux-node help", FontSize = 14,
                Foreground = Brush("#B3CDFF")
            };
            var steps = new SelectableTextBlock
            {
                Name = "RemoteShareSteps", FontSize = 13, LineHeight = 20,
                Foreground = Brush("#CDD0D6"), TextWrapping = TextWrapping.Wrap,
                Text = T(
                    """
                    1. 공유할 기기에서 고유한 서버 ID(GUID), 사설 IP, 포트와 모델 별칭을 정하세요. GGUF, Windows FLM 또는 지원되는 Mac MLX-LM 모델 하나를 시작합니다.

                    2. 두 기기에 OS가 신뢰하는 서로 다른 서버용·클라이언트용 인증서가 필요합니다. 서버 인증서에는 선택한 IP가 포함돼야 합니다. 서버에 클라이언트 공개 인증서만 DER(.cer 또는 .der)로 전달하고, 두 인증서의 SHA-256 지문을 별도 경로로 대조하세요. 개인 키와 암호는 공유하지 마세요.

                    3. 도움말에 따라 모델, 클라이언트와 수신 연결을 각각 승인해 공유를 시작하세요. 공유 중에는 같은 콘솔에서 status로 상태를 확인하고 stop으로 종료합니다. 선택적으로 --approve-discovery를 사용해 동일 IPv4 LAN에서 발견될 수 있습니다.

                    4. 요청할 기기의 ‘원격 기기’에 같은 서버 ID, 사설 IP, 포트와 서버 지문을 등록하세요. 해당 클라이언트 인증서를 선택해 승인하고 상태를 확인한 뒤 협업방에서 모델 별칭을 선택하세요. 앱을 닫으면 등록과 신뢰 승인이 해제됩니다.
                    """,
                    """
                    1. On the host, choose a unique server ID (GUID), private IP, port and model alias. The node starts one GGUF, Windows FLM or supported Mac MLX-LM model.

                    2. Use separate OS-trusted server and client certificates. The server certificate must cover the chosen IP. Give the host only the public client certificate in DER format (.cer or .der). Verify both SHA-256 fingerprints through a separate channel. Never share private keys or passwords.

                    3. Follow the help to explicitly approve the model, client and listener. While sharing, use status in the same console to check the node and stop to end sharing. Optional --approve-discovery makes the node discoverable on the same private IPv4 LAN.

                    4. On the requesting device, register the same server ID, private IP, port and server fingerprint in Remote devices. Select and approve the matching client certificate, check status, then choose the model alias in the room. Registration and trust expire on app exit.
                    """)
            };
            return new Expander
            {
                Name = "RemoteShareGuide", IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch,
                Header = T("이 기기 모델 공유 설정 안내","How to share a model from this device"),
                Content = new StackPanel { Spacing = 8, Children =
                {
                    _ui.Note(T("공유할 기기에 별도 선택 패키지 nflux-node를 준비하세요. 아래 명령을 복사해 콘솔에서 도움말을 확인하세요.",
                        "Prepare the optional nflux-node package on the host. Copy this command into its console to view help.")),
                    help, steps
                }}
            };
        }

        private Control RemotePage()
        {
            var api = _main.Devices;
            var page = Section(T("원격 기기","Remote devices"),T(
                "앱을 닫으면 등록과 승인이 해제됩니다. 협업방에는 기기 ID와 모델 별칭만 남습니다.",
                "Registration and trust expire on app exit. Rooms keep only the device ID and alias."));
            page.Children.Add(LocalDeviceCard());
            var online = _ui.Note("");
            online.Name = "RemoteVerifiedDevices";
            var autoStatus = _ui.Note(T("승인 기기 자동 갱신 대기 중","Waiting to refresh approved devices"));
            autoStatus.Name = "RemoteAutoRefreshState";
            var refreshAll = _ui.Button(T("지금 새로고침","Refresh now"),"subtle");
            refreshAll.Name = "RemoteRefreshAll";
            page.Children.Add(_ui.Card(new StackPanel { Spacing=8, Children={
                _ui.Text(T("연결 검증된 nflux 기기","Verified nflux devices"),15,bold:true),online,
                _ui.Note(T("승인 기기만 1분마다 갱신 · 최근 2분 내 검증 기준",
                    "Approved devices refresh every minute · verified within 2 minutes")),
                autoStatus,refreshAll } }));
            ObserveWorkload(online, () =>
            {
                var verified = api.List().Where(n => VerifiedOnline(n) && _main._clientPins.ContainsKey(n.NodeId)).ToArray();
                return verified.Length == 0 ? T("연결 검증된 원격 기기 없음","No verified remote devices") :
                    string.Join("\n\n",verified.Select(n => $"{n.Name} · {n.Endpoint}\n" +
                        (n.Telemetry is {} ? RemoteDeviceTelemetryText(n) :
                            (n.Models.Count==0 ? T("추론 모델 없음 · 세션 전용 기기 가능","No inference model · may be a session-only host") :
                            string.Join(", ",n.Models) + " · " + T("사용량 미확인","Usage unknown")))));
            });
            var management = new StackPanel { Spacing=9 };
            var managePanel = new Expander { Name="RemoteConnectionManagement", IsExpanded=false,
                Header=T("기기 등록 및 연결 관리","Register and manage devices"), Content=management };
            page.Children.Add(managePanel);
            page.Children.Add(ShareGuide());
            TextBox Input(string key,string hint,int length)
            {
                var input = _ui.Entry(watermark:hint,maxLength:length);
                input.Name="Remote"+key;
                return input;
            }
            var name = Input("Name",T("기기 이름","Device name"),80);
            var id = Input("Id",T("호스트 기기 ID (GUID)","Host node ID (GUID)"),36);
            var ip = Input("Ip",T("사설 IP 주소","Private IP address"),45);
            var port = Input("Port",T("포트","Port"),5);
            var pin = Input("Pin",T("서버 인증서 SHA-256 지문","Server certificate SHA-256 fingerprint"),96);
            var nodes = new ListBox { Name="RemoteNodes",MinHeight=52,MaxHeight=140 };
            var aliases = new ListBox { Name="RemoteAliases",MinHeight=44,MaxHeight=125 };
            var state = _ui.Note("");
            state.Name="RemoteState";
            var status = _ui.Note("");
            status.Name="RemoteStatus";
            var usage = _ui.Note("");
            usage.Name="RemoteDeviceTelemetry";
            var receiveId = Input("ReceiveSessionId","Session ID",36);
            var receiveHash = Input("ReceiveSessionHash","SHA-256",64);
            var identity = Choice("RemoteIdentity");
            RemoteIdentity[] certificates = [];
            RemoteNodeInfo[] rows = [];
            Guid? Selected()
            {
                int i = nodes.SelectedIndex;
                return i >= 0 && i < rows.Length ? rows[i].NodeId : null;
            }
            RemoteNodeInfo? Current() => api.List().FirstOrDefault(n => n.NodeId == Selected());
            string Summary(RemoteNodeInfo n) => $"{n.Name} · {n.Endpoint}\n{n.NodeId}\nServer SHA-256 · {_main._serverPins[n.NodeId]}";
            bool Unchanged(RemoteNodeInfo reviewed,string pinAtReview,long revision) =>
                _main._remoteRevision == revision && Current() is {} now && now.NodeId == reviewed.NodeId &&
                now.Endpoint == reviewed.Endpoint && now.State == reviewed.State &&
                _main._serverPins.GetValueOrDefault(now.NodeId) == pinAtReview;
            CancellationTokenSource? pending = null;
            bool attached = false;
            int reviewing = 0;
            var refreshTimer = new DispatcherTimer { Interval = _main._remoteRefreshInterval };
            var autoDiscover = new CheckBox { Name="RemoteAutoDiscover", Content=T("자동 LAN 탐색 (1분마다)","Auto-discover on LAN (every minute)") };
            Button discovery = null!, reviewDiscovered = null!;
            CancellationTokenSource? discoveryPending = null;
            string IdleDiscovery() => T("공유를 켠 기기만 검색됩니다.","Only hosts with sharing enabled can reply.");
            var discoveryStatus = _ui.Note(IdleDiscovery());
            discoveryStatus.Name = "RemoteDiscoveryStatus";
            var discovered = new ListBox { Name="RemoteDiscovered",MinHeight=42,MaxHeight=125 };
            DiscoveredNode[] candidates = [];
            bool discoveredSelectionValid() => discovered.SelectedIndex>=0 && discovered.SelectedIndex<candidates.Length;
            async Task<bool> Confirm(string title,string detail,string action)
            {
                ++reviewing;
                try { return await _ui.ConfirmAsync(_win,title,detail,action); }
                finally { --reviewing; }
            }
            _win.Closed += (_,_) => { attached=false; refreshTimer.Stop(); pending?.Cancel(); discoveryPending?.Cancel(); };
            Button approve = null!, check = null!, revoke = null!, remove = null!, stop = null!, refreshUsage = null!, receive = null!;
            Guid? aliasOwner = null;
            bool updatingAliases = false;
            var useBoth = _ui.Button(T("주·보조 모델로 선택","Use for both models"),"primary");
            useBoth.Name = "RemoteUseBoth";
            var modelChoice = new StackPanel { Spacing=6, Children={
                _ui.Field(T("공개 모델 별칭","Published model aliases"),aliases),
                _ui.Note(T("LIVE 초안입니다. 기본값에서 적용 범위를 확인하고 저장하세요.",
                    "LIVE draft only. Review the scope in Defaults before saving.")),useBoth } };
            useBoth.Click += (_,_) =>
            {
                if (!attached || _closed || pending != null || reviewing != 0 || _page != ModelPage.Remote ||
                    aliasOwner is not Guid owner || owner != Selected() || aliases.SelectedItem is not string alias) return;
                var target = new RemoteModelTarget(owner,alias);
                if (_main.Online(target) == null)
                {
                    Draw();
                    status.Text = Unavailable();
                    return;
                }
                _apply(RemoteReference.Encode(target));
                Navigate(ModelPage.Defaults);
            };
            void UpdateChoice()
            {
                useBoth.IsEnabled = pending == null && aliasOwner is Guid owner && owner == Selected() &&
                    aliases.SelectedItem is string alias && _main.Online(new RemoteModelTarget(owner,alias)) != null;
            }
            aliases.SelectionChanged += (_,_) => { if (!updatingAliases) UpdateChoice(); };
            void Draw()
            {
                var node = Current();
                var enabled = node != null && node.State != RemoteNodeState.Disabled;
                var verified = node != null && VerifiedOnline(node) && _main._clientPins.ContainsKey(node.NodeId);
                var label = node?.State switch
                {
                    null => T("기기를 등록하거나 선택하세요.","Register or select a device."),
                    RemoteNodeState.Online => verified ?
                        (node!.Models.Count > 0 ? T("연결 가능 · 온라인","Available · Online") : T("온라인 · 공개 모델 없음","Online · No published models")) : T("검증 만료 · 다시 확인","Verification expired · recheck"),
                    RemoteNodeState.Disabled => identity.SelectedIndex < 0
                        ? T("승인 필요 · 인증서를 선택하세요.","Approval required · Choose a certificate.")
                        : T("승인 필요 · 양쪽 지문을 확인하세요.","Approval required · Verify both fingerprints."),
                    RemoteNodeState.Offline => T("연결 실패 · 호스트를 확인하고 다시 시도하세요.","Connection failed · Check the host and retry."),
                    RemoteNodeState.ApprovalRequired => T("호스트 승인 필요","Host approval required"),
                    RemoteNodeState.TimedOut => T("연결 실패 · 응답 시간 초과","Connection failed · Timed out"),
                    RemoteNodeState.InvalidResponse => T("연결 실패 · 유효하지 않은 응답","Connection failed · Invalid response"),
                    RemoteNodeState.Unchecked => T("승인됨 · 상태를 확인하세요.","Approved · Check status."),
                    _ => T("미확인","Unchecked")
                };
                state.Text = label + (node?.LastChecked is {} at ? $" · {at.ToLocalTime():g}" : "");
                var models = verified ? node!.Models : Array.Empty<string>();
                Guid? owner = verified ? node!.NodeId : null;
                if (owner != aliasOwner || !aliases.Items.Cast<string>().SequenceEqual(models))
                {
                    // A refresh must never silently switch an existing choice.
                    var sameDevice = owner == aliasOwner;
                    var previous = sameDevice ? aliases.SelectedItem as string : null;
                    updatingAliases = true;
                    try
                    {
                        aliasOwner = owner;
                        aliases.ItemsSource = models;
                        if (!sameDevice && models.Count == 1) aliases.SelectedIndex = 0;
                        else aliases.SelectedItem = previous != null && models.Contains(previous) ? previous : null;
                    }
                    finally { updatingAliases = false; }
                }
                modelChoice.IsVisible = models.Count > 0;
                UpdateChoice();
                approve.IsEnabled = node != null && !enabled && identity.SelectedIndex >= 0 && pending == null;
                check.IsEnabled = enabled && pending == null;
                receive.IsEnabled = enabled && pending == null;
                // Even if the last verified sample expired, the separately authenticated
                // usage route can revalidate a sharing host during long inference.
                refreshUsage.IsEnabled = node?.State == RemoteNodeState.Online && pending == null;
                usage.Text = RemoteDeviceTelemetryText(node);
                revoke.IsEnabled = enabled;
                remove.IsEnabled = node != null && pending == null;
                stop.IsVisible = pending != null;
                check.Content = node?.State is RemoteNodeState.Offline or RemoteNodeState.TimedOut or RemoteNodeState.InvalidResponse
                    ? T("다시 연결","Retry connection") : T("상태 확인","Check status");
                discovered.IsVisible = reviewDiscovered.IsVisible = candidates.Length > 0;
                nodes.IsEnabled = pending == null;
                discovery.IsEnabled = pending==null && discoveryPending==null;
                discovery.Classes.Set("primary", candidates.Length == 0);
                discovery.Classes.Set("subtle", candidates.Length > 0);
                reviewDiscovered.IsEnabled = pending==null && discoveryPending==null && discoveredSelectionValid();
                refreshAll.IsEnabled = pending == null && discoveryPending==null && api.List().Any(n =>
                    n.State != RemoteNodeState.Disabled && _main._clientPins.ContainsKey(n.NodeId));
            }
            async Task RefreshApproved()
            {
                if (!attached || _closed || pending != null || discoveryPending != null || reviewing != 0) return;
                var approved = api.List().Where(n => n.State != RemoteNodeState.Disabled &&
                    _main._clientPins.ContainsKey(n.NodeId)).Select(n => n.NodeId).ToArray();
                if (approved.Length == 0) return;
                using var op = new CancellationTokenSource(TimeSpan.FromSeconds(50));
                pending = op;
                Draw();
                autoStatus.Text = T("승인 기기 새로고침 중…","Refreshing approved devices…");
                async Task Probe(Guid id)
                {
                    try { await api.RefreshDeviceAsync(id,true,op.Token); }
                    catch { /* Revocation/removal or cancellation: registry controls trusted state. */ }
                }
                try
                {
                    // At most eight short independent probes; no unbounded fanout.
                    foreach (var batch in approved.Chunk(8))
                    {
                        if (op.IsCancellationRequested) break;
                        await Task.WhenAll(batch.Where(id => _main._clientPins.ContainsKey(id)).Select(Probe));
                    }
                    if (attached && !_closed)
                    {
                        var stamp = DateTime.Now.ToString("T");
                        autoStatus.Text = (op.IsCancellationRequested
                            ? T("새로고침 중단 · ","Refresh interrupted · ")
                            : T("마지막 갱신 시도 · ","Last refresh attempt · ")) + stamp;
                    }
                }
                finally
                {
                    pending = null;
                    if (attached && !_closed) Draw();
                }
            }
            refreshAll.Click += async (_,_) => { try { await RefreshApproved(); } catch
            { if (attached && !_closed) autoStatus.Text=T("새로고침 실패","Refresh failed"); } };
            refreshTimer.Tick += async (_,_) =>
            {
                try
                {
                    await RefreshApproved();
                    if(autoDiscover.IsChecked==true) await FindCandidates();
                }
                catch { if(attached && !_closed) autoStatus.Text=T("새로고침 실패","Refresh failed"); }
            };
            void RefreshNodes(Guid? select)
            {
                rows = api.List();
                nodes.ItemsSource = rows.Select(n => $"{n.Name} · {n.Endpoint}").ToArray();
                nodes.SelectedIndex = Array.FindIndex(rows,n => n.NodeId == select);
                Draw();
            }
            void ClearCandidates()
            {
                candidates=[];
                discovered.ItemsSource=null;
                discovered.SelectedIndex=-1;
                Draw();
            }
            async Task FindCandidates()
            {
                if (!attached || _closed || pending != null || discoveryPending!=null || reviewing != 0) return;
                using var op=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                discoveryPending=op;
                ClearCandidates();
                var searching = T("같은 LAN 검색 중…","Searching LAN…");
                discoveryStatus.Text = searching;
                try
                {
                    var hints=RemoteDiscovery.FilterCandidates(await api.DiscoverAsync(op.Token));
                    if(op.IsCancellationRequested || !attached || _closed) return;
                    // Never alter a previously approved registration on the basis of
                    // an advertisement. Suppress already-known IDs, endpoints and pins,
                    // including conflicting (potentially spoofed) advertisements.
                    var registered=api.List();
                    candidates=hints.Where(c=>!registered.Any(n=>n.NodeId==c.NodeId ||
                        n.Endpoint==$"https://{c.Address}:{c.Port}/" ||
                        _main._serverPins.GetValueOrDefault(n.NodeId)==c.ServerSha256)).ToArray();
                    discovered.ItemsSource=candidates.Select(c => $"nflux · {c.Address}:{c.Port}").ToArray();
                    if (candidates.Length == 1 && autoDiscover.IsChecked != true) discovered.SelectedIndex = 0;
                    discoveryStatus.Text=candidates.Length == 0 ?
                        T("새 nflux 응답 없음 · 공유 서비스가 켜져 있어야 합니다.","No new nflux replies · sharing service must be running.") :
                        T("발견 · 승인 필요 · 기기를 선택해 지문을 확인하세요.","Found · Approval required. Review the device fingerprint.");
                }
                catch
                {
                    if (!op.IsCancellationRequested && attached && !_closed)
                        discoveryStatus.Text=T("검색 실패 · LAN 연결을 확인하세요.","Search failed · Check your LAN.");
                }
                finally
                {
                    discoveryPending=null;
                    if (attached && !_closed)
                    {
                        if (op.IsCancellationRequested && discoveryStatus.Text == searching)
                            discoveryStatus.Text=T("검색 시간 초과 · 다시 검색하세요.","Search timed out · Try again.");
                        Draw();
                    }
                }
            }
            discovery=AsyncButton("RemoteDiscover",T("LAN 검색","Search LAN"),FindCandidates,"primary");
            autoDiscover.IsCheckedChanged += async (_,_) =>
            {
                if(autoDiscover.IsChecked==true && attached && !_closed)
                {
                    await FindCandidates();
                }
                else
                {
                    discoveryPending?.Cancel(); ClearCandidates();
                    discoveryStatus.Text=IdleDiscovery();
                }
            };
            void Prefill()
            {
                if(pending!=null || discoveryPending!=null || !discoveredSelectionValid()) return;
                var selected=candidates[discovered.SelectedIndex];
                if(api.List().Any(n=>n.NodeId==selected.NodeId || n.Endpoint==$"https://{selected.Address}:{selected.Port}/" ||
                    _main._serverPins.GetValueOrDefault(n.NodeId)==selected.ServerSha256))
                { status.Text=T("이미 등록된 정보와 충돌합니다. 다시 탐색하세요.","Conflicts with existing registration. Discover again."); return; }
                name.Text="nflux "+selected.Address;
                id.Text=selected.NodeId.ToString("D");
                ip.Text=selected.Address.ToString();
                port.Text=selected.Port.ToString();
                pin.Text=selected.ServerSha256;
                managePanel.IsExpanded=true;
                Dispatcher.UIThread.Post(() => { if (attached && !_closed && managePanel.IsExpanded) name.BringIntoView(); },
                    DispatcherPriority.Loaded);
                status.Text=T("발견 정보 입력됨 · 실제 기기에서 지문을 검증한 후 등록하세요.",
                    "Discovery filled fields · verify the fingerprint on the actual host before registering.");
            }
            reviewDiscovered=ActionButton("RemoteReviewDiscovered",T("선택 기기 연결 검토","Review selected device"),Prefill,"primary");
            reviewDiscovered.IsEnabled=false;
            discovered.SelectionChanged+=(_,_)=>Draw();
            page.Children.Insert(2,_ui.Card(new StackPanel{ Spacing=8,Children={
                _ui.Text(T("같은 LAN의 nflux 찾기","Find nflux on this LAN"),15,bold:true),
                _ui.Note(T("사설 LAN에 검색 요청만 보냅니다. 연결에는 별도 승인이 필요합니다.",
                    "Sends a discovery request on your private LAN. Connecting requires separate approval.")),
                Row("Auto,*",discovery,autoDiscover),discoveryStatus,discovered,reviewDiscovered,
                new Expander { Name="RemoteDiscoveryDetails",Header=T("검색 범위","Discovery details"),
                    Content=_ui.Note(T("같은 IPv4 사설 LAN에서 탐색을 허용한 nflux 공유 기기만 응답합니다. 응답은 미검증이며 자동 등록·로그인하지 않습니다.",
                        "Only nflux hosts allowing discovery on this private IPv4 LAN can reply. Replies are unverified. No automatic registration or login.")) }
            }}));
            var register = ActionButton("RemoteRegister",T("기기 등록","Register device"),() => {
                if (pending != null) return;
                try
                {
                    var address = (ip.Text ?? "").Trim();
                    if (!IPAddress.TryParse(address,out var parsed) || !string.Equals(parsed.ToString(),address,StringComparison.OrdinalIgnoreCase)
                        || !ushort.TryParse(port.Text,out var p) || p == 0) throw new ArgumentException();
                    var fingerprint = (pin.Text ?? "").Replace(":","").Replace(" ","");
                    var node = api.Register(Guid.Parse(id.Text ?? ""),name.Text ?? "",
                        $"https://{(address.Contains(':') ? "["+address+"]" : address)}:{p}",fingerprint);
                    _main._serverPins[node.NodeId] = fingerprint.ToUpperInvariant();
                    candidates=candidates.Where(c=>c.NodeId!=node.NodeId && node.Endpoint!=$"https://{c.Address}:{c.Port}/" &&
                        c.ServerSha256!=fingerprint.ToUpperInvariant()).ToArray();
                    discovered.ItemsSource=candidates.Select(c=>$"nflux · {c.Address}:{c.Port}").ToArray();
                    discovered.SelectedIndex=-1;
                    if (candidates.Length == 0) discoveryStatus.Text=T("등록 정보는 연결 관리에서 확인하세요.","Review registered devices in connection management.");
                    RefreshNodes(node.NodeId);
                    name.Text=id.Text=ip.Text=port.Text=pin.Text="";
                    status.Text="";
                }
                catch { status.Text=T("ID, 이름, 사설 IP, 포트, 지문과 중복 등록 여부를 확인하세요.",
                    "Check ID, name, private IP, port, fingerprint and duplicates."); }
            });
            var read = ActionButton("RemoteCertificates",T("인증서 조회","List certificates"),() => {
                identity.SelectedIndex=-1;
                identity.ItemsSource=null;
                certificates=[];
                try
                {
                    certificates=api.ListCertificates();
                    identity.ItemsSource=certificates.Select(c => $"{c.Name} · {c.Sha256}").ToArray();
                    status.Text=certificates.Length == 0 ? T("사용 가능한 클라이언트 인증서가 없습니다.","No eligible client certificates.") : "";
                }
                catch { status.Text=T("사용자 인증서 저장소를 읽을 수 없습니다.","Cannot read the user certificate store."); }
                Draw();
            });
            approve = AsyncButton("RemoteApprove",T("승인","Approve"),async () => {
                if (Current() is not { State:RemoteNodeState.Disabled } node || identity.SelectedIndex < 0) return;
                var cert = certificates[identity.SelectedIndex];
                var server = _main._serverPins[node.NodeId];
                var revision = _main._remoteRevision;
                if (!await Confirm(T("기기 승인","Approve device"),Summary(node)+
                    $"\nClient SHA-256 · {cert.Sha256}\n"+T("별도 경로로 양쪽 지문을 확인한 경우에만 승인하세요. 승인 후 이 탭이 열려 있으면 1분마다 연결과 집계 사용량만 확인합니다. 대화는 보내지 않습니다.",
                    "Approve only after independently verifying both fingerprints. Approval permits checks of connectivity and aggregate usage every minute while this tab is open. No conversation is sent."),T("승인","Approve")) || _closed || !Unchanged(node,server,revision) ||
                    identity.SelectedIndex < 0 || certificates[identity.SelectedIndex] != cert) return;
                try
                {
                    api.Enable(node.NodeId,cert.Sha256,true);
                    _main._clientPins[node.NodeId]=cert.Sha256;
                    ++_main._remoteRevision;
                    status.Text="";
                }
                catch { status.Text=T("인증서 신뢰 체인, 유효 기간과 개인 키 접근 권한을 확인하세요.",
                    "Check certificate trust, validity and private key access."); }
                Draw();
            });
            check = AsyncButton("RemoteCheck",T("상태 확인","Check status"),async () => {
                if (pending != null || Current() is not {} node || !_main._clientPins.TryGetValue(node.NodeId,out var client)) return;
                var server = _main._serverPins[node.NodeId];
                var revision = _main._remoteRevision;
                if (!await Confirm(T("기기 상태 확인","Check device status"),Summary(node)+
                    $"\nClient SHA-256 · {client}\n"+T("인증서로 연결해 공개 모델 목록을 요청합니다. 대화는 보내지 않습니다.",
                    "Connect with this certificate to request public aliases. No conversation is sent."),T("연결","Connect"))
                    || _closed || !Unchanged(node,server,revision) || _main._clientPins.GetValueOrDefault(node.NodeId) != client) return;
                using var op = new CancellationTokenSource();
                pending=op;
                status.Text=T("확인 중…","Checking…");
                Draw();
                try { await api.CheckAsync(node.NodeId,op.Token); if (!op.IsCancellationRequested) status.Text=""; }
                catch { if (!op.IsCancellationRequested) status.Text=T("상태 확인 실패","Status check failed"); }
                finally { pending=null; if (!_closed) Draw(); }
            });
            refreshUsage = AsyncButton("RemoteTelemetryRefresh",T("사용량 확인","Refresh usage"),async () => {
                if (pending != null || Current() is not {State:RemoteNodeState.Online} node ||
                    !_main._clientPins.TryGetValue(node.NodeId,out var client)) return;
                var server = _main._serverPins[node.NodeId];
                var revision = _main._remoteRevision;
                if (!await Confirm(T("원격 사용량 확인","Check remote usage"),Summary(node)+"\n"+
                    T("승인된 기기에 가용 메모리와 모델 처리·대기 요청 수만 묻습니다. 대화나 세션 이름은 전송하지 않습니다.",
                        "Request only available memory and model active/queued counts from this approved device. No conversation or session names are sent."),T("조회","Refresh"))
                    || _closed || !Unchanged(node,server,revision) || _main._clientPins.GetValueOrDefault(node.NodeId) != client) return;
                using var op = new CancellationTokenSource();
                pending=op;
                Draw();
                try
                {
                    var result=await api.RefreshTelemetryAsync(node.NodeId,true,op.Token);
                    if (!op.IsCancellationRequested) status.Text=result.Telemetry == null ?
                        T("사용량 미확인 · 구버전 또는 응답 없음","Usage unknown · older host or no response") : "";
                }
                catch { if (!op.IsCancellationRequested) status.Text=T("사용량 확인 실패","Usage check failed"); }
                finally { pending=null; if (!_closed) Draw(); }
            });
            receive = AsyncButton("RemoteReceiveSession",T("공유 세션 받기","Receive shared session"),async () =>
            {
                if (pending!=null || Current() is not {} node || !_main._clientPins.TryGetValue(node.NodeId,out var client)) return;
                if (!Guid.TryParseExact(receiveId.Text,"D",out var sessionId) || sessionId==Guid.Empty ||
                    receiveHash.Text is not { Length:64 } hash || !hash.All(char.IsAsciiHexDigit))
                { status.Text=T("정확한 세션 ID와 SHA-256을 입력하세요.","Enter the exact session ID and SHA-256."); return; }
                hash=hash.ToUpperInvariant();
                var server=_main._serverPins[node.NodeId];
                var revision=_main._remoteRevision;
                var selectedProject=_main._projectId;
                if (!await Confirm(T("공유 세션 요청 검토","Review session request"),
                    Summary(node)+$"\nClient SHA-256 · {client}\nSession ID · {sessionId:D}\nSHA-256 · {hash}\n"+T(
                        "승인된 기기에서 지정한 완료 대화 하나만 읽습니다. 아직 로컬 세션에는 반영하지 않습니다.",
                        "Read exactly this completed dialogue from the approved host. No local session is changed yet."),
                    T("받기","Fetch")) || _closed || !Unchanged(node,server,revision) ||
                    _main._clientPins.GetValueOrDefault(node.NodeId)!=client || _main._projectId!=selectedProject) return;
                using var op=new CancellationTokenSource();
                pending=op; Draw();
                try
                {
                    var snapshot=await api.FetchSessionAsync(node.NodeId,sessionId,hash,true,op.Token);
                    if (_closed || op.IsCancellationRequested) return;
                    // Even an overridden/test adapter cannot import a different revision.
                    if (snapshot.SessionId!=sessionId || snapshot.HeadSha256!=hash) throw new InvalidOperationException();
                    var target=_main.Handoff.TargetProject(selectedProject,snapshot);
                    var name=_main._service.Snapshot().Projects.Single(p=>p.Id==target).Name;
                    if (!await Confirm(T("가져올 공유 세션 확인","Review shared session import"),
                        T("로컬 프로젝트: ","Local project: ")+name+"\n"+T(
                            "같은 ID의 기존 대화가 정확히 일치하는 경우에만 추가합니다. 다른 분기, 오래된 사본 또는 다른 원본 ID는 거부합니다. 모델 설정은 복사하지 않습니다.",
                            "Append only if existing history is an exact prefix. Diverged or stale revisions are rejected. Model settings are not copied.")+
                        "\n\n"+ReviewHandoff(snapshot),T("가져오기","Import")) || _closed || op.IsCancellationRequested ||
                        _main._clientPins.GetValueOrDefault(node.NodeId)!=client || _main._projectId!=selectedProject) return;
                    var outcome=_main.Handoff.Import(target,snapshot,userApproved:true);
                    if (_main._closed) return;
                    _main._rooms.EnsureRoom(target);
                    _main._sharedTab=true;
                    _main._projectId=target;
                    _main.SwitchSession(snapshot.SessionId);
                    _main.SetNotice(outcome==HandoffOutcome.AlreadyCurrent ? T("이미 최신 공유 세션입니다.","Shared session already current.") :
                        T("공유 세션 가져오기 완료 · 로컬 모델로 계속 대화하세요.","Shared session imported. Continue using your local model."));
                    _win.Close();
                }
                catch { if (!op.IsCancellationRequested && !_closed) status.Text=T(
                    "세션을 받지 못했습니다. 정확한 지문·ID·리비전, 10분 공유 시간 또는 충돌을 확인하세요. 기존 대화는 덮어쓰지 않았습니다.",
                    "Could not receive session. Check fingerprints, ID, revision, 10-minute offer or conflicts. Existing history was not overwritten."); }
                finally { pending=null; if (!_closed) Draw(); }
            });
            stop = ActionButton("RemoteCancel",T("취소","Cancel"),() => { pending?.Cancel(); status.Text=T("취소됨","Cancelled"); });
            revoke = ActionButton("RemoteRevoke",T("승인 철회","Revoke"),() => {
                if (Current() is not {} node) return;
                pending?.Cancel();
                api.Disable(node.NodeId);
                _main._clientPins.Remove(node.NodeId);
                ++_main._remoteRevision;
                status.Text=T("승인이 철회되었습니다.","Approval revoked.");
                Draw();
            });
            remove = AsyncButton("RemoteRemove",T("삭제","Remove"),async () => {
                if (Current() is not {} node) return;
                var server = _main._serverPins[node.NodeId];
                var revision = _main._remoteRevision;
                if (!await Confirm(T("기기 삭제","Remove device"),
                    Summary(node),T("삭제","Remove")) || _closed || !Unchanged(node,server,revision)) return;
                api.Remove(node.NodeId);
                _main._serverPins.Remove(node.NodeId);
                _main._clientPins.Remove(node.NodeId);
                ++_main._remoteRevision;
                RefreshNodes(null);
            });
            nodes.SelectionChanged += (_,_) => { identity.SelectedIndex=-1; status.Text=""; Draw(); };
            identity.SelectionChanged += (_,_) => Draw();
            RefreshNodes(null);
            management.Children.Add(Row("2*,3*",name,id));
            management.Children.Add(Row("*,110",ip,port));
            management.Children.Add(Row("*,Auto",pin,register));
            management.Children.Add(_ui.Field(T("등록 정보 (오프라인·미승인 포함)","Saved connections (including offline & unapproved)"),nodes));
            management.Children.Add(state);
            management.Children.Add(_ui.Field(T("OS 사용자 인증서","OS user certificate"),Row("Auto,*",read,identity)));
            management.Children.Add(new WrapPanel { HorizontalAlignment=HorizontalAlignment.Right, ItemSpacing=8, LineSpacing=6, Children={ approve,check,refreshUsage,stop,revoke,remove } });
            management.Children.Add(status);
            management.Children.Add(modelChoice);
            management.Children.Add(_ui.Card(new StackPanel { Spacing=7,Children=
            {
                _ui.Text(T("공유된 세션 받기","Receive Shared sessions"),15,bold:true),
                _ui.Note(T("세션 전용 nflux-node share-session 기기를 등록하고 승인한 뒤 제공된 ID와 해시를 입력하세요. 모델 실행은 필요 없습니다.",
                    "Register and approve a session-only nflux-node share-session host, then enter its offered ID and hash. No model is required.")),
                _ui.Field("Session ID",receiveId),_ui.Field("SHA-256",receiveHash),receive
            }}));
            management.Children.Add(_ui.Card(usage));
            ObserveWorkload(usage,()=>RemoteDeviceTelemetryText(Current()));
            var view = new ScrollViewer { Content=page };
            view.AttachedToVisualTree += async (_,_) =>
            {
                attached=true; Draw(); refreshTimer.Start();
                if(autoDiscover.IsChecked==true) await FindCandidates();
            };
            view.DetachedFromVisualTree += (_,_) =>
            {
                attached=false; refreshTimer.Stop(); pending?.Cancel(); discoveryPending?.Cancel(); ClearCandidates();
                discoveryStatus.Text = IdleDiscovery();
            };
            return view;
        }
    }
}
