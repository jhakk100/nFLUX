using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Flux.Core.Connections;
using Flux.Core.Connections.Flm;
using Flux.Desktop;
using static SmokeUi;

var scenario = args.Single();
var platform = scenario switch
{
    "unsupported" => FlmHardwareState.UnsupportedPlatform,
    "unknown" => FlmHardwareState.Unknown,
    "ready" => FlmHardwareState.Detected,
    _ => throw new ArgumentException("Use run.sh")
};
var home = Environment.GetEnvironmentVariable("HOME") ?? "";
var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
Check(OperatingSystem.IsLinux() && Path.IsPathFullyQualified(home) && Path.GetFileName(home) == scenario &&
    Path.GetFileName(Path.GetDirectoryName(home))?.StartsWith("nflux-flm-ui.", StringComparison.Ordinal) == true &&
    data == Path.Combine(home, "data") && !Directory.Exists(Path.Combine(data, "FLUX2")), "Use bash run.sh");

AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
    .SetupWithoutStarting();
var manager = new FakeFlmManager(platform);
var engine = new DialogCommands();
var ctor = typeof(MainWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
    new[] { typeof(IManagedEngineCommands), typeof(IFlmManager) }, null)
    ?? throw new MissingMethodException("FLM tests require both mock dependencies");
var main = (MainWindow)ctor.Invoke(new object[] { engine, manager });
try
{
    main.Show();
    Pump();
    Click(Find<Button>(main, "ModelButton"));
    var center = Modal(main);
    Click(Find<Button>(center, "ModelFlm"));
    RunCase(center, manager, platform, Path.Combine(home, "flm.exe"));
    center.Close();
    Pump();
}
finally { main.Close(); Pump(); }
Check(engine.Starts == 0 && engine.Runs == 0 && engine.Stops == 0, "manager issued an engine command");
Console.WriteLine($"PASS FLM UI {scenario}");

