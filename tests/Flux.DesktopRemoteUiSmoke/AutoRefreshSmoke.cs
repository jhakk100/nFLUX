using System.Reflection;
using Avalonia.Controls;
using Flux.Core.RemoteNodes;
using Flux.Desktop;
using static SmokeUi;

internal static class AutoRefreshSmoke
{
    internal static void Run()
    {
        var fake = new FakeDevices();
        var approved = RegistrationBoundary.Device;
        var unapproved = Guid.NewGuid();
        fake.Register(approved,"Approved test peer","https://192.168.42.7:9443",RegistrationBoundary.Pin);
        fake.Register(unapproved,"Unapproved test peer","https://192.168.42.8:9443",FakeDevices.SecondPin);
        fake.Enable(approved,FakeDevices.Client,true);

        // Inject a short interval only for this headless test. Enrollment approval
        // behavior is exercised by the regular UI smoke test using the 60s interval.
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var ctor = typeof(MainWindow).GetConstructor(flags,null,new[]{typeof(IRemoteDevices),typeof(TimeSpan)},null)!;
        var main = (MainWindow)ctor.Invoke(new object[]{fake,TimeSpan.FromMilliseconds(180)});
        var pins = (Dictionary<Guid,string>)typeof(MainWindow).GetField("_clientPins",flags)!.GetValue(main)!;
        pins.Add(approved,FakeDevices.Client);
        var serverPins = (Dictionary<Guid,string>)typeof(MainWindow).GetField("_serverPins",flags)!.GetValue(main)!;
        serverPins.Add(approved,RegistrationBoundary.Pin);
        serverPins.Add(unapproved,FakeDevices.SecondPin);
        try
        {
            main.Show();
            Pump();
            Click(Find<Button>(main,"ModelButton"));
            var center = Modal(main);
            Click(Find<Button>(center,"ModelRemote"));
            var verified = Find<TextBlock>(center,"RemoteVerifiedDevices");
            Until(() => fake.AutoChecks.Count > 0 && (verified.Text ?? "").Contains("Approved test peer"));
            Check(!((verified.Text ?? "").Contains("Unapproved test peer")) &&
                fake.AutoChecks.All(id => id == approved) && fake.Discoveries == 0 &&
                fake.Checks.Count == 0 && fake.Turns.Count == 0,"auto timer contacted unapproved peer or discovery/inference");
            // The same page object is reused, so detach/reattach lifecycle matters.
            Click(Find<Button>(center,"ModelDefaults"));
            var count = fake.AutoChecks.Count;
            for (int i=0; i<8; i++) Pump();
            Check(fake.AutoChecks.Count == count,"timer continued outside device tab");

            fake.BlockRefresh = true;
            Click(Find<Button>(center,"ModelRemote"));
            Until(() => fake.AutoChecks.Count > count);
            count = fake.AutoChecks.Count;
            for (int i=0; i<8; i++) Pump();
            Check(fake.AutoChecks.Count == count,"overlapping refresh ran");
            Click(Find<Button>(center,"ModelDefaults"));
            Until(() => fake.AutoCancelled == 1);
            for (int i=0; i<8; i++) Pump();
            Check(fake.AutoChecks.Count == count,"detached page restarted canceled refresh");

            fake.BlockRefresh = false;
            fake.NextStatus = RemoteNodeState.Offline;
            Click(Find<Button>(center,"ModelRemote"));
            Until(() => fake.Nodes[approved].State == RemoteNodeState.Offline &&
                !(verified.Text ?? "").Contains("Approved test peer"));
            fake.NextStatus = RemoteNodeState.Online;
            Until(() => fake.Nodes[approved].State == RemoteNodeState.Online &&
                (verified.Text ?? "").Contains("Approved test peer"));
            Check(fake.AutoChecks.All(id => id == approved) && fake.Unauthorized == 0 && fake.Discoveries == 0,
                "auto refresh broadened trust");
            center.Close(); Pump();
            count = fake.AutoChecks.Count;
            for (int i=0; i<8; i++) Pump();
            Check(fake.AutoChecks.Count == count,"closed device window continued polling");
        }
        finally { main.Close(); Pump(); }
        Console.WriteLine("PASS scoped automatic device timer, approved peers only, no overlap, detach cancellation and offline recovery");
    }
}
