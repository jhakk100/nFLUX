using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Flux.Core.Sandbox;
using Flux.Desktop;

static void Check(bool value, string title)
{
    if (!value) throw new Exception(title);
    Console.WriteLine("PASS: " + title);
}
static void Pump(int ms = 70) { using var ct = new CancellationTokenSource(ms); Dispatcher.UIThread.MainLoop(ct.Token); }
static T Named<T>(Window w, string name) where T : Control =>
    w.GetLogicalDescendants().OfType<T>().Single(x => x.Name == name);
static void Click(Button b)
{
    if (!b.IsEnabled) throw new Exception("Disabled: " + b.Content);
    b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Pump();
}
static void Until(Func<bool> check)
{
    for (int i = 0; i < 90 && !check(); i++) Pump();
    if (!check()) throw new TimeoutException("UI condition");
}
static Window Modal(Window w) => w.OwnedWindows.Single(x => x.IsVisible);

var official = """{"Arg":"https://cdn.winget.microsoft.com/cache","Data":"Microsoft.Winget.Source_8wekyb3d8bbwe","Explicit":false,"Identifier":"Microsoft.Winget.Source_8wekyb3d8bbwe","Name":"winget","TrustLevel":["Trusted","StoreOrigin"],"Type":"Microsoft.PreIndexed.Package"}""";
Check(SandboxRuntimeSetup.IsOfficialWinGetSource(official), "canonical Microsoft source accepted");
Check(!SandboxRuntimeSetup.IsOfficialWinGetSource(official.Replace("cdn.winget.microsoft.com", "mirror.invalid")), "external source rejected");
Check(!SandboxRuntimeSetup.IsOfficialWinGetSource(official.Replace("StoreOrigin", "Untrusted")), "missing trust marker rejected");
Check(!SandboxRuntimeSetup.IsOfficialWinGetSource(official.Replace("\"Name\":\"winget\"", "\"Name\":\"bad\",\"Name\":\"winget\"")), "duplicate key rejected");
Check(!SandboxRuntimeSetup.IsOfficialWinGetSource("broken") && !SandboxRuntimeSetup.IsOfficialWinGetSource(new string('a', 17000)), "invalid and oversized output rejected");
var win = SandboxRuntimeSetup.Describe(SandboxSetupPlatform.Windows, false, @"C:\Fake\winget.exe");
Check(win.State == SandboxSetupState.Ready && win.Command.Contains("--exact --interactive --no-upgrade") &&
    !win.Command.Contains("ignore-security") && !win.Command.Contains("accept-package"), "WinGet package immutable reviewed command");
var mac = SandboxRuntimeSetup.Describe(SandboxSetupPlatform.MacOS, false, "/opt/homebrew/bin/brew");
Check(mac.State == SandboxSetupState.Ready && mac.Command.Contains("--require-sha") && mac.Command.EndsWith("homebrew/cask/docker-desktop"), "Homebrew qualified checksummed cask");
Check(SandboxRuntimeSetup.Describe(SandboxSetupPlatform.MacOS, false, null).State == SandboxSetupState.ManagerUnavailable, "missing manager fallback");
Check(SandboxRuntimeSetup.Describe(SandboxSetupPlatform.Other, false, "/synthetic/brew").State == SandboxSetupState.Unsupported, "unsupported OS");
Check(SandboxRuntimeSetup.Describe(SandboxSetupPlatform.Windows, true, @"C:\Fake\winget.exe").State == SandboxSetupState.AlreadyInstalled, "no reinstall");
try { new SandboxRuntimeSetup().InstallAsync(win, false).GetAwaiter().GetResult(); throw new Exception("unapproved called"); }
catch (InvalidOperationException ex) { Check(ex.Message.Contains("approval"), "core refusal before process launch"); }
if (OperatingSystem.IsLinux())
{
    try { new SandboxRuntimeSetup().InstallAsync(win, true).GetAwaiter().GetResult(); throw new Exception("forged offer executed"); }
    catch (InvalidOperationException ex) { Check(ex.Message.Contains("changed"), "stale/forged cross-platform offer rejected"); }
}

AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
    .SetupWithoutStarting();
