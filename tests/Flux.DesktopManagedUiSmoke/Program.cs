using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Flux.Core.Connections;
using Flux.Desktop;
using Flux.Core.Connections.Flm;
using static SmokeUi;

var home = Environment.GetEnvironmentVariable("HOME") ?? "";
var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
Check(OperatingSystem.IsLinux() && Path.IsPathFullyQualified(home) &&
    Path.GetFileName(home).StartsWith("nflux-managed-ui.", StringComparison.Ordinal) &&
    data == Path.Combine(home, "data") && !Directory.Exists(Path.Combine(data, "FLUX2")), "Use bash run.sh");

AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
    .SetupWithoutStarting();
if (args.SequenceEqual(new[] { "--models" }))
{
    ModelLibrarySmoke.Run(home);
    return;
}
if (args.SequenceEqual(new[] { "--broad" }))
{
    FitSmoke.RunBroad(home);
    return;
}
if (args.Length == 1 && args[0] is "--fit-low" or "--fit-high")
{
    FitSmoke.Run(home, args[0] == "--fit-high");
    return;
}
Check(args.Length == 0, "Unknown smoke option");
var fake = new DialogCommands();
var setup = new SupportedSetup(Path.Combine(home, "flm.exe"));
var manager = new FakeFlmManager(FlmHardwareState.Detected);
var ctor = typeof(MainWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
    new[] { typeof(IRuntimeSetupService), typeof(IManagedEngineCommands), typeof(IFlmManager) }, null) ?? throw new MissingMethodException("Missing mock injection");
