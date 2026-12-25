using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Flux.Core.Connections;
using Flux.Desktop;
using System.Reflection;
using System.Net;
using System.Text;

static void Check(bool condition, string title)
{
    if (!condition) throw new Exception("Failed: " + title);
    Console.WriteLine("PASS: " + title);
}
static void Pump(int ms = 100)
{
    using var cancellation = new CancellationTokenSource(ms);
    Dispatcher.UIThread.MainLoop(cancellation.Token);
}
static T Named<T>(Window window, string id) where T : Control =>
    window.GetLogicalDescendants().OfType<T>().FirstOrDefault(t => t.Name == id) ?? window.FindControl<T>(id) ?? throw new Exception("Missing " + id);
static void Click(Button button)
{
    if (!button.IsEnabled) throw new Exception("Button disabled: " + button.Content);
    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
}
static Window Modal(Window owner) => owner.OwnedWindows.OfType<Window>().Single(x => x.IsVisible);
static string ModalText(Window owner) => string.Join("\n", Modal(owner).GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));

var temp = Path.Combine(Path.GetTempPath(), "nflux-defaults-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    string legacy = Path.Combine(temp, "desktop-settings.json"), scopes = Path.Combine(temp, "session-model-defaults.json");
    File.WriteAllText(legacy, "{\"Live\":true,\"BaseUrl\":\"http://127.0.0.1:1234/v1\",\"MainModel\":\"old-main\",\"WorkerModel\":\"old-worker\"}");
    var preferences = new SessionModelPreferences(legacy, scopes);
    var a = Guid.NewGuid(); var b = Guid.NewGuid();
    Check(preferences.Resolve(a).Settings.MainModel == "old-main" && preferences.Resolve(a).ScopeId == null,
        "legacy global settings migrate unchanged and serve unconfigured sessions");
    var global = preferences.Global;
    preferences.SetGlobal(global, "global-secret");
    var aSettings = global with { MainModel = "a-main", WorkerModel = "a-worker" };
    var bSettings = global with { MainModel = "b-main", WorkerModel = "b-worker" };
    preferences.SetCustom(a, aSettings);
    Check(preferences.Resolve(a).LegacyToken == "" && preferences.Resolve(b).LegacyToken == "global-secret",
        "new session override never inherits global credential implicitly");
    preferences.SetCustom(a, aSettings, "a-secret");
    var capturedA = preferences.Resolve(a);
    preferences.SetCustom(b, bSettings, "b-secret");
    Check(preferences.Resolve(a).Settings.MainModel == "a-main" && preferences.Resolve(b).Settings.MainModel == "b-main"
        && preferences.IsCurrent(a, capturedA), "distinct defaults and unrelated session changes do not invalidate origin");
    Check(SessionModelPreferences.ModelFor("explicit-model", true, aSettings) == "explicit-model"
        && SessionModelPreferences.ModelFor("demo", false, aSettings) == "a-worker",
        "explicit participant model takes priority over session defaults");
    preferences.SetCustom(a, aSettings with { BaseUrl = "http://127.0.0.1:2345/v1" });
    Check(!preferences.IsCurrent(a, capturedA) && preferences.Resolve(a).LegacyToken == "",
        "changing origin endpoint invalidates snapshot and clears prior credential");
    Check(!File.ReadAllText(legacy).Contains("-secret") && !File.ReadAllText(scopes).Contains("-secret"),
        "no credentials serialized in either settings file");
    var reopened = new SessionModelPreferences(legacy, scopes);
    Check(reopened.Resolve(a).Settings.MainModel == "a-main" && reopened.Resolve(b).Settings.MainModel == "b-main"
        && reopened.Resolve(a).LegacyToken == "", "session overrides persist, keys do not survive restart");
    reopened.UseGlobal(a);
    Check(reopened.Resolve(a).Settings.MainModel == "old-main" && reopened.Resolve(a).ScopeId == null
        && reopened.Resolve(b).Settings.MainModel == "b-main", "disabling one override returns only that session to global");

    // This test must be run with a disposable LocalApplicationData location.
    var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (!Path.GetFullPath(localData).StartsWith("/tmp/", StringComparison.Ordinal) &&
        !Path.GetFullPath(localData).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Use a disposable HOME/XDG_DATA_HOME for the desktop smoke test.");
    AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true }).SetupWithoutStarting();
    var handler = new NoRealNetworkMock();
    using var registry = new ApiConnectionRegistry(Path.Combine(temp, "connections.json"), handler);
    var apiA = registry.Register("A endpoint", "https://example.org/v1", true);
    var apiB = registry.Register("B endpoint", "https://example.net/v1", true);
    var refA = ModelReference.Encode(apiA.Id, "api-model-a");
    var refB = ModelReference.Encode(apiB.Id, "api-model-b");
    var win = new MainWindow();
    typeof(MainWindow).GetField("_apiRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(win, registry);
    win.Show(); Pump(250);
    Check(Named<TextBlock>(win,"HeaderMode").Text!.Contains("DEMO") &&
        Named<TextBlock>(win,"HeaderRoute").Text!.Contains("실제 추론 없음"),
        "new workspace clearly labels offline DEMO");
    // Simulate only the returned list (never open an actual local service).
    Click(Named<Button>(win,"ModelButton"));
    var localCenter=Modal(win);
    Click(Named<Button>(localCenter,"ModelLocalApi"));
    var localList=Named<ComboBox>(localCenter,"DefaultsDiscoveredModels");
    localList.IsEnabled=true;localList.ItemsSource=new[]{"synthetic-local-model"};localList.SelectedIndex=0;Pump();
    Click(Named<Button>(localCenter,"DefaultsLocalBoth"));
    Click(Named<Button>(localCenter,"LocalApiDefaults"));
    Check(Named<ComboBox>(localCenter,"DefaultsMode").SelectedIndex==1 &&
        Named<TextBox>(localCenter,"DefaultsMain").Text=="synthetic-local-model" &&
        Named<TextBox>(localCenter,"DefaultsWorker").Text=="synthetic-local-model" &&
        Named<TextBlock>(win,"HeaderMode").Text!.Contains("DEMO"),"local list selects both roles and stages LIVE only");
    localCenter.Close(false);Pump();
    Check(Named<TextBlock>(win,"HeaderMode").Text!.Contains("DEMO") && handler.Count==0,
        "discarding local draft neither persists nor sends");
    registry.SetToken(apiA.Id,"synthetic-test-only-secret");
    void SaveOverride(string model,bool commit=true)
    {
        Click(Named<Button>(win,"ModelButton"));
        var dialog = Modal(win);
        var useCustom = Named<CheckBox>(dialog,"SessionDefaultsCheck");
        useCustom.IsChecked = true;
        Pump();
        void Pick(int role)
        {
            var choices = dialog.GetLogicalDescendants().OfType<Button>().Where(x=>
                Equals(x.Content,"등록 모델에서 선택") || Equals(x.Content,"Choose from registered models")).ToArray();
            Check(choices.Length==2,"registered role picker is visible");
            Click(choices[role]);
            var picker=Modal(dialog);
            Check(ModelReference.TryDecode(model,out var connectionId,out var modelId),"valid synthetic target");
            var connections=Named<ListBox>(picker,"ApiConnections");
            connections.SelectedItem=connections.Items.Cast<ListBoxItem>().Single(item=>Equals(item.Tag,connectionId));
            Pump();
            Named<TextBox>(picker,"ApiModelId").Text=modelId;Pump();
            Click(Named<Button>(picker,"ApiChooseModel"));
            Check(!picker.IsVisible && Named<TextBox>(dialog,role==0?"DefaultsMain":"DefaultsWorker").Text==model,
                "explicit registered model choice enters draft");
        }
        Pick(0);Pick(1);
        var draftMode=Named<ComboBox>(dialog,"DefaultsMode").SelectedIndex;
        Console.WriteLine($"Actual mode after choosing both registered real models: {draftMode} (0=DEMO,1=LIVE)");
        Check(draftMode==1 && Named<TextBlock>(dialog,"DefaultsDraftModeStatus").Text!.Contains("현재 DEMO") &&
            Named<TextBlock>(win,"HeaderMode").Text!.Contains("DEMO") && handler.Count==0,
            "explicit real picker stages LIVE instead of silently retaining DEMO; committed mode still unchanged");
        if(!commit)
        {
            dialog.Close(false);Pump();
            Check(Named<TextBlock>(win,"HeaderMode").Text!.Contains("DEMO"),"discarding registered model draft keeps DEMO");
            return;
        }
        Pump(); Click(Named<Button>(dialog,"DefaultsSave"));
        Check(ModelReference.TryDecode(model,out _,out var raw),"known model alias");
        var headerRoute=Named<TextBlock>(win,"HeaderRoute").Text!;
        var tooltip=ToolTip.GetTip(Named<Button>(win,"ModelButton"))?.ToString()??"";
        Check(!dialog.IsVisible && Named<TextBlock>(win,"HeaderMode").Text!.Contains("LIVE") &&
            headerRoute.Contains(raw) && headerRoute.Contains(model==refA?"example.org":"example.net") &&
            tooltip.Contains(raw) && !tooltip.Contains("/v1") && !tooltip.Contains("synthetic-test-only-secret") &&
            !headerRoute.Contains("api:") && handler.Count==0,
            "explicit Save activates LIVE and shows model/host without credential or full URL");
    }
    SaveOverride(refA,false);
    SaveOverride(refA);
    Click(Named<Button>(win,"NewSessionButton"));
    Click(Named<Button>(Modal(win),"SessionIdentitySave"));
    Check(Named<TextBlock>(win,"HeaderMode").Text!.Contains("DEMO"), "new second session remains in global demo, not first override");
    SaveOverride(refB);

    Named<TextBox>(win,"PromptBox").Text = "Synthetic session B goal";
    Click(Named<Button>(win,"SendButton")); Pump();
    Check(ModalText(win).Contains("https://example.net/v1") && !ModalText(win).Contains("https://example.org/v1")
        && handler.Count == 0, "second session review names only its own external destination before networking");
    Modal(win).Close(false); Pump();

    var nav = Named<StackPanel>(win,"SessionsPanel");
    var other = nav.GetLogicalDescendants().OfType<Button>().Where(x => x.Classes.Contains("session") && !x.Classes.Contains("selected")).ToArray();
    Check(other.Length == 1, "two independent session navigation entries");
    Click(other[0]);
    Named<TextBox>(win,"PromptBox").Text = "Synthetic session A goal";
    Click(Named<Button>(win,"SendButton")); Pump();
    Check(ModalText(win).Contains("https://example.org/v1") && !ModalText(win).Contains("https://example.net/v1")
        && handler.Count == 0, "first session review still names only its own external destination");
    registry.Update(apiA.Id, apiA.Name, "https://example.com/v1", true);
    Modal(win).Close(true); Pump(250);
    Check(handler.Count == 0, "destination mutation after consent preview is rejected before any request");
    win.Close(); Pump();

    // A persisted managed reference is intentionally invalid after app/engine exit.
    // Show the problem as LIVE needing attention; never masquerade as offline DEMO.
    var currentPrefs = new SessionModelPreferences();
    var stale = "managed:"+Guid.NewGuid().ToString("N");
    currentPrefs.SetGlobal(new ProviderSettings { Live=true, MainModel=stale,WorkerModel=stale });
    var reopenedWin=new MainWindow();reopenedWin.Show();Pump();
    Click(Named<Button>(reopenedWin,"NewSessionButton"));
    Click(Named<Button>(Modal(reopenedWin),"SessionIdentitySave"));
    var staleMode=Named<TextBlock>(reopenedWin,"HeaderMode").Text!;
    var staleDetail=ToolTip.GetTip(Named<Button>(reopenedWin,"ModelButton"))?.ToString()??"";
    Check(staleMode.Contains("LIVE") && staleMode.Contains("확인 필요") && staleDetail.Contains("선택 만료") &&
        !staleDetail.Contains(stale),"stopped/expired local engine visibly needs reselection, never falls back to DEMO");
    reopenedWin.Close();Pump();
    Console.WriteLine("Session-defaults smoke passed; no real API calls.");
}
finally { if (Directory.Exists(temp)) Directory.Delete(temp,true); }

sealed class NoRealNetworkMock : HttpMessageHandler
{
    public int Count { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Count++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"mock\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json")
        });
    }
}
