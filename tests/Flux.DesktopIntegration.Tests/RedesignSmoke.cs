using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flux.Core.Connections;
using Flux.Desktop;

internal static partial class RedesignSmoke
{
    private const string Original = "alpha-47 · 원래 목표";
    private const string Revised = "omega-29 · 수정된 목표";
    private const string Decision = "나의 최종 결정 · user-only 173";
    private const string Draft = "임시 입력 · unchanged";
    private const string Connection = "Offline smoke";
    private const string ModelA = "synthetic-a";
    private const string ModelB = "synthetic-b";

    internal static void Run(bool reopen)
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? "";
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var state = Path.Combine(data, "FLUX2");
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(home) ||
            !Path.GetFileName(home).StartsWith("nflux-desktop.", StringComparison.Ordinal) ||
            data != Path.Combine(home, "data") || Directory.Exists(state) != reopen)
            throw new InvalidOperationException("Use bash run-redesign.sh with a disposable Linux profile.");

        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            UseHeadlessDrawing = true
        }).SetupWithoutStarting();

        var file = Path.Combine(state, "connections.json");
        var network = new DenyNetwork();
        using var registry = new ApiConnectionRegistry(file, network);
        var main = new MainWindow();
        // Same injected transport as SessionDefaultsSmoke. Persist through the real registry.
        var slot = typeof(MainWindow).GetField("_apiRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Update the registry injection seam before running UI tests.");
        if (slot.GetValue(main) is not null) throw new InvalidOperationException("Unexpected eager registry.");
        slot.SetValue(main, registry);
        try
        {
            main.Show();
            Pump(160);
            if (!reopen)
            {
                LayoutAndLanguage(main);
                Intervention(main);
                SaveModelOptions(main, file);
            }
            else
            {
                Check(Caption(main, "SendButton").Contains("Send"), "English survives process restart");
                Check(CountMessage(main, Decision) == 1, "one restored user decision");
                VerifyModelOptions(main, file);
                Named<TextBox>(main, "PromptBox").Text = "cancel only this goal";
                Click(main, "SendButton");
                Until(() => Named<Button>(main, "CancelButton").IsEffectivelyVisible, "stop control visible");
                Click(main, "CancelButton");
                Until(() => Named<Button>(main, "SendButton").IsEffectivelyVisible &&
                    Named<Button>(main, "SendButton").IsEnabled, "stopping returns to the composer");
                Check(CountMessage(main, Decision) == 1, "stopping preserves the earlier decision");
                Click(main, "LanguageButton");
                Check(Caption(main, "SendButton").Contains("전송") && CountMessage(main, Decision) == 1,
                    "switching back to Korean preserves decision text");
            }
        }
        finally { main.Close(); Pump(); }
        Check(network.Calls == 0, "zero registered API requests");
    }

    private static void LayoutAndLanguage(MainWindow main)
    {
        Check(Caption(main, "SendButton").Contains("전송") && Caption(main, "RoomButton").Contains("협업"),
            "Korean first run");
        var input = Named<TextBox>(main, "PromptBox");
        input.Text = Draft;
        var nav = Named<Border>(main, "Navigation");
        var details = Named<Border>(main, "RightPanel");
        var conversation = Named<Grid>(main, "ConversationLayout");
        Check(nav.IsVisible && !details.IsVisible, "left navigation only at startup");
        Check(Named<StackPanel>(main, "WelcomeHeading").IsEffectivelyVisible &&
            Grid.GetRow(Named<StackPanel>(main, "ComposerDock")) == 0 &&
            !Named<StackPanel>(main, "RunningActions").IsEffectivelyVisible,
            "empty session centers the composer and hides intervention actions");
        var width = conversation.Bounds.Width;
        Click(main, "NavigationButton");
        Check(!nav.IsVisible && conversation.Bounds.Width > width, "collapse navigation returns usable space");
        Click(main, "NavigationButton");
        Click(main, "PanelButton");
        Check(details.IsVisible && conversation.Bounds.Width < width, "collaboration panel opens on demand");
        Click(main, "PanelButton");
        Check(!details.IsVisible && input.Text == Draft, "layout changes keep draft");

        Click(main, "ModelButton");
        var settings = Modal(main);
        Check(Named<ComboBox>(settings, "DefaultsMode").SelectedIndex == 0, "model shortcut opens offline settings");
        settings.Close();
        Pump();
        Click(main, "RoomButton");
        var room = main.OwnedWindows.OfType<RoomWindow>().Single();
        var direction = Named<TextBox>(room, "Direction");
        direction.Text = "room · 방 초안";
        Check(Caption(room, "DirectionButton").Contains("목표"), "room starts in Korean");
        Click(main, "LanguageButton");
        Until(() => Caption(main, "SendButton").Contains("Send") && Caption(main, "RoomButton").Contains("room") &&
            Caption(room, "DirectionButton").Contains("goal"), "English labels in both open windows");
        Check(input.Text == Draft && direction.Text == "room · 방 초안", "both drafts preserved");
        Check(Named<TextBox>(main, "SessionSearch").Watermark?.Contains("Search") == true &&
            Named<TextBlock>(main, "WelcomeTitle").Text?.Contains("work") == true,
            "search and empty-state text localize without replacing the draft");
        room.Close();
        Pump();
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        Pump(140);
        foreach (var name in new[] { "SendButton", "ModelButton", "LanguageButton", "RoomButton" })
        {
            var button = Named<Button>(main, name);
            var p = button.TranslatePoint(default, main);
            Check(button.IsEffectivelyVisible && p.HasValue && p.Value.X >= -1 && p.Value.Y >= -1 &&
                button.Bounds.Width > 0 && button.Bounds.Height > 0 &&
                p.Value.X + button.Bounds.Width <= main.Bounds.Width + 1 &&
                p.Value.Y + button.Bounds.Height <= main.Bounds.Height + 1, "minimum viewport " + name);
        }
        Click(main, "PanelButton");
        Check(!nav.IsVisible && details.IsVisible, "narrow layout reserves space for collaboration");
        Click(main, "PanelButton");
        Check(nav.IsVisible && !details.IsVisible && input.Text == Draft, "narrow layout restores sidebar and draft");
        main.Width = 1180;
        main.Height = 800;
        Pump();
    }

    private static void Intervention(MainWindow main)
    {
        Named<TextBox>(main, "PromptBox").Text = Original;
        Click(main, "SendButton");
        Until(() => Named<StackPanel>(main, "RunningActions").IsEffectivelyVisible &&
            !Named<Button>(main, "SendButton").IsEffectivelyVisible, "running controls replace send");
        Check(!Named<StackPanel>(main, "WelcomeHeading").IsEffectivelyVisible &&
            Grid.GetRow(Named<StackPanel>(main, "ComposerDock")) == 1,
            "conversation docks composer after send");
        Click(main, "RoomButton");
        var room = main.OwnedWindows.OfType<RoomWindow>().Single();
        var approve = Named<Button>(room, "ApproveButton");
        Until(() => approve.IsEffectivelyVisible, "demo proposes, no automatic approval");
        var direction = Named<TextBox>(room, "Direction");
        direction.Text = Revised;
        Click(room, "DirectionButton");
        Until(() => Named<TextBlock>(room, "CurrentGoal").Text?.Contains(Revised) == true &&
            !approve.IsEffectivelyVisible, "intervention invalidates old approval");
        Until(() => approve.IsEffectivelyVisible, "replacement proposal ready");
        Click(main, "LanguageButton");
        Until(() => Named<TextBlock>(room, "RoomStatus").Text?.Contains("승인") == true &&
            Named<TextBlock>(main, "ComposerStatus").Text?.Contains("승인") == true, "pending status localizes live");
        Click(main, "LanguageButton");
        Check(Named<TextBlock>(room, "CurrentGoal").Text?.Contains(Revised) == true &&
            Named<TextBlock>(main, "ComposerStatus").Text?.Contains("approval") == true,
            "English status restored, goal unchanged");
        Click(room, "DecideButton");
        var editor = Modal(room);
        editor.GetLogicalDescendants().OfType<TextBox>().Single(t => t.AcceptsReturn).Text = Decision;
        Click(editor.GetLogicalDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary")));
        Until(() => !editor.IsVisible && !approve.IsEffectivelyVisible &&
            CountMessage(main, Decision) == 1 && Named<Button>(main, "SendButton").IsEnabled,
            "explicit user decision projected once");
        Check(string.IsNullOrEmpty(Named<TextBlock>(room, "WaitTime").Text),
            "no waiting indicator after the decision");
        room.Close();
        Pump();
        var search = Named<TextBox>(main, "SessionSearch");
        search.Text = "no-matching-session-333";
        Until(() => Named<TextBlock>(main, "SearchEmpty").IsEffectivelyVisible &&
            SessionRows(main) == 0, "search shows empty result");
        search.Text = "ALPHA-47";
        Until(() => SessionRows(main) == 1 && !Named<TextBlock>(main, "SearchEmpty").IsEffectivelyVisible,
            "case-insensitive session title search");
        search.Text = "";
        Pump();
        Check(CountMessage(main, Decision) == 1, "filter preserves selected conversation");
    }

    private static int SessionRows(MainWindow main) =>
        Named<StackPanel>(main, "SessionsPanel").GetLogicalDescendants().OfType<Button>().Count(b => b.IsVisible);

    private static int CountMessage(MainWindow main, string text) =>
        Named<StackPanel>(main, "MessagesPanel").GetLogicalDescendants().OfType<SelectableTextBlock>()
            .Count(t => t.Text == text);

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + label);
        Console.WriteLine("PASS " + label);
    }

    private static void Pump(int ms = 50)
    {
        using var stop = new CancellationTokenSource(ms);
        Dispatcher.UIThread.MainLoop(stop.Token);
    }

    private static void Until(Func<bool> test, string label)
    {
        var elapsed = Stopwatch.StartNew();
        while (!test() && elapsed.Elapsed < TimeSpan.FromSeconds(10)) Pump();
        Check(test(), label);
    }

    private static T Named<T>(Window owner, string name) where T : Control =>
        owner.GetLogicalDescendants().OfType<T>().SingleOrDefault(x => x.Name == name) ?? owner.FindControl<T>(name)
        ?? throw new InvalidOperationException($"Missing {owner.GetType().Name}.{name}");

    private static string Caption(Window owner, string name) => Named<Button>(owner, name).Content?.ToString() ?? "";
    private static Window Modal(Window owner) => owner.OwnedWindows.OfType<Window>().Single(w => w.IsVisible);
    private static void Click(Window owner, string name) => Click(Named<Button>(owner, name));
    private static void Click(Button button)
    {
        button.BringIntoView();
        if (!button.IsEffectivelyVisible || !button.IsEffectivelyEnabled)
            throw new InvalidOperationException("Unavailable action " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private sealed class DenyNetwork : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("No network request expected in the desktop smoke.");
        }
    }
}
