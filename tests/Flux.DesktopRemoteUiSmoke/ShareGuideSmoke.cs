using Avalonia.Controls;
using Avalonia.LogicalTree;
using System.Diagnostics.Tracing;
using static SmokeUi;

internal static class ShareGuideSmoke
{
    private sealed class NetworkProbe : EventListener
    {
        private int _attempts;
        internal int Attempts => Volatile.Read(ref _attempts);

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.NameResolution")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName is "RequestStart" or "ConnectStart" or "ResolutionStart")
                Interlocked.Increment(ref _attempts);
        }
    }

    // Count attempts too, including invalid registrations and removals of absent devices.
    private static object Activity(FakeDevices d) => new
    {
        d.Registrations, d.Removals, d.IdentityReads, d.Unauthorized, d.Disposals,
        d.Grants.Count, Checks = d.Checks.Count, Revoked = d.Revoked.Count,
        Routes = d.Routes.Count, Turns = d.Turns.Count
    };

    internal static Window OpenBothLanguages(Window main, FakeDevices devices, string data)
    {
        using var network = new NetworkProbe();
        var before = Activity(devices);
        Window Open()
        {
            Click(Find<Button>(main, "ModelButton"));
            var center = Modal(main);
            Click(Find<Button>(center, "ModelRemote"));
            Check(network.Attempts == 0 && before.Equals(Activity(devices)), "opening Remote devices triggered an operation");
            return center;
        }

        var ko = Open();
        Verify(ko, devices, data, english: false);
        ko.Close();
        Pump();
        Click(Find<Button>(main, "LanguageButton"));
        var en = Open();
        Verify(en, devices, data, english: true);
        en.Close();
        Pump();
        Click(Find<Button>(main, "LanguageButton"));
        return Open();
    }

    internal static void Verify(Window center, FakeDevices devices, string data, bool english)
    {
        var guide = Find<Expander>(center, "RemoteShareGuide");
        Check(guide.IsEffectivelyVisible && guide.IsEffectivelyEnabled && !guide.IsExpanded &&
            guide.Header?.ToString() == (english ? "How to share a model from this device" : "이 기기 모델 공유 설정 안내"),
            "guide missing, expanded by default or in wrong language");

        var pin = Find<TextBox>(center, "RemotePin");
        var previous = pin.Text;
        pin.Text = FakeDevices.SecondPin;
        Pump();
        var before = Activity(devices);
        var fields = new[] { "RemoteName", "RemoteId", "RemoteIp", "RemotePort", "RemotePin" };
        string?[] Values() => fields.Select(name => Find<TextBox>(center, name).Text).ToArray();
        var draft = Values();
        var nodes = Find<ListBox>(center, "RemoteNodes");
        var identity = Find<ComboBox>(center, "RemoteIdentity");
        var selected = (nodes.SelectedIndex, identity.SelectedIndex);
        var files = Snapshot(data);
        using var network = new NetworkProbe();

        void Unchanged()
        {
            Check(network.Attempts == 0 && before.Equals(Activity(devices)) && !center.OwnedWindows.Any(w => w.IsVisible),
                "guide opened a dialog or triggered device, trust, certificate or inference operations");
            Check(draft.SequenceEqual(Values()) && selected == (nodes.SelectedIndex, identity.SelectedIndex),
                "guide changed registration draft or selection");
            Check(files.SequenceEqual(Snapshot(data)), "guide changed app data");
        }

        guide.IsExpanded = true;
        Pump();
        Until(() => Find<SelectableTextBlock>(center, "RemoteShareSteps").IsEffectivelyVisible);
        var help = Find<SelectableTextBlock>(center, "RemoteShareHelp");
        var steps = Find<SelectableTextBlock>(center, "RemoteShareSteps").Text ?? "";
        Check(help.IsEffectivelyVisible && help.Text == "nflux-node help", "expected a selectable help command");
        var content = guide.Content as Control ?? throw new Exception("missing guide body");
        var children = content.GetLogicalDescendants().OfType<Control>().Prepend(content).ToArray();
        Check(!children.Any(c => c is Button or TextBox or MenuItem), "guide has interactive actions");
        var text = string.Join("\n", children.OfType<TextBlock>().Select(t => t.Text));
        LogGuard.VerifyText(text);
        Check(!text.Contains("nflux-node start", StringComparison.OrdinalIgnoreCase) &&
            !System.Text.RegularExpressions.Regex.IsMatch(text, "[a-fA-F0-9]{64}"), "unexpected start command or fingerprint");
        var terms = english
            ? new[] { "server ID", "private IP", "fingerprint", "public client certificate", "approve", "private keys", "passwords" }
            : new[] { "서버 ID", "사설 IP", "지문", "공개 인증서", "승인", "개인 키", "암호" };
        foreach (var term in terms.Concat(new[] { "GUID", "DER", "SHA-256", "status", "stop" }))
            Check(steps.Contains(term, StringComparison.OrdinalIgnoreCase), "missing guide term " + term);
        Unchanged();
        guide.IsExpanded = false;
        Pump();
        Check(!guide.IsExpanded, "guide did not collapse");
        Unchanged();
        pin.Text = previous;
        Pump();
    }

    private static (string, long, DateTime)[] Snapshot(string data) =>
        Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => (p, new FileInfo(p).Length, File.GetLastWriteTimeUtc(p))).ToArray();
}
