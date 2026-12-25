using Flux.Core.Rooms;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Flux.Core;
using Flux.Desktop;

static class ValidationSmoke
{
    public static void Run(MainWindow main, Action<Button> click, Func<Window,Window> watch, Action pump, bool en)
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }
        static T Find<T>(Window w, string id) where T : Control =>
            w.GetLogicalDescendants().OfType<T>().Single(x => x.Name == id);
        Window Child(Window? except = null) =>
            watch(main.OwnedWindows.OfType<Window>().Single(w => w != except && w.IsVisible));
        void Enter(TextBox box)
        {
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            pump();
        }
        var service = (FluxService)typeof(MainWindow).GetField("_service",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        int Count() => service.Snapshot().Projects.Count();
        var count = Count();
        if (en) click(Find<Button>(main, "LanguageButton"));
        click(Find<Button>(main, "NewProjectButton"));
        var dialog = Child();
        var input = Find<TextBox>(dialog, "ProjectName");
        var error = Find<TextBlock>(dialog, "ProjectNameError");
        var create = Find<Button>(dialog, "ProjectCreate");
        click(create);
        Check(error.IsEffectivelyVisible && error.Text == (en ? "Enter a project name." : "프로젝트 이름을 입력하세요."),
            "empty click explains required name");
        input.Text = "temporary";
        pump();
        Check(string.IsNullOrEmpty(error.Text), "name hint cleared before keyboard retry");
        input.Text = "   ";
        pump();
        Enter(input);
        Check(dialog.IsVisible && !string.IsNullOrEmpty(error.Text) && Count() == count, "whitespace blocked");
        input.Text = "  validation fixture  ";
        pump();
        Check(string.IsNullOrEmpty(error.Text), "name hint clears before submit");
        if (en) Enter(input); else click(create);
        pump();
        var project = service.Snapshot().Projects.Single(p => p.Name == "validation fixture");
        int Sessions() => service.ProjectRoster(project.Id).Children.Length;
        Check(Count() == count + 1 && Sessions() == 1, "one trimmed project and session");

        click(Find<Button>(main, "RoomButton"));
        var room = Child();
        var direction = Find<TextBox>(room, "Direction");
        var warning = Find<SelectableTextBlock>(room, "RoomError");
        var send = Find<Button>(room, "DirectionButton");
        var summary = Find<TextBlock>(room, "RosterSummary");
        Check(summary.Text!.Contains(en ? "Requires 2" : "세션 2"), "session condition visible before sending");
        click(send);
        var required = en ? "Enter a goal or changes." : "목표나 변경할 내용을 입력하세요.";
        Check(warning.IsVisible && warning.Text == required, "blank goal");
        direction.Text = "   ";
        pump();
        Check(warning.Text == required, "spaces retain warning");
        direction.Text = "draft";
        pump();
        Check(warning.IsVisible && warning.Text!.Contains(en ? "Add a session" : "새 세션"),
            "session recovery without another send");
        click(send);
        Check(direction.Text == "draft" && !room.OwnedWindows.Any(), "blocked send preserves draft");
        click(Find<Button>(main, "NewSessionButton"));
        click(Find<Button>(Child(room), "SessionIdentitySave"));
        pump();
        Check(Sessions() == 2 && !warning.IsVisible && direction.Text == "draft", "second session clears warning");
        direction.Text = "";
        pump();
        click(send);
        direction.Text = "recovered";
        pump();
        Check(!warning.IsVisible && direction.Text == "recovered", "valid roster clears blank goal");
        typeof(RoomWindow).GetMethod("ShowError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(room, new object[] { "non-validation error" });
        direction.Text += "!";
        pump();
        Check(warning.IsVisible && warning.Text == "non-validation error", "unrelated error preserved");
        room.Close();
        pump();

        T Field<T>(object owner, string field) => (T)owner.GetType().GetField(field,
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        void MainClick(string id) => click(Find<Button>(main, id));
        var prompt = Find<TextBox>(main, "PromptBox");
        var children = service.ProjectRoster(project.Id).Children;
        var first = children[0].SessionId;
        var sessions = Find<StackPanel>(main, "SessionsPanel");
        click(sessions.Children.OfType<Button>().Last());
        Check(Field<Guid>(main, "_sessionId") == first, "selected older session");
        const string goal = "S1-only draft";
        prompt.Text = goal;
        pump();
        for (int i = 0; i < 3; i++)
        {
            MainClick("SharedSessionsTab");
            Check(Field<Guid>(main, "_sessionId") == Guid.Empty && string.IsNullOrEmpty(prompt.Text),
                "empty shared tab shows no local draft");
            MainClick("LocalSessionsTab");
            Check(Field<Guid>(main, "_sessionId") == first && prompt.Text == goal, "local selection and draft restored");
        }
        var projects = Find<StackPanel>(main, "ProjectsPanel");
        click(projects.Children.OfType<Button>().First());
        Check(Field<Guid>(main, "_projectId") != project.Id, "changed project");
        click(projects.Children.OfType<Button>().Last());
        Check(Field<Guid>(main, "_sessionId") == first && prompt.Text == goal, "project selection restored");

        var sessionStore = Field<RoomService>(main, "_rooms");
        var projectStore = Field<RoomService>(main, "_projectRooms");
        Check(prompt.Watermark!.Contains("DEMO") && prompt.Watermark.Contains(en ? "session" : "세션"), "DEMO destination");
        MainClick("SendButton");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (sessionStore.Snapshot(project.Id).Phase != RoomPhase.AwaitingUser &&
            timer.Elapsed < TimeSpan.FromSeconds(8)) pump();
        pump();
        var rev = sessionStore.Snapshot(project.Id);
        Check(rev.Phase == RoomPhase.AwaitingUser && rev.Revision == 1 && rev.OriginSessionId == first &&
            rev.Goal == goal && rev.Messages.Length > 1 && projectStore.Snapshot(project.Id).Revision == 0,
            "only session store advanced to user approval");
        var card = Find<TextBlock>(main, "SummaryTitle").Text!;
        Check(card.Contains("DEMO") && card.Contains("REV 01") && card.Contains(en ? "Session room" : "세션"),
            "session card names actual mode");
        foreach (var link in new[] { "RoomButton", "ReviewButton" })
        {
            MainClick(link);
            var current = Child();
            Check(ReferenceEquals(Field<RoomService>(current, "_service"), sessionStore) &&
                Field<Guid>(current, "_projectId") == project.Id &&
                Find<TextBlock>(current, "CurrentGoal").Text!.Contains(goal) &&
                Find<TextBlock>(current, "ProviderHint").Text!.Contains("DEMO") &&
                Find<Button>(current, "ApproveButton").IsVisible, link + " same session revision and approval");
            current.Close();
            pump();
        }
        var second = children.Single(c => c.SessionId != first).SessionId;
        void Select(Guid id)
        {
            if (Field<Guid>(main, "_sessionId") != id)
                click(sessions.Children.OfType<Button>().ElementAt(id==second?0:1));
            if (Field<Guid>(main, "_sessionId") != id) throw new Exception("session selection");
        }
        Select(second);
        prompt.Text = "QA-2 private";
        pump();
        MainClick("RoomButton");
        var otherRoom = Child();
        var otherInput = Find<TextBox>(otherRoom,"Direction");
        var load = Find<Button>(otherRoom,"LoadGoal");
        if (load.IsEnabled && load.IsVisible) click(load);
        Console.WriteLine($"ownerFirst={rev.OriginSessionId == first} selectedSecond={Field<Guid>(main, "_sessionId")==second} goalCopied={otherInput.Text==goal} mainUnchanged={prompt.Text=="QA-2 private"}");
        Check(string.IsNullOrEmpty(otherInput.Text) && prompt.Text=="QA-2 private", "foreign goal blocked");
        Check(!load.IsVisible && otherInput.IsReadOnly &&
            !Find<Button>(otherRoom,"DirectionButton").IsEnabled &&
            !Find<Button>(otherRoom,"ApproveButton").IsVisible &&
            !Find<TextBlock>(otherRoom,"CurrentGoal").Text!.Contains(goal) &&
            !Find<StackPanel>(otherRoom,"Transcript").GetLogicalDescendants()
                .OfType<SelectableTextBlock>().Any(t=>t.Text?.Contains(goal)==true),
            "other active session cannot read, revise or approve the goal");
        void StaleClick(string name) => Find<Button>(otherRoom,name).RaiseEvent(
            new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        StaleClick("LoadGoal");
        Check(string.IsNullOrEmpty(otherInput.Text), "stale click cannot copy goal");
        otherInput.Text = "QA-2 direction";
        StaleClick("DirectionButton");
        StaleClick("ApproveButton");
        pump();
        Check(sessionStore.Snapshot(project.Id).Revision == rev.Revision &&
            sessionStore.Snapshot(project.Id).Phase == RoomPhase.AwaitingUser, "stale actions cannot revise or approve");
        Select(first);
        Check(string.IsNullOrEmpty(otherInput.Text) && load.IsVisible && load.IsEnabled, "owner has separate room draft");
        click(load);
        Check(otherInput.Text == goal && !load.IsEnabled, "owner can load own goal");
        Select(second);
        MainClick("RoomButton");
        Check(otherInput.Text == "QA-2 direction" && prompt.Text == "QA-2 private" && !load.IsVisible,
            "reused room restores only selected session drafts");
        Select(first);
        Check(otherInput.Text == goal, "owner draft restored after switching back");
        otherRoom.Close();
        pump();
        var caption = Find<TextBlock>(main, "HeaderSubtitle").Text!;
        Check(caption.Contains(goal), "auto-title from sent goal");
        MainClick("ProjectRoomButton");
        var independent = Child();
        Check(ReferenceEquals(Field<RoomService>(independent, "_service"), projectStore) &&
            !Find<TextBlock>(independent, "CurrentGoal").Text!.Contains(goal), "separate project store");
        click(Find<Button>(independent, "TeamButton"));
        var team = watch(independent.OwnedWindows.OfType<Window>().Single(w => w.IsVisible));
        Check(team.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Name == "RosterMember" && t.Text == caption),
            "project roster matches main auto-title");
        var pick = team.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "ProjectModeratorPick" && Equals(b.Tag, first));
        click(pick);
        var ready = en ? "Sessions 2 · Models ready 0/2" : "세션 2 · 모델 준비 0/2";
        Check(Find<TextBlock>(team, "RosterReadiness").Text!.Contains(ready) &&
            Find<TextBlock>(independent, "RosterSummary").Text!.Contains(ready) &&
            !Find<TextBlock>(independent, "RoomSummary").Text!.Contains("모델 2명"), "moderator does not invent readiness");
        team.Close();
        pump();
        independent.Close();
        pump();
        MainClick("PanelButton");
        Check(Find<StackPanel>(main, "WorkersPanel").GetLogicalDescendants().OfType<TextBlock>()
            .Any(t => t.Name == "ProjectRosterSidebarMember" && t.Text == caption), "sidebar auto-title matches");
        var isolated = projectStore.Snapshot(project.Id);
        Check(isolated.Config.ModeratorId == first && isolated.Revision == 0 && isolated.Messages.Length == 0 &&
            !isolated.Config.Members.Any(m => m.Role.Contains(goal)) &&
            sessionStore.Snapshot(project.Id).Phase == RoomPhase.AwaitingUser,
            "display title excluded from execution, no automatic decision or project turn");

        // A completed goal must not be copied into a fresh run under a different origin.
        MainClick("RoomButton");
        var finished = Child();
        click(Find<Button>(finished, "ApproveButton"));
        Check(sessionStore.Snapshot(project.Id).Phase == RoomPhase.Completed, "owner approves own demo");
        Select(second);
        var nextInput = Find<TextBox>(finished, "Direction");
        var nextLoad = Find<Button>(finished, "LoadGoal");
        nextLoad.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(!nextLoad.IsVisible && !nextInput.IsReadOnly && string.IsNullOrEmpty(nextInput.Text),
            "completed foreign goal cannot seed a new run");
        const string newGoal = "QA-2 explicit goal";
        nextInput.Text = newGoal;
        pump();
        click(Find<Button>(finished, "DirectionButton"));
        timer.Restart();
        while (sessionStore.Snapshot(project.Id).Phase != RoomPhase.AwaitingUser &&
            timer.Elapsed < TimeSpan.FromSeconds(8)) pump();
        pump();
        var next = sessionStore.Snapshot(project.Id);
        Check(next.OriginSessionId == second && next.Goal == newGoal && next.Revision == 2 &&
            next.Phase == RoomPhase.AwaitingUser && prompt.Text == "QA-2 private" &&
            projectStore.Snapshot(project.Id).Revision == 0, "new goal bound only to second session");
        var visible = Find<StackPanel>(finished, "Transcript").GetLogicalDescendants()
            .OfType<SelectableTextBlock>().Select(t => t.Text).ToArray();
        Check(visible.Any(t => t == newGoal) && !visible.Any(t => t?.Contains(goal)==true),
            "second session transcript excludes completed first revision");
        click(nextLoad);
        Check(nextInput.Text == newGoal, "second session loads only own goal");
        finished.Close();
        pump();
        Select(first);

        MainClick("PanelButton");
        MainClick("SharedSessionsTab");
        Guid AddShared()
        {
            MainClick("NewSessionButton");
            click(Find<Button>(Child(), "SessionIdentitySave"));
            pump();
            return Field<Guid>(main, "_sessionId");
        }
        var sharedA = AddShared();
        var sharedB = AddShared();
        click(sessions.Children.OfType<Button>().Last());
        prompt.Text = "shared draft";
        pump();
        MainClick("LocalSessionsTab");
        Check(Field<Guid>(main, "_sessionId") == first && prompt.Text != "shared draft", "local selection after shared edits");
        MainClick("SharedSessionsTab");
        Check(Field<Guid>(main, "_sessionId") == sharedA && sharedA != sharedB && prompt.Text == "shared draft",
            "nonempty shared selection and draft restored");
        MainClick("MoveSharedSession");
        click(Child().GetLogicalDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary")));
        pump();
        Check(Field<Guid>(main, "_sessionId") == sharedA && !Field<bool>(main, "_sharedTab"),
            "explicit move selects moved session");
        MainClick("SharedSessionsTab");
        Check(Field<Guid>(main, "_sessionId") == sharedB && prompt.Text != "shared draft",
            "removed selection falls back within shared tab");
    }
}
