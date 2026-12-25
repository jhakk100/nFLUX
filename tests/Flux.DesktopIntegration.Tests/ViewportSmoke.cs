using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flux.Core;
using Flux.Core.Rooms;
using Flux.Desktop;

internal static class ViewportSmoke
{
    private static T Control<T>(Window window, string name) where T:Control =>
        window.GetLogicalDescendants().OfType<T>().SingleOrDefault(x=>x.Name==name) ?? window.FindControl<T>(name) ?? throw new InvalidOperationException(name);
    private static void Pump(int ms=200)
    {
        using var token=new CancellationTokenSource(ms);
        Dispatcher.UIThread.MainLoop(token.Token);
    }
    private static void Check(bool ok,string text)
    {
        if (!ok) throw new InvalidOperationException(text);
        Console.WriteLine("PASS "+text);
    }
    private static void Click(Button button)
    {
        if (!button.IsEffectivelyEnabled || !button.IsEffectivelyVisible)
            throw new InvalidOperationException("Unavailable: "+button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
    }
    private static Window Modal(Window owner) => owner.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
    private static void Press(Control target, Key key, KeyModifiers modifiers)
    {
        target.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=key,KeyModifiers=modifiers});
        Pump();
    }
    private static double Remaining(ScrollViewer scroll) =>
        scroll.Extent.Height-scroll.Viewport.Height-scroll.Offset.Y;
    private static void BoundsCheck(Window window,string name,bool probe)
    {
        var button=Control<Button>(window,name);
        var point=button.TranslatePoint(default,window);
        bool visible=button.IsEffectivelyVisible && point.HasValue && point.Value.X>=-1 && point.Value.Y>=-1 &&
            button.Bounds.Width>0 && button.Bounds.Height>0 &&
            point.Value.X+button.Bounds.Width<=window.Bounds.Width+1 &&
            point.Value.Y+button.Bounds.Height<=window.Bounds.Height+1;
        Console.WriteLine($"Layout {name}: {point} + {button.Bounds.Size}; viewport {window.Bounds.Size}; visible={visible}");
        if (!probe) Check(visible,"minimum Model Center "+name);
    }

    internal static void Run(bool probe)
    {
        var home=Environment.GetEnvironmentVariable("HOME")??"";
        var data=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var state=Path.Combine(data,"FLUX2");
        if (!OperatingSystem.IsLinux() || Path.GetFileName(home).StartsWith("nflux-viewport.",StringComparison.Ordinal)==false ||
            data!=Path.Combine(home,"data") || Directory.Exists(state))
            throw new InvalidOperationException("Use a disposable nflux-viewport Linux profile.");
        Directory.CreateDirectory(state);
        var project=new ProjectInfo(Guid.NewGuid(),"Viewport fixture");
        var old=new SessionInfo(Guid.NewGuid(),project.Id,"Long transcript",
            Enumerable.Range(0,90).Select(i=>new MessageInfo(Guid.NewGuid(),i%2==0?"user":"assistant",
                $"Synthetic message {i+1}\n"+string.Join("\n",Enumerable.Repeat("Long local fixture line with no personal data.",5)),
                DateTimeOffset.UnixEpoch.AddMinutes(i))).ToArray(),null);
        var other=new SessionInfo(Guid.NewGuid(),project.Id,"Alternate transcript",
            Enumerable.Range(0,20).Select(i=>new MessageInfo(Guid.NewGuid(),i%2==0?"user":"assistant",
                $"Other fixture {i+1}\n"+string.Join("\n",Enumerable.Repeat("Only synthetic text.",5)),
                DateTimeOffset.UnixEpoch.AddHours(5).AddMinutes(i))).ToArray(),null);
        File.WriteAllText(Path.Combine(state,"state.json"),JsonSerializer.Serialize(new
        { SchemaVersion=2,State=new FluxSnapshot([project],[old,other]) }));
        var legacyPath=Path.Combine(state,"rooms.json");
        var dedicatedPath=Path.Combine(state,"project-rooms.json");
        RoomState? preserved=null;
        byte[]? preservedBytes=null;
        // Probe also covers startup with real, completed legacy history already on disk.
        // The regular viewport case retains its previously fresh room store.
        if(probe)
        {
            var legacy=new RoomService(legacyPath);
            legacy.EnsureRoom(project.Id);
            legacy.StartAsync(project.Id,old.Id,"Synthetic legacy history",new RoomDemoProvider()).GetAwaiter().GetResult();
            legacy.Approve(project.Id);
            preserved=legacy.Snapshot(project.Id);
            preservedBytes=File.ReadAllBytes(legacyPath);
        }
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=true}).SetupWithoutStarting();
        var main=new MainWindow();
        try
        {
            main.Show();Pump(350);
            Check(File.Exists(legacyPath)&&File.Exists(dedicatedPath)&&
                !new RoomService(legacyPath).Snapshot(project.Id).Config.AutoRoster&&
                new RoomService(dedicatedPath).Snapshot(project.Id).Config.AutoRoster,
                "default profile opens distinct legacy and dedicated project stores");
            var scroll=Control<ScrollViewer>(main,"ChatScroll");
            Check(scroll.Extent.Height>scroll.Viewport.Height*4,"long fixture can scroll");
            Check(Remaining(scroll)<48,"initial conversation opens at latest");
            scroll.Offset=new Vector(0,80);Pump();
            Check(Remaining(scroll)>300,"reader scrolls away from bottom");
            var before=scroll.Offset.Y;
            Click(Control<Button>(main,"SettingsButton"));
            var settings=Modal(main);
            settings.Width=settings.MinWidth;
            settings.Height=settings.MinHeight;Pump(300);
            foreach(var name in new[]{"ModelSearch","ModelCancel","ModelDownload"})
                BoundsCheck(settings,name,probe);
            settings.Close();Pump(300);
            Console.WriteLine($"Scroll after settings close: before={before}, after={scroll.Offset.Y}, remaining={Remaining(scroll)}");
            if(!probe) Check(Math.Abs(scroll.Offset.Y-before)<100 && Remaining(scroll)>300,
                "closing settings preserves reading position");
            scroll.Offset=new Vector(0,120);Pump();
            before=scroll.Offset.Y;
            Click(Control<Button>(main,"LanguageButton"));
            Console.WriteLine($"Scroll after language: before={before}, after={scroll.Offset.Y}, remaining={Remaining(scroll)}");
            if(!probe) Check(Math.Abs(scroll.Offset.Y-before)<100 && Remaining(scroll)>300,"language switch does not jump to latest");
            Click(Control<Button>(main,"SettingsButton"));
            settings=Modal(main);settings.Width=settings.MinWidth;settings.Height=settings.MinHeight;Pump(300);
            foreach(var name in new[]{"ModelSearch","ModelCancel","ModelDownload"}) BoundsCheck(settings,name,probe);
            settings.Close();Pump(250);
            if(probe)
            {
                Check(File.ReadAllBytes(legacyPath).SequenceEqual(preservedBytes!),"startup preserves existing legacy history bytes");
                // A completed session revision exposes separate session and project entry points.
                Click(Control<Button>(main,"RoomButton"));
                var sessionRoom=Modal(main);
                Check(Control<TextBlock>(sessionRoom,"CurrentGoal").Text?.Contains(preserved!.Goal)==true &&
                    !Control<TextBlock>(sessionRoom,"RosterSummary").IsVisible,
                    "session entry opens the preserved goal");
                sessionRoom.Close();Pump();
                Click(Control<Button>(main,"ProjectRoomButton"));
                var dedicated=Modal(main);
                Check(Control<TextBlock>(dedicated,"RosterSummary").IsVisible &&
                    Control<TextBlock>(dedicated,"CurrentGoal").Text?.Contains(preserved!.Goal)==false,
                    "project entry opens the independent roster without the session goal");
                Click(Control<Button>(dedicated,"TeamButton"));
                var roster=Modal(dedicated);
                var legacyButton=roster.GetLogicalDescendants().OfType<Button>().Single(b=>b.Content?.ToString() is
                    "Open session room" or "개별 세션 협업방 열기");
                Click(legacyButton);Pump(350);
                var legacy=main.OwnedWindows.OfType<Window>().Single(w=>w.IsVisible&&w!=dedicated);
                Check(Control<TextBlock>(legacy,"CurrentGoal").Text?.Contains(preserved!.Goal)==true &&
                    !Control<TextBlock>(legacy,"RosterSummary").IsVisible && dedicated.IsVisible,
                    "roster action opens the preserved session while the project room stays open");
                legacy.Close();dedicated.Close();Pump();
                Check(File.ReadAllBytes(legacyPath).SequenceEqual(preservedBytes!),"opening both rooms preserves existing legacy history bytes");
                Click(Control<Button>(main,"NewProjectButton"));
                var form=Modal(main);
                var input=form.GetLogicalDescendants().OfType<TextBox>().Single();
                input.Text="Synthetic default-path project";
                Press(input,Key.Enter,KeyModifiers.None);
                Pump(350);
                var projects=new FluxService(Path.Combine(state,"state.json")).Snapshot().Projects;
                var created=projects.Single(x=>x.Name=="Synthetic default-path project");
                var legacyReopen=new RoomService(legacyPath);var dedicatedReopen=new RoomService(dedicatedPath);
                var savedLegacy=legacyReopen.Snapshot(project.Id);
                Check(savedLegacy.Messages.SequenceEqual(preserved!.Messages)&&savedLegacy.FinalDecision==preserved.FinalDecision&&
                    !legacyReopen.Snapshot(created.Id).Config.AutoRoster&&dedicatedReopen.Snapshot(created.Id).Config.AutoRoster&&
                    dedicatedReopen.Snapshot(project.Id).Messages.Length==0,
                    "create project and reopen both default stores preserves legacy transcript and empty dedicated histories");
                return;
            }
            var sessions=Control<StackPanel>(main,"SessionsPanel");
            var alternate=sessions.Children.OfType<Button>().Single(b=>(b.Content as TextBlock)?.Text=="Alternate transcript");
            Click(alternate);Pump(300);
            Check(Remaining(scroll)<48,"switching to another session follows latest");
            var longButton=sessions.Children.OfType<Button>().Single(b=>(b.Content as TextBlock)?.Text=="Long transcript");
            Click(longButton);Pump(300);
            Check(Remaining(scroll)<48,"switching back follows latest for selected session");
            var messages=Control<StackPanel>(main,"MessagesPanel");
            var earlier=messages.Children.OfType<Button>().Single();
            Click(earlier);
            Check(Remaining(scroll)>300 && scroll.Offset.Y<100,"load earlier messages stays at the older page");
            // Preserve deliberate send semantics. Modified Ctrl chords must not send;
            // exact Ctrl remains the advertised non-Mac shortcut.
            var prompt=Control<TextBox>(main,"PromptBox");
            prompt.Text="Never send modified chord";
            Press(prompt,Key.Enter,KeyModifiers.Control|KeyModifiers.Shift);
            Check(prompt.Text?.Contains("Never send modified chord")==true &&
                Control<Button>(main,"SendButton").IsEnabled,"Ctrl+Shift+Enter does not submit");
            Press(prompt,Key.Enter,KeyModifiers.Control|KeyModifiers.Alt);
            Check(prompt.Text?.Contains("Never send modified chord")==true &&
                Control<Button>(main,"SendButton").IsEnabled,"Ctrl+Alt+Enter does not submit");
            Check(Control<TextBlock>(main,"ShortcutHint").Text?.Contains("Ctrl")==true,"Linux shortcut hint remains Ctrl");
            var helper=typeof(MainWindow).Assembly.GetType("Flux.Desktop.DesktopShortcuts")
                ?? throw new InvalidOperationException("Missing shortcut policy");
            var policy=helper.GetMethod("IsPrimary",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic,
                null,new[]{typeof(KeyModifiers),typeof(bool)},null)!;
            bool Accept(KeyModifiers keys,bool mac)=>(bool)policy.Invoke(null,new object[]{keys,mac})!;
            Check(Accept(KeyModifiers.Meta,true) && Accept(KeyModifiers.Control,true) &&
                Accept(KeyModifiers.Control,false) && !Accept(KeyModifiers.Meta,false) &&
                !Accept(KeyModifiers.Meta|KeyModifiers.Shift,true) &&
                !Accept(KeyModifiers.Control|KeyModifiers.Alt,true),"Mac native Cmd plus Ctrl fallback and strict chords");
            prompt.Text="Intentional demo shortcut";
            Press(prompt,Key.Enter,KeyModifiers.Control);
            Check(!Control<Button>(main,"SendButton").IsEnabled || prompt.Text=="","exact Ctrl+Enter submits in demo");
        }
        finally {main.Close();Pump();}
    }
}
