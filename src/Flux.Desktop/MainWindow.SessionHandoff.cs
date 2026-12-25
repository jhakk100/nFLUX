using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Flux.Core;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private bool _sharedTab;
    private readonly Dictionary<(Guid Project, bool Shared), Guid> _lastSessions = new();

    private Guid PreferredSession(SessionInfo[] visible)
    {
        var key = (_projectId, _sharedTab);
        if (_lastSessions.TryGetValue(key, out var last) && visible.Any(s => s.Id == last)) return last;
        _lastSessions.Remove(key);
        return visible.LastOrDefault()?.Id ?? Guid.Empty;
    }
    private SessionHandoffService Handoff => new(_service,_rooms);

    private void UpdateSharedSessionLabels()
    {
        var local=C<Button>("LocalSessionsTab"); var shared=C<Button>("SharedSessionsTab");
        local.Content=UiLocale.F("로컬 세션","Local sessions");
        shared.Content=UiLocale.F("공유된 세션","Shared sessions");
        local.Classes.Set("selected",!_sharedTab); shared.Classes.Set("selected",_sharedTab);
        C<Button>("MoveSharedSession").Content=_sharedTab ? UiLocale.F("로컬로 이동","Move to local")
            : UiLocale.F("공유된 세션으로 이동","Move to shared");
        C<Button>("ExportSharedSession").Content=UiLocale.F("선택 세션 내보내기","Export selected session");
        C<Button>("ReceiveSharedSession").Content=UiLocale.F("다른 기기 세션 받기","Receive device session");
        C<Button>("ExportSharedSession").IsVisible=_sharedTab;
        C<Button>("ReceiveSharedSession").IsVisible=_sharedTab;
    }

    private void ShowSharedTab(bool shared)
    {
        if (_sharedTab==shared) return;
        _sharedTab=shared;
        var visible = _service.Snapshot().Sessions.Where(s => s.ProjectId == _projectId && s.IsShared == shared).ToArray();
        SwitchSession(PreferredSession(visible));
    }

    private async Task MoveSharedSessionAsync()
    {
        var project=_projectId; var id=_sessionId; var shared=!_sharedTab;
        if (id==Guid.Empty) return;
        var session=_service.Snapshot().Sessions.FirstOrDefault(s=>s.Id==id && s.ProjectId==project);
        if (session==null) return;
        var ui=new FeatureUi(UiLocale.Instance.English);
        try
        {
            var detail=SessionTitle(session)+"\n\n"+(shared
                ? UiLocale.F("공유된 세션 탭으로 분류만 변경합니다. 별도 내보내기와 기기 승인이 있어야 전송됩니다.",
                    "Move into Shared sessions locally only. Nothing is sent until you export and approve a peer.")
                : UiLocale.F("로컬 탭으로 이동합니다. 이미 내려받은 상대 기기의 사본은 지워지지 않습니다. 공유 중인 nflux-node 콘솔도 종료하세요.",
                    "Move to the local tab. Already received copies are not deleted. Stop any running session-share nflux-node console too."));
            if (!await ui.ConfirmAsync(this,UiLocale.F("세션 분류 변경","Change session visibility"),detail,UiLocale.F("이동","Move")) ||
                _closed || _projectId!=project || _sessionId!=id || _sharedTab==shared) return;
            Handoff.SetShared(project,id,shared,userApproved:true);
            _sharedTab=shared;
            SwitchSession(id);
        }
        catch { SetNotice(UiLocale.F("세션 이동 실패 · 진행 중이거나 완료되지 않은 작업을 확인하세요.","Could not move session. Check active or incomplete turns.")); }
    }

    private static string ReviewHandoff(SessionHandoff snapshot)
    {
        var details=UiLocale.F("제목: {0}\n세션: {1}\n완료 대화: {2}\nSHA-256: {3}",
            "Title: {0}\nSession: {1}\nCompleted turns: {2}\nSHA-256: {3}",snapshot.Title,snapshot.SessionId,snapshot.Revision,snapshot.HeadSha256);
        return details+"\n\n"+string.Join("\n\n",snapshot.Turns.Select(t=>
            UiLocale.F("사용자: ","User: ")+t.Goal+"\n"+UiLocale.F("최종 답변: ","Final answer: ")+t.Decision));
    }

    private async Task ExportSharedSessionAsync()
    {
        var project=_projectId; var id=_sessionId;
        if (!_sharedTab || id==Guid.Empty) return;
        var ui=new FeatureUi(UiLocale.Instance.English);
        try
        {
            var snapshot=Handoff.Capture(id,true);
            var warning=UiLocale.F("선택한 완료 대화 전체를 별도 로컬 파일에 저장합니다. 대화 내용 자체에 비밀이나 경로가 포함되어 있다면 같이 저장됩니다. 모델 설정, 인증서, 연결 정보, 다른 세션은 포함하지 않습니다. 내용을 확인하세요. 아직 네트워크 전송은 없습니다.",
                "Save only the selected completed dialogue in a local file. Secrets or paths written in the dialogue itself will be included. Model settings, certificates, connections, and other sessions are excluded. Review the contents. No network transfer yet.");
            if (!await ui.ConfirmAsync(this,UiLocale.F("공유 세션 내보내기 검토","Review session export"),
                warning+"\n\n"+ReviewHandoff(snapshot),UiLocale.F("파일 저장","Save file")) || _closed ||
                _projectId!=project || _sessionId!=id || !_sharedTab) return;
            if (Handoff.Capture(id,true).HeadSha256!=snapshot.HeadSha256) throw new InvalidOperationException();
            var file=await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title=UiLocale.F("새 공유 세션 파일","New shared session file"),
                SuggestedFileName=$"session-{id:N}-r{snapshot.Revision}.nflux-session.json",
                DefaultExtension="json",ShowOverwritePrompt=true,
                FileTypeChoices=[new FilePickerFileType("nflux session") { Patterns=["*.nflux-session.json"] }]
            });
            if (file==null || _closed || _projectId!=project || _sessionId!=id || !_sharedTab ||
                Handoff.Capture(id,true).HeadSha256!=snapshot.HeadSha256) return;
            var path=file.TryGetLocalPath();
            if (path==null || !Path.IsPathFullyQualified(path) || !path.EndsWith(".nflux-session.json",StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("//") || path.StartsWith(@"\\") ||
                (OperatingSystem.IsMacOS() && (path.StartsWith("/Volumes/",StringComparison.OrdinalIgnoreCase) ||
                                               path.StartsWith("/Network/",StringComparison.OrdinalIgnoreCase))) ||
                (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Fixed))
                throw new ArgumentException();
            var options=new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            using (var output=new FileStream(path,options)) { output.Write(SessionHandoffCodec.Encode(snapshot)); output.Flush(true); }
            var guide=UiLocale.F("저장됨. 공유할 기기의 nflux-node help 에서 share-session 명령을 확인하세요. 이 파일 하나와 승인된 인증서를 선택하면 10분 동안 제공되며 모델을 실행하지 않습니다. 상대 기기의 ‘원격 기기’에서 등록·승인 후 아래 ID와 해시로 세션을 받으세요.",
                "Saved. On this host, see nflux-node help for share-session. Select this one file and approved certificates to offer it for 10 minutes without starting a model. On the receiver, register and approve the host under Remote devices, then fetch this ID and hash.");
            var win=Dialog(UiLocale.F("공유 세션 준비됨","Session offer prepared"),570,360);
            var close=MakeButton(UiLocale.F("닫기","Close"),"primary");
            close.Click+=(_,_)=>win.Close();
            win.Content=new StackPanel { Margin=new Avalonia.Thickness(22),Spacing=10,Children=
            {
                ui.Note(guide),ui.Field(UiLocale.F("저장 파일","Saved file"),ui.Entry(path,readOnly:true,maxLength:4096)),
                ui.Field("Session ID",ui.Entry(snapshot.SessionId.ToString("D"),readOnly:true)),
                ui.Field("SHA-256",ui.Entry(snapshot.HeadSha256,readOnly:true)),close
            } };
            await win.ShowDialog(this);
        }
        catch { SetNotice(UiLocale.F("내보내기 실패 · 새 파일 이름, 완료된 대화 및 세션 크기를 확인하세요.","Export failed. Check the new filename, completed turns, and session size.")); }
    }
}