var main = (MainWindow)ctor.Invoke(new object[] { setup, fake, manager });
try
{
    main.Show();
    Pump();
    Click(Find<Button>(main, "ModelButton"));
    var settings = Modal(main);
    var mode = Find<ComboBox>(settings, "DefaultsMode");
    var primary = Find<TextBox>(settings, "DefaultsMain");
    var worker = Find<TextBox>(settings, "DefaultsWorker");
    var previous = (primary.Text, worker.Text, mode.SelectedIndex);
    Click(Find<Button>(settings, "DefaultsEngine"));
    var draft = Modal(settings);
    Find<ComboBox>(draft, "EngineKind").SelectedIndex = 1;
    var path = Path.Combine(home, "flm.exe");
    var input = Find<TextBox>(draft, "EngineExecutable");
    var tag = Find<TextBox>(draft, "EngineModel");
    var launch = Find<Button>(draft, "EngineStart");
    input.Text = path;
    tag.Text = FakeFlmManager.Installed;
    Pump();
    Check(!File.Exists(path) && !launch.IsEnabled && !tag.IsEffectivelyVisible &&
        !Find<Button>(draft, "EngineStop").IsEnabled && !Find<Button>(draft, "EngineSelect").IsEnabled &&
        fake.Starts == 0, "a typed path and tag cannot start FLM");
    File.WriteAllText(path, "inert fixture");
    tag.Text = "";
    tag.Text = FakeFlmManager.Installed;
    Pump();
    Check(!launch.IsEnabled && fake.Starts == 0, "file presence cannot replace inspection");
    Click(Find<Button>(draft, "EngineFlmManager"));
    Until(() => !draft.IsVisible);
    Check(Find<TextBox>(settings, "FlmExecutable").Text == path &&
        !Find<Button>(settings, "FlmInspect").IsEnabled, "manager receives an unapproved draft");
    Click(Find<Button>(settings, "FlmConnect"));
    Until(() => Find<Button>(settings, "FlmQuickLoad").IsEnabled);
    Check(fake.Starts == 0, "inspection started an engine");
    Click(Find<Button>(settings, "ModelDefaults"));
    Click(Find<Button>(settings, "DefaultsEngine"));
    var dialog = Modal(settings);
    var choices = Find<ComboBox>(dialog, "EngineFlmModels");
    Check(choices.IsEffectivelyVisible && choices.ItemCount == 1 &&
        choices.SelectedItem as string == FakeFlmManager.Installed &&
        Find<TextBox>(dialog, "EngineExecutable").Text == path, "only approved installed NPU model");
    var start = Find<Button>(dialog, "EngineStart");
    var stop = Find<Button>(dialog, "EngineStop");
    var select = Find<Button>(dialog, "EngineSelect");
    var status = Find<TextBlock>(dialog, "EngineStatus");
    var error = Find<TextBlock>(dialog, "EngineError");
    Check(start.IsEnabled && !stop.IsEnabled && !select.IsEnabled && fake.Starts == 0, "offline controls");
    var offline = status.Text;
    Click(start);
    Check(fake.Starts == 0, "launched before approval");
    Answer(dialog, false);
    Check(start.IsEnabled && fake.Starts == 0, "launch declined");
    Click(start);
    Answer(dialog, true);
    Until(() => fake.Starts == 1);
    Check(fake.Approved && fake.Config is { Kind: ManagedEngineKind.Flm, Model: FakeFlmManager.Installed,
        ContextSize: 4096, ReasoningEffort: null, MaxTokens: null } cfg && cfg.ExecutablePath == path &&
        typeof(ManagedEngineConfig).GetProperty("AcquireFlm", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)?.GetValue(cfg) is Delegate, "approved input bound to inspection");
    Check(!start.IsEnabled && !select.IsEnabled && Find<Button>(dialog, "EngineCancel").IsVisible, "pending");
    fake.Ready.SetResult();
    Until(() => stop.IsEnabled && select.IsEnabled);
    Check(!start.IsEnabled && status.Text != offline &&
        Find<TextBlock>(dialog,"EngineSelectionNote").IsEffectivelyVisible,
        "running controls distinguish loaded engine from applied chat model");

    Click(stop);
    Check(fake.Stops == 0, "stopped before approval");
    Answer(dialog, false);
    Check(stop.IsEnabled && fake.Stops == 0, "stop declined");
    Click(stop);
    Answer(dialog, true);
    Until(() => start.IsEnabled);
    Check(fake.Stops == 1 && fake.StopTarget == fake.Launched.RoomModel && !select.IsEnabled &&
        !stop.IsEnabled && status.Text == offline, "confirmed stop");

    Click(start);
    Answer(dialog, true);
    Until(() => select.IsEnabled);
    fake.Current = null; // Child exits between render and selection.
    Click(select);
    Check(dialog.IsVisible && !select.IsEnabled && !string.IsNullOrEmpty(error.Text), "offline selection");
    fake.Current = fake.Launched;
    Click(Find<Button>(dialog, "EngineRefresh"));
    fake.Current = fake.Launched with { RoomModel = $"managed:{Guid.NewGuid():N}" };
    Click(select);
    Check(dialog.IsVisible && !string.IsNullOrEmpty(error.Text) &&
        previous == (primary.Text, worker.Text, mode.SelectedIndex), "stale selection changed defaults");
    Click(Find<Button>(dialog, "EngineRefresh"));
    Click(select);
    Until(() => !dialog.IsVisible);
    Check(primary.Text == fake.Current!.RoomModel && worker.Text == primary.Text && mode.SelectedIndex == 1 &&
        Find<TextBlock>(settings,"DefaultsNotice").Text!.Contains("LIVE") &&
        Find<TextBlock>(main,"HeaderMode").Text!.Contains("DEMO"),
        "current selection populates both LIVE draft fields without silently applying");
    Click(Find<Button>(settings, "ModelInstances"));
    var running = Find<TextBlock>(settings, "InstanceStatus").Text;
    Check(running?.Contains("127.0.0.1:41235") == true, "loaded instance not shown");
    Click(Find<Button>(settings, "ModelLocalApi"));
    Click(Find<Button>(settings, "LocalApiRefresh"));
    Click(Find<Button>(settings, "LocalApiDefaults"));
    Check(Find<TextBox>(settings, "DefaultsMain").Text == fake.Current.RoomModel &&
        Find<ComboBox>(settings, "DefaultsMode").SelectedIndex == 1, "tab switch lost unsaved defaults");
    settings.Close();
    Pump();
    Check(Find<TextBlock>(main,"HeaderMode").Text!.Contains("DEMO"),
        "closing loaded engine draft leaves committed DEMO");
    Click(Find<Button>(main, "ApiRegistryButton"));
    var api = Modal(main);
    Click(Find<Button>(api, "ApiEngine"));
    var manage = Modal(api);
    Check(!Find<Button>(manage, "EngineSelect").IsVisible && Find<Button>(manage, "EngineStop").IsEnabled,
        "management entry point");
    manage.Close();
    api.Close();
    Check(fake.Starts == 2 && fake.Stops == 1 && fake.Runs == 0, "unexpected engine operation");
}
finally { main.Close(); Pump(); }
Check(setup.Checks == 2 && manager.Selections == 1 && manager.Inspections == 1 &&
    manager.SelectionApproved && manager.SelectedPath == Path.Combine(home, "flm.exe") &&
    manager.Pulls == 0 && manager.Releases == 0, "one trust decision, exact recheck for both launches");
Console.WriteLine("PASS managed engine headless consent, status and selection");
