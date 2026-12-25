using System.Reflection;
using Avalonia.Controls;
using Flux.Core.RemoteNodes;
using Flux.Desktop;
using static SmokeUi;

internal static class DiscoveryRefreshSmoke
{
    internal static void Run()
    {
        var fake=new FakeDevices();
        var first=RegistrationBoundary.Device;
        var good=new DiscoveredNode(first,System.Net.IPAddress.Parse("192.168.42.7"),9443,RegistrationBoundary.Pin);
        var bad=good with {Port=9444};

        var ctor=typeof(MainWindow).GetConstructor(BindingFlags.NonPublic|BindingFlags.Instance,null,new[]{typeof(IRemoteDevices),typeof(TimeSpan)},null)!;
        var main=(MainWindow)ctor.Invoke(new object[]{fake,TimeSpan.FromMilliseconds(160)});
        try
        {
            main.Show(); Pump();
            Click(Find<Button>(main,"ModelButton"));
            var center=Modal(main);
            Click(Find<Button>(center,"ModelRemote"));
            var auto=Find<CheckBox>(center,"RemoteAutoDiscover");
            var candidates=Find<ListBox>(center,"RemoteDiscovered");
            var verified=Find<TextBlock>(center,"RemoteVerifiedDevices");
            for(int i=0;i<8;i++) Pump();
            Check(fake.Discoveries==0 && auto.IsChecked!=true,"automatic discovery before approval");
            fake.DiscoveryHints=[good,bad];
            auto.IsChecked=true;
            Until(()=>fake.Discoveries>=1 && candidates.ItemCount==0);
            fake.DiscoveryHints=[good];
            Until(()=>fake.Discoveries>=2 && candidates.ItemCount==1);
            Check(fake.Registrations==0 && fake.Grants.Count==0 && fake.Checks.Count==0 && fake.IdentityReads==0 &&
                !(verified.Text??"").Contains("192.168.42.7"),"scan is not authenticated trust or identity lookup");
            candidates.SelectedIndex=0; Pump();
            Check(string.IsNullOrWhiteSpace(Find<TextBox>(center,"RemoteIp").Text),"candidate selection overwrote manual form");
            auto.IsChecked=false;
            var count=fake.Discoveries;
            for(int i=0;i<8;i++) Pump();
            Check(fake.Discoveries==count && candidates.ItemCount==0,"opt-out did not stop and clear");
            auto.IsChecked=true;
            Until(()=>fake.Discoveries>count && candidates.ItemCount==1);
            Click(Find<Button>(center,"ModelDefaults"));
            count=fake.Discoveries;
            for(int i=0;i<8;i++) Pump();
            Check(fake.Discoveries==count,"discovery ran outside Devices");
            Click(Find<Button>(center,"ModelRemote"));
            Until(()=>fake.Discoveries>count && candidates.ItemCount==1);
            center.Close(); Pump();
            count=fake.Discoveries;
            for(int i=0;i<8;i++) Pump();
            Check(fake.Discoveries==count && fake.Registrations==0 && fake.Grants.Count==0 && fake.Turns.Count==0,"closed window continued discovery or auto trust");
        }
        finally { main.Close(); Pump(); }
        Console.WriteLine("PASS opt-in bounded LAN discovery timer, candidate-only, opt-out, detach and close");
    }
}