static void RunCase(Window center, FakeFlmManager manager, FlmHardwareState platform, string path)
{
    Button ButtonFor(string id) => Find<Button>(center, id);
    string Label(string id) => Find<TextBlock>(center, id).Text ?? "";
    bool Mentions(string id, params string[] words) =>
        words.Any(word => Label(id).Contains(word, StringComparison.OrdinalIgnoreCase));

    void Review(string id, bool approve, string? expected = null)
    {
        var calls = manager.Operations;
        Click(ButtonFor(id));
        var dialog = Modal(center);
        Check(manager.Operations == calls, id + " ran before permission");
        if (expected != null)
            Check(dialog.GetLogicalDescendants().OfType<TextBlock>().Any(t => id == "FlmReleasePage"
                ? t.Text?.Split('\n')[0] == expected : t.Text?.Contains(expected) == true),
                id + " missing approval target");
        Answer(center, approve);
        if (!approve) Check(manager.Operations == calls, id + " ran after refusal");
    }

    var download = ButtonFor("FlmDownload");
    var load = ButtonFor("FlmLoad");
    var supported = Find<ListBox>(center, "FlmSupported");
    var installed = Find<ListBox>(center, "FlmInstalled");
    Check(manager.Operations == 0 && !download.IsEnabled && !load.IsEnabled && installed.ItemCount == 0,
        "automatic operation on open");
    if (platform == FlmHardwareState.UnsupportedPlatform)
    {
        Check(Mentions("FlmHardware", "미지원", "지원하지", "unsupported", "not supported") &&
            !ButtonFor("FlmSelect").IsEnabled && !ButtonFor("FlmInspect").IsEnabled &&
            !ButtonFor("FlmCheckUpdate").IsEnabled && !ButtonFor("FlmBrowse").IsEnabled,
            "unsupported platform not gated");
        return;
    }

    bool unknown = platform == FlmHardwareState.Unknown;
    Check(Mentions("FlmVersion", "미선택", "No executable selected"), "unselected is not missing");
    Check(Mentions("FlmHardware", "미확인", "unknown"), "registry hint must not imply ready");
    if (unknown) Check(!Mentions("FlmHardware", "XDNA2"), "unknown device reported as detected");
    else Check(Mentions("FlmHardware", "XDNA2"), "missing AMD device hint");
    Find<TextBox>(center, "FlmExecutable").Text = path;
    Pump();

    Check(Label("FlmTrust").Contains(path) && manager.Operations == 0,"trust review");
    Click(ButtonFor("FlmDiscard"));
    Check(manager.Operations == 0 && !ButtonFor("FlmSelect").IsEnabled,"discard");
    Find<TextBox>(center,"FlmExecutable").Text = path;
    Pump();
    Click(ButtonFor("FlmSelect"));
    Check(!center.OwnedWindows.Any(w=>w.IsVisible),"blocked window");

    Until(() => ButtonFor("FlmInspect").IsEnabled);
    Check(manager.SelectionApproved && manager.SelectedPath == path && manager.Selections == 1 &&
        manager.Inspections == 0 && manager.Releases == 0, "selection must not inspect or check releases");
    Review("FlmInspect", false, path);
    Review("FlmInspect", true, path);
    Until(() => manager.Inspections == 1 && Label("FlmVersion").Contains(FakeFlmManager.Version));
    Check(manager.Releases == 0 && manager.Pulls == 0, "inspection must not contact release or pull services");

    static int Index(ListBox list, string tag) =>
        Array.FindIndex(list.Items.Cast<object>().ToArray(), x => x.ToString()?.Contains(tag) == true);
    var local = Index(installed, FakeFlmManager.Installed);
    var remote = Index(supported, FakeFlmManager.Available);
    Check(local >= 0 && remote >= 0 && Index(installed, FakeFlmManager.Available) < 0, "catalog state mismatch");
    supported.SelectedIndex = remote;
    Pump();
    if (unknown)
    {
        Check(Mentions("FlmHardware", "미확인", "unknown") && !load.IsEnabled && !download.IsEnabled,
            "unknown NPU readiness enabled local operations");
        return;
    }

    Check(Mentions("FlmHardware", "준비", "ready"), "verified AMD NPU readiness");
    Review("FlmCheckUpdate", false, "ROCm/FastFlowLM");
    manager.ReleaseState = FlmReleaseState.Unknown;
    Review("FlmCheckUpdate", true);
    Check(manager.NetworkApproved && manager.CheckedVersion == FakeFlmManager.Version &&
        Mentions("FlmRelease", "미확인", "Comparison unavailable"), "unknown release mistaken for current");
    manager.ReleaseState = FlmReleaseState.UpdateAvailable;
    Review("FlmCheckUpdate", true);
    Check(manager.Releases == 2 && Mentions("FlmRelease", FakeFlmManager.Latest) &&
        Mentions("FlmRelease", "수동", "manually") &&
        Mentions("FlmRelease", "새 버전 있음", "Update available") && manager.Pulls == 0, "manual update guidance");
    // Never launch a real browser or installer.
    Review("FlmReleasePage", false, "https://github.com/ROCm/FastFlowLM/releases");
    Check(manager.Releases == 2 && manager.Pulls == 0 && manager.Inspections == 1,
        "release preview triggered an operation");

    foreach (var tag in new[] { FakeFlmManager.Unverified, FakeFlmManager.Gpu, FakeFlmManager.Installed })
    {
        var index = Index(supported, tag);
        Check(index >= 0, "missing catalog entry " + tag);
        supported.SelectedIndex = index;
        Pump();
        Check(!download.IsEnabled, "unexpected pull eligibility " + tag);
    }
    supported.SelectedIndex = remote;
    Pump();
    Review("FlmDownload", false, FakeFlmManager.Available);
    Review("FlmDownload", true, FakeFlmManager.Available);
    Until(() => manager.OperationInProgress);
    Check(manager.Pulls == 1 && manager.PullApproved && manager.RequestedTag == FakeFlmManager.Available &&
        !download.IsEnabled && !ButtonFor("FlmInspect").IsEnabled && !load.IsEnabled &&
        Find<ProgressBar>(center, "FlmProgress").IsVisible, "duplicate operation or missing progress");
    Click(ButtonFor("ModelInstances"));
    Check(manager.OperationInProgress,"navigation interrupted download");
    Click(ButtonFor("ModelFlm"));
    Click(ButtonFor("FlmCancel"));
    Until(() => manager.Canceled && !manager.OperationInProgress && ButtonFor("FlmInspect").IsEnabled);
    Check(!manager.Completed && installed.ItemCount == 0 && supported.ItemCount == 0 &&
        !download.IsEnabled && !load.IsEnabled && Mentions("FlmStatus", "취소", "Canceled"),
        "cancellation must invalidate stale catalog entries");
    Check(manager.Inspections == 1 && manager.Pulls == 1, "automatic retry or inspection");
    Review("FlmInspect", false, path);
    Review("FlmInspect", true, path);
    Until(() => Index(supported, FakeFlmManager.Available) >= 0);
    supported.SelectedIndex = Index(supported, FakeFlmManager.Available);
    Pump();
    manager.BlockPull = false;
    manager.FailPull = true;
    Review("FlmDownload", false, FakeFlmManager.Available);
    Review("FlmDownload", true, FakeFlmManager.Available);
    Check(manager.Pulls == 2 && manager.Inspections == 2 && !manager.Completed &&
        installed.ItemCount == 0 && supported.ItemCount == 0 && !load.IsEnabled && !download.IsEnabled,
        "catalog mismatch must invalidate previous entries without automatic retry");
    manager.FailPull = false;
    Review("FlmInspect", true, path);
    Until(() => Index(supported, FakeFlmManager.Available) >= 0);
    supported.SelectedIndex = Index(supported, FakeFlmManager.Available);
    Pump();
    Review("FlmDownload", true, FakeFlmManager.Available);
    Until(() => Index(installed, FakeFlmManager.Available) >= 0);
    Check(manager.Pulls == 3 && manager.Inspections == 3 && manager.Completed, "retry or unapproved rescan");
    supported.SelectedIndex = Index(supported, FakeFlmManager.Available);
    Pump();
    Check(!download.IsEnabled, "installed model can be downloaded twice");
    installed.SelectedIndex = Index(installed, FakeFlmManager.Available);
    Pump();
    Click(load);
    var engine = Modal(center);
    Check(Find<TextBox>(engine, "EngineModel").Text == FakeFlmManager.Available &&
        Find<TextBox>(engine, "EngineExecutable").Text == path, "load must prefill only the selected installation and tag");
    engine.Close();
    Pump();
    Click(ButtonFor("FlmClear"));
    Check(manager.Clears == 1 && manager.SelectedPath == null && !ButtonFor("FlmInspect").IsEnabled &&
        !load.IsEnabled && !download.IsEnabled && installed.ItemCount == 0 &&
        !Mentions("FlmRelease", FakeFlmManager.Latest), "clearing selection left stale permissions");
}
