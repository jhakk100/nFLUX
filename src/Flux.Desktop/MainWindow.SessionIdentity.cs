using Avalonia;
using Avalonia.Controls;
using Flux.Core;
using Flux.Core.Rooms;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private bool _editingSessionIdentity;

    private bool BoundRolesCurrent(RoomState state)
    {
        var sessions = _service.Snapshot().Sessions.Where(s => s.ProjectId == state.ProjectId)
            .ToDictionary(s => s.Id);
        return state.Config.Members.All(m => m.BoundSessionId is not Guid id ||
            sessions.TryGetValue(id, out var session) && session.RoleTag != null &&
            session.RoleTag == m.Name && m.Id == id && session.SamplingSeed == m.SamplingSeed);
    }

    private async Task EditSessionIdentityAsync(bool create = false)
    {
        if (_editingSessionIdentity || _closed || _projectId == Guid.Empty) return;
        var project = _projectId; var scope = _sessionId; var shared = _sharedTab;
        var previous = create ? null : _service.Snapshot().Sessions
            .FirstOrDefault(s => s.ProjectId == project && s.Id == scope);
        if (!create && previous == null) return;
        _editingSessionIdentity = true;
        try
        {
            var win = Dialog(create ? UiLocale.F("새 세션", "New session") :
                UiLocale.F("세션 이름 수정", "Edit session identity"), 460, 420);
            var tag = new TextBox { Name = "SessionRoleTag", MaxLength = SessionRoleTag.MaxLength,
                Text = create ? _service.SuggestRoleTag(project) : previous?.RoleTag ?? "",
                Watermark = "BE-2" };
            var title = new TextBox { Name = "SessionFreeTitle", MaxLength = 160,
                Text = create || previous?.Title == "새 대화" ? "" : previous?.Title,
                Watermark = UiLocale.F("예: 모델 연결 (비우면 자동 제목)", "e.g. Model connection (blank: automatic title)") };
            var seedNote = Label(create ? UiLocale.F("저장 시 독립 시드가 생성됩니다.", "An independent seed is generated on save.") :
                previous?.SamplingSeed is int seed ? UiLocale.F("세션 시드: {0} (적용 여부는 모델에 따라 다름)", "Session seed: {0} (support depends on model)", seed) :
                UiLocale.F("이전 세션 · 시드 미설정", "Legacy session · no seed set"),12,"#A5B0BE");
            var generate = new CheckBox { Name="GenerateSessionSeed", IsVisible=!create && previous?.SamplingSeed==null,
                Content=UiLocale.F("독립 시드 생성", "Generate independent seed") };
            var error = Label("", 12, "#FFB5A9");
            var cancel = MakeButton(UiLocale.T("취소"), "ghost");
            var save = MakeButton(create ? UiLocale.T("만들기") : UiLocale.T("저장"), "primary");
            save.Name = "SessionIdentitySave";
            cancel.Click += (_, _) => win.Close((Guid?)null);
            save.Click += (_, _) =>
            {
                if (_closed || _projectId != project || _sharedTab != shared || !create && _sessionId != scope)
                { win.Close((Guid?)null); return; }
                try
                {
                    var label = SessionRoleTag.Normalize(tag.Text);
                    if (create && label is null) label = _service.SuggestRoleTag(project);
                    var name = string.IsNullOrWhiteSpace(title.Text) ? "새 대화" : title.Text.Trim();
                    if (create)
                    {
                        var id = _service.CreateSession(project, name, label);
                        if (shared) _service.SetSessionShared(id, true, userApproved:true);
                        win.Close((Guid?)id);
                        return;
                    }
                    var latest = _service.Snapshot().Sessions.FirstOrDefault(s => s.ProjectId == project && s.Id == scope);
                    if (latest == null || latest.RoleTag != previous!.RoleTag || latest.Title != previous.Title || latest.SamplingSeed != previous.SamplingSeed)
                        throw new InvalidOperationException(UiLocale.F("세션이 변경되었습니다. 다시 여세요.", "Session changed. Reopen the editor."));
                    var room = _rooms.Snapshot(project);
                    bool bound = room.Config.Members.Any(m => m.BoundSessionId == scope);
                    bool seedChange = generate.IsChecked == true && latest.SamplingSeed == null;
                    if (bound && (latest.RoleTag != label || seedChange) && (InProgress(room.Phase) || room.FailedTurn != null ||
                        room.Phase == RoomPhase.Interrupted || label == null))
                        throw new InvalidOperationException(UiLocale.F("연결된 협업을 먼저 해결하거나 참여자 연결을 해제하세요.",
                            "Resolve the linked collaboration or remove its session binding first."));
                    _service.RenameSession(scope, name, label);
                    int? updatedSeed = seedChange ? _service.EnsureSamplingSeed(scope) : latest.SamplingSeed;
                    if (bound && (latest.RoleTag != label || seedChange))
                    {
                        // Identity only: do not change any model, role instruction, moderator or permissions.
                        // If the second file fails, BoundRolesCurrent prevents running a stale binding.
                        try { _rooms.Configure(project, room.Config with
                            { Members = room.Config.Members.Select(m => m.BoundSessionId == scope ?
                                m with { Name = label!, SamplingSeed=updatedSeed } : m).ToArray() }); }
                        catch { SetNotice(UiLocale.F("세션 이름표는 저장됐습니다. 협업 참여자 설정을 다시 저장하세요.",
                            "Session tag saved. Re-save the collaboration team settings.")); }
                    }
                    win.Close((Guid?)scope);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                { error.Text = ex.Message; }
                catch { error.Text = UiLocale.F("세션 이름을 저장할 수 없습니다.", "Could not save the session identity."); }
            };
            win.Content = new StackPanel { Margin = new Thickness(23), Spacing = 9, Children =
            {
                Label(UiLocale.F("이름표 (프로젝트 내 고유)", "Role tag (unique in this project)"), 14, "#E5E8EC"),
                tag,
                Label(UiLocale.F("세션 이름", "Session title"), 14, "#E5E8EC"),
                title,
                Label(UiLocale.F("예: BE-2 - 모델 연결 · 협업방에서는 BE-2만 표시합니다.",
                    "Example: BE-2 - Model connection · the room shows only BE-2."), 12, "#A5B0BE"),
                seedNote, generate, error, Buttons(cancel, save)
            } };
            var result = await win.ShowDialog<Guid?>(this);
            if (result is Guid id && !_closed && _projectId == project && _sharedTab == shared)
            {
                if (create) SwitchSession(id);
                else Refresh();
                C<TextBox>("PromptBox").Focus();
            }
        }
        catch { SetNotice(UiLocale.F("세션 이름 편집을 열 수 없습니다.", "Could not open the session identity editor.")); }
        finally { _editingSessionIdentity = false; }
    }
}
