using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Flux.Core.RemoteNodes;
using Flux.Desktop;
using static SmokeUi;

var home = Environment.GetEnvironmentVariable("HOME") ?? "";
var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
Check(OperatingSystem.IsLinux() && Path.IsPathFullyQualified(home) &&
    Path.GetFileName(home).StartsWith("nflux-remote-ui.", StringComparison.Ordinal) &&
    data == Path.Combine(home, "data") && !Directory.Exists(Path.Combine(data, "FLUX2")), "Use bash run.sh");

using (var logs = new LogGuard())
{
    RegistrationBoundary.Run();
    AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
        .SetupWithoutStarting();
    var devices = new FakeDevices();
    var ctor = typeof(MainWindow).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
        new[] { typeof(IRemoteDevices) }, null) ?? throw new MissingMethodException("Missing remote mock constructor");
    var main = (MainWindow)ctor.Invoke(new object[] { devices });
    try
    {
        main.Show();
        Pump();
        var first = RegistrationBoundary.Device;
        var second = Guid.NewGuid();
        var center = ShareGuideSmoke.OpenBothLanguages(main, devices, data);
        Check(devices.IdentityReads == 0 && devices.Checks.Count == 0, "automatic lookup");
        var management = Find<Expander>(center,"RemoteConnectionManagement");
        Check(!management.IsExpanded && devices.Discoveries == 0,"connection manager not collapsed or discovery automatic");
        var verified = Find<TextBlock>(center,"RemoteVerifiedDevices");
        Check((verified.Text ?? "").Contains("없음"),"unverified computer shown as active");
        var discover = Find<Button>(center,"RemoteDiscover");
        Check(Find<CheckBox>(center,"RemoteAutoDiscover").IsChecked!=true && devices.Discoveries==0,"LAN scan not opt-in");
        Click(discover);
        var results = Find<ListBox>(center,"RemoteDiscovered");
        Until(() => devices.Discoveries == 1 && results.ItemCount == 1);
        results.SelectedIndex=0; Pump();
        Check(!management.IsExpanded && string.IsNullOrWhiteSpace(Find<TextBox>(center,"RemoteIp").Text),"selection applied unverified candidate");
        Click(Find<Button>(center,"RemoteReviewDiscovered"));
        Check(management.IsExpanded && devices.Registrations == 0 && devices.Grants.Count == 0 && devices.Checks.Count == 0 &&
            (verified.Text ?? "").Contains("없음") && Find<TextBox>(center,"RemoteIp").Text == "192.168.42.7",
            "discovery auto-registered, trusted or surfaced a candidate");
        Enroll(center, devices, first, "Desk-A", "192.168.42.7", RegistrationBoundary.Pin);
        ShareGuideSmoke.Verify(center, devices, data, english: false);
        Enroll(center, devices, second, "Desk-B", "100.64.12.8", FakeDevices.SecondPin);
        Until(() => (verified.Text ?? "").Contains("Desk-A") && (verified.Text ?? "").Contains("Desk-B"));
        Check(devices.Checks.SequenceEqual(new[] { first, second }) && devices.Grants.Count == 2 &&
            devices.Routes.Count == 0 && devices.Turns.Count == 0, "registration must not initiate inference");
        var usageButton = Find<Button>(center,"RemoteTelemetryRefresh");
        var usageLabel = Find<TextBlock>(center,"RemoteDeviceTelemetry");
        Check(devices.UsageChecks.Count == 0 && Find<TextBlock>(center,"LocalDeviceCapacity") != null, "automatic remote usage or missing local card");
        Click(usageButton); Answer(center,false);
        Check(devices.UsageChecks.Count == 0,"decline usage ignored");
        Click(usageButton); Answer(center,true);
        Until(() => devices.UsageChecks.Count == 1 && (usageLabel.Text ?? "").Contains("15.0 GiB"));
        Check(devices.UsageChecks.Single() == second && (usageLabel.Text ?? "").Contains("1") &&
            devices.Routes.Count == 0, "wrong device usage or inference");
        center.Close();
        Pump();
        RoomRouting.Run(main, devices, first, second);
        Check(devices.Unauthorized == 0, "remote provider requested without approval");
    }
    finally { main.Close(); Pump(); }
    Check(devices.Disposals == 1, "device session not cleared on exit");
    AutoRefreshSmoke.Run();
    DiscoveryRefreshSmoke.Run();
    SharedSessionSmoke.Run();
    logs.Verify(data);
}
Console.WriteLine("PASS bilingual node guide, remote enrollment, consent, participant routes, auto-refresh lifecycle, shared-session navigation/import, invalidation and log checks");