var temp = Directory.CreateTempSubdirectory("nflux-sandbox-runtime-smoke-");
try
{
    var fake = new FakeSetup(win);
    var window = new SandboxWindow(workflow: new SandboxWorkflow(Path.Combine(temp.FullName, "sandbox")),
        runtimeDiscovery: fake.Discover, english: true, runtimeSetup: fake);
    window.Show(); Pump();
    Button Install() => Named<Button>(window, "SandboxInstallRuntime");
    Check(Install().IsEnabled && fake.InstallCalls == 0 && !Directory.Exists(Path.Combine(temp.FullName, "sandbox")),
        "real sandbox window: opt-in install shown without running anything");
    Check(Named<TextBlock>(window, "SandboxInstallStatus").Text!.Contains("Podman currently supports native Linux"), "unsupported Podman not offered");

    Click(Install());
    var dialog = Modal(window);
    Check(fake.InstallCalls == 0 && !Named<Button>(dialog, "SandboxConfirm").IsEnabled, "approval checkbox gates execution");
    Check(dialog.GetLogicalDescendants().OfType<SelectableTextBlock>().Any(x => x.Text?.Contains(win.Command) == true &&
        x.Text.Contains(SandboxRuntimeSetup.TermsUrl)),"review shows exact command and vendor terms");
    Click(Named<Button>(dialog, "SandboxDecline"));
    Check(fake.InstallCalls == 0 && Install().IsEnabled, "declined install does not execute");

    Click(Install()); dialog = Modal(window);
    Named<CheckBox>(dialog, "SandboxApprovalCheckbox").IsChecked = true;
    Click(Named<Button>(dialog, "SandboxConfirm"));
    Until(() => fake.InstallCalls == 1);
    Check(!Install().IsEnabled && !Named<Button>(window, "SandboxStage").IsEnabled, "busy installation blocks duplicate/start");
    window.Close(); Pump();
    Check(window.IsVisible, "close blocked while installation underway");
    fake.Complete(0, true);
    Until(() => Named<TextBlock>(window, "SandboxInstallStatus").Text!.Contains("no reinstall"));
    Check(!Install().IsEnabled && fake.InspectCalls >= 3 &&
        Named<TextBlock>(window, "SandboxInstallResult").Text!.Contains("CLI found"), "successful install re-detects and disables reinstall");
    Check(fake.InstallCalls == 1 && !Directory.Exists(Path.Combine(temp.FullName, "sandbox")), "no job or container created by installation");
    window.Close(); Pump();

    fake = new FakeSetup(SandboxRuntimeSetup.Describe(SandboxSetupPlatform.MacOS, false, null));
    window = new SandboxWindow(workflow: new SandboxWorkflow(Path.Combine(temp.FullName, "sandbox2")),
        runtimeDiscovery: fake.Discover, runtimeSetup: fake);
    window.Show(); Pump();
    Check(!Named<Button>(window, "SandboxInstallRuntime").IsEnabled &&
        Named<Button>(window, "SandboxRuntimeGuide").IsEnabled &&
        Named<TextBlock>(window, "SandboxInstallStatus").Text!.Contains("공식 설치 안내"), "KR missing manager official fallback");
    window.Close(); Pump();

    fake = new FakeSetup(mac);
    window = new SandboxWindow(workflow: new SandboxWorkflow(Path.Combine(temp.FullName, "sandbox3")),
        runtimeDiscovery: fake.Discover, english: true, runtimeSetup: fake);
    window.Show(); Pump();
    Click(Named<Button>(window, "SandboxInstallRuntime"));
    dialog = Modal(window);
    Named<CheckBox>(dialog, "SandboxApprovalCheckbox").IsChecked = true;
    Click(Named<Button>(dialog, "SandboxConfirm"));
    Until(() => fake.InstallCalls == 1);
    fake.Complete(13, false);
    Until(() => Named<TextBlock>(window, "SandboxInstallResult").Text!.Contains("code 13"));
    Check(Named<Button>(window, "SandboxInstallRuntime").IsEnabled &&
        !Named<Button>(window, "SandboxStage").IsEnabled && fake.InspectCalls >= 2, "installer failure re-detects without claiming readiness");
    window.Close(); Pump();
    Console.WriteLine("Sandbox runtime smoke complete; no real package manager, runtime, browser, network, or image executed.");
}
finally { temp.Delete(true); }

sealed class FakeSetup(SandboxSetupOffer initial) : ISandboxRuntimeSetup
{
    private SandboxSetupOffer _offer = initial;
    private bool _installed;
    private readonly TaskCompletionSource<SandboxSetupResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int InspectCalls { get; private set; }
    public int InstallCalls { get; private set; }
    public SandboxSetupOffer Inspect() { InspectCalls++; return _offer; }
    public IReadOnlyList<SandboxRuntimeAvailability> Discover() =>
        [new(SandboxRuntimeKind.Docker, _installed ? "/synthetic/docker" : null, "mock"),
         new(SandboxRuntimeKind.Podman, null, "mock")];
    public Task<SandboxSetupResult> InstallAsync(SandboxSetupOffer reviewed, bool approved)
    {
        if (!approved || reviewed != _offer) throw new InvalidOperationException();
        InstallCalls++;
        return _result.Task;
    }
    public void Complete(int code, bool found)
    {
        _installed = found;
        _offer = SandboxRuntimeSetup.Describe(initial.Platform, found, initial.ManagerPath);
        _result.SetResult(new(code, found));
    }
}
