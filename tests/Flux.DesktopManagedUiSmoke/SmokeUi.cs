using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;

internal static class SmokeUi
{
    internal static void Answer(Window owner, bool approve)
    {
        var dialog = Modal(owner);
        Click(dialog.GetLogicalDescendants().OfType<Button>().Single(b => b.Classes.Contains(approve ? "primary" : "ghost")));
    }

    internal static void Click(Button button)
    {
        button.BringIntoView();
        Check(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, $"Unavailable {button.Name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    internal static Window Modal(Window parent) => parent.OwnedWindows.OfType<Window>().Single(w => w.IsVisible);
    internal static T Find<T>(Window parent, string name) where T : Control =>
        parent.GetLogicalDescendants().OfType<T>().SingleOrDefault(c => c.Name == name)
        ?? parent.FindControl<T>(name) ?? throw new Exception($"Missing {name}");

    internal static void Pump()
    {
        using var timeout = new CancellationTokenSource(60);
        Dispatcher.UIThread.MainLoop(timeout.Token);
    }

    internal static void Until(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.Elapsed < TimeSpan.FromSeconds(5)) Pump();
        Check(done(), "UI transition timeout");
    }

    internal static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
    }
}
