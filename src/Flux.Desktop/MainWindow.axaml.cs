using Flux.Desktop.Localization;
using Flux.Core.Connections;
using Flux.Core.Skills;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Flux.Core.RemoteNodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Flux.Core;
using Flux.Core.Providers;
using Flux.Core.Rooms;

namespace Flux.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly FluxService _service;
    private readonly Dictionary<Guid, string> _drafts = new();
    private readonly QueuedGoalStore? _queuedGoals;
    private (Guid Project, Guid Session, int Revision)? _queueOffer;
    private Guid _projectId;
    private Guid _sessionId;
    private string _notice = "";
    private readonly SessionModelPreferences _preferences = new(Program.ProfileFile("desktop-settings.json"),
        Program.ProfileFile("session-model-defaults.json"));
    private Guid? SelectedScope => _sessionId == Guid.Empty ? null : _sessionId;
    private ProviderSettings SelectedSettings => _preferences.Resolve(SelectedScope).Settings;
    private ProviderSettings? _shownModelDefaults;
    private bool _panelOpen;
    private bool _navigationOpen = true;
    private ApiConnectionRegistry? _apiRegistry;
    private ApiConnectionRegistry Registry => _apiRegistry ??= new ApiConnectionRegistry(Program.ProfileFile("connections.json"));
    private readonly RoomService _rooms;
    private readonly RoomService? _projectRooms;
    private RoomService ProjectRooms=>_projectRooms??throw new InvalidOperationException("Independent project room storage unavailable.");
    private readonly Dictionary<Guid,RoomWindow> _legacyWindows=new();
    private readonly Dictionary<Guid, RoomWindow> _windows = new();
    private bool _closed;
    private bool _refreshQueued;
    private Guid _lastProject;
    private RoomPhase? _lastPhase;
    private int _lastRevision;
    private Guid? _lastMessageId;
    private Guid? _lastDecision;
    private Guid? _shownFailure;
    private bool _reviewingRetry;
    private bool _showingWelcome;
    private RoomConfig? _shownConfig;
    private readonly Dictionary<Guid, TextBlock> _waitingLabels = new();
    private string _messageSignature = "";
    private (Guid Project,Guid Session)? _chatScrollContext;
    private int _chatScrollRequest;
    private int _messageLimit = 80;
    private string _navigationSignature = "";
    private readonly object _refreshLock = new();

    public MainWindow()
    {
        var dispatchGate=new RoomDispatchGate();
        _rooms=new RoomService(Program.ProfileFile("rooms.json"),dispatchGate);
        try{_projectRooms=new RoomService(Program.ProfileFile("project-rooms.json")??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FLUX2","project-rooms.json"),dispatchGate);}
        catch(IOException){}catch(UnauthorizedAccessException){}
        AvaloniaXamlLoader.Load(this);
        C<Button>("LanguageButton").IsVisible = true;
        C<Button>("LanguageButton").Click += (_, _) => UiLocale.Instance.Toggle();
        foreach (var name in new[] { "ApiRegistryButton", "SandboxButton", "SkillButton" })
            C<Button>(name).IsVisible = true;
        C<Button>("ApiRegistryButton").Click += async (_, _) => await OpenApiRegistryAsync();
        C<Button>("SkillButton").Click += async (_, _) => await OpenSkillsAsync(this);
        C<Button>("SandboxButton").Click += async (_, _) => await OpenSandboxAsync();
        C<Button>("StartupEngines").Click += async (_,_) => await OpenSettingsAsync(ModelPage.Runtimes);
        Opened += (_,_) => _initialProbe ??= ProbeOnOpenAsync();
        UiLocale.Instance.Changed += OnLanguageChanged;
        _service = new FluxService(Program.ProfileFile("state.json"));
        // A damaged queue file must never prevent ordinary conversation startup or be overwritten.
        try { _queuedGoals = new QueuedGoalStore(Program.ProfileFile("queued-goals.json")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        C<Button>("NewSessionButton").Click += (_, _) => CreateSession();
        C<Button>("EditSessionNameButton").Click += async (_, _) => await EditSessionIdentityAsync();
        C<Button>("LocalSessionsTab").Click += (_,_) => ShowSharedTab(false);
        C<Button>("SharedSessionsTab").Click += (_,_) => ShowSharedTab(true);
        C<Button>("MoveSharedSession").Click += async (_,_) => await MoveSharedSessionAsync();
        C<Button>("ExportSharedSession").Click += async (_,_) => await ExportSharedSessionAsync();
        C<Button>("ReceiveSharedSession").Click += async (_,_) => await OpenSettingsAsync(ModelPage.Remote);
        C<Button>("NewProjectButton").Click += async (_, _) => await AddProjectAsync();
        C<Button>("ProjectFolderButton").Click += async (_, _) => await OpenProjectFolderAsync();
        C<Button>("NavigationButton").Click += (_, _) => SetNavigation(!C<Border>("Navigation").IsVisible);
        C<Button>("ModelButton").Click += async (_, _) => await OpenSettingsAsync();
        var search = C<TextBox>("SessionSearch");
        search.TextChanged += (_, _) => FilterSessions();
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                search.Text = "";
                C<TextBox>("PromptBox").Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                var first = C<StackPanel>("SessionsPanel").Children.OfType<Button>().FirstOrDefault(b => b.IsVisible);
                first?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if (first != null) C<TextBox>("PromptBox").Focus();
                e.Handled = true;
            }
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!DesktopShortcuts.IsPrimary(e.KeyModifiers)) return;
            if (e.Key == Key.K)
            {
                SetNavigation(true);
                search.Focus();
                search.SelectAll();
            }
            else if (e.Key == Key.B) SetNavigation(!C<Border>("Navigation").IsVisible);
            else if (e.Key == Key.N) CreateSession();
            else return;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        C<Button>("SettingsButton").Click += async (_, _) => await OpenSettingsAsync(ModelPage.Explore);
        C<Button>("PanelButton").Click += (_, _) => TogglePanel();
        SizeChanged += (_, _) => UpdatePanelWidth();
        Activated += (_,_) => RenderDefaultRoute();
        C<Button>("SendButton").Click += async (_, _) => await SubmitAsync(false);
        C<Button>("QueueCancelButton").Click += (_, _) => CancelQueuedGoal();
        C<Button>("ReviseButton").Click += async (_, _) => await SubmitAsync(true);
        C<Button>("CancelButton").Click += (_, _) => Cancel();
        C<TextBox>("PromptBox").AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.Enter || !DesktopShortcuts.IsPrimary(e.KeyModifiers)) return;
            e.Handled = true;
            if (C<Button>("SendButton").IsEnabled)
                await SubmitAsync(false);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        C<Button>("RoomButton").Click += (_, _) => OpenRoom(legacy: _headerShowsSession);
        C<Button>("ProjectRoomButton").Click += (_, _) => OpenRoom();
        C<Button>("ReviewButton").Click += (_, _) => OpenRoom(legacy:true);
        C<Button>("ResumeButton").Click += async (_, _) => await ResumeFailedTurnAsync();
        Closing += OnEngineClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            SaveSelection();
            _probeLifetime.Cancel();
            _rooms.Changed -= OnChanged;
            if(_projectRooms!=null)_projectRooms.Changed-=OnChanged;
            _service.Changed-=OnChanged;
            UiLocale.Instance.Changed -= OnLanguageChanged;
            _remoteDevices?.Dispose();
            _apiRegistry?.Dispose();
        };
        var first = _service.Snapshot();
        if(_projectRooms!=null)foreach(var item in first.Projects.Where(p=>!p.IsPersonal))
            try{_projectRooms.EnsureProjectRoom(item.Id);}catch(IOException){}catch(UnauthorizedAccessException){}
        var selection = ResolveSelection(first, ReadSelection());
        _projectId = selection.ProjectId;
        _sessionId = selection.SessionId;
        _sharedTab = selection.Shared;
        if (_projectId != Guid.Empty) _rooms.EnsureRoom(_projectId);
        _rooms.Changed += OnChanged;
        if(_projectRooms!=null)_projectRooms.Changed+=OnChanged;
        _service.Changed+=OnChanged;
        SetNavigationLabels();
        Refresh();
    }

    private void UpdatePanelCaption()
    {
        C<Button>("PanelButton").Content = _panelOpen
            ? UiLocale.F("참여자 닫기", "Hide participants") : UiLocale.F("참여자", "Participants");
    }

    private void SetNavigationLabels()
    {
        UpdatePanelCaption();
        UpdateSharedSessionLabels();
        C<Button>("EditSessionNameButton").Content = UiLocale.F("이름표 / 세션 이름 수정", "Edit role tag / title");
        var modifier = DesktopShortcuts.Modifier;
        C<TextBox>("SessionSearch").Watermark = UiLocale.F("세션 검색    {0}+K", "Search sessions    {0}+K", modifier);
        C<TextBlock>("SearchEmpty").Text = UiLocale.F("일치하는 세션이 없습니다.", "No matching sessions.");
        ToolTip.SetTip(C<Button>("NavigationButton"), UiLocale.F("사이드바 전환 · {0}+B", "Toggle sidebar · {0}+B", modifier));
        ToolTip.SetTip(C<Button>("NewSessionButton"), UiLocale.F("새 세션 · {0}+N", "New session · {0}+N", modifier));
        ToolTip.SetTip(C<Button>("ModelButton"), UiLocale.F("모델 설정", "Model settings"));
    }

    private void FilterSessions()
    {
        var query = C<TextBox>("SessionSearch").Text?.Trim() ?? "";
        bool found = false;
        foreach (var row in C<StackPanel>("SessionsPanel").Children)
        {
            if (row is Button { Content: TextBlock title })
            {
                row.IsVisible = query.Length == 0 || title.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
                found |= row.IsVisible;
            }
            else row.IsVisible = query.Length == 0;
        }
        C<TextBlock>("SearchEmpty").IsVisible = query.Length > 0 && !found;
    }

    private Task OpenApiRegistryAsync() => OpenSettingsAsync(ModelPage.External);

    private async Task<string?> PickRegisteredModelAsync(Window owner)
    {
        var window = new ApiRegistryWindow(Registry, UiLocale.Instance.English, selectionMode: true, engineDialog: OpenEngineAsync);
        await window.ShowDialog(owner);
        return window.SelectedModelReference;
    }

    private SkillInfo[]? _proposalCatalog;
    private SkillProposalParseResult ParseSkillProposal(RoomMessage message, int revision)
    {
        if (_proposalCatalog is null)
        {
            using var web = new PublicUrlReadSkill();
            using var mcp = new McpListToolsSkill();
            _proposalCatalog = new SkillService([web, mcp]).List();
        }
        return SkillProposalParser.Parse(message, revision, _proposalCatalog);
    }

    private async Task ReviewProposalAsync(Guid projectId, Window owner, SkillProposal proposal,RoomService? roomSource=null)
    {
        var room = (roomSource??_rooms).Snapshot(projectId);
        var message = room.Messages.FirstOrDefault(m => m.Id == proposal.SourceMessageId);
        var fresh = message is null ? null : ParseSkillProposal(message, room.Revision);
        if (fresh?.Status != SkillProposalStatus.Ready || fresh.Proposal is not { } current ||
            current.SourceSha256 != proposal.SourceSha256 || current.Revision != proposal.Revision)
            throw new InvalidOperationException(UiLocale.F("이전 목표의 제안입니다. 현재 협업방을 다시 확인하세요.", "This suggestion is stale. Review the current collaboration room."));
        await OpenSkillsAsync(owner, current, projectId,roomSource);
    }

    private async Task OpenSkillsAsync(Window owner, SkillProposal? proposal = null, Guid? roomProject = null,RoomService? roomSource=null)
    {
        try
        {
            using var web = new PublicUrlReadSkill();
            using var mcp = new McpListToolsSkill();
            var registry = Registry;
            var service = new SkillService([web, mcp,
                new ImageDescribeAiSkill(registry), new ImageGenerateAiSkill(registry, Program.ProfileFile("skill-staging"))]);
            var expectedProject = roomProject ?? _projectId;
            var expectedSession = _sessionId;
            var expected = (roomSource??_rooms).Snapshot(expectedProject);
            var active = InProgress(expected.Phase);
            bool OnDraft(SkillDraftHandoff handoff)
            {
                if (_closed) return false;
                if (owner is RoomWindow roomOwner)
                    return roomOwner.AppendSkillDraft(proposal?.Revision ?? expected.Revision, active,
                        handoff.SkillId, handoff.Text);
                if (_projectId != expectedProject || _sessionId != expectedSession || _sessionId == Guid.Empty ||
                    CurrentQueuedGoal() != null) return false;
                var current = _rooms.Snapshot(expectedProject);
                if (current.Revision != expected.Revision || InProgress(current.Phase) != active ||
                    active && current.OriginSessionId != expectedSession) return false;
                var composer = C<TextBox>("PromptBox");
                if (!SkillDraftComposer.TryAppend(composer.Text, current.Goal, active, handoff.SkillId,
                    handoff.Text, UiLocale.Instance.English, out var draft)) return false;
                composer.Text = draft;
                composer.CaretIndex = draft.Length;
                composer.Focus();
                return true;
            }
            var window = new SkillWindow(service, UiLocale.Instance.English, registry,
                proposal?.SkillId, proposal?.Prefill, proposal?.DisplayOnly, OnDraft);
            await window.ShowDialog(owner);
        }
        catch (Exception ex) { SetNotice(UiLocale.F("스킬 실행 오류: {0}", "Skill error: {0}", ex.Message)); }
    }

    private async Task OpenSandboxAsync()
    {
        try { await new SandboxWindow(english: UiLocale.Instance.English,
            suggestedDestination: _service.GetValidProjectFolder(_projectId)).ShowDialog(this); }
        catch (Exception ex) { SetNotice(UiLocale.F("격리 작업 오류: {0}", "Sandbox error: {0}", ex.Message)); }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _messageSignature = "";
        _shownConfig = null;
        _shownProjectEntries=null;
        SetNavigationLabels();
        _notice = "";
        Refresh();
    }

    private T C<T>(string name) where T : Control =>
        this.FindControl<T>(name) ?? throw new InvalidOperationException($"UI control {name} not found");

    private static IBrush Brush(string value) => new SolidColorBrush(Color.Parse(value));
    private static TextBlock Label(string text, double size = 13, string foreground = "#E5E8EC",
        FontWeight weight = FontWeight.Normal) => new()
    {
        Text = text, FontSize = size, Foreground = Brush(foreground),
        FontWeight = weight, TextWrapping = TextWrapping.Wrap
    };

    private static Button NavButton(string text, bool selected, string? hint = null)
    {
        var control = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
        };
        control.Classes.Add("session");
        if (selected) control.Classes.Add("selected");
        if (hint is not null) ToolTip.SetTip(control, hint);
        return control;
    }

    private void OpenRoom(bool legacy=false,Guid? explicitProject=null)
    {
        var id=explicitProject??_projectId;
        try
        {
            var personal=_service.ProjectRoster(id).IsPersonal;
            bool dedicated=!legacy&&!personal;
            var windows=dedicated?_windows:_legacyWindows;
            var source=dedicated?ProjectRooms:_rooms;
            if(dedicated)
            {
                _service.EnsureProjectRoleTags(id);
                source.EnsureProjectRoom(id);
            }
            else source.EnsureRoom(id);
            if(windows.TryGetValue(id,out var existing))
            {
                if(existing.WindowState==WindowState.Minimized)existing.WindowState=WindowState.Normal;
                if(!dedicated&&id==_projectId)
                    existing.SetOriginSessionHint(_sessionId==Guid.Empty?null:_sessionId,C<TextBlock>("HeaderSubtitle").Text??"");
                existing.Activate();return;
            }
            var window=new RoomWindow(source,id,CreateRoomProvider,ParseSkillProposal,
                (owner,proposal)=>ReviewProposalAsync(id,owner,proposal,source),PickRegisteredModelAsync,
                dedicated?PrepareProjectRoomProviderAsync:PrepareRoomProviderAsync,
                ()=>_service.GetValidProjectFolder(id),PickRemoteModelAsync,DisplayModel,
                ()=>_service.Snapshot().Sessions.Where(s=>s.ProjectId==id).ToArray(),sessionId=>_service.EnsureSamplingSeed(sessionId),
                dedicated?_service:null,
                dedicated?()=>DisplayRoster(_service.ProjectRoster(id),source.Snapshot(id)):null,
                dedicated?moderator=>ConfigureProjectRoster(id,moderator):null,
                dedicated?()=>ConfigureProjectRoster(id,source.Snapshot(id).Config.ModeratorId):null,
                dedicated?()=>OpenRoom(legacy:true,explicitProject:id):null);
            var title=_service.Snapshot().Projects.Single(p=>p.Id==id).Name;
            if (!dedicated) window.SessionRun = SessionRun(id);
            window.SetProjectTitle(title);
            if(!dedicated&&id==_projectId)
                window.SetOriginSessionHint(_sessionId==Guid.Empty?null:_sessionId,C<TextBlock>("HeaderSubtitle").Text??"");
            window.Closed+=(_,_)=>windows.Remove(id);
            window.Show(this);windows.Add(id,window);
        }
        catch(Exception ex){SetNotice(UiLocale.T("협업방 열기 실패: ")+ex.Message);}
    }

    private RoomState ConfigureProjectRoster(Guid id,Guid moderator)
    {
        var source=ProjectRooms.Snapshot(id);
        if(InProgress(source.Phase)||source.CanContinue||source.Phase==RoomPhase.Interrupted)
            throw new InvalidOperationException(UiLocale.F("현재 협업을 종료한 뒤 다음 참여자를 준비하세요.","Resolve current collaboration before preparing the next roster."));
        _service.EnsureProjectRoleTags(id);
        var roster=_service.ProjectRoster(id);
        if(roster.IsPersonal||roster.Children.Length<2||roster.Children.Length>RoomService.MaxParticipants)
            throw new InvalidOperationException(UiLocale.F("실제 하위 세션 2~9명이 필요합니다. 개별 세션은 계속 사용할 수 있습니다.","Two to nine actual child sessions are required. Individual sessions remain available."));
        if(!roster.Children.Any(c=>c.SessionId==moderator))
            throw new InvalidOperationException(UiLocale.F("실제 참여자 중 중재자를 지정하세요.","Choose a moderator from actual participants."));
        var members=roster.Children.Select(child=>new RoomMember(child.SessionId,child.RoleTag??throw new InvalidOperationException("Missing role tag"),
            ExplicitSessionRosterModel(child.SessionId)??"unconfigured",
            child.Title)
            {BoundSessionId=child.SessionId,SamplingSeed=child.SamplingSeed??_service.EnsureSamplingSeed(child.SessionId)}).ToArray();
        ProjectRooms.Configure(id,new RoomConfig(members,moderator,RoomDecisionMode.UserApproval,source.Config.Members.Length==0&&members.Length>=3?2:source.Config.Rounds)
            {AutoRoster=true,DirectedDialogue=members.Length>=3,DependencyFollowup=source.Config.DependencyFollowup&&members.Length>=3});
        return ProjectRooms.Snapshot(id);
    }

    private string? ExplicitSessionRosterModel(Guid sessionId)
    {
        // The origin session's defaults must never masquerade as another role's selection.
        if (!_preferences.HasCustom(sessionId)) return null;
        var route=_preferences.Resolve(sessionId).Settings;
        return string.IsNullOrWhiteSpace(route.MainModel) || route.MainModel.Equals("demo",StringComparison.OrdinalIgnoreCase)
            ? null : route.MainModel;
    }

    private string DescribeRosterModel(Guid sessionId,string model)
    {
        if(!_preferences.HasCustom(sessionId)||!_preferences.Resolve(sessionId).Settings.Live)
            return UiLocale.F("세션 LIVE 미활성화","Session LIVE not enabled");
        if(ManagedLocalEngine.IsManagedModel(model))
            return _engine?.Current is {} current && current.RoomModel==model ? RoomProviderCaption.Managed(current.Kind)+" · "+UiLocale.F("로드됨 · 사용 시 검토","Loaded · reviewed on use") :
                UiLocale.F("로드되지 않음 · 대기","Not loaded · waiting");
        if(RemoteReference.IsRemote(model)) return UiLocale.F("원격 연결 · 독립 협업 미지원","Remote route · unavailable in independent collaboration");
        if(ModelReference.TryDecode(model,out var id,out _))
            return Registry.List().FirstOrDefault(c=>c.Id==id) is {} connection?RoomProviderCaption.Registered(connection)+" · "+
                (connection.RequiresToken&&!Registry.HasToken(id)?UiLocale.F("메모리 API 키 필요","RAM API key required"):UiLocale.F("호출 시 검토","Reviewed on use")):
                UiLocale.F("등록 API 연결 없음","Registered API connection missing");
        return UiLocale.F("직접 주소 모델 · 독립 협업 미지원","Direct-address model · unavailable in independent collaboration");
    }

    private static string ModelFor(RoomMember member, bool moderator, ProviderSettings settings) =>
        SessionModelPreferences.ModelFor(member.Model, moderator, settings);

    private IChatRoomProvider CreateRoomProvider() => _preferences.Global.Live
        ? throw new InvalidOperationException(UiLocale.F("LIVE 모델에는 연결 확인이 필요합니다.", "LIVE models require connection review."))
        : new RoomDemoProvider();

    // We freeze the chosen provider metadata for one approved turn sequence. A registry
    // edit cannot silently redirect an already approved room discussion to another host.
    private async Task<IChatRoomProvider?> PrepareRoomProviderAsync(Window owner, RoomState state, Guid? intendedSessionId)
    {
        if (InProgress(state.Phase) && state.OriginSessionId != intendedSessionId ||
            intendedSessionId is Guid scope && !_service.Snapshot().Sessions.Any(x => x.Id == scope && x.ProjectId == state.ProjectId))
            throw new InvalidOperationException(UiLocale.F("협업의 시작 세션이 일치하지 않습니다.", "The originating session does not match this room."));
        if (!BoundRolesCurrent(state))
            throw new InvalidOperationException(UiLocale.F("세션 이름표가 변경되었습니다. 협업방 참여 모델 설정을 다시 저장하세요.",
                "A session role tag changed. Re-save the collaboration team settings."));
        var route = _preferences.Resolve(intendedSessionId);
        var settings = route.Settings;
        if (!settings.Live)
        {
            if (state.Config.Members.Any(m => RemoteReference.IsRemote(m.Model)))
                throw new InvalidOperationException(UiLocale.F("원격 참여자를 사용하려면 LIVE를 선택하세요.","Select LIVE for remote participants."));
            return new RoomDemoProvider();
        }
        var revision = _remoteRevision;
        var targets = new Dictionary<Guid,RemoteModelTarget>();
        var token = route.LegacyToken;
        var known = Registry.List().ToDictionary(c => c.Id);
        var selected = new Dictionary<Guid,ApiConnection>();
        string? managed = null;
        bool directLocal=false;
        var external = new List<string>();
        foreach (var member in state.Config.Members)
        {
            var value = ModelFor(member, member.Id == state.Config.ModeratorId, settings);
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException(UiLocale.F("모델 ID를 지정하세요.", "Choose a model ID."));
            if (RemoteReference.IsRemote(value))
            {
                var target = RemoteReference.Decode(value);
                var node = Online(target) ?? throw new InvalidOperationException(Unavailable());
                targets.Add(member.Id,target!);
                external.Add($"{member.Name} · {target!.ModelId}\n{node.Name} · {node.Endpoint}\n{node.NodeId}\nServer SHA-256 · {_serverPins[node.NodeId]}\nClient SHA-256 · {_clientPins[node.NodeId]}");
                continue;
            }
            if (ManagedLocalEngine.IsManagedModel(value))
            {
                if (_engine?.Current?.RoomModel != value) throw new InvalidOperationException(ExpiredEngine());
                managed = value;
                continue;
            }
            if (!ModelReference.TryDecode(value, out var id, out var model))
            {
                if (value.StartsWith("api:", StringComparison.Ordinal)) throw new InvalidOperationException(UiLocale.F("등록 모델 참조가 올바르지 않습니다.", "Invalid registered model reference."));
                directLocal=true;
                continue; // local-only fallback validates its endpoint independently
            }
            if (!known.TryGetValue(id, out var connection)) throw new InvalidOperationException(UiLocale.F("등록 모델 연결을 찾을 수 없습니다.", "Registered model connection not found."));
            selected[id] = connection;
            if (!new Uri(connection.BaseUrl).IsLoopback)
                external.Add($"{member.Name} · {model}\n{connection.Name} · {connection.BaseUrl}");
        }
        if (state.Config.DirectedDialogue && targets.Count > 0)
            throw new InvalidOperationException(UiLocale.F("역할 간 직접 질문 모드는 현재 원격 기기 모델을 지원하지 않습니다.",
                "Direct role questions do not yet support remote-device models."));
        if (external.Count > 0)
        {
            string detail = UiLocale.F("현재 목표, 같은 세션에서 완료한 이전 대화의 일부, 이번 협업방의 공개 발언이 아래 서비스에 전송됩니다. 모델 API 비용이 발생할 수 있습니다. 파일·API 키는 자동 첨부되지 않습니다.", "Your current goal, a bounded part of this session's completed history, and this room's current public discussion will be sent to the following services. Model API charges may apply. Files and API keys are not attached automatically.")
                + "\n" + (route.ScopeId.HasValue ? UiLocale.F("모델 설정: 시작 세션 전용", "Model settings: originating session override")
                    : UiLocale.F("모델 설정: 전역 기본값", "Model settings: global defaults"))
                + "\n\n" + string.Join("\n\n", external);
            if (targets.Count > 0) detail = UiLocale.F(
                "원격 기기에 참여자 이름과 역할, 라운드 및 결정 방식도 전달됩니다.",
                "Remote devices also receive participant name, role, round and decision mode.") + "\n" + detail;
            var ui = new FeatureUi(UiLocale.Instance.English);
            if (!await ui.ConfirmAsync(owner, UiLocale.F("외부 모델 요청 확인", "Review external model request"), detail,
                targets.Count > 0 ? UiLocale.F("검토한 대상에 전송","Send to reviewed destinations") :
                UiLocale.F("외부 API로 전송", "Send to external APIs"))) return null;
        }
        // Modal dialogs on one window do not prevent changes from a different room.
        var current = _rooms.Snapshot(state.ProjectId);
        if (managed != null && _engine?.Current?.RoomModel != managed) throw new InvalidOperationException(ExpiredEngine());
        if (!_preferences.IsCurrent(intendedSessionId, route) ||
            current.Revision != state.Revision || current.Phase != state.Phase ||
            current.OriginSessionId != state.OriginSessionId ||
            intendedSessionId is Guid reviewedScope && !_service.Snapshot().Sessions.Any(x => x.Id == reviewedScope && x.ProjectId == state.ProjectId) ||
            current.Config.ModeratorId != state.Config.ModeratorId ||
            current.Config.Rounds != state.Config.Rounds ||
            current.Config.DecisionMode != state.Config.DecisionMode ||
            current.Config.DirectedDialogue != state.Config.DirectedDialogue ||
            !current.Config.Members.SequenceEqual(state.Config.Members) || !BoundRolesCurrent(current) ||
            selected.Any(pair => !Registry.List().Contains(pair.Value)))
            throw new InvalidOperationException(UiLocale.F("모델 또는 협업 상태가 변경되었습니다. 다시 검토하세요.", "Model or room settings changed. Review again."));
        if (targets.Count > 0 && (revision != _remoteRevision || targets.Values.Any(t => Online(t) == null)))
            throw new InvalidOperationException(Unavailable());
        var remote = targets.Count == 0 ? null : Devices.CreateRoomProvider(targets,true);
        return new LiveProvider(settings, token, Registry, selected, managed == null ? null : _engine,remote,targets,
            routeCaption:RoomProviderCaption.Approved(managed!=null,managed==null?null:_engine?.Current?.Kind,
                selected.Values,targets.Count>0,directLocal));
    }

    // The registered connection is selected by the explicit model reference in the room.
    // Legacy raw local IDs still route to the configured localhost provider.
    private sealed class LiveProvider(ProviderSettings settings, string token, ApiConnectionRegistry registry,
        IReadOnlyDictionary<Guid,ApiConnection> approvedConnections, ManagedLocalEngine? engine,
        IChatRoomProvider? remote, IReadOnlyDictionary<Guid,RemoteModelTarget> targets, bool strictExplicit=false,string? routeCaption=null) : IChatRoomProvider, IRoomWorkloadRoute, IRoomSamplingSeedSupport, IDisposable
    {
        private readonly RemoteRoomRouter _router = new(new RegisteredRoomProvider(registry,
            strictExplicit?new RejectRoomProvider():new LazyLocalProvider(settings.BaseUrl, token), true, approvedConnections) { ManagedEngine = engine },remote,targets);
        public string Name => routeCaption ?? RoomProviderCaption.Approved(false,null,[],false,false);
        // Weak request keys preserve exact successful-turn disposition without retaining prompts/history.
        private sealed record SeedReceipt(RoomSamplingSeedDisposition Disposition);
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RoomTurnRequest,SeedReceipt> _seedReceipts = new();
        public bool IsSamplingSeedUnsupported(RoomTurnRequest request) =>
            GetSamplingSeedDisposition(request) == RoomSamplingSeedDisposition.Unsupported;
        public RoomSamplingSeedDisposition GetSamplingSeedDisposition(RoomTurnRequest request) =>
            _seedReceipts.TryGetValue(request,out var receipt) ? receipt.Disposition : RoomSamplingSeedDisposition.Unconfirmed;
        public string? ResolveWorkloadModel(RoomTurnRequest request)
        {
            var model = ModelFor(request.Speaker, request.IsModerator, settings);
            return ManagedLocalEngine.IsManagedModel(model) || RemoteReference.IsRemote(model) ? model : null;
        }
        public async Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
        {
            var model = ModelFor(request.Speaker, request.IsModerator, settings);
            if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException(UiLocale.F("모델 ID를 지정하세요.", "Choose a model ID."));
            _seedReceipts.Remove(request);
            // The exact owned alias is immutable for this loaded engine; a route change fails closed.
            var capable = ManagedLocalEngine.IsManagedModel(model) && engine?.Current is { SupportsRequestSeed:true } current &&
                current.RoomModel == model;
            var answer = await _router.RespondAsync(request with { Speaker = request.Speaker with { Model = model } }, cancellationToken).ConfigureAwait(false);
            // Record only successful requests; never equate sending a seed with deterministic model output.
            if (request.SamplingSeed.HasValue)
                _seedReceipts.AddOrUpdate(request,new SeedReceipt(capable ? RoomSamplingSeedDisposition.Submitted : RoomSamplingSeedDisposition.Unsupported));
            return answer;
        }
        public void Dispose() => _router.Dispose();
    }

    private sealed class RejectRoomProvider : IChatRoomProvider
    {
        public string Name=>"Unavailable route";
        public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)
            =>Task.FromException<string>(new InvalidOperationException("Only explicitly approved managed or registered model routes are enabled."));
    }

    private sealed class LazyLocalProvider(string endpoint, string key) : IChatRoomProvider, IDisposable
    {
        private RoomOpenAiProvider? _provider;
        public string Name => "Local";
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken) =>
            (_provider ??= new RoomOpenAiProvider(endpoint, key)).RespondAsync(request, cancellationToken);
        public void Dispose() => _provider?.Dispose();
    }

    private void OnChanged()
    {
        lock (_refreshLock)
        {
            if (_refreshQueued) return;
            _refreshQueued = true;
        }
        Dispatcher.UIThread.Post(() =>
        {
            lock (_refreshLock) _refreshQueued = false;
            if (!_closed) RefreshRoom();
        });
    }

    private void SaveDraft()
    {
        if (_sessionId != Guid.Empty && !C<TextBox>("PromptBox").IsReadOnly)
            _drafts[_sessionId] = C<TextBox>("PromptBox").Text ?? "";
    }

    private void SwitchSession(Guid id)
    {
        C<TextBox>("SessionSearch").Text = "";
        if (_sessionId != id || id == Guid.Empty)
        {
            SaveDraft();
            _sessionId = id;
            C<TextBox>("PromptBox").Text = CurrentQueuedGoal()?.Goal ?? _drafts.GetValueOrDefault(id, "");
            _messageSignature = "";
            _messageLimit = 80;
        }
        _notice = "";
        Refresh();
    }

    private async void CreateSession() => await EditSessionIdentityAsync(create: true);

    private async Task AddProjectAsync()
    {
        try
        {
            var input = new TextBox { Name = "ProjectName", Watermark = UiLocale.T("예: 개인 AI 연구"), MaxLength = 90 };
            var win = Dialog(UiLocale.T("새 프로젝트"), 440, 242);
            var cancel = MakeButton(UiLocale.T("취소"), "ghost");
            var create = MakeButton(UiLocale.T("만들기"), "primary");
            create.Name = "ProjectCreate";
            var error = Label("", 12, "#FFB5A9");
            error.Name = "ProjectNameError";
            void Create()
            {
                var value = input.Text?.Trim();
                if (!string.IsNullOrWhiteSpace(value)) { win.Close(value); return; }
                error.Text = UiLocale.F("프로젝트 이름을 입력하세요.", "Enter a project name.");
                input.Focus();
            }
            win.Opened += (_, _) => input.Focus();
            cancel.Click += (_, _) => win.Close((string?)null);
            create.Click += (_, _) => Create();
            input.TextChanged += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(input.Text)) error.Text = "";
            };
            input.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                Create();
            };
            win.Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 12,
                Children = { Label(UiLocale.T("프로젝트 이름"), 18, "#E5E8EC", FontWeight.SemiBold), input,
                    error, Buttons(cancel, create) }
            };
            var name = await win.ShowDialog<string?>(this);
            if (string.IsNullOrWhiteSpace(name)) return;
            var pid = _service.CreateProject(name);
            _rooms.EnsureRoom(pid);
            try{_projectRooms?.EnsureProjectRoom(pid);}catch(IOException){}catch(UnauthorizedAccessException){}
            var session = _service.CreateSession(pid, "새 대화", _service.SuggestRoleTag(pid));
            _sharedTab = false;
            _projectId = pid;
            SwitchSession(session);
        }
        catch (Exception ex) { Refresh(); SetNotice(UiLocale.T("프로젝트 생성 실패: ") + ex.Message); }
    }

    private async Task OpenProjectFolderAsync()
    {
        var project = _service.Snapshot().Projects.FirstOrDefault(p => p.Id == _projectId);
        if (project is null) return;
        var win = Dialog(UiLocale.F("프로젝트 폴더 연결", "Link project folder"), 480, 288);
        var heading = Label(project.Name, 18, "#E5E8EC", FontWeight.SemiBold);
        heading.MaxLines = 1;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        var linked = Label(project.WorkspaceFolder ?? UiLocale.F("연결된 폴더 없음", "No linked folder"), 13, "#A5B0BE");
        linked.Name = "LinkedFolderPath";
        linked.MaxLines = 2;
        linked.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(linked, project.WorkspaceFolder);
        var note = Label(UiLocale.F("선택한 로컬 폴더 경로만 저장합니다. 파일을 읽거나 모델에 보내지 않으며, 격리 작업에서 반영 위치로 제안될 뿐입니다.", "Only the selected local folder path is saved. Files are not read or sent to models; the folder is only suggested for sandbox promotion."), 12, "#A5B0BE");
        var error = Label("", 12, "#FFB5A9");
        var choose = MakeButton(UiLocale.F("폴더 선택", "Choose folder"), "primary");
        choose.Name = "ChooseProjectFolder";
        var clear = MakeButton(UiLocale.F("연결 해제", "Unlink"), "ghost");
        clear.Name = "ClearProjectFolder";
        clear.IsEnabled = project.WorkspaceFolder is not null;
        var close = MakeButton(UiLocale.F("닫기", "Close"), "ghost");
        close.Click += (_, _) => win.Close();
        var choosing = false;
        win.Closing += (_, e) => { if (choosing) e.Cancel = true; };
        choose.Click += async (_, _) =>
        {
            if (choosing) return;
            choosing = true;
            choose.IsEnabled = clear.IsEnabled = close.IsEnabled = false;
            error.Text = "";
            try
            {
                if (!win.StorageProvider.CanPickFolder)
                    throw new InvalidOperationException(UiLocale.F("폴더 선택 기능을 사용할 수 없습니다.", "Folder picker is unavailable."));
                var result = await win.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = UiLocale.F("기존 로컬 프로젝트 폴더 선택", "Select an existing local project folder"),
                    AllowMultiple = false
                });
                if (result.Count != 0)
                {
                    var folder = result[0].TryGetLocalPath();
                    if (folder is null)
                        throw new ArgumentException(UiLocale.F("로컬 폴더만 지원됩니다.", "Only local folders are supported."));
                    _service.SetProjectFolder(project.Id, folder);
                    choosing = false;
                    win.Close();
                }
            }
            catch (Exception ex) { error.Text = ex.Message; }
            finally
            {
                choosing = false;
                choose.IsEnabled = close.IsEnabled = true;
                clear.IsEnabled = project.WorkspaceFolder is not null;
            }
        };
        clear.Click += (_, _) =>
        {
            try { _service.SetProjectFolder(project.Id, null); win.Close(); }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        win.Content = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children =
            {
                new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    Content = new StackPanel { Spacing = 9, Children = { heading, linked, note, error } } },
                Buttons(clear, close, choose)
            }
        };
        Grid.SetRow(((Grid)win.Content).Children[1], 1);
        await win.ShowDialog(this);
        Refresh();
    }

    private void SelectProject(Guid id)
    {
        try { _rooms.EnsureRoom(id); }
        catch (Exception ex) { SetNotice(UiLocale.T("협업방 연결 실패: ") + ex.Message); return; }
        _projectId = id;
        var sessions = _service.Snapshot().Sessions.Where(s => s.ProjectId == id && s.IsShared == _sharedTab).ToArray();
        SwitchSession(PreferredSession(sessions));
    }

    private void Refresh()
    {
        try
        {
            var snapshot = _service.Snapshot();
            var project = snapshot.Projects.FirstOrDefault(p => p.Id == _projectId);
            if (project is null)
            {
                project = snapshot.Projects.FirstOrDefault();
                _projectId = project?.Id ?? Guid.Empty;
            }
            var visibleSessions = snapshot.Sessions.Where(s => s.ProjectId == _projectId && s.IsShared == _sharedTab).ToArray();
            var session = visibleSessions.FirstOrDefault(s => s.Id == _sessionId);
            if (session is null)
            {
                SaveDraft();
                _sessionId = PreferredSession(visibleSessions);
                session = visibleSessions.FirstOrDefault(s => s.Id == _sessionId);
                C<TextBox>("PromptBox").Text = CurrentQueuedGoal()?.Goal ?? _drafts.GetValueOrDefault(_sessionId, "");
            }
            _personalProject = project?.IsPersonal == true;
            if (session != null) _lastSessions[(_projectId, _sharedTab)] = session.Id;

            var projectsPanel = C<StackPanel>("ProjectsPanel");
            projectsPanel.Children.Clear();
            foreach (var p in snapshot.Projects)
            {
                var button = NavButton(p.Name, p.Id == _projectId, p.Name);
                var name = (TextBlock)button.Content!;
                button.Content = null;
                var folder = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                folder.Children.Add(new Avalonia.Controls.Shapes.Path
                {
                    Width = 17, Height = 16, Data = Geometry.Parse("M1,3 H7 L9,5 H16 V14 H1 Z"),
                    Stroke = Brush("#A9BDE3"), StrokeThickness = 1.4, VerticalAlignment = VerticalAlignment.Center
                });
                name.MaxWidth = 162;
                folder.Children.Add(name);
                button.Content = folder;
                button.Click += (_, _) => SelectProject(p.Id);
                projectsPanel.Children.Add(button);
            }
            C<TextBlock>("HeaderTitle").Text = project?.Name ?? UiLocale.T("워크스페이스");
            var folderButton = C<Button>("ProjectFolderButton");
            folderButton.IsEnabled = project is not null;
            var savedFolder = project?.WorkspaceFolder;
            C<TextBlock>("ProjectFolderLabel").Text = savedFolder is null
                ? UiLocale.F("+ 프로젝트 폴더 연결", "+ Link project folder")
                : UiLocale.F("▣ 폴더 · {0}", "▣ Folder · {0}", Path.GetFileName(savedFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            ToolTip.SetTip(folderButton, savedFolder is null
                ? UiLocale.F("기존 로컬 폴더 연결", "Link an existing local folder")
                : UiLocale.F("연결된 폴더 (클릭하여 변경 또는 해제): {0}", "Linked folder (click to change or unlink): {0}", savedFolder));
            RenderDefaultRoute();
            UpdateSharedSessionLabels();
            C<Button>("EditSessionNameButton").IsEnabled = session is not null;
            C<Button>("MoveSharedSession").IsEnabled = session is not null;
            C<Button>("ExportSharedSession").IsEnabled = session is not null && session.IsShared;
            C<Button>("ReceiveSharedSession").IsEnabled = project is not null;
            C<Button>("NewSessionButton").IsEnabled = project is not null;
            C<Button>("RoomButton").IsEnabled = project is not null;
            RefreshRoom(true, visibleSessions);
        }
        catch (Exception ex)
        {
            C<TextBlock>("ComposerStatus").Text = UiLocale.T("상태를 불러오지 못했습니다: ") + ex.Message;
        }
    }

    private string SessionTitle(SessionInfo session)
    {
        if (session.Title != "새 대화") return SessionRoleTag.Display(session.RoleTag, session.Title);
        var first = session.Messages.Concat(_rooms.SessionMessages(session.ProjectId, session.Id))
            .Where(m => m.Role == "user").OrderBy(m => m.CreatedAt).FirstOrDefault()?.Content;
        var firstLine = first?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        var title = string.IsNullOrWhiteSpace(firstLine) ? UiLocale.T("새 대화") :
            firstLine.Length > 42 ? firstLine[..42] + "…" : firstLine;
        return SessionRoleTag.Display(session.RoleTag, title);
    }

    private void DrawSessionNavigation(SessionInfo[] sessions, SessionInfo? selected)
    {
        var rows = sessions.Select(item => (Session: item, Title: SessionTitle(item),
            Queued: _queuedGoals?.Get(item.ProjectId, item.Id) != null)).ToArray();
        var signature = string.Join("|", rows.Select(row => $"{row.Session.Id}:{row.Title}:{row.Queued}")) + $"|{_sessionId}|{UiLocale.Instance.English}";
        if (signature != _navigationSignature)
        {
            _navigationSignature = signature;
            var panel = C<StackPanel>("SessionsPanel");
            panel.Children.Clear();
            foreach (var row in rows.Reverse())
            {
                var title = row.Title + (row.Queued ? UiLocale.F(" · 대기", " · Queued") : "");
                var button = NavButton(title, row.Session.Id == _sessionId, row.Title);
                button.Click += (_, _) => SwitchSession(row.Session.Id);
                panel.Children.Add(button);
            }
            if (rows.Length == 0) panel.Children.Add(Label(UiLocale.T("아직 세션이 없어요."), 12, "#A4A4AE"));
            FilterSessions();
        }
        C<TextBlock>("HeaderSubtitle").Text = selected is null ? UiLocale.T("프로젝트 협업방") : SessionTitle(selected);
    }

    private void DrawChat(SessionInfo? session)
    {
        var messages = session is null ? Array.Empty<MessageInfo>() : session.IsShared
            // Shared dialogue is ordered by authoritative revision, not cross-device wall clocks.
            ? _rooms.SessionMessages(session.ProjectId,session.Id)
            : session.Messages.Concat(_rooms.SessionMessages(session.ProjectId, session.Id))
                .GroupBy(m => m.Id).Select(group => group.First()).OrderBy(m => m.CreatedAt).ToArray();
        var signature = $"{_projectId}:{session?.Id}:{SelectedSettings.Live}:{UiLocale.Instance.English}:{_messageLimit}:" +
            string.Join(",", messages.Select(m => m.Id)) + ":" + session?.Job?.Error;
        if (_messageSignature == signature) return;
        _messageSignature = signature;
        var panel = C<StackPanel>("MessagesPanel");
        panel.Children.Clear();
        _showingWelcome = messages.Length == 0;
        if (_showingWelcome || session is null)
        {
            PrepareWelcome(session is not null);
            return;
        }
        if (messages.Length > _messageLimit)
        {
            var earlier = MakeButton(UiLocale.F("이전 대화 더 보기", "Show earlier messages"), "ghost");
            earlier.Click += (_, _) =>
            {
                if (_sessionId != session.Id || _projectId != session.ProjectId) return;
                ++_chatScrollRequest; // Explicit history navigation wins over queued auto-follow.
                _messageLimit += 80;
                DrawChat(session);
                C<ScrollViewer>("ChatScroll").Offset = default;
            };
            panel.Children.Add(earlier);
        }
        foreach (var message in messages.TakeLast(_messageLimit))
            panel.Children.Add(MessageCard(message));
        if (session.Job?.Error is { Length: > 0 } error)
            panel.Children.Add(Label(error, 12, "#E6B77D"));
    }

    private void PrepareWelcome(bool hasSession)
    {
        C<TextBlock>("WelcomeTitle").Text = UiLocale.F("무엇을 함께 할까요?", "What shall we work on?");
        RenderSetup();
        C<Button>("StartupEngines").IsVisible = hasSession;
        C<TextBlock>("WelcomeDetail").Text = !hasSession
            ? UiLocale.F("새 세션을 만들거나 기존 세션을 선택하세요.","Create or select a session.")
            : SelectedSettings.Live
            ? UiLocale.F("목표를 보내면 참여 모델이 의견을 나누고 중재자가 제안을 정리합니다.",
                "Your models discuss the goal and the moderator prepares a proposal.")
            : UiLocale.F("DEMO · 오프라인입니다. 모델 설정에서 LIVE로 전환할 수 있습니다.",
                "DEMO · Offline. Switch to LIVE in Model settings.");
        var suggestions = C<WrapPanel>("Suggestions");
        suggestions.Children.Clear();
        if (!hasSession) return;
        foreach (var item in new[] {
            (UiLocale.T("프로젝트 기획"), UiLocale.T("작은 로컬 AI 비서의 기능 요구사항과 초기 구현 계획을 정리해줘.")),
            (UiLocale.T("요구사항 비교"), UiLocale.T("실험용 모델 후보를 같은 기준으로 비교하는 평가 계획을 작성해줘.")),
            (UiLocale.T("문서 개선"), UiLocale.T("팀 프로젝트의 가상 요구사항을 명확한 체크리스트로 정리해줘."))
        })
        {
            var action = MakeButton(item.Item1, "suggestion");
            ToolTip.SetTip(action, item.Item2);
            action.Click += (_, _) =>
            {
                var input = C<TextBox>("PromptBox");
                var prefix = string.IsNullOrWhiteSpace(input.Text) ? "" : input.Text + Environment.NewLine;
                if (prefix.Length + item.Item2.Length > input.MaxLength)
                {
                    SetNotice(UiLocale.F("입력 길이 제한을 초과합니다.", "This would exceed the input limit."));
                    return;
                }
                input.Text = prefix + item.Item2;
                input.CaretIndex = input.Text.Length;
                input.Focus();
            };
            suggestions.Children.Add(action);
        }
    }

    private void ArrangeConversation(bool welcome, bool canRevise, bool active)
    {
        var dock = C<StackPanel>("ComposerDock");
        Grid.SetRow(dock, welcome ? 0 : 1);
        dock.VerticalAlignment = welcome ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        C<ScrollViewer>("ChatScroll").IsVisible = !welcome;
        C<StackPanel>("WelcomeHeading").IsVisible = welcome;
        C<WrapPanel>("Suggestions").IsVisible = welcome && !active;
        C<StackPanel>("RunningActions").IsVisible = canRevise;
        C<Button>("SendButton").IsVisible = !canRevise;
        C<TextBlock>("ShortcutHint").Text = active ? "" :
            UiLocale.F("{0} + Enter  전송", "{0} + Enter  Send", DesktopShortcuts.Modifier);
    }

    private Control MessageCard(MessageInfo message)
    {
        var user = string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase);
        var system = string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase);
        var outer = new StackPanel { Spacing = 7 };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var name = Label(user ? UiLocale.T("나") : system ? UiLocale.T("시스템") : UiLocale.T("nflux · 조정자"), 12,
            user ? "#B6C4D3" : "#B3CDFF", FontWeight.SemiBold);
        row.Children.Add(name);
        var timestamp = Label(message.CreatedAt.ToLocalTime().ToString("HH:mm"), 11, "#A1A1AB");
        timestamp.VerticalAlignment = VerticalAlignment.Center;
        timestamp.Margin = new Thickness(8, 0);
        Grid.SetColumn(timestamp, 1);
        row.Children.Add(timestamp);
        var copy = MakeButton(UiLocale.T("복사"), "ghost");
        copy.Padding = new Thickness(5, 2);
        copy.FontSize = 11;
        copy.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    await clipboard.SetTextAsync(message.Content);
            }
            catch (Exception ex) { SetNotice(UiLocale.T("복사 실패: ") + ex.Message); }
        };
        Grid.SetColumn(copy, 2); row.Children.Add(copy);
        var text = new SelectableTextBlock
        {
            Text = message.Content, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("#E4E7EB"), FontSize = 14, LineHeight = 23
        };
        outer.Children.Add(row);
        if (user)
        {
            outer.Children.Add(new Border
            {
                Background = Brush("#2A2B2F"), CornerRadius = new CornerRadius(16),
                Padding = new Thickness(16, 12), Child = text
            });
            outer.HorizontalAlignment = HorizontalAlignment.Right;
            outer.Margin = new Thickness(48, 0, 0, 0);
        }
        else
        {
            outer.Children.Add(text);
        }
        return outer;
    }

    private static bool InProgress(RoomPhase phase) =>
        phase is RoomPhase.WaitingForModel or RoomPhase.AwaitingUser;

    private void RefreshRoom(bool force = false, SessionInfo[]? visibleSessions = null)
    {
        try
        {
            var room = _rooms.Snapshot(_projectId);
            DrawRoomLinks(room);
            // Capture the reading position before rebuilding or remeasuring the transcript.
            // Force refreshes (settings/language/status) do not mean "jump to the end".
            var chat = C<ScrollViewer>("ChatScroll");
            var previousOffset = chat.Offset.Y;
            bool nearEnd = chat.Extent.Height - chat.Viewport.Height - previousOffset < 48;
            var context = (_projectId,_sessionId);
            bool contextChanged = _chatScrollContext != context;
            var oldMessageSignature = _messageSignature;
            // Participant turns affect room status only. Main sessions project goals and final decisions.
            var decision = room.Revisions.LastOrDefault()?.DecisionMessageId;
            if (force || _lastProject != _projectId || _lastRevision != room.Revision || _lastDecision != decision)
            {
                var sessions = visibleSessions ?? _service.Snapshot().Sessions.Where(s => s.ProjectId == _projectId && s.IsShared == _sharedTab).ToArray();
                var session = sessions.FirstOrDefault(s => s.Id == _sessionId);
                DrawSessionNavigation(sessions, session);
                if (_legacyWindows.TryGetValue(_projectId, out var viewer))
                    viewer.SetOriginSessionHint(session?.Id, C<TextBlock>("HeaderSubtitle").Text ?? "");
                DrawChat(session);
                _lastDecision = decision;
            }
            var waiting = room.Config.Members.FirstOrDefault(m => m.Id == room.WaitingForMemberId);
            var status = room.Phase switch
            {
                RoomPhase.WaitingForModel => UiLocale.F("{0} 응답 대기 중", "Waiting for {0}", waiting?.Name ?? UiLocale.T("참여자")),
                RoomPhase.AwaitingUser => UiLocale.T("중재자 제안 · 사용자 승인 대기"),
                RoomPhase.Completed => UiLocale.T("최종 결정 완료"),
                RoomPhase.Cancelled => UiLocale.T("협업 중지됨"),
                RoomPhase.Interrupted => UiLocale.T("협업이 중단되었습니다. 다시 전송하세요."),
                RoomPhase.Failed => UiLocale.T("협업 실패"),
                _ => UiLocale.T("입력 대기 중")
            };
            var lastMessage = room.Messages.LastOrDefault()?.Id;
            var changed = _lastProject != _projectId || _lastRevision != room.Revision ||
                (room.OriginSessionId == _sessionId && _shownFailure != room.FailedTurn?.Id) ||
                _lastPhase != room.Phase || (room.Phase != RoomPhase.WaitingForModel && _lastMessageId != lastMessage);
            _lastMessageId = lastMessage;
            if (changed) { _notice = ""; RenderDefaultRoute(); }
            _lastProject = _projectId;
            _lastPhase = room.Phase;
            _lastRevision = room.Revision;
            bool active = InProgress(room.Phase);
            bool ownsRevision = _sessionId != Guid.Empty && room.OriginSessionId == _sessionId;
            bool review = room.Phase == RoomPhase.AwaitingUser && ownsRevision;
            var failure = ownsRevision ? room.FailedTurn : null;
            _shownFailure = failure?.Id;
            var retry = C<Button>("ResumeButton");
            retry.IsVisible = failure != null;
            retry.IsEnabled = failure != null && !_reviewingRetry;
            if (failure != null)
            {
                retry.Content = UiLocale.F("실패한 차례부터 재개", "Retry failed turn");
                var cause = failure.Kind switch
                {
                    RoomTurnFailureKind.TokenLimit => UiLocale.F("출력 토큰 한도 도달", "Output token limit reached"),
                    RoomTurnFailureKind.EmptyFinalContent => UiLocale.F("빈 응답", "Empty response"),
                    RoomTurnFailureKind.Timeout => UiLocale.F("응답 시간 초과", "Response timed out"),
                    _ => status
                };
                status = UiLocale.F("{0}라운드 · {1} · {2}", "Round {0} · {1} · {2}", failure.Round, failure.MemberName, cause);
            }
            bool canChange = ownsRevision && (active || failure != null);
            var queued = CurrentQueuedGoal();
            bool blockedOther = !ownsRevision && QueuedGoalPolicy.IsBlocked(room);
            bool canQueue = queued == null && _queuedGoals != null &&
                QueuedGoalPolicy.CanQueue(room, _projectId, _sessionId);
            bool canStartQueued = queued != null &&
                QueuedGoalPolicy.CanStart(queued, room, _projectId, _sessionId);
            bool duplicate = queued != null && QueuedGoalPolicy.AlreadySubmitted(queued, room);
            _queueOffer = canQueue ? (_projectId, _sessionId, room.Revision) : null;
            var send = C<Button>("SendButton");
            send.Content = queued != null ? UiLocale.F("대기 목표 시작", "Start queued goal") :
                canQueue ? UiLocale.F("대기 등록", "Queue goal") : UiLocale.F("전송", "Send");
            send.IsEnabled = _sessionId != Guid.Empty &&
                (queued != null ? canStartQueued && !canChange : !canChange && (canQueue || !active && !blockedOther));
            var queueCancel = C<Button>("QueueCancelButton");
            queueCancel.Content = UiLocale.F("대기 취소", "Cancel queue");
            queueCancel.IsVisible = queueCancel.IsEnabled = queued != null;
            var composer = C<TextBox>("PromptBox");
            composer.IsReadOnly = queued != null || _sessionId == Guid.Empty;
            if (queued != null && composer.Text != queued.Goal) composer.Text = queued.Goal;
            C<Button>("ReviseButton").IsEnabled = canChange && queued == null;
            C<Button>("CancelButton").IsEnabled = canChange;
            composer.Watermark = _sessionId == Guid.Empty ? UiLocale.F("세션을 먼저 선택하세요.","Select a session first.")
                : canQueue ? UiLocale.F("다음 목표를 입력하고 대기 등록을 누르세요.","Enter the next goal and select Queue goal.")
                : queued != null ? UiLocale.F("저장된 대기 목표", "Saved queued goal") : failure != null
                ? UiLocale.F("목표를 수정하거나, 위의 재개 버튼으로 실패한 차례를 다시 시도하세요.",
                    "Enter a revised goal, or retry the failed turn above.")
                : active
                ? ownsRevision ? UiLocale.T("변경할 내용을 입력하고 목표 수정을 누르세요.")
                    : UiLocale.F("다른 세션에서 협업 중입니다. 세션 협업방에서 확인하세요.", "Another session is collaborating. Open the session room to review its progress.")
                : UiLocale.F("개별 세션 협업 · {0} 모드로 목표를 전송합니다.", "Send a goal to the session room · {0}.",
                    SelectedSettings.Live ? "LIVE" : "DEMO");
            var blockingReason = room.Phase switch
            {
                RoomPhase.AwaitingUser => UiLocale.F("중재자 제안 · 사용자 승인 대기", "Moderator proposal · awaiting user approval"),
                RoomPhase.Interrupted => UiLocale.F("이전 협업 중단 · 먼저 해결 필요", "Previous collaboration interrupted · resolve it first"),
                RoomPhase.Failed => UiLocale.F("실패한 차례 해결 대기", "Resolve the failed turn first"),
                _ => UiLocale.F("다른 세션의 협업 진행 중", "Collaboration active in another session")
            };
            C<TextBlock>("ComposerStatus").Text = _sessionId == Guid.Empty
                ? UiLocale.F("새 세션을 만들거나 기존 세션을 선택하세요.","Create or select a session.")
                : _notice.Length > 0 ? _notice :
                queued != null ? duplicate
                    ? UiLocale.F("이미 전송된 목표입니다. 대기 기록만 취소하세요.", "Goal already submitted. Cancel only the queue record.")
                    : canStartQueued
                        ? UiLocale.F("대기 목표 준비됨 · 직접 시작하면 모델 승인을 검토합니다.", "Queued goal ready · start it explicitly to review model approval.")
                        : room.Revision < queued.AfterRevision
                            ? UiLocale.F("협업 기록이 이전 상태입니다. 대기 기록을 확인하고 취소하세요.", "Room history is older than the queue. Review and cancel the queue record.")
                            : UiLocale.F("대기 목표 저장됨 · {0}", "Queued goal saved · {0}", blockingReason)
                : blockedOther && (canQueue || _queuedGoals == null) ? _queuedGoals == null
                    ? UiLocale.F("{0} · 대기 저장소를 사용할 수 없습니다.", "{0} · queue storage unavailable", blockingReason)
                    : UiLocale.F("{0} · 로컬 대기 등록 가능 (자동 실행 없음).", "{0} · queue locally (no automatic execution)", blockingReason)
                : ownsRevision ? status : UiLocale.T("입력 대기 중");
            var summary = ownsRevision && room.Phase is not (RoomPhase.Idle or RoomPhase.Completed);
            var messages = C<StackPanel>("MessagesPanel");
            ArrangeConversation(_showingWelcome && !summary, canChange, active || canChange || queued != null || blockedOther);
            if (canQueue || canStartQueued)
                C<TextBlock>("ShortcutHint").Text = UiLocale.F("{0} + Enter  {1}", "{0} + Enter  {1}",
                    DesktopShortcuts.Modifier, send.Content);
            messages.IsVisible = !summary || !_showingWelcome;
            C<Border>("RoomSummary").IsVisible = summary;
            if (summary)
            {
                C<TextBlock>("SummaryTitle").Text = SessionRun(room.ProjectId).Caption(room.Revision) + $" · REV {room.Revision:00}";
                C<SelectableTextBlock>("SummaryGoal").Text = room.Goal;
                C<SelectableTextBlock>("SummaryGoal").IsVisible = _showingWelcome;
                var result = room.Phase switch
                {
                    RoomPhase.Completed => room.FinalDecision,
                    RoomPhase.AwaitingUser => room.Proposal,
                    RoomPhase.Failed or RoomPhase.Interrupted or RoomPhase.Cancelled => room.Error,
                    _ => null
                };
                var output = C<SelectableTextBlock>("SummaryResult");
                if (output.Text != result) output.Text = result;
                output.IsVisible = !string.IsNullOrWhiteSpace(result);
                C<Button>("ReviewButton").Content = review ? UiLocale.T("제안 검토 및 결정") : UiLocale.T("발언 보기");
            }
            C<TextBlock>("SummaryStatus").Text = status;
            _chatScrollContext = context;
            bool transcriptChanged = oldMessageSignature != _messageSignature;
            if (contextChanged || (nearEnd && (transcriptChanged || changed)))
            {
                var request = ++_chatScrollRequest;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed || request != _chatScrollRequest || context != (_projectId,_sessionId)) return;
                    var scroll = C<ScrollViewer>("ChatScroll");
                    // A reader moving away after this update also wins over the queued follow.
                    if (!contextChanged && previousOffset - scroll.Offset.Y > 48) return;
                    if (_showingWelcome) scroll.Offset = default; else scroll.ScrollToEnd();
                }, DispatcherPriority.Background);
            }
            else if (!nearEnd)
                ++_chatScrollRequest; // Cancel a follow queued before the reader scrolled back.

            if (!_panelOpen) return;
            var roster=_service.ProjectRoster(_projectId);
            if(!roster.IsPersonal)
            {
                RefreshProjectParticipants(roster);
                return;
            }
            SetPersonalParticipantPanel();
            C<TextBlock>("RevisionLabel").Text = $"REV {room.Revision:00}";
            C<TextBlock>("GoalLabel").Text = ownsRevision ? room.Goal : UiLocale.T("아직 시작한 목표가 없습니다.");
            C<TextBlock>("GoalStatus").Text = status;
            string mode = room.Config.DecisionMode == RoomDecisionMode.UserApproval ? UiLocale.T("사용자 승인") : UiLocale.T("중재자 자율 결정");
            C<TextBlock>("RoomMode").Text = UiLocale.F("{0}  ·  {1}라운드", "{0}  ·  {1} round(s)", mode, room.Config.Rounds);
            var roomDefaults = _preferences.Resolve(active ? room.OriginSessionId : SelectedScope).Settings;
            if (_shownConfig is null || _shownConfig.ModeratorId != room.Config.ModeratorId ||
                !_shownConfig.Members.SequenceEqual(room.Config.Members) || _shownModelDefaults != roomDefaults)
                DrawMembers(room.Config, roomDefaults);
            foreach (var (memberId, label) in _waitingLabels)
                label.IsVisible = memberId == waiting?.Id;
        }
        catch (Exception ex) { SetNotice(UiLocale.T("협업 상태 조회 실패: ") + ex.Message); }
    }

    private void DrawMembers(RoomConfig config, ProviderSettings settings)
    {
        var panel = C<StackPanel>("WorkersPanel");
        panel.Children.Clear();
        _waitingLabels.Clear();
        foreach (var member in config.Members)
        {
            var moderator = member.Id == config.ModeratorId;
            var column = new StackPanel { Spacing = 5 };
            var roleLabel = moderator ? UiLocale.T("중재자") : UiLocale.T("참여자");
            if (member.Name != roleLabel) column.Children.Add(Label(roleLabel, 11, "#97A0AC"));
            column.Children.Add(Label(member.Name, 14, "#E5E8EC", FontWeight.SemiBold));
            if (member.Role != roleLabel && member.Role != member.Name)
                column.Children.Add(Label(member.Role, 12, "#B1B9C2"));
            var model = settings.Live ? DisplayModel(ModelFor(member, moderator, settings)) : UiLocale.T("DEMO · 오프라인");
            column.Children.Add(Label(model, 11, "#97A0AC"));
            var pending = Label(UiLocale.T("응답 대기 중"), 12, "#B3CDFF");
            _waitingLabels.Add(member.Id, pending);
            column.Children.Add(pending);
            var card = new Border { Child = column };
            card.Classes.Add("card");
            panel.Children.Add(card);
        }
        _shownConfig = config;
        _shownModelDefaults = settings;
        _shownProjectEntries=null;
    }

    private void SetNavigation(bool open)
    {
        _navigationOpen = open;
        if (open && _panelOpen && Bounds.Width < 1060) TogglePanel();
        else UpdatePanelWidth();
    }

    private void UpdatePanelWidth()
    {
        var width = Bounds.Width > 0 ? Bounds.Width : Width;
        var columns = C<Grid>("LayoutGrid").ColumnDefinitions;
        bool showNavigation = _navigationOpen && (!_panelOpen || width >= 1060);
        C<Border>("Navigation").IsVisible = showNavigation;
        columns[0].Width = new GridLength(showNavigation ? (width < 1100 ? 220 : 244) : 0);
        columns[2].Width = new GridLength(_panelOpen ? Math.Clamp(width * 0.26, 264, 314) : 0);
        C<ScrollViewer>("ProjectList").MaxHeight = Bounds.Height < 660 ? 70 : 116;
    }

    private void TogglePanel()
    {
        _panelOpen = !_panelOpen;
        C<Border>("RightPanel").IsVisible = _panelOpen;
        UpdatePanelWidth();
        if (_panelOpen) RefreshRoom();
        if (_showingWelcome)
            Dispatcher.UIThread.Post(()=>{if(!_closed && _showingWelcome) C<ScrollViewer>("ChatScroll").Offset=default;},DispatcherPriority.Background);
        UpdatePanelCaption();
    }

    private async Task ResumeFailedTurnAsync()
    {
        if (_closed || _reviewingRetry || _sessionId == Guid.Empty || _shownFailure is not Guid failureId) return;
        var project = _projectId;
        var session = _sessionId;
        var revision = _lastRevision;
        bool Matches(RoomState state) => state.Revision == revision && state.OriginSessionId == session &&
            state.FailedTurn?.Id == failureId;
        try
        {
            var state = _rooms.Snapshot(project);
            if (!Matches(state)) { RefreshRoom(); return; }
            _reviewingRetry = true;
            C<Button>("ResumeButton").IsEnabled = false;
            var provider = await PrepareRoomProviderAsync(this, state, session);
            if (provider is null) return;
            using var lifetime = provider as IDisposable;
            if (_closed || project != _projectId || session != _sessionId || !Matches(_rooms.Snapshot(project))) return;
            var work = _rooms.ResumeFailedTurnAsync(project, revision, failureId, provider);
            if (!work.IsFaulted && !work.IsCanceled) SessionRun(project).Record(revision, provider);
            RefreshRoom();
            await work;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed && project == _projectId && session == _sessionId)
                SetNotice(UiLocale.F("재개 실패 · {0}", "Could not resume · {0}", ex.Message));
        }
        finally
        {
            _reviewingRetry = false;
            if (!_closed) RefreshRoom();
        }
    }

    private QueuedGoal? CurrentQueuedGoal() => _queuedGoals?.Get(_projectId, _sessionId);

    private void CancelQueuedGoal()
    {
        var queued = CurrentQueuedGoal();
        if (queued == null || _queuedGoals == null) return;
        try
        {
            bool duplicate = QueuedGoalPolicy.AlreadySubmitted(queued, _rooms.Snapshot(_projectId));
            _queuedGoals.Remove(queued);
            var draft = duplicate ? "" : queued.Goal;
            _drafts[_sessionId] = draft;
            C<TextBox>("PromptBox").Text = draft;
            _notice = "";
            RefreshRoom(true);
        }
        catch { SetNotice(UiLocale.F("대기 목표를 취소하지 못했습니다. 저장소를 확인하세요.",
            "Could not cancel the queued goal. Check storage.")); }
    }

    private async Task SubmitAsync(bool revision)
    {
        var id = _projectId;
        var session = _sessionId;
        var input = C<TextBox>("PromptBox");
        var prompt = input.Text?.Trim();
        var queueOffer = revision ? null : _queueOffer;
        if (string.IsNullOrWhiteSpace(prompt)) { SetNotice(UiLocale.T("요청 내용을 입력하세요.")); return; }
        try
        {
            var state = _rooms.Snapshot(id);
            var queued = CurrentQueuedGoal();
            if (queued != null)
            {
                if (revision || prompt != queued.Goal ||
                    !QueuedGoalPolicy.CanStart(queued, state, id, session)) { RefreshRoom(); return; }
            }
            else if (queueOffer != null)
            {
                // The user clicked a queue-labelled button, never a normal Send.
                // If the room changed, re-render instead of silently sending.
                if (queueOffer != (id, session, state.Revision) || _queuedGoals == null ||
                    !QueuedGoalPolicy.CanQueue(state, id, session) ||
                    !_service.SessionScopes().Any(s => s.ProjectId == id && s.SessionId == session))
                { RefreshRoom(); return; }
                try
                {
                    _queuedGoals.Enqueue(state, id, session, prompt);
                    _drafts[session] = "";
                    _notice = "";
                    RefreshRoom(true);
                }
                catch { SetNotice(UiLocale.F("대기 목표를 저장하지 못했습니다. 기존 등록과 저장소를 확인하세요.",
                    "Could not save the queued goal. Check existing queue entries and storage.")); }
                return; // Persist the explicit queue only. No provider preparation or inference.
            }
            else if (!revision && QueuedGoalPolicy.CanQueue(state, id, session))
            { RefreshRoom(); return; } // A changed room cannot turn a normal Send into queue consent.
            bool canRevise = InProgress(state.Phase) || (state.OriginSessionId == session && state.FailedTurn != null);
            if (session == Guid.Empty || revision != canRevise ||
                revision && (state.OriginSessionId != session || state.Revision != _lastRevision ||
                             state.FailedTurn?.Id != _shownFailure))
            {
                RefreshRoom();
                return;
            }
            var provider = await PrepareRoomProviderAsync(this, state, revision ? state.OriginSessionId : session);
            if (provider is null) return;
            using var lifetime = provider as IDisposable;
            if (_closed || _projectId != id || _sessionId != session || input.Text?.Trim() != prompt) return;
            var current = _rooms.Snapshot(id);
            if (current.Revision != state.Revision || current.Phase != state.Phase ||
                current.FailedTurn?.Id != state.FailedTurn?.Id ||
                (queued != null && (CurrentQueuedGoal() != queued ||
                    !QueuedGoalPolicy.CanStart(queued, current, id, session)))) return;
            var work = revision
                ? _rooms.ReviseAsync(id, state.Revision, prompt, provider)
                : _rooms.StartAsync(id, session, prompt, provider);
            if (!work.IsFaulted && !work.IsCanceled) SessionRun(id).Record(state.Revision + 1, provider);
            input.Text = "";
            _drafts[session] = "";
            _notice = "";
            if (queued != null)
            {
                // Launch synchronously commits the goal before its Task is returned.
                // If removing the queue fails, the identical committed goal blocks
                // duplicate submission even after app restart.
                try
                {
                    if (QueuedGoalPolicy.AlreadySubmitted(queued, _rooms.Snapshot(id)))
                        _queuedGoals!.Remove(queued);
                }
                catch { SetNotice(UiLocale.F("목표는 전송됐지만 대기 기록을 지우지 못했습니다.",
                    "Goal submitted, but the queue record could not be removed.")); }
            }
            await work;
        }
        catch (OperationCanceledException) { /* Superseded or stopped in either window. */ }
        catch (Exception ex)
        {
            if (_closed || _projectId != id) return;
            if (_sessionId == session && string.IsNullOrEmpty(input.Text)) input.Text = prompt;
            SetNotice(UiLocale.T("협업 실행 실패: ") + ex.Message);
        }
    }

    private void Cancel()
    {
        try
        {
            var state = _rooms.Snapshot(_projectId);
            if (_sessionId == Guid.Empty || state.OriginSessionId != _sessionId ||
                state.Revision != _lastRevision || state.FailedTurn?.Id != _shownFailure) return;
            _rooms.Cancel(_projectId, state.Revision);
        }
        catch (Exception ex) { SetNotice(UiLocale.T("중지 실패: ") + ex.Message); }
    }

    private void SetNotice(string notice)
    {
        _notice = notice;
        C<TextBlock>("ComposerStatus").Text = notice;
    }

    private static Button MakeButton(string title, string cls)
    {
        var button = new Button { Content = title };
        button.Classes.Add(cls);
        return button;
    }

    private static StackPanel Buttons(params Button[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var item in controls) panel.Children.Add(item);
        return panel;
    }

    private static Window Dialog(string title, double width, double height) => new()
    {
        Title = title, Width = width, Height = height, CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner
    };

    private async Task OpenSettingsAsync(ModelPage initial = ModelPage.Defaults)
    {
        try { await ShowModelCenterAsync(initial); }
        catch { SetNotice(UiLocale.F("모델 설정을 열 수 없습니다. 저장소 접근 권한을 확인하세요.",
            "Could not open model settings. Check storage access.")); }
    }

    private async Task ShowModelCenterAsync(ModelPage initial)
    {
        var capturedSession = SelectedScope;
        var win = new ApiRegistryWindow(Registry, UiLocale.Instance.English, engineDialog: OpenEngineAsync)
        {
            Title = UiLocale.F("모델 설정 · nflux", "Model settings · nflux"),
            Width = Math.Clamp(Bounds.Width - 36, 940, 1180), Height = Math.Clamp(Bounds.Height - 42, 580, 830),
            MinWidth = 900, MinHeight = 530
        };
        var external = (Control)win.Content!;
        win.Content = null;
        var body = new StackPanel { Margin = new Thickness(24, 22, 24, 10), Spacing = 10 };
        var custom = new CheckBox
        {
            Name = "SessionDefaultsCheck", IsEnabled = capturedSession.HasValue,
            Content = UiLocale.F("이 세션 전용 기본값 사용", "Use custom defaults for this session"),
            IsChecked = capturedSession is Guid id && _preferences.HasCustom(id)
        };
        var scopeNote = Label("", 12, "#B3CDFF");
        var mode = new ComboBox { Name = "DefaultsMode", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { UiLocale.T("DEMO · 오프라인 시뮬레이션"), UiLocale.F("LIVE · 실제 모델", "LIVE · Real models") } };
        var url = new TextBox { Name = "DefaultsUrl", Watermark = "http://127.0.0.1:1234/v1" };
        var main = new TextBox { Name = "DefaultsMain", Watermark = UiLocale.T("조정자 모델 ID") };
        var worker = new TextBox { Name = "DefaultsWorker", Watermark = UiLocale.T("작업자 모델 ID") };
        var key = new TextBox { Name = "DefaultsKey", PasswordChar = '●', MaxLength = 2048,
            Watermark = UiLocale.F("새 키 입력 (기존 키는 표시하지 않음)", "Enter a new key (existing key is hidden)") };
        var clearKey = new CheckBox { Content = UiLocale.F("이 범위의 메모리 키 지우기", "Clear the RAM key for this scope") };
        var keyStatus = Label("", 11, "#97A0AC");
        var note = Label("", 12, "#E6B77D");
        note.Name = "DefaultsNotice";
        var draftModeStatus = Label("",12,"#B3CDFF");
        draftModeStatus.Name = "DefaultsDraftModeStatus";
        var discover = MakeButton(UiLocale.T("모델 목록 불러오기"), "subtle");
        discover.Name = "DefaultsDiscover";
        var discoverDisclosure = Label(UiLocale.F(
            "목록 불러오기를 누르면 위 로컬 주소에 모델 목록만 요청하며, 이 범위의 키가 있으면 인증에만 사용합니다. 채팅·파일은 보내지 않습니다.",
            "Requesting models sends only a model-list request to the local address above, with this scope's key for authentication if present. No chat or files are sent."), 12, "#97A0AC");
        var discoverStatus = Label("", 12, "#E6B77D");
        discoverStatus.Name = "DefaultsDiscoverStatus";
        CancellationTokenSource? discoverRequest = null;
        var stopDiscover = MakeButton(UiLocale.F("요청 중지","Cancel request"),"ghost");
        stopDiscover.IsVisible = false;
        stopDiscover.Click += (_,_) => discoverRequest?.Cancel();
        var discovered = new ComboBox { Name="DefaultsDiscoveredModels", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = UiLocale.T("모델을 조회하면 선택 가능") };
        var chooseMain = MakeButton(UiLocale.T("조정자에 적용"), "ghost");
        var chooseWorker = MakeButton(UiLocale.T("작업자에 적용"), "ghost");
        var chooseBoth = MakeButton(UiLocale.F("두 기본 모델에 적용","Apply to both defaults"),"primary");
        chooseMain.Name="DefaultsLocalMain"; chooseWorker.Name="DefaultsLocalWorker"; chooseBoth.Name="DefaultsLocalBoth";
        void StageLive(params TextBox[] roles)
        {
            mode.SelectedIndex = 1;
            note.Text = roles.Length == 2
                ? UiLocale.F("두 기본 모델 선택됨 · LIVE 초안. 저장 및 적용을 누르세요.",
                    "Both defaults selected · LIVE draft. Choose Save & apply.")
                : UiLocale.F("실제 모델 선택됨 · LIVE 초안. 두 기본 모델을 확인하고 저장 및 적용을 누르세요.",
                    "Real model selected · LIVE draft. Check both defaults and choose Save & apply.");
        }
        void StageModel(TextBox target,string picked)
        {
            target.Text = picked;
            StageLive(target);
        }
        void StageLocal(params TextBox[] roles)
        {
            if (discovered.SelectedItem is not string picked) return;
            foreach (var role in roles) role.Text = picked;
            StageLive(roles);
            discoverStatus.Text = UiLocale.F("LIVE 초안에 선택했습니다. 모델 기본값에서 저장 및 적용하세요.",
                "Selected in the LIVE draft. Go to Model defaults to Save & apply.");
        }
        chooseMain.Click += (_, _) => StageLocal(main);
        chooseWorker.Click += (_, _) => StageLocal(worker);
        chooseBoth.Click += (_, _) => StageLocal(main,worker);
        void UpdateLocalPickers()
        {
            chooseMain.IsEnabled = chooseWorker.IsEnabled = chooseBoth.IsEnabled =
                discovered.IsEnabled && discovered.SelectedItem is string && discoverRequest == null;
        }
        discovered.SelectionChanged += (_,_) => UpdateLocalPickers();
        UpdateLocalPickers();
        var save = MakeButton(UiLocale.F("저장 및 적용","Save & apply"), "primary");
        var cancel = MakeButton(UiLocale.T("취소"), "ghost");
        save.Name = "DefaultsSave";
        cancel.Click += (_, _) => win.Close(false);

        Guid? ScopeBeingEdited() => custom.IsChecked == true ? capturedSession : null;
        string CurrentKey(string address)
        {
            if (!string.IsNullOrWhiteSpace(key.Text)) return key.Text;
            if (clearKey.IsChecked == true) return "";
            var scope = ScopeBeingEdited();
            var original = _preferences.Resolve(scope);
            // A new override must never silently borrow the global credential.
            return original.ScopeId == scope && SessionModelPreferences.SameEndpoint(original.Settings, new ProviderSettings { BaseUrl = address })
                ? original.LegacyToken : "";
        }
        void UpdateDraftModeStatus()
        {
            var committed = _preferences.Resolve(ScopeBeingEdited()).Settings.Live;
            draftModeStatus.Text = (committed,mode.SelectedIndex == 1) switch
            {
                (false,true) => UiLocale.F("현재 DEMO · 저장 및 적용 후 LIVE로 전환됩니다. 아직 모델을 호출하지 않습니다.",
                    "Current: DEMO · Save & apply switches to LIVE. No model is called yet."),
                (true,false) => UiLocale.F("현재 LIVE · 저장 및 적용 후 오프라인 DEMO로 전환됩니다.",
                    "Current: LIVE · Save & apply switches to offline DEMO."),
                (true,true) => UiLocale.F("LIVE 설정 편집 중 · 저장 전에는 기존 설정이 유지됩니다.",
                    "Editing LIVE · existing settings remain until Save & apply."),
                _ => UiLocale.F("DEMO · 실제 모델을 호출하지 않습니다. 실제 모델을 선택하거나 LIVE로 전환하세요.",
                    "DEMO · no real model calls. Choose a real model or switch to LIVE.")
            };
        }
        mode.SelectionChanged += (_,_) => UpdateDraftModeStatus();
        void LoadScope()
        {
            var scope = ScopeBeingEdited();
            var existing = _preferences.Resolve(scope);
            var values = existing.Settings;
            mode.SelectedIndex = values.Live ? 1 : 0;
            url.Text = values.BaseUrl; main.Text = values.MainModel; worker.Text = values.WorkerModel;
            key.Text = ""; clearKey.IsChecked = false;
            keyStatus.Text = existing.ScopeId == scope && existing.LegacyToken.Length > 0
                ? UiLocale.F("현재 이 범위에 메모리 키가 있습니다. 주소를 바꾸면 삭제됩니다.", "This scope has a RAM key. Changing the endpoint clears it.")
                : UiLocale.F("이 범위의 메모리 키 없음", "No RAM key in this scope");
            scopeNote.Text = scope.HasValue
                ? UiLocale.F("이 세션만 적용 · 새 협업과 목표 수정에 사용합니다.", "Only this session · used for new goals and revisions.")
                : UiLocale.F("전역 기본값 · 전용 설정이 없는 모든 세션에 적용합니다.", "Global defaults · used by all sessions without an override.");
            discovered.ItemsSource = Array.Empty<string>(); discovered.IsEnabled = false;
            note.Text = "";
            discoverStatus.Text = "";
            UpdateLocalPickers();
            UpdateDraftModeStatus();
        }
        custom.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) LoadScope();
        };
        LoadScope();

        discover.Click += async (_, _) =>
        {
            if (discoverRequest != null || !discover.IsEnabled) return;
            var scope = ScopeBeingEdited();
            string address = (url.Text ?? "").Trim();
            string credential = CurrentKey(address);
            using var request = new CancellationTokenSource();
            discoverRequest = request;
            discover.IsEnabled = save.IsEnabled = custom.IsEnabled = false;
            url.IsReadOnly = key.IsReadOnly = true;
            clearKey.IsEnabled = false;
            stopDiscover.IsVisible = true;
            discovered.ItemsSource = Array.Empty<string>();
            discovered.IsEnabled = false;
            UpdateLocalPickers();
            discoverStatus.Text = UiLocale.F("요청 중…","Requesting…");
            try
            {
                // The local address and inline disclosure precede this explicit action.
                // Endpoint validation still rejects non-loopback legacy destinations.
                using var validation = new RoomOpenAiProvider(address, credential);
                var models = await OpenAiCompatibleProvider.ListModelsAsync(address, credential, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (!win.IsVisible || ScopeBeingEdited() != scope || (url.Text ?? "").Trim() != address) return;
                discovered.ItemsSource = models.ToArray(); discovered.IsEnabled = models.Count > 0;
                if (models.Count > 0) discovered.SelectedIndex = 0;
                discoverStatus.Text = models.Count > 0 ? UiLocale.F("{0}개 모델 확인", "Found {0} model(s)", models.Count) :
                    UiLocale.F("서버에서 모델 목록이 비어 있습니다.","The server returned an empty model list.");
            }
            catch (OperationCanceledException) { if (win.IsVisible) discoverStatus.Text = UiLocale.F("요청을 취소했습니다.","Request canceled."); }
            catch { if (win.IsVisible) discoverStatus.Text = UiLocale.F("모델 목록 요청 실패. 로컬 주소와 키를 확인하세요.", "Model list request failed. Check the local endpoint and key."); }
            finally
            {
                discoverRequest = null;
                if (win.IsVisible)
                {
                    discover.IsEnabled = save.IsEnabled = true;
                    custom.IsEnabled = capturedSession.HasValue;
                    url.IsReadOnly = key.IsReadOnly = false;
                    clearKey.IsEnabled = true;
                    stopDiscover.IsVisible = false;
                    UpdateLocalPickers();
                }
            }
        };
        save.Click += (_, _) =>
        {
            if (SelectedScope != capturedSession)
            {
                note.Text = UiLocale.F("세션이 변경됐습니다. 설정을 다시 여세요.", "Session changed. Reopen settings.");
                return;
            }
            var scope = ScopeBeingEdited();
            var live = mode.SelectedIndex == 1;
            var address = (url.Text ?? "").Trim();
            var primary = (main.Text ?? "").Trim();
            var helper = (worker.Text ?? "").Trim();
            if (live && (string.IsNullOrWhiteSpace(primary) || string.IsNullOrWhiteSpace(helper)))
            {
                note.Text = UiLocale.F("LIVE는 두 기본 모델 ID 또는 등록 모델 참조가 필요합니다.", "LIVE requires two default model IDs or registered model references.");
                return;
            }
            try
            {
                if (string.IsNullOrWhiteSpace(address)) address = "http://127.0.0.1:1234/v1";
                // Even if both defaults are registered refs, the legacy fallback address must stay local.
                using var validation = new RoomOpenAiProvider(address, CurrentKey(address));
                if (live) foreach (var model in new[] { primary, helper }.Where(x => x.Length > 0))
                {
                    if (RemoteReference.IsRemote(model))
                    {
                        if (Online(RemoteReference.Decode(model)) == null) { note.Text = Unavailable(); return; }
                        continue;
                    }
                    if (ManagedLocalEngine.IsManagedModel(model))
                    {
                        if (_engine?.Current?.RoomModel != model) { note.Text = ExpiredEngine(); return; }
                        continue;
                    }
                    if (ModelReference.TryDecode(model, out var connectionId, out _))
                    {
                        if (!Registry.List().Any(c => c.Id == connectionId)) throw new ArgumentException(UiLocale.F("등록 모델 연결을 찾을 수 없습니다.", "Registered model connection not found."));
                        continue;
                    }
                    if (model.StartsWith("api:", StringComparison.Ordinal)) throw new ArgumentException(UiLocale.F("등록 모델 참조 형식이 올바르지 않습니다.", "Invalid registered model reference."));
                    if (model.Length > 256 || model.Any(char.IsControl) || model.Equals("demo", StringComparison.OrdinalIgnoreCase)
                        || model.StartsWith("demo:", StringComparison.OrdinalIgnoreCase) || model.StartsWith("demo-", StringComparison.OrdinalIgnoreCase)
                        || model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException(UiLocale.T("실제 로컬 모델 ID를 입력하세요."));
                }
                var settings = new ProviderSettings { Live = live, BaseUrl = address, MainModel = primary, WorkerModel = helper };
                string? newToken = string.IsNullOrWhiteSpace(key.Text) ? null : key.Text.Trim();
                if (scope.HasValue)
                    _preferences.SetCustom(scope.Value, settings, newToken, clearKey.IsChecked == true);
                else
                {
                    _preferences.SetGlobal(settings, newToken, clearKey.IsChecked == true);
                    if (capturedSession is Guid previous) _preferences.UseGlobal(previous);
                }
                key.Text = "";
                _shownConfig = null;
                win.Close(true);
            }
            catch { note.Text = UiLocale.F("설정 저장 실패: 주소, 모델 ID·등록 참조 또는 키를 확인하세요.", "Could not save. Check local endpoint, model IDs/references, or key."); }
        };
        body.Children.Add(Label(UiLocale.F("모델 기본값", "Model defaults"), 22, "#E5E8EC", FontWeight.SemiBold));
        body.Children.Add(custom); body.Children.Add(scopeNote);
        body.Children.Add(Label(UiLocale.F("범위를 바꾸면 입력을 해당 범위의 저장값으로 다시 불러옵니다. 전용 설정을 해제하여 저장하면 이 세션은 전역 기본값으로 돌아갑니다. 현재 실행 중인 협업의 승인된 모델 경로는 변경되지 않습니다.",
            "Switching scope reloads its saved values. Saving with the override disabled returns this session to global defaults. An already approved active run keeps its routing."), 12, "#97A0AC"));
        body.Children.Add(Label(UiLocale.F("DEMO는 오프라인입니다. LIVE는 등록 모델 참조 또는 로컬 모델 ID를 사용합니다. 외부 모델 사용 전 시작 세션의 일부 대화와 협업 기록을 보낼 대상을 확인합니다.",
            "DEMO is offline. LIVE uses registered model references or local IDs. External use requires reviewing destinations before sending bounded originating-session history and discussion."), 12, "#97A0AC"));
        body.Children.Add(mode);
        body.Children.Add(draftModeStatus);
        var engineButton = MakeButton(UiLocale.F("로컬 엔진 관리 · GGUF / FLM / MLX", "Manage local engine · GGUF / FLM / MLX"), "subtle");
        engineButton.Name = "DefaultsEngine";
        void SelectDefaults(string picked)
        {
            main.Text = worker.Text = picked;
            StageLive(main,worker);
        }
        engineButton.Click += async (_, _) =>
        {
            if (await OpenEngineAsync(win, EngineUse.Both) is { } picked) SelectDefaults(picked);
        };
        body.Children.Add(engineButton);

        void ModelField(string label, TextBox value, Button picker)
        {
            var field = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            var remote = MakeButton(UiLocale.F("원격 기기","Remote device"),"ghost");
            remote.Name = value == main ? "DefaultsRemoteMain" : "DefaultsRemoteWorker";
            remote.Click += async (_,_) => {
                try { if (await PickRemoteModelAsync(win) is {} selected) StageModel(value,selected); }
                catch { note.Text = Unavailable(); }
            };
            Grid.SetColumn(remote,2);
            field.Children.Add(remote);
            field.Children.Add(value);
            Grid.SetColumn(picker, 1);
            field.Children.Add(picker);
            body.Children.Add(Label(label, 12, "#B6C4D3"));
            body.Children.Add(field);
        }
        var pickMain = MakeButton(UiLocale.F("등록 모델에서 선택", "Choose from registered models"), "ghost");
        pickMain.Name="DefaultsRegisteredMain";
        pickMain.HorizontalAlignment=HorizontalAlignment.Right;
        pickMain.Click += async (_,_) => { try { var picked = await PickRegisteredModelAsync(win); if (picked is not null) StageModel(main,picked); } catch { note.Text = UiLocale.F("등록 모델 선택 실패", "Could not choose registered model"); } };
        ModelField(UiLocale.T("중재자 기본 모델"), main, pickMain);
        var pickWorker = MakeButton(UiLocale.F("등록 모델에서 선택", "Choose from registered models"), "ghost");
        pickWorker.Name="DefaultsRegisteredWorker";
        pickWorker.HorizontalAlignment=HorizontalAlignment.Right;
        pickWorker.Click += async (_,_) => { try { var picked = await PickRegisteredModelAsync(win); if (picked is not null) StageModel(worker,picked); } catch { note.Text = UiLocale.F("등록 모델 선택 실패", "Could not choose registered model"); } };
        ModelField(UiLocale.T("참여자 기본 모델"), worker, pickWorker);
        var endpoint = new StackPanel { Spacing = 9 };
        endpoint.Children.Add(Label(UiLocale.T("로컬 API 주소 · LM Studio 1234 / Ollama 11434"), 12, "#B6C4D3"));
        endpoint.Children.Add(url);
        endpoint.Children.Add(Label(UiLocale.T("API 키 (선택)"), 12, "#B6C4D3")); endpoint.Children.Add(key);
        endpoint.Children.Add(keyStatus); endpoint.Children.Add(clearKey);
        endpoint.Children.Add(discoverDisclosure);
        endpoint.Children.Add(Buttons(discover,stopDiscover));
        endpoint.Children.Add(discoverStatus);
        endpoint.Children.Add(discovered);
        endpoint.Children.Add(new WrapPanel { ItemSpacing = 8, LineSpacing = 6,
            Children = { chooseMain,chooseWorker,chooseBoth } });
        endpoint.DetachedFromVisualTree += (_,_) => discoverRequest?.Cancel();
        var form = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        form.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(24, 10, 24, 16) };
        var buttons = Buttons(cancel, save);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(note);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 1);
        form.Children.Add(footer);
        var center = new ModelCenter(this, win, form, external, endpoint, SelectDefaults);
        body.Children.Add(center.LoadDefaults());
        win.Content = center.Build(initial);
        win.Closed += (_, _) => { discoverRequest?.Cancel(); key.Text = ""; };
        if (await win.ShowDialog<bool>(this))
        {
            _messageSignature = "";
            SetNotice(UiLocale.T("설정을 저장했습니다."));
        }
        RenderSetup();
        _shownConfig = null;
        foreach (var room in _windows.Values.ToArray()) room.NotifyRosterSettingsChanged();
        Refresh();
    }
}