static void Enroll(Window center, FakeDevices devices, Guid id, string name, string ip, string pin)
{
    var checks = devices.Checks.Count;
    var grants = devices.Grants.Count;
    var reads = devices.IdentityReads;
    Button Action(string key) => Find<Button>(center, key);
    Find<TextBox>(center, "RemoteName").Text = name;
    Find<TextBox>(center, "RemoteId").Text = id.ToString();
    Find<TextBox>(center, "RemoteIp").Text = ip;
    Find<TextBox>(center, "RemotePort").Text = "9443";
    Find<TextBox>(center, "RemotePin").Text = pin;
    Pump();
    Click(Action("RemoteRegister"));
    Check(devices.Nodes.TryGetValue(id, out var device) && device.State == RemoteNodeState.Disabled &&
        device.Name == name && device.Endpoint == $"https://{ip}:9443/", "local registration");
    var nodes = Find<ListBox>(center, "RemoteNodes");
    nodes.SelectedIndex = Array.FindIndex(nodes.Items.Cast<object>().ToArray(), x => x.ToString()?.Contains(name) == true);
    Pump();
    var aliases = Find<ListBox>(center, "RemoteAliases");
    Check(nodes.SelectedIndex >= 0 && aliases.ItemCount == 0 && !Action("RemoteCheck").IsEnabled &&
        devices.Checks.Count == checks && devices.Grants.Count == grants && devices.IdentityReads == reads,
        "registration or row selection contacted a device or certificate store");
    if (checks == 0)
    {
        devices.FailIdentityRead = true;
        Click(Action("RemoteCertificates"));
        Check(devices.IdentityReads == 1 && devices.Checks.Count == 0, "identity lookup failure did not stay local");
        LogGuard.VerifyText(Find<TextBlock>(center, "RemoteStatus").Text ?? "");
        devices.FailIdentityRead = false;
    }
    Click(Action("RemoteCertificates"));
    var identities = Find<ComboBox>(center, "RemoteIdentity");
    identities.SelectedIndex = 0;
    Pump();
    Check(devices.Grants.Count == grants && devices.Checks.Count == checks, "identity selection granted trust");
    void Review(string key, bool approve)
    {
        int previous = devices.Grants.Count;
        Click(Action(key));
        var detail = string.Join("\n", Modal(center).GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
        Check(detail.Contains(ip) && detail.Contains(pin) && detail.Contains(FakeDevices.Client) &&
            detail.Contains(id.ToString()) && devices.Checks.Count == checks && devices.Grants.Count == previous,
            "device review must identify the endpoint before any operation");
        Answer(center, approve);
        if (!approve) Check(devices.Grants.Count == previous && devices.Checks.Count == checks, "decline ignored");
    }
    Review("RemoteApprove", false);
    Review("RemoteApprove", true);
    Check(devices.Grants.Count == grants + 1 && devices.Grants.Last() == (id, FakeDevices.Client, true) &&
        devices.Checks.Count == checks && aliases.ItemCount == 0, "wrong identity or automatic status request");
    Review("RemoteCheck", false);
    Review("RemoteCheck", true);
    Until(() => aliases.ItemCount == 1);
    var status = Find<TextBlock>(center, "RemoteState").Text ?? "";
    Check((status.Contains("온라인") || status.Contains("Online")) &&
        devices.Checks.Count == checks + 1 && devices.Checks.Last() == id &&
        aliases.Items[0]?.ToString()?.Contains(FakeDevices.Alias) == true, "wrong online alias");
}
