using Avalonia.Controls;
using Avalonia.Media;
using Flux.Core;
using Flux.Core.Rooms;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private ProjectRosterEntry[]? _shownProjectEntries;
    private Guid _shownRosterProject,_shownRosterModerator;
    private bool _shownRosterAvailable;

    private void SetPersonalParticipantPanel()
    {
        C<TextBlock>("ParticipantPanelTitle").Text=UiLocale.F("개인 작업 협업","Personal workspace collaboration");
        C<TextBlock>("ParticipantPanelDescription").Text=UiLocale.F("기존 개별 세션 실행 설정","Legacy individual-session execution settings");
        C<TextBlock>("ParticipantPanelFootnote").Text=UiLocale.F("개인 작업의 기존 협업 기록 및 실행 설정입니다.","Legacy collaboration history and execution settings for personal work.");
        if(_shownProjectEntries!=null){_shownProjectEntries=null;_shownConfig=null;}
    }

    private void RefreshProjectParticipants(ProjectChildRoster roster)
    {
        // Never reuse the legacy individual-session config to stand in for actual child membership.
        RoomState? state=null;
        try{state=_projectRooms?.Snapshot(roster.ProjectId);}catch(ArgumentException){}catch(InvalidOperationException){}
        bool available=state!=null;
        state??=new RoomState(roster.ProjectId,new RoomConfig([],Guid.Empty,RoomDecisionMode.UserApproval,1){AutoRoster=true},
            RoomPhase.Idle,0,"",[],null,null,null,null,null);
        if(!state.Config.AutoRoster || state.ProjectId!=roster.ProjectId)
        {
            available=false;
            state=new RoomState(roster.ProjectId,new RoomConfig([],Guid.Empty,RoomDecisionMode.UserApproval,1){AutoRoster=true},
                RoomPhase.Idle,0,"",[],null,null,null,null,null);
        }
        var view = DisplayRoster(roster, state);
        C<TextBlock>("ParticipantPanelTitle").Text=UiLocale.F("프로젝트 실제 참여자","Actual project participants");
        C<TextBlock>("ParticipantPanelDescription").Text = view.Summary(state.Config.ModeratorId);
        C<TextBlock>("ParticipantPanelFootnote").Text=UiLocale.F("프로젝트 협업방은 개별 세션 기록과 분리되어 있습니다. 새 참여자는 다음 리비전에 반영됩니다.",
            "Project collaboration has separate history. New participants enter the next revision.");
        C<TextBlock>("RevisionLabel").Text=available?$"REV {state.Revision:00}":"—";
        C<TextBlock>("GoalLabel").Text=string.IsNullOrWhiteSpace(state.Goal)?UiLocale.T("아직 시작한 목표가 없습니다."):state.Goal;
        var waiting=view.Members.FirstOrDefault(m=>m.Child.SessionId==state.WaitingForMemberId);
        string status=!available?UiLocale.F("프로젝트 협업 기록을 확인할 수 없습니다.","Project room status unavailable."):
            state.Phase switch
            {
                RoomPhase.WaitingForModel=>UiLocale.F("{0} 응답 대기 중","Waiting for {0}",waiting?.Child.RoleTag??UiLocale.F("현재 리비전","current revision")),
                RoomPhase.AwaitingUser=>UiLocale.T("중재자 제안 · 사용자 승인 대기"),
                RoomPhase.Completed=>UiLocale.T("최종 결정 완료"),
                RoomPhase.Cancelled=>UiLocale.T("협업 중지됨"),
                RoomPhase.Interrupted=>UiLocale.F("저장된 협업 중단 · 직접 재개 가능","Saved collaboration interrupted · explicit resume"),
                RoomPhase.Failed=>UiLocale.T("협업 실패"),
                _=>UiLocale.T("입력 대기 중")
            };
        if(view.Members.Length>RoomService.MaxParticipants)
            status+=" · "+UiLocale.F("실행 최대 9명 · 모든 하위 세션 표시","Run limit 9 · all children shown");
        if(view.Active&&view.Members.Any(m=>m.Pending))
            status+=" · "+UiLocale.F("다음 리비전 대기 {0}명","Pending next revision: {0}",view.Members.Count(m=>m.Pending));
        C<TextBlock>("GoalStatus").Text=status;
        C<TextBlock>("RoomMode").Text=UiLocale.F("독립 프로젝트 협업 · 사용자 승인 · {0}라운드","Independent project room · user approval · {0} round(s)",state.Config.Rounds);
        if(_shownProjectEntries==null||_shownRosterProject!=roster.ProjectId||_shownRosterModerator!=state.Config.ModeratorId||
            _shownRosterAvailable!=available||!_shownProjectEntries.SequenceEqual(view.Members))
        {
            var panel=C<StackPanel>("WorkersPanel");panel.Children.Clear();_waitingLabels.Clear();
            foreach(var member in view.Members)
            {
                var column=new StackPanel{Spacing=5};
                column.Children.Add(Label(member.Child.SessionId==state.Config.ModeratorId?UiLocale.T("중재자"):
                    UiLocale.T("참여자"),11,"#97A0AC"));
                var title=Label(member.DisplayTitle,14,"#E5E8EC",FontWeight.SemiBold);
                title.Name="ProjectRosterSidebarMember";
                column.Children.Add(title);
                // Use route status only, not raw model references or endpoints.
                column.Children.Add(Label(member.Status,12,"#B1B9C2"));
                if(member.Pending)column.Children.Add(Label(UiLocale.F("다음 리비전 대기","Pending next revision"),12,"#E6B77D"));
                var label=Label(UiLocale.T("응답 대기 중"),12,"#B3CDFF");
                _waitingLabels.Add(member.Child.SessionId,label);column.Children.Add(label);
                var card=new Border{Child=column};card.Classes.Add("card");panel.Children.Add(card);
            }
            _shownProjectEntries=view.Members;_shownRosterProject=roster.ProjectId;
            _shownRosterModerator=state.Config.ModeratorId;_shownRosterAvailable=available;_shownConfig=null;
        }
        foreach(var (id,label) in _waitingLabels)
            label.IsVisible=available&&state.Phase==RoomPhase.WaitingForModel&&id==state.WaitingForMemberId;
    }
}
