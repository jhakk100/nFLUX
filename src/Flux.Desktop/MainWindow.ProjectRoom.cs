using Avalonia.Controls;
using Flux.Core.Connections;
using Flux.Core.Rooms;
using Flux.Core.RemoteNodes;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private async Task<IChatRoomProvider?> PrepareProjectRoomProviderAsync(Window owner,RoomState state,Guid? intended)
    {
        if(intended.HasValue||!state.Config.AutoRoster||state.OriginSessionId.HasValue)
            throw new InvalidOperationException("Invalid project room scope.");
        var roster=_service.ProjectRoster(state.ProjectId);
        var children=roster.Children;
        bool resuming=state.CanContinue&&state.Phase is RoomPhase.Interrupted or RoomPhase.Failed;
        if(roster.IsPersonal||state.Config.Members.Length<2||state.Config.Members.Length>RoomService.MaxParticipants||
            (resuming?state.Config.Members.Any(m=>!children.Any(c=>c.SessionId==m.Id)):
                !children.Select(c=>c.SessionId).SequenceEqual(state.Config.Members.Select(m=>m.Id))))
            throw new InvalidOperationException(UiLocale.F("프로젝트 참여자가 변경되었습니다. 다시 시도하세요.","Project participants changed. Try again."));
        var known=Registry.List().ToDictionary(c=>c.Id);
        var selected=new Dictionary<Guid,ApiConnection>();
        var routes=new Dictionary<Guid,ResolvedModelPreferences>();
        var external=new List<string>();
        string? managed=null;
        foreach(var member in state.Config.Members)
        {
            var child=children.Single(c=>c.SessionId==member.Id);
            if(!resuming&&(child.RoleTag!=member.Name||child.SamplingSeed!=member.SamplingSeed)||
                !_preferences.HasCustom(member.Id)||ExplicitSessionRosterModel(member.Id)!=member.Model)
                throw new InvalidOperationException(UiLocale.F("{0}의 세션 전용 모델을 지정하세요.","Choose a session-specific model for {0}.",member.Name));
            var route=_preferences.Resolve(member.Id);
            if(!route.Settings.Live)
                throw new InvalidOperationException(UiLocale.F("{0}의 LIVE 모델을 명시적으로 활성화하세요.","Explicitly enable LIVE for {0}.",member.Name));
            routes.Add(member.Id,route);
            if(ManagedLocalEngine.IsManagedModel(member.Model))
            {
                if(_engine?.Current?.RoomModel!=member.Model)throw new InvalidOperationException(UiLocale.F("{0} 모델이 로드되지 않았습니다. 직접 로드한 후 다시 시도하세요.","{0}'s model is not loaded. Load it explicitly and try again.",member.Name));
                managed=member.Model;continue;
            }
            if(!ModelReference.TryDecode(member.Model,out var connectionId,out var model)||!known.TryGetValue(connectionId,out var connection))
                throw new InvalidOperationException(UiLocale.F("{0}: 현재 독립 협업은 관리형 또는 등록 API 모델만 지원합니다. 원격 및 직접 주소는 별도 연결이 필요합니다.",
                    "{0}: independent collaboration supports managed or registered API routes only; remote and direct-address routes are unavailable.",member.Name));
            selected[connectionId]=connection;
            if(!new Uri(connection.BaseUrl).IsLoopback)external.Add($"{member.Name} · {model}\n{connection.Name} · {new Uri(connection.BaseUrl).GetLeftPart(UriPartial.Authority)}");
        }
        if(external.Count>0)
        {
            var ui=new FeatureUi(UiLocale.Instance.English);
            var detail=UiLocale.F("이 프로젝트의 현재 목표와 공개 협업 발언만 아래 API에 전송할 수 있습니다. 개별 세션 기록·파일·API 키는 자동 첨부되지 않습니다. 비용이 발생할 수 있습니다.",
                "Only the current project goal and public project discussion may be sent to these APIs. Individual session history, files and API keys are not attached automatically. Charges may apply.")
                +(state.Config.DependencyFollowup?"\n"+UiLocale.F("필수 질문 추가 요청 최대 {0}회, 요청당 출력 한도 768토큰. 입력 및 서비스별 추론 비용은 별도입니다.",
                    "Up to {0} extra required-question calls, each requesting at most 768 output tokens. Input and provider reasoning charges may apply separately.",
                    Math.Min(8,(state.Config.Members.Length-1)*2)):"")
                +"\n\n"+string.Join("\n\n",external);
            if(!await ui.ConfirmAsync(owner,UiLocale.F("프로젝트 외부 모델 검토","Review external project models"),detail,
                UiLocale.F("검토한 API에 전송","Send to reviewed APIs")))return null;
        }
        var current=ProjectRooms.Snapshot(state.ProjectId);
        if(_closed||current.Revision!=state.Revision||current.Phase!=state.Phase||
            current.Config.ModeratorId!=state.Config.ModeratorId||current.Config.Rounds!=state.Config.Rounds||
            current.Config.DecisionMode!=state.Config.DecisionMode||current.Config.DirectedDialogue!=state.Config.DirectedDialogue||current.Config.DependencyFollowup!=state.Config.DependencyFollowup||!current.Config.AutoRoster||!current.Config.Members.SequenceEqual(state.Config.Members)||
            !_service.ProjectRoster(state.ProjectId).Children.SequenceEqual(children)||
            routes.Any(x=>!_preferences.IsCurrent(x.Key,x.Value))||
            selected.Any(x=>!Registry.List().Contains(x.Value))||
            managed!=null&&_engine?.Current?.RoomModel!=managed)
            throw new InvalidOperationException(UiLocale.F("승인 중 프로젝트 참여자 또는 연결이 바뀌었습니다. 다시 검토하세요.","Participants or routes changed during review. Review again."));
        return new LiveProvider(new ProviderSettings{Live=true},"",Registry,selected,managed==null?null:_engine,null,
            new Dictionary<Guid,RemoteModelTarget>(),strictExplicit:true,routeCaption:RoomProviderCaption.Approved(managed!=null,managed==null?null:_engine?.Current?.Kind,selected.Values,false,false));
    }
}
