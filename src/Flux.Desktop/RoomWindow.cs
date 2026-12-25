using Flux.Core.Skills;
using Flux.Core.Sandbox;
using Flux.Desktop.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Flux.Core.Rooms;

namespace Flux.Desktop;

public sealed partial class RoomWindow : Window
{
    private readonly RoomService _service;
    private readonly Guid _projectId;
    private readonly Func<IChatRoomProvider> _providerFactory;
    private readonly Func<RoomMessage,int,SkillProposalParseResult>? _parseSkill;
    private readonly Func<RoomWindow,SkillProposal,Task>? _reviewSkill;
    private readonly Func<Window,Task<string?>>? _modelPicker;
    private readonly Func<Window,RoomState,Guid?,Task<IChatRoomProvider?>>? _prepareProvider;
    private readonly Func<Window,Task<string?>>? _remotePicker;
    private readonly Func<string,string>? _remoteDisplay;
    private readonly Func<string?>? _workspaceFolder;
    private readonly Func<IReadOnlyList<Flux.Core.SessionInfo>>? _taggedSessions;
    private readonly Func<Guid,int>? _ensureSessionSeed;
    private readonly Flux.Core.FluxService? _rosterSource;
    private readonly Func<ProjectRosterView>? _projectRoster;
    private readonly Func<Guid,RoomState>? _chooseModerator;
    private readonly Func<RoomState>? _prepareAutoTeam;
    private readonly Action? _openLegacy;
    private bool _preparing;
    private bool _validatingGoal;
    private int? _sessionCount;
    private string? _roomError;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBox _input;
    private readonly StackPanel _list;
    private readonly ScrollViewer _scroll;
    private RoomState _state;
    private int _queued;
    private bool _closed;
    private int _operation;
    private const int PageSize = 36;
    private int _start;
    // Project rooms share history. Only a session viewer follows the selected session.
    private readonly Dictionary<Guid, string> _roomDrafts = new();
    private RoomMessage[] _history = [];
    private bool OwnsGoal => SessionRun == null ||
        (_originSessionHint.HasValue && _state.OriginSessionId == _originSessionHint);
    private bool CanWrite => SessionRun == null ||
        (_originSessionHint.HasValue && (!Active(_state) || OwnsGoal));
    private RoomMessage[] _visible = [];
    private int _scrollRequest;
    internal SessionRunLabel? SessionRun { get; set; }
    private string? _providerName;
    private string _projectTitle = "";
    private int _providerRevision;
    private Guid? _originSessionHint;
    private string _originSessionTitle = "";

