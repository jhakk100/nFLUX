using Flux.Desktop.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Flux.Core.Rooms;
using Flux.Core;

namespace Flux.Desktop;

public sealed partial class RoomWindow
{
    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Muted
    };

    private static Button ActionButton(string text, string style)
    {
        var button = new Button { Content = text };
        button.Classes.Add(style);
        return button;
    }

    private static Window Editor(string title, Control body, int height, string? action, Action save, string? actionName=null)
    {
        var window = new Window
        {
            Title = title, Width = 700, Height = height, MinWidth = 570, MinHeight = 365,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(20) };
        root.Children.Add(new ScrollViewer { Content = body });
        var footer = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        var error = Note("");
        error.Foreground = Brush.Parse("#FFB5A9");
        error.IsVisible = false;
        footer.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right
        };
        var close = ActionButton(action is null ? UiLocale.T("닫기") : UiLocale.T("취소"), "ghost");
        close.Click += (_, _) => window.Close();
        buttons.Children.Add(close);
        if (action != null)
        {
            var confirm = ActionButton(action, "primary");
            if (actionName != null) confirm.Name = actionName;
            confirm.Click += (_, _) =>
            {
                try { save(); window.Close(); }
                catch (Exception ex) { error.Text = ex.Message; error.IsVisible = true; }
            };
            buttons.Children.Add(confirm);
        }
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);
        window.Content = root;
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        return window;
    }

    private async Task EditDecisionAsync()
    {
        var revision = _state.Revision;
        var expectedDecision = _state.Revisions.LastOrDefault()?.DecisionMessageId;
        var field = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 16000,
            Text = _state.FinalDecision ?? _state.Proposal ?? "",
            Watermark = UiLocale.T("최종 결정 내용을 작성하세요."), MinHeight = 210, MaxHeight = 340
        };
        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(Note(UiLocale.F("R{0} · 확정하면 현재 토론이 종료되고 작성한 내용이 최종 결정으로 기록됩니다.", "R{0} · Confirming ends this discussion and records your final decision.", revision)));
        body.Children.Add(field);
        var dialog = Editor(UiLocale.T("사용자 최종 결정"), body, 490, UiLocale.T("최종 확정"), () =>
        {
            if (!OwnsGoal || _service.Snapshot(_projectId).Revision != revision)
                throw new InvalidOperationException(UiLocale.T("새 목표로 변경되었습니다. 최신 토론을 확인하세요."));
            _service.Override(_projectId, revision, expectedDecision, field.Text?.Trim() ?? "");
            _operation++;
        });
        dialog.Opened += (_, _) => field.Focus();
        await dialog.ShowDialog(this);
    }

    private static ComboBox Choice(int selected, params string[] options) => new()
    {
        ItemsSource = options, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private sealed record SessionChoice(Guid? Id, string Tag, int? Seed=null)
    {
        public override string ToString() => Tag;
    }

    private sealed record MemberFields(Guid ManualId, RadioButton Moderator, TextBox Name, TextBox Model,
        TextBox Role, Border Card, Control? PickModel, ComboBox Binding, int? ManualSeed)
    {
        public RoomMember Read()
        {
            var session = Binding.SelectedItem as SessionChoice;
            return new RoomMember(session?.Id ?? ManualId, session?.Id.HasValue == true ? session.Tag : Name.Text?.Trim() ?? "",
                Model.Text?.Trim() ?? "", Role.Text?.Trim() ?? "") { BoundSessionId = session?.Id, SamplingSeed = session?.Id.HasValue == true ? session.Seed : ManualSeed };
        }
    }

    private MemberFields MemberEditor(RoomMember member, Guid moderator, int index)
    {
        var pick = new RadioButton { Content = UiLocale.T("중재자"), GroupName = "roomModerator", IsChecked = member.Id == moderator };
        var name = new TextBox { Text = member.Name, Watermark = UiLocale.T("표시 이름"), MaxLength = 80 };
        var model = new TextBox { Name = $"MemberModel{index}", Text = member.Model, Watermark = UiLocale.T("모델 ID"), MaxLength = 256 };
        var role = new TextBox
        {
            Text = member.Role, Watermark = UiLocale.T("역할과 지시"), MaxLength = 512, TextWrapping = TextWrapping.Wrap, MaxHeight = 90
        };
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,2*,3*") };
        fields.Children.Add(pick);
        name.Margin = model.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(name, 1);
        Grid.SetColumn(model, 2);
        fields.Children.Add(name);
        fields.Children.Add(model);
        var group = new StackPanel { Spacing = 7 };
        group.Children.Add(Note(UiLocale.F("참여자 {0} · 이름표 / 모델 ID / 역할", "Participant {0} · Role tag / model ID / role",index+1)));
        var choices = new List<SessionChoice> { new(null, UiLocale.F("수동 참여자", "Manual participant")) };
        choices.AddRange((_taggedSessions?.Invoke() ?? Array.Empty<Flux.Core.SessionInfo>())
            .Where(s => s.ProjectId == _projectId && s.RoleTag != null)
            .Select(s => new SessionChoice(s.Id, s.RoleTag!,s.SamplingSeed)));
        if (member.BoundSessionId.HasValue && !choices.Any(c => c.Id == member.BoundSessionId))
            choices.Add(new(member.BoundSessionId, member.Name)); // Save rejects a stale binding.
        var binding = new ComboBox { Name = $"MemberSession{index}", ItemsSource = choices,
            SelectedItem = choices.First(c => c.Id == member.BoundSessionId),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var seedLabel = Note("");
        void BoundName()
        {
            bool linked = binding.SelectedItem is SessionChoice { Id: not null } session;
            name.IsReadOnly = linked;
            if (linked) name.Text = ((SessionChoice)binding.SelectedItem!).Tag;
            var seed = linked ? ((SessionChoice)binding.SelectedItem!).Seed : member.BoundSessionId.HasValue ? null : member.SamplingSeed;
            seedLabel.Text = seed is int value ? UiLocale.F("요청 시드: {0} (지원 여부는 모델에 따라 다름)", "Requested seed: {0} (model support varies)", value)
                : UiLocale.F("저장 시 독립 시드 생성", "Generate independent seed on save");
        }
        binding.SelectionChanged += (_,_) => BoundName();
        BoundName();
        group.Children.Add(binding);
        group.Children.Add(fields);
        group.Children.Add(seedLabel);
        var pickers = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        if (_modelPicker is not null)
        {
            var chooseModel = ActionButton(UiLocale.F("등록 모델 선택", "Choose registered model"), "ghost");
            chooseModel.HorizontalAlignment = HorizontalAlignment.Right;
            chooseModel.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(model) is not Window owner) return;
                try
                {
                    var reference = await _modelPicker(owner);
                    if (reference is not null) model.Text = reference;
                }
                catch (Exception ex) { ShowError(ex.Message); }
            };
            pickers.Children.Add(chooseModel);
        }
        if (_remotePicker != null)
        {
            var remote = ActionButton(UiLocale.F("원격 기기","Remote device"),"ghost");
            remote.Name = $"MemberRemote{index}";
            remote.Click += async (_,_) => {
                if (TopLevel.GetTopLevel(model) is not Window owner) return;
                try { if (await _remotePicker(owner) is {} target) model.Text = target; }
                catch { ShowError(UiLocale.F("원격 기기를 확인하세요.","Check remote devices.")); }
            };
            var summary = Note("");
            void UpdateTarget()
            {
                var value = model.Text?.Trim() ?? "";
                summary.IsVisible = RemoteReference.IsRemote(value);
                summary.Text = summary.IsVisible ? _remoteDisplay?.Invoke(value) : "";
            }
            model.TextChanged += (_,_) => UpdateTarget();
            UpdateTarget();
            group.Children.Add(summary);
            pickers.Children.Add(remote);
        }
        group.Children.Add(pickers);
        group.Children.Add(role);
        var card = new Border { Child = group, Margin = new Thickness(0, 0, 10, 0) };
        card.Classes.Add("card");
        return new MemberFields(member.BoundSessionId.HasValue ? Guid.NewGuid() : member.Id,
            pick, name, model, role, card, pickers, binding,member.BoundSessionId.HasValue?null:member.SamplingSeed);
    }

    private async Task ShowProjectRosterAsync()
    {
        var body=new StackPanel{Spacing=10};
        var status=Note("");
        void Render()
        {
            body.Children.Clear();
            var roster=_projectRoster!();
            var summary = Note(roster.Summary(_service.Snapshot(_projectId).Config.ModeratorId));
            summary.Name = "RosterReadiness";
            body.Children.Add(summary);
            body.Children.Add(Note(UiLocale.F("프로젝트 하위 세션은 자동 참여합니다. 별도의 가입은 없습니다. 이 목록은 실행 또는 모델 로드를 시작하지 않습니다.",
                "Project child sessions participate automatically; no separate join. This roster does not start inference or load models.")));
            if(roster.Members.Length<2)body.Children.Add(Note(UiLocale.F("협업에는 모델이 지정된 두 세션 이상이 필요합니다. 개별 세션은 계속 사용할 수 있습니다.",
                "Collaboration requires at least two configured child sessions. Individual sessions remain available.")));
            if(roster.Members.Length>RoomService.MaxParticipants)body.Children.Add(Note(UiLocale.F("현재 실행 한도는 9명입니다. 모든 세션을 표시하고 있으며 초과 인원을 누락하지 않습니다.",
                "Current execution limit is nine. Every child session is shown; none is silently omitted.")));
            if(roster.PreviousOnly>0)body.Children.Add(Note(UiLocale.F("이전 실행 설정의 {0}명은 실제 하위 세션이 아니므로 자동 목록에 포함하지 않습니다. 기존 기록은 보존됩니다.",
                "{0} previous execution participants are not actual child sessions and are excluded from this roster. History is preserved.",roster.PreviousOnly)));
            if (_chooseModerator != null) body.Children.Add(Note(UiLocale.F(
                "중재자를 지정하고 각 세션의 모델 설정에서 LIVE와 전용 모델을 선택하세요. 로드가 확인된 관리형 모델만 준비 수에 포함됩니다. 등록 API는 요청 전 검토하며 여기서 연결을 시험하지 않습니다. 최종 결정은 사용자가 합니다.",
                "Choose a moderator and set a LIVE model for each session. Only confirmed loaded managed models count as ready. Registered APIs are reviewed before use and are not probed here. You make the final decision.")));
            if(_openLegacy!=null)
            {
                var legacy=ActionButton(UiLocale.F("개별 세션 협업방 열기","Open session room"),"ghost");
                legacy.Click+=(_,_)=>{(TopLevel.GetTopLevel(legacy) as Window)?.Close();Avalonia.Threading.Dispatcher.UIThread.Post(_openLegacy);};body.Children.Add(legacy);
            }
            body.Children.Add(status);
            var config=_service.Snapshot(_projectId).Config;
            if(_chooseModerator!=null)
            {
                var extra=new CheckBox{Name="DependencyFollowupToggle",IsChecked=config.DependencyFollowup,
                    Content=UiLocale.F("필수 역할 질문에 추가 답변 기회 허용","Allow bounded follow-ups for required role questions"),
                    IsEnabled=!roster.Active&&config.AutoRoster&&config.DirectedDialogue&&config.Members.Length>=3};
                extra.Click+=(_,_)=>{try{
                    var current=_service.Snapshot(_projectId);
                    if(Active(current)||current.CanContinue||current.Phase==RoomPhase.Interrupted)throw new InvalidOperationException("Resolve the current revision first.");
                    _service.Configure(_projectId,current.Config with {DependencyFollowup=extra.IsChecked==true});
                }catch(Exception ex){status.Text=ex.Message;extra.IsChecked=_service.Snapshot(_projectId).Config.DependencyFollowup;}};
                body.Children.Add(extra);
                body.Children.Add(Note(UiLocale.F("이미 예정된 역할 발언을 우선합니다. 필요한 경우 최대 {0}회 추가 요청 (역할당 최대 2회, 질문당 1회, 요청당 최대 출력 768토큰). API 입력·추론 비용은 별도일 수 있습니다. 미해결 질문은 중재자 실행을 막습니다.",
                    "Use scheduled role turns first. If needed, up to {0} extra calls (2 per role, 1 per question, up to 768 requested output tokens per call). API input/reasoning charges may apply. Unanswered required questions block the moderator.",Math.Min(8,Math.Max(0,roster.Members.Length-1)*2))));
            }
            foreach(var row in roster.Members)
            {
                var tag=row.Child.RoleTag??UiLocale.F("이름표 미설정","Untagged");
                var stack=new StackPanel{Spacing=4};
                stack.Children.Add(new TextBlock{Name="RosterMember",Text=row.DisplayTitle,TextWrapping=TextWrapping.Wrap,FontWeight=FontWeight.SemiBold});
                stack.Children.Add(Note(UiLocale.F("이름표: {0} · {1}", "Role tag: {0} · {1}",tag,row.Child.SessionId)));
                stack.Children.Add(Note(row.Status));
                if(_chooseModerator!=null)
                {
                    if(config.ModeratorId==row.Child.SessionId)stack.Children.Add(Note(UiLocale.F("현재 중재자","Current moderator")));
                    else
                    {
                        var pick=ActionButton(UiLocale.F("중재자로 지정","Set as moderator"),"ghost");
                        pick.Name="ProjectModeratorPick";pick.Tag=row.Child.SessionId;
                        pick.IsEnabled=!roster.Active&&roster.Members.Length>=2&&roster.Members.Length<=RoomService.MaxParticipants;
                        pick.Click+=(_,_)=>{try{_chooseModerator(row.Child.SessionId);status.Text=UiLocale.F("중재자를 지정했습니다. 모델 실행은 시작하지 않았습니다.","Moderator selected. No inference started.");Render();}
                            catch(Exception ex){status.Text=ex.Message;}};
                        stack.Children.Add(pick);
                    }
                }
                if(row.Pending)stack.Children.Add(Note(UiLocale.F("다음 리비전 대기 · 현재 실행 설정은 유지됩니다.","Pending next revision · current execution remains frozen.")));
                body.Children.Add(new Border{Child=stack,Classes={"card"}});
            }
        }
        Render();
        var dialog=Editor(UiLocale.F("프로젝트 자동 참여 목록","Automatic project roster"),body,700,null,()=>{});
        void Changed()=>Avalonia.Threading.Dispatcher.UIThread.Post(()=>{if(dialog.IsVisible)Render();});
        if(_rosterSource!=null)_rosterSource.Changed+=Changed;
        _service.Changed+=Changed;
        RosterSettingsChanged+=Changed;
        try{await dialog.ShowDialog(this);}
        finally{if(_rosterSource!=null)_rosterSource.Changed-=Changed;_service.Changed-=Changed;RosterSettingsChanged-=Changed;}
    }

    private async Task EditTeamAsync()
    {
        if(_projectRoster!=null){await ShowProjectRosterAsync();return;}
        var config = _state.Config;
        bool locked = Active(_state);
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(Note(locked
            ? UiLocale.T("토론을 중지하거나 결정을 마치면 참여 모델과 규칙을 바꿀 수 있습니다.")
            : UiLocale.T("중재자는 마지막에 전체 의견을 종합합니다. 사용자 승인 모드에서는 제안을 검토한 뒤 직접 확정합니다. 자율 모드에서는 중재안이 바로 확정되며 나중에 수정할 수 있습니다.")));
        body.Children.Add(Note(UiLocale.T("DEMO는 실제 추론 없이 진행됩니다. LIVE에서는 모델 ID에 demo를 두면 앱 설정의 조정자 또는 작업자 모델을 사용합니다.")));
        var count = Choice(config.Members.Length - 2, Enumerable.Range(2,RoomService.MaxParticipants-1)
            .Select(n=>UiLocale.F("참여자 {0}명", "{0} participants",n)).ToArray());
        count.Name = "TeamParticipantCount";
        body.Children.Add(Note(UiLocale.F("중재자 1명 포함 최대 9명 · 모델 호출은 순차 실행합니다. 2라운드는 앞선 역할에 질문할 기회를 한 번 더 줍니다.",
            "Up to 9 including one moderator · model calls remain serial. Two rounds give earlier roles another opportunity to reply.")));
        var rounds = Choice(config.Rounds - 1, UiLocale.T("1라운드"), UiLocale.T("2라운드"));
        var mode = Choice(config.DecisionMode == RoomDecisionMode.UserApproval ? 0 : 1, UiLocale.T("사용자 승인"), UiLocale.T("중재자 자율 결정"));
        var options = new Grid { ColumnDefinitions = new ColumnDefinitions("140,120,*"), IsEnabled = !locked };
        options.Children.Add(count);
        rounds.Margin = new Thickness(8, 0);
        Grid.SetColumn(rounds, 1);
        Grid.SetColumn(mode, 2);
        options.Children.Add(rounds);
        options.Children.Add(mode);
        body.Children.Add(options);
        var directed = new CheckBox { Name="DirectedDialogue", IsChecked=config.DirectedDialogue,
            Content=UiLocale.F("역할 간 직접 질문 / 답변", "Direct role questions / replies") };
        body.Children.Add(directed);
        body.Children.Add(Note(UiLocale.F(
            "정해진 라운드 안에서 역할 이름표로 질문합니다. 필수 질문이 해결되지 않으면 자동 결정을 중지합니다. 현재 원격 기기 참여는 지원하지 않습니다.",
            "Ask by role within the existing rounds. Unanswered required questions block automatic decisions. Remote-device roles are not supported in this mode yet.")));
        var rows = new List<MemberFields>();
        for (int i = 0; i < RoomService.MaxParticipants; i++)
        {
            var member = config.Members.ElementAtOrDefault(i) ??
                new RoomMember(Guid.NewGuid(), $"참여자 {i + 1}", "demo", "다른 관점에서 제안을 검토합니다.");
            var row = MemberEditor(member, config.ModeratorId, i);
            row.Moderator.IsEnabled = !locked;
            row.Binding.IsEnabled = !locked;
            row.Name.IsReadOnly = locked || row.Binding.SelectedItem is SessionChoice { Id: not null };
            row.Model.IsReadOnly = row.Role.IsReadOnly = locked;
            if (row.PickModel is not null) row.PickModel.IsEnabled = !locked;
            rows.Add(row);
            body.Children.Add(row.Card);
        }
        void UpdateMembers()
        {
            int size = count.SelectedIndex + 2;
            directed.IsEnabled = !locked && size >= 3;
            if (size < 3) directed.IsChecked = false;
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].Card.IsVisible = i < size;
                if (i >= size) rows[i].Moderator.IsChecked = false;
            }
            if (!rows.Any(r => r.Moderator.IsChecked == true)) rows[0].Moderator.IsChecked = true;
        }
        count.SelectionChanged += (_, _) => UpdateMembers();
        UpdateMembers();
        var dialog = Editor(UiLocale.T("참여 모델과 결정 방식"), body, 690, locked ? null : UiLocale.T("설정 저장"), () =>
        {
            var selected = rows.Take(count.SelectedIndex + 2).ToArray();
            var moderator = selected.FirstOrDefault(r => r.Moderator.IsChecked == true)
                ?? throw new InvalidOperationException(UiLocale.T("중재자를 한 명 선택하세요."));
            var members = selected.Select(r => r.Read()).ToArray();
            var current = (_taggedSessions?.Invoke() ?? Array.Empty<Flux.Core.SessionInfo>()).ToDictionary(s => s.Id);
            if (members.Any(m => m.BoundSessionId is Guid id &&
                (!current.TryGetValue(id,out var session) || session.ProjectId != _projectId || session.RoleTag != m.Name)))
                throw new InvalidOperationException(UiLocale.F("세션 이름표가 변경되었습니다. 다시 선택하세요.", "Session tag changed. Choose it again."));
            var decision = mode.SelectedIndex == 1 ? RoomDecisionMode.ModeratorAutonomy : RoomDecisionMode.UserApproval;
            var baseConfig = new RoomConfig(members, moderator.Read().Id, decision, rounds.SelectedIndex + 1)
                { DirectedDialogue = directed.IsChecked == true };
            // Avoid assigning a seed if the team selection is structurally invalid.
            if (members.Select(m=>m.Id).Distinct().Count()!=members.Length ||
                members.Any(m=>string.IsNullOrWhiteSpace(m.Name)||string.IsNullOrWhiteSpace(m.Model)||string.IsNullOrWhiteSpace(m.Role)))
                throw new InvalidOperationException(UiLocale.F("중복되거나 누락된 참여자를 확인하세요.","Check duplicate or missing participants."));
            var used = current.Values.Where(s=>s.ProjectId==_projectId).Select(s=>s.SamplingSeed)
                .Concat(members.Where(m=>m.BoundSessionId==null).Select(m=>m.SamplingSeed)).ToList();
            for (int i=0; i<members.Length;i++)
            {
                var member=members[i];
                int seed = member.BoundSessionId is Guid id ? current[id].SamplingSeed ??
                    (_ensureSessionSeed?.Invoke(id) ?? throw new InvalidOperationException("Could not assign session seed.")) :
                    member.SamplingSeed ?? SamplingSeedGenerator.NewDistinct(used);
                used.Add(seed);
                members[i]=member with { SamplingSeed=seed };
            }
            _service.Configure(_projectId, baseConfig with { Members=members });
        }, "TeamSave");
        await dialog.ShowDialog(this);
    }
}
