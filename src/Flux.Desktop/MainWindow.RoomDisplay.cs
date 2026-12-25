using Avalonia.Controls;
using Flux.Core;
using Flux.Core.Connections;
using Flux.Core.Rooms;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

// Only the session room uses these labels. Never infer a past run's mode from today's settings.
internal sealed class SessionRunLabel
{
    private int _revision;
    private string? _mode;
    internal void Record(int revision, IChatRoomProvider provider)
    {
        _revision = revision;
        _mode = provider is RoomDemoProvider ? "DEMO" : "LIVE";
    }

    internal string Caption(int revision)
    {
        var mode = _revision == revision ? _mode : null;
        return UiLocale.F("개별 세션 협업", "Session room") + " · " +
            (mode ?? UiLocale.F("실행 모드 미확인", "Mode unknown"));
    }
}

public sealed partial class MainWindow
{
    private readonly Dictionary<Guid, SessionRunLabel> _sessionRuns = new();
    private bool _headerShowsSession;
    private bool _personalProject;

    private SessionRunLabel SessionRun(Guid id)
    {
        if (!_sessionRuns.TryGetValue(id, out var run)) _sessionRuns[id] = run = new();
        return run;
    }

    private void DrawRoomLinks(RoomState room)
    {
        // A session revision and its review card must lead to the same store.
        _headerShowsSession = _personalProject || room.Revision > 0;
        var header = C<Button>("RoomButton");
        var project = C<Button>("ProjectRoomButton");
        project.IsVisible = !_personalProject && _headerShowsSession;
        project.Content = UiLocale.F("프로젝트 협업방", "Project room");
        header.Content = _headerShowsSession ? UiLocale.F("세션 협업방", "Session room") : project.Content;
        ToolTip.SetTip(header, _headerShowsSession
            ? UiLocale.F("메인에서 보낸 목표와 결정을 확인합니다.", "Review goals sent from the main conversation.")
            : UiLocale.F("세션별 LIVE 모델과 중재자를 설정합니다.", "Set up LIVE session models and a moderator."));
        ToolTip.SetTip(project, UiLocale.F("별도 기록 · 세션별 LIVE 모델과 중재자 설정",
            "Separate history · set up LIVE session models and a moderator"));
    }

    private ProjectRosterView DisplayRoster(ProjectChildRoster roster, RoomState state)
    {
        var view = ProjectRosterView.Build(roster, state, ExplicitSessionRosterModel, (id, model) =>
        {
            try { return DescribeRosterModel(id, model); }
            catch { return UiLocale.F("경로 미확인", "Route unknown"); }
        });
        var sessions = _service.Snapshot().Sessions.Where(s => s.ProjectId == roster.ProjectId)
            .ToDictionary(s => s.Id);
        var loaded = _engine?.Current?.RoomModel;
        return view with { Members = view.Members.Select(row =>
        {
            var id = row.Child.SessionId;
            // Display only. Never substitute an inferred title into the execution roster or prompts.
            var title = sessions.TryGetValue(id, out var session) ? SessionTitle(session) : row.DisplayTitle;
            var ready = loaded != null && row.Model == loaded && ManagedLocalEngine.IsManagedModel(loaded)
                && _preferences.HasCustom(id) && _preferences.Resolve(id).Settings.Live;
            return row with { Caption = title, Ready = ready };
        }).ToArray() };
    }
}