    public RoomWindow(RoomService service, Guid projectId, Func<IChatRoomProvider> providerFactory,
        Func<RoomMessage,int,SkillProposalParseResult>? parseSkill=null, Func<RoomWindow,SkillProposal,Task>? reviewSkill=null,
        Func<Window,Task<string?>>? modelPicker=null, Func<Window,RoomState,Guid?,Task<IChatRoomProvider?>>? prepareProvider=null,
        Func<string?>? workspaceFolder=null, Func<Window,Task<string?>>? remotePicker=null, Func<string,string>? remoteDisplay=null,
        Func<IReadOnlyList<Flux.Core.SessionInfo>>? taggedSessions=null, Func<Guid,int>? ensureSessionSeed=null, Flux.Core.FluxService? rosterSource=null, Func<ProjectRosterView>? projectRoster=null, Func<Guid,RoomState>? chooseModerator=null, Func<RoomState>? prepareAutoTeam=null,Action? openLegacy=null)
    {
        AvaloniaXamlLoader.Load(this);
        _service = service;
        _projectId = projectId;
        _providerFactory = providerFactory;
        _parseSkill = parseSkill;
        _reviewSkill = reviewSkill;
        _modelPicker = modelPicker;
        _prepareProvider = prepareProvider;
        _workspaceFolder = workspaceFolder;
        _taggedSessions = taggedSessions;
        _ensureSessionSeed = ensureSessionSeed;
        _rosterSource=rosterSource;
        _projectRoster=projectRoster;
        _chooseModerator=chooseModerator;_prepareAutoTeam=prepareAutoTeam;_openLegacy=openLegacy;
        _remotePicker = remotePicker;
        _remoteDisplay = remoteDisplay;
        _state = service.EnsureRoom(projectId);
        _input = Get<TextBox>("Direction");
        _list = Get<StackPanel>("Transcript");
        _scroll = Get<ScrollViewer>("Conversation");
        _clock.Tick += (_, _) => ShowElapsed();
        var loadGoal = Get<Button>("LoadGoal");
        loadGoal.Click += (_, _) =>
        {
            if (!OwnsGoal || !string.IsNullOrWhiteSpace(_input.Text)) return;
            var latest = _service.Snapshot(_projectId);
            if (latest.Revision != _state.Revision || latest.OriginSessionId != _state.OriginSessionId ||
                latest.Goal != _state.Goal) return;
            _input.Text = _state.Goal;
            _input.CaretIndex = _state.Goal.Length;
            _input.Focus();
        };
        _input.TextChanged += (_, _) =>
        {
            loadGoal.IsEnabled = OwnsGoal && string.IsNullOrWhiteSpace(_input.Text);
            if (_validatingGoal) RenderError();
        };
        Get<Button>("DirectionButton").Click += (_, _) => TryAction(Submit);
        Get<Button>("ResumeProjectButton").Click+=async (_,_)=>await ResumeProjectAsync();
        Get<Button>("StopRoom").Click += (_, _) => TryAction(() =>
        {
            if (!OwnsGoal) return;
            CheckCurrent();
            _service.Cancel(_projectId, _state.Revision);
            _operation++;
        });
        Get<Button>("ApproveButton").Click += (_, _) => TryAction(() =>
        {
            if (!OwnsGoal) return;
            CheckCurrent();
            var proposalId = _state.Messages.LastOrDefault(m =>
                m.Revision == _state.Revision && m.Kind == RoomMessageKind.ModeratorProposal)?.Id
                ?? throw new InvalidOperationException(UiLocale.F("중재자 제안이 없습니다.", "No moderator proposal."));
            _service.Approve(_projectId, _state.Revision, proposalId);
        });
        Get<Button>("TeamButton").Click += async (_, _) => await EditTeamAsync();
        Get<Button>("DecideButton").Click += async (_, _) => { if (OwnsGoal) await EditDecisionAsync(); };
        Get<Button>("ReviewButton").Click += (_, _) => ToggleReview();
        Get<Button>("EarlierPage").Click += (_, _) => Page(_start - PageSize, false, _start);
        Get<Button>("LaterPage").Click += (_, _) => Page(_start + _visible.Length, false);
        Get<Button>("LatestPage").Click += (_, _) => Page(LastPage, true);
        _input.AddHandler(KeyDownEvent, OnInputKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11 || (e.Key == Key.Escape && WindowState == WindowState.FullScreen))
            {
                e.Handled = true;
                ToggleReview();
            }
        };
        Opened += (_, _) =>
        {
            _service.Changed += QueueRefresh;
            if(_rosterSource!=null)_rosterSource.Changed+=RosterChanged;
            UiLocale.Instance.Changed += OnLanguageChanged;
            TryAction(() => Refresh(true));
            _input.Focus();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _service.Changed -= QueueRefresh;
            if(_rosterSource!=null)_rosterSource.Changed-=RosterChanged;
            UiLocale.Instance.Changed -= OnLanguageChanged;
            _clock.Stop();
        };
    }

    public void SetProjectTitle(string name)
    {
        _projectTitle = name;
        Title = (_projectRoster != null ? UiLocale.F("프로젝트 협업방 · nflux", "Project room · nflux") :
            SessionRun != null ? UiLocale.F("세션 협업방 · nflux", "Session room · nflux") :
            UiLocale.T("협업 채팅방 · nflux")) + (string.IsNullOrWhiteSpace(name) ? "" : " · " + name);
    }

    internal void SetOriginSessionHint(Guid? sessionId, string title)
    {
        if (_closed) return;
        _originSessionTitle = title;
        if (_originSessionHint == sessionId) { UpdateOriginHint(); return; }
        if (_originSessionHint is Guid previous && !string.IsNullOrEmpty(_input.Text))
            _roomDrafts[previous] = _input.Text;
        _operation++; // Do not restore an earlier session's failed send into this input.
        _originSessionHint = sessionId;
        _validatingGoal = false;
        _input.IsUndoEnabled = false;
        _input.Text = sessionId is Guid id && _roomDrafts.Remove(id, out var draft) ? draft : "";
        _input.IsUndoEnabled = true;
        if (IsVisible) Refresh(true);
        else UpdateOriginHint();
    }

    private void UpdateOriginHint()
    {
        if (SessionRun != null && !OwnsGoal)
        {
            Get<TextBlock>("ProviderHint").Text = _originSessionTitle;
            return;
        }
        var baseText = _providerRevision == _state.Revision && _providerName != null
            ? _providerName : SessionRun != null && _state.Revision > 0 ? SessionRun.Caption(_state.Revision) :
            _prepareAutoTeam!=null ?
            UiLocale.F("프로젝트 세션별 실제 실행 경로는 요청 전 검토합니다. 이전 실행 경로는 미확인입니다.",
                "Review each project session's actual route before running. Previous run route is unconfirmed.") :
            UiLocale.T("앱 설정의 실행 모드를 사용합니다. DEMO는 실제 추론 없이 진행됩니다.");
        if (!Active(_state) && _originSessionHint.HasValue && !string.IsNullOrWhiteSpace(_originSessionTitle))
            baseText += "  ·  " + UiLocale.F("다음 목표의 세션: {0}", "Next goal session: {0}", _originSessionTitle);
        Get<TextBlock>("ProviderHint").Text = baseText;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        SetProjectTitle(_projectTitle);
        _visible = [];
        _list.Children.Clear();
        TryAction(() => Refresh(true));
    }

    internal bool AppendSkillDraft(int expectedRevision, bool expectedActive, string skillId, string text)
    {
        if (_closed) return false;
        var current = _service.Snapshot(_projectId);
        if (!OwnsGoal || current.Revision != expectedRevision || Active(current) != expectedActive) return false;
        if (!SkillDraftComposer.TryAppend(_input.Text, current.Goal, expectedActive,
            skillId, text, UiLocale.Instance.English, out var draft)) return false;
        _input.Text = draft;
        _input.CaretIndex = draft.Length;
        _input.Focus();
        return true;
    }

    private T Get<T>(string name) where T : Control =>
        this.FindControl<T>(name) ?? throw new InvalidOperationException(name);

    private WindowState _previousState;
    private void ToggleReview()
    {
        if (WindowState == WindowState.FullScreen) WindowState = _previousState;
        else
        {
            _previousState = WindowState;
            WindowState = WindowState.FullScreen;
        }
        Get<Button>("ReviewButton").Content = WindowState == WindowState.FullScreen ? UiLocale.T("전체 화면 종료") : UiLocale.T("전체 화면");
    }

    private void OnInputKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !DesktopShortcuts.IsPrimary(e.KeyModifiers)) return;
        e.Handled = true;
        TryAction(Submit);
    }

    private void RosterChanged() => QueueRefresh();
    private event Action? RosterSettingsChanged;
    internal void NotifyRosterSettingsChanged(){QueueRefresh();RosterSettingsChanged?.Invoke();}

    private void UpdateRosterHeader()
    {
        var label=Get<TextBlock>("RosterSummary");
        label.IsVisible=_projectRoster!=null;
        if(_projectRoster==null)return;
        var roster=_projectRoster();
        _sessionCount = roster.Members.Length;
        if (_validatingGoal) RenderError();
        label.Text = roster.Summary(_service.Snapshot(_projectId).Config.ModeratorId);
        if(roster.Active && roster.Members.Any(m=>m.Pending))
            label.Text+=UiLocale.F(" · 다음 리비전 대기 {0}명"," · Pending next revision: {0}",roster.Members.Count(m=>m.Pending));
        if (SessionRequirement() != null)
            label.Text += UiLocale.F(" · 협업 조건: 세션 2~{0}개", " · Requires 2–{0} sessions", RoomService.MaxParticipants);
    }

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (!_closed) TryAction(() => Refresh(false));
        });
    }

    private void TryAction(Action action)
    {
        try { action(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private string? SessionRequirement()
    {
        if (_prepareAutoTeam == null || Active(_state) || _state.CanContinue || _state.Phase == RoomPhase.Interrupted)
            return null;
        return _sessionCount switch
        {
            < 2 => UiLocale.F("협업에는 세션이 2개 이상 필요합니다. 프로젝트에 새 세션을 추가하세요.",
                "Add a session to this project. Collaboration requires at least two sessions."),
            > RoomService.MaxParticipants => UiLocale.F("협업에는 세션이 최대 {0}개까지 허용됩니다.",
                "Collaboration supports up to {0} sessions.", RoomService.MaxParticipants),
            _ => null
        };
    }

    private void ShowError(string? error)
    {
        _roomError = error;
        if (!string.IsNullOrWhiteSpace(error)) _validatingGoal = false;
        RenderError();
    }

    private void RenderError()
    {
        var error = _roomError;
        if (_validatingGoal)
        {
            var issue = string.IsNullOrWhiteSpace(_input.Text)
                ? UiLocale.T("목표나 변경할 내용을 입력하세요.") : SessionRequirement();
            _validatingGoal = issue != null;
            error = issue ?? _roomError;
        }
        var label = Get<SelectableTextBlock>("RoomError");
        label.Text = error;
        label.IsVisible = !string.IsNullOrWhiteSpace(error);
    }

    private static bool Active(RoomState state) =>
        state.Phase is RoomPhase.WaitingForModel or RoomPhase.AwaitingUser;

    private void CheckCurrent()
    {
        var current = _service.Snapshot(_projectId);
        if (current.Revision != _state.Revision || current.Phase != _state.Phase ||
            current.Proposal != _state.Proposal || current.Goal != _state.Goal)
            throw new InvalidOperationException(UiLocale.T("진행 상태가 바뀌었습니다. 최신 내용을 확인하고 다시 시도하세요."));
    }

    private async Task ResumeProjectAsync()
    {
        if(_prepareAutoTeam==null||_preparing||_closed)return;
        IChatRoomProvider? provider=null;
        _preparing=true;
        try
        {
            CheckCurrent();
            var state=_service.Snapshot(_projectId);
            if(!state.CanContinue||state.Phase is not(RoomPhase.Interrupted or RoomPhase.Failed)||_prepareProvider==null)return;
            provider=await _prepareProvider(this,state,null);
            if(provider==null||_closed)return;
            var current=_service.Snapshot(_projectId);
            if(current.Revision!=state.Revision||current.Phase!=state.Phase||!current.CanContinue||
                current.FailedTurn?.Id!=state.FailedTurn?.Id||!current.Config.Members.SequenceEqual(state.Config.Members)||
                current.Config.DependencyFollowup!=state.Config.DependencyFollowup)throw new InvalidOperationException("Project revision changed.");
            var work=state.FailedTurn is {} failure?_service.ResumeFailedTurnAsync(_projectId,state.Revision,failure.Id,provider):
                _service.ResumeAsync(_projectId,state.Revision,provider);
            _providerName=provider.Name;_providerRevision=state.Revision;
            _=ObserveAsync(work,provider,new WeakReference<RoomWindow>(this),++_operation,state.Goal);
            provider=null;
        }
        catch(Exception ex){ShowError(ex.Message);}
        finally{(provider as IDisposable)?.Dispose();_preparing=false;}
    }

    private async void Submit()
    {
        if (_preparing || _closed || !CanWrite) return;
        if (_projectRoster!=null && _prepareAutoTeam==null)
        {
            ShowError(UiLocale.F("자동 참여 목록은 준비되었습니다. 독립 프로젝트 협업 실행은 아직 연결되지 않았습니다. 개별 세션은 기존 방식으로 사용할 수 있습니다.",
                "Automatic membership is available. Independent project-room execution is not connected yet; individual sessions retain their existing workflow."));
            return;
        }
        var text = _input.Text?.Trim() ?? "";
        IChatRoomProvider? provider = null;
        _preparing = true;
        try
        {
            CheckCurrent();
            if (_projectRoster != null) UpdateRosterHeader();
            _validatingGoal = true;
            RenderError();
            if (_validatingGoal) { _input.Focus(); return; }
            var state = _state;
            if(_prepareAutoTeam!=null)
            {
                if(Active(state))
                    throw new InvalidOperationException(UiLocale.F("현재 리비전을 중지하거나 결정한 다음 새 목표를 시작하세요.","Stop or decide the current revision before starting a new goal."));
                state=_prepareAutoTeam();
            }
            var intendedSession = _prepareAutoTeam!=null?null:Active(state) ? state.OriginSessionId : _originSessionHint;
            provider = _prepareProvider is null ? _providerFactory() : await _prepareProvider(this, state, intendedSession);
            if (provider is null) return;
            if (_closed || _input.Text?.Trim() != text ||
                (SessionRun != null && _originSessionHint != intendedSession)) return;
            var latest = _service.Snapshot(_projectId);
            if (latest.Revision != state.Revision || latest.Phase != state.Phase ||
                latest.Goal != state.Goal || latest.Proposal != state.Proposal || !latest.Config.Members.SequenceEqual(state.Config.Members) || latest.Config.ModeratorId!=state.Config.ModeratorId||latest.Config.DependencyFollowup!=state.Config.DependencyFollowup)
                throw new InvalidOperationException(UiLocale.T("진행 상태가 바뀌었습니다. 최신 내용을 확인하고 다시 시도하세요."));
            if(_prepareAutoTeam!=null)
            {
                var roster=_projectRoster!();
                if(!roster.Members.Select(m=>m.Child.SessionId).SequenceEqual(state.Config.Members.Select(m=>m.Id))||
                    roster.Members.Zip(state.Config.Members).Any(p=>p.First.Child.RoleTag!=p.Second.Name||
                        p.First.Child.SamplingSeed!=p.Second.SamplingSeed||p.First.Model!=p.Second.Model))
                    throw new InvalidOperationException(UiLocale.F("프로젝트 참여자가 변경되었습니다. 다시 검토하세요.","Project participants changed. Review again."));
            }
            var name = provider.Name;
            var work = Active(state)
                ? _service.ReviseAsync(_projectId, state.Revision, text, provider)
                : _service.StartAsync(_projectId, intendedSession, text, provider);
            if (!work.IsFaulted && !work.IsCanceled) SessionRun?.Record(state.Revision + 1, provider);
            _providerName = name;
            _providerRevision = state.Revision + 1;
            if (!work.IsFaulted && !work.IsCanceled) _input.Text = "";
            ShowError(null);
            _ = ObserveAsync(work, provider, new WeakReference<RoomWindow>(this), ++_operation, text);
            provider = null; // ObserveAsync owns it until the request drains.
            _input.Focus();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            (provider as IDisposable)?.Dispose();
            _preparing = false;
        }
    }

    // Closing the viewer must neither cancel the room nor retain its visual tree.
    private static async Task ObserveAsync(Task work, IChatRoomProvider provider,
        WeakReference<RoomWindow> owner, int operation, string text)
    {
        try { await work; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (owner.TryGetTarget(out var window) && !window._closed && window._operation == operation)
            {
                if (string.IsNullOrEmpty(window._input.Text)) window._input.Text = text;
                window.ShowError(ex.Message);
            }
        }
        finally { (provider as IDisposable)?.Dispose(); }
    }

    private void Refresh(bool initial)
    {
        var next = _service.Snapshot(_projectId);
        UpdateRosterHeader();
        if (!initial && next.Revision == _state.Revision && next.Phase == _state.Phase &&
            next.Messages.LastOrDefault()?.Id == _state.Messages.LastOrDefault()?.Id &&
            next.Config.ModeratorId == _state.Config.ModeratorId &&
            next.Config.Rounds == _state.Config.Rounds && next.Config.DecisionMode == _state.Config.DecisionMode &&
            next.Config.DirectedDialogue == _state.Config.DirectedDialogue &&
            next.Config.DependencyFollowup==_state.Config.DependencyFollowup &&
            next.Config.Members.SequenceEqual(_state.Config.Members)) return;
        bool follow = initial || (_start + _visible.Length >= _history.Length &&
            _scroll.Extent.Height - _scroll.Viewport.Height - _scroll.Offset.Y < 36);
        if (_state.Revision != next.Revision) { _visible = []; _list.Children.Clear(); }
        _state = next;
        _history = next.Messages;
        if (SessionRun != null)
        {
            // Revisions are one-based, with one immutable origin per revision.
            _history = _originSessionHint is Guid origin ? next.Messages.Where(m =>
                m.Revision > 0 && m.Revision <= next.Revisions.Length &&
                next.Revisions[m.Revision - 1].OriginSessionId == origin).ToArray() : [];
        }
        var team = next.Config;
        var moderator = team.Members.FirstOrDefault(m => m.Id == team.ModeratorId);
        var waiting = team.Members.FirstOrDefault(m => m.Id == next.WaitingForMemberId);
        var mode = team.DecisionMode == RoomDecisionMode.UserApproval ? UiLocale.T("사용자 승인") : UiLocale.T("중재자 자율 결정");
        var moderatorCaption = UiLocale.T("중재자");
        if (!string.IsNullOrWhiteSpace(moderator?.Name) && moderator.Name != moderatorCaption)
            moderatorCaption += " " + moderator.Name;
        Get<TextBlock>("RoomSummary").Text =
            (_projectRoster == null
                ? UiLocale.F("{0} · 모델 {1}명 · {2}라운드 · {3}", "{0} · {1} participants · {2} round(s) · {3}", moderatorCaption, team.Members.Length, team.Rounds, mode)
                : UiLocale.F("{0} · {1}라운드 · {2}", "{0} · {1} round(s) · {2}", moderator == null ? UiLocale.F("중재자 미지정","Moderator needed") : moderatorCaption, team.Rounds, mode)) +
            (team.DirectedDialogue ? UiLocale.F(" · 역할 질문/답변", " · Role Q&A") : "") +
            (team.DependencyFollowup?UiLocale.F(" · 추가 답변 최대 {0}회"," · up to {0} follow-ups",Math.Min(8,(team.Members.Length-1)*2)):"");
        Get<TextBlock>("CurrentGoal").Text = string.IsNullOrWhiteSpace(next.Goal)
            ? (_projectRoster == null ? UiLocale.F("세션 협업방", "Session room") : UiLocale.T("프로젝트 기본 협업방")) : $"R{next.Revision}   {next.Goal.ReplaceLineEndings(" ")}";
        Get<TextBlock>("RoomStatus").Text = next.Phase switch
        {
            RoomPhase.WaitingForModel => UiLocale.F("{0} 응답 대기 중", "Waiting for {0}", waiting?.Name ?? UiLocale.T("모델")) +
                (string.Equals(waiting?.Model, "demo", StringComparison.OrdinalIgnoreCase) ? "" : $"   ·   {waiting?.Model}"),
            RoomPhase.AwaitingUser => UiLocale.F("중재자 제안 (정답 검증 아님) · 검토 후 승인하거나 직접 수정하세요.", "Moderator proposal (not verified) · Review and approve or edit."),
            RoomPhase.Completed => UiLocale.T("최종 결정 완료"),
            RoomPhase.Cancelled => UiLocale.T("사용자가 중지했습니다."),
            RoomPhase.Failed => UiLocale.T("응답을 받지 못했습니다."),
            RoomPhase.Interrupted => UiLocale.T("앱 종료로 중단되었습니다."),
            _ => UiLocale.T("첫 목표를 입력하면 참여 모델이 차례로 의견을 나눕니다.")
        };
        if(next.WaitingForQuestionId is Guid qid&&next.Messages.FirstOrDefault(m=>m.Id==qid) is {} asked)
            Get<TextBlock>("RoomStatus").Text+=UiLocale.F(" · 필수 질문 답변 대기 {0} → {1}"," · Waiting on required question {0} → {1}",asked.Author,asked.DirectedQuestion?.TargetTag);
        var resume=Get<Button>("ResumeProjectButton");
        resume.IsVisible=resume.IsEnabled=_prepareAutoTeam!=null&&next.CanContinue;
        resume.Content=UiLocale.F("저장된 차례 재개","Resume saved turn");
        var outstanding = RoomDirectedDialogue.Pending(next.Messages.Where(m=>m.Revision==next.Revision));
        if (outstanding.Length>0)
            Get<TextBlock>("RoomStatus").Text += UiLocale.F(" · 미해결 질문 {0} (필수 {1})",
                " · Open questions {0} (required {1})",outstanding.Length,outstanding.Count(q=>q.Required));
        bool active = Active(next);
        Get<Button>("TeamButton").Content = _projectRoster!=null ? UiLocale.F("프로젝트 참여자","Project participants") : active ? UiLocale.T("참여 모델 보기") : UiLocale.T("참여 모델 및 설정");
        Get<Button>("StopRoom").IsVisible = active || _prepareAutoTeam!=null && next.FailedTurn!=null;
        Get<Button>("LoadGoal").IsVisible = next.Phase != RoomPhase.Idle;
        Get<Button>("ApproveButton").IsVisible = next.Phase == RoomPhase.AwaitingUser &&
            !string.IsNullOrWhiteSpace(next.Proposal);
        Get<Button>("DecideButton").IsVisible = next.Phase != RoomPhase.Idle;
        Get<Button>("DecideButton").Content = next.Phase == RoomPhase.Completed ? UiLocale.T("최종 결정 수정") : UiLocale.T("직접 결정");
        string send = active ? UiLocale.T("개입 및 재논의") : UiLocale.T("새 목표 전송");
        var direction = Get<Button>("DirectionButton");
        var approval = Get<Button>("ApproveButton").IsVisible;
        direction.Content = _projectRoster!=null && _prepareAutoTeam==null ? UiLocale.F("독립 실행 준비 중","Independent run pending") : send + "  ↑";
        direction.IsEnabled=_projectRoster==null || _prepareAutoTeam!=null && !active;
        direction.Classes.Set("primary", !approval);
        direction.Classes.Set("subtle", approval);
        Get<TextBlock>("ShortcutHint").Text = DesktopShortcuts.Modifier + " + Enter   " + send;
        _input.Watermark = active ? UiLocale.T("기존 목표를 대체할 전체 내용을 입력하세요. ‘목표 불러오기’로 수정할 수 있습니다.") : UiLocale.T("함께 해결할 목표를 입력하세요.");
        UpdateOriginHint();
        var load = Get<Button>("LoadGoal");
        load.IsEnabled = OwnsGoal && string.IsNullOrWhiteSpace(_input.Text);
        _input.IsReadOnly = !CanWrite;
        if (!OwnsGoal)
        {
            load.IsVisible = Get<Button>("DecideButton").IsVisible =
                Get<Button>("ApproveButton").IsVisible = Get<Button>("StopRoom").IsVisible = false;
            Get<TextBlock>("CurrentGoal").Text = UiLocale.F("선택한 세션의 협업 기록", "Selected session history");
            Get<TextBlock>("RoomStatus").Text = !_originSessionHint.HasValue
                ? UiLocale.F("먼저 세션을 선택하세요.", "Select a session first.")
                : active ? UiLocale.F("다른 세션에서 협업 중입니다. 해당 세션에서 검토하세요.",
                    "Collaboration is active in another session. Switch to that session to review it.")
                : UiLocale.T("함께 해결할 목표를 입력하세요.");
            direction.IsEnabled = CanWrite;
            _input.Watermark = CanWrite ? UiLocale.T("함께 해결할 목표를 입력하세요.") : "";
            if (!CanWrite) Get<TextBlock>("ShortcutHint").Text = "";
        }
        ShowError(OwnsGoal ? next.Error : null);
        if (next.Phase == RoomPhase.WaitingForModel && next.WaitingSince.HasValue) _clock.Start();
        else _clock.Stop();
        ShowElapsed();
        Page(follow ? LastPage : _start, follow ? true : null,
            follow ? null : _start + _visible.Length);
    }

    private void ShowElapsed()
    {
        var label = Get<TextBlock>("WaitTime");
        if (!_clock.IsEnabled || _state.WaitingSince is not { } since) { label.Text = ""; return; }
        var elapsed = DateTimeOffset.UtcNow - since;
        label.Text = elapsed < TimeSpan.Zero ? "0:00" : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    private int LastPage => Math.Max(0, _history.Length - PageSize);

    // A fixed number of live rows, including when years of messages are persisted.
    private void Page(int start, bool? bottom, int? end = null)
    {
        var messages = _history;
        _start = Math.Clamp(start, 0, messages.Length);
        var length = Math.Clamp((end ?? messages.Length) - _start, 0, PageSize);
        var page = messages.AsSpan(_start, length).ToArray();
        Get<Button>("EarlierPage").IsVisible = _start > 0;
        Get<Button>("LaterPage").IsVisible = _start + length < messages.Length;
        Get<Button>("LatestPage").IsVisible = messages.Length > 0;
        Get<TextBlock>("PageRange").Text = messages.Length == 0 ? "" :
            UiLocale.F("발언 {0}–{1} / {2}", "Messages {0}–{1} / {2}", _start+1,_start+page.Length,messages.Length);
        if (_list.Children.Count == 0 || !_visible.SequenceEqual(page))
        {
            if (_visible.Length == 0) _list.Children.Clear();
            int first = page.Length == 0 ? -1 : Array.FindIndex(_visible, m => m.Id == page[0].Id);
            int keep = 0;
            if (first >= 0)
            {
                while (keep < page.Length && first + keep < _visible.Length &&
                       page[keep] == _visible[first + keep]) keep++;
                for (int i = 0; i < first; i++) _list.Children.RemoveAt(0);
            }
            while (_list.Children.Count > keep) _list.Children.RemoveAt(_list.Children.Count - 1);
            foreach (var message in page.Skip(keep)) _list.Children.Add(Row(message));
            if (page.Length == 0) _list.Children.Add(new TextBlock
            {
                Text = UiLocale.T("여기에 참여 모델의 공개 발언과 최종 결정이 표시됩니다."),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 44), Opacity = 0.7
            });
            _visible = page;
        }
        int request = ++_scrollRequest;
        if (bottom is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || request != _scrollRequest) return;
            if (bottom.Value) _scroll.ScrollToEnd();
            else _scroll.Offset = default;
        }, DispatcherPriority.Background);
    }

    private static readonly IBrush Accent = Brush.Parse("#B3CDFF");
    private static readonly IBrush Decision = Brush.Parse("#A3E5C4");
    private static readonly IBrush UserBubble = Brush.Parse("#2A2B2F");
    private static readonly IBrush Muted = Brush.Parse("#A9B5C5");
    private Control Row(RoomMessage message)
    {
        var role = message.Kind switch
        {
            RoomMessageKind.User => UiLocale.T("사용자"),
            RoomMessageKind.ModeratorProposal => UiLocale.F("중재자 제안 (검증 아님)", "Moderator proposal (not verified)"),
            RoomMessageKind.Decision => UiLocale.T("최종 결정"),
            RoomMessageKind.System => UiLocale.T("안내"),
            _ => UiLocale.T("참여 모델")
        };
        bool highlighted = message.Kind is RoomMessageKind.Decision or RoomMessageKind.ModeratorProposal;
        var color = message.Kind == RoomMessageKind.Decision ? Decision : highlighted ? Accent : Muted;
        var row = new StackPanel { Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = (message.SenderRoleTag ?? (message.Author == role ? role : $"{message.Author}   ·   {role}")) +
                $"   ·   R{message.Revision}   ·   {message.CreatedAt.ToLocalTime():MM.dd HH:mm}",
            FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = color,
            TextWrapping = TextWrapping.Wrap
        });
        row.Children.Add(new SelectableTextBlock
        {
            Text = message.Content, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 24
        });
        if (message.RequestedSamplingSeed is int seed)
            row.Children.Add(new TextBlock { Text=message.SeedDisposition switch
            {
                RoomSamplingSeedDisposition.Unsupported => UiLocale.F("시드 {0} · 이 경로는 미지원", "Seed {0} · unsupported on this route", seed),
                RoomSamplingSeedDisposition.Submitted => UiLocale.F("시드 {0} · 지원 엔진에 전달됨", "Seed {0} · sent to supported engine", seed),
                _ => UiLocale.F("시드 {0} · 실제 적용 여부 미확인", "Seed {0} · application unconfirmed", seed)
            },
                TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12 });
        if(message.FollowupQuestionId.HasValue)
            row.Children.Add(new TextBlock{Text=UiLocale.F("필수 질문 추가 답변","Required-question follow-up"),TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12});
        if (message.DirectedQuestion is { } question)
            row.Children.Add(new SelectableTextBlock { Text=UiLocale.F("질문 → {0}{1}: {2}", "Question → {0}{1}: {2}",
                question.TargetTag,question.Required?UiLocale.F(" (필수)"," (required)"):"",question.Text),
                TextWrapping=TextWrapping.Wrap,Foreground=Accent,FontSize=13 });
        if (message.DirectedReply is { } reply)
            row.Children.Add(new SelectableTextBlock { Text=UiLocale.F("{0} → {1}: {2}", "{0} → {1}: {2}",
                reply.Status==RoomDirectedReplyStatus.Answered?UiLocale.F("답변","Answer"):UiLocale.F("차단 사유","Blocked"),
                reply.ToTag,reply.Text),TextWrapping=TextWrapping.Wrap,Foreground=Accent,FontSize=13 });
        if (message.DirectedRejected)
            row.Children.Add(new TextBlock { Text=UiLocale.F("역할 메시지 형식 오류 · 일반 발언으로 유지됨",
                "Invalid role metadata · retained as ordinary speech"),TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12 });
        if (_parseSkill is not null && _reviewSkill is not null)
        {
            try
            {
                var result = _parseSkill(message, _state.Revision);
                if (result.Status == SkillProposalStatus.Ready && result.Proposal is { } proposal)
                {
                    var review = new Button {
                        Content = UiLocale.F("제안된 스킬 검토 · {0}", "Review suggested skill · {0}", proposal.SkillId),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    review.Classes.Add("subtle");
                    review.Click += async (_, _) =>
                    {
                        try { await _reviewSkill(this, proposal); }
                        catch (Exception ex) { ShowError(ex.Message); }
                    };
                    row.Children.Add(new TextBlock { Text=proposal.Description, TextWrapping=TextWrapping.Wrap, FontSize=12, Foreground=Muted });
                    row.Children.Add(review);
                }
            }
            catch { /* invalid or unavailable suggestion has no execution action */ }
        }
        try
        {
            var artifact = ArtifactProposalParser.Parse(message, _state.Revision);
            if (artifact.Status == ArtifactProposalStatus.Ready && artifact.Proposal is { } fileProposal)
            {
                var review = new Button {
                    Content = UiLocale.F("새 파일 제안 검토 · {0}개", "Review new-file proposal · {0}", fileProposal.Files.Length),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                review.Classes.Add("subtle");
                review.Click += async (_,_) =>
                {
                    try
                    {
                        var current = _service.Snapshot(_projectId);
                        var currentMessage = current.Messages.SingleOrDefault(m=>m.Id==fileProposal.SourceMessageId);
                        var fresh = currentMessage is null ? null : ArtifactProposalParser.Parse(currentMessage, current.Revision).Proposal;
                        if (fresh is null || fresh.SourceSha256!=fileProposal.SourceSha256 || fresh.Revision!=fileProposal.Revision)
                            throw new InvalidOperationException(UiLocale.F("이전 목표의 파일 제안입니다.", "This file proposal is stale."));
                        await new ArtifactReviewWindow(_service,_projectId,fresh,_workspaceFolder).ShowDialog(this);
                    }
                    catch(Exception ex) { ShowError(ex.Message); }
                };
                row.Children.Add(new TextBlock { Text=fileProposal.Description, TextWrapping=TextWrapping.Wrap, FontSize=12, Foreground=Muted });
                row.Children.Add(review);
            }
        }
        catch { /* invalid proposal has no action */ }
        if (message.Kind == RoomMessageKind.User)
            return new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(48, 0, 0, 0),
                Background = UserBubble, Padding = new Thickness(16, 12), CornerRadius = new CornerRadius(16), Child = row
            };
        return highlighted ? new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0), BorderBrush = color,
            Padding = new Thickness(14, 3), Child = row
        } : row;
    }
}
