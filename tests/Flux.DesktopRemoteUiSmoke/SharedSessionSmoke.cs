using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Flux.Core;
using Flux.Core.Rooms;
using Flux.Desktop;
using static SmokeUi;

internal static class SharedSessionSmoke
{
    internal static void Run()
    {
        var fake=new FakeDevices();
        var peer=RegistrationBoundary.Device;
        fake.Register(peer,"Session-only fixture","https://192.168.42.7:9443",RegistrationBoundary.Pin);
        fake.Enable(peer,FakeDevices.Client,true);
        var stamp=DateTimeOffset.UtcNow;
        var incoming=SessionHandoffCodec.Create(Guid.NewGuid(),Guid.NewGuid(),"Received shared chat",
            [new(Guid.NewGuid(),stamp,"synthetic question",Guid.NewGuid(),stamp.AddSeconds(1),"synthetic final answer")]);
        fake.OfferedSession=incoming;
        var flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var ctor=typeof(MainWindow).GetConstructor(flags,null,new[]{typeof(IRemoteDevices)},null)!;
        var main=(MainWindow)ctor.Invoke(new object[]{fake});
        T Read<T>(string field)=>(T)typeof(MainWindow).GetField(field,flags)!.GetValue(main)!;
        Read<Dictionary<Guid,string>>("_clientPins").Add(peer,FakeDevices.Client);
        Read<Dictionary<Guid,string>>("_serverPins").Add(peer,RegistrationBoundary.Pin);
        try
        {
            main.Show(); Pump();
            // Fresh local project through the actual GUI. No existing profile rows reused.
            Click(Find<Button>(main,"NewProjectButton"));
            var modal=Modal(main);
            modal.GetLogicalDescendants().OfType<TextBox>().Single().Text="Handoff fixture project";
            Answer(main,true);
            var service=Read<FluxService>("_service");
            var project=Read<Guid>("_projectId");
            var local=service.Snapshot().Sessions.Single(s=>s.ProjectId==project);
            Check(!local.IsShared,"new normal session unexpectedly shared");
            Click(Find<Button>(main,"SharedSessionsTab"));
            Check(Read<Guid>("_sessionId")==Guid.Empty,"local session visible in shared tab");
            Click(Find<Button>(main,"NewSessionButton"));
            Click(Modal(main).GetLogicalDescendants().OfType<Button>().Single(b=>b.Name=="SessionIdentitySave"));
            var shared=service.Snapshot().Sessions.Single(s=>s.ProjectId==project && s.IsShared);
            Check(shared.Id!=local.Id && Read<Guid>("_sessionId")==shared.Id,"shared tab did not create isolated session");
            Click(Find<Button>(main,"LocalSessionsTab"));
            Check(Read<Guid>("_sessionId")==local.Id,"shared session appeared in local tab");
            Click(Find<Button>(main,"MoveSharedSession")); Answer(main,true);
            Check(service.Snapshot().Sessions.Single(s=>s.Id==local.Id).IsShared && Read<bool>("_sharedTab"),
                "explicit move did not preserve ID and shared visibility");
            Click(Find<Button>(main,"MoveSharedSession")); Answer(main,true);
            Check(!service.Snapshot().Sessions.Single(s=>s.Id==local.Id).IsShared && !Read<bool>("_sharedTab"),
                "unshare did not restore local visibility");

            Click(Find<Button>(main,"SharedSessionsTab"));
            Click(Find<Button>(main,"ReceiveSharedSession"));
            var center=Modal(main);
            Find<Expander>(center,"RemoteConnectionManagement").IsExpanded=true;
            Pump();
            Find<ListBox>(center,"RemoteNodes").SelectedIndex=0;
            Find<TextBox>(center,"RemoteReceiveSessionId").Text=incoming.SessionId.ToString("D");
            Find<TextBox>(center,"RemoteReceiveSessionHash").Text=incoming.HeadSha256;
            Pump();
            var receive=Find<Button>(center,"RemoteReceiveSession");
            Click(receive); Answer(center,false);
            Check(fake.SessionFetches==0,"declined request contacted peer");
            Click(receive); Answer(center,true);
            Until(()=>center.OwnedWindows.Any(w=>w.IsVisible)); Answer(center,false);
            Check(fake.SessionFetches==1 && !service.Snapshot().Sessions.Any(s=>s.Id==incoming.SessionId),"declined import wrote session");
            Click(receive); Answer(center,true);
            Until(()=>center.OwnedWindows.Any(w=>w.IsVisible)); Answer(center,true);
            Until(()=>!center.IsVisible && Read<Guid>("_sessionId")==incoming.SessionId);
            Check(fake.SessionFetches==2 && service.Snapshot().Sessions.Single(s=>s.Id==incoming.SessionId).IsShared &&
                Read<RoomService>("_rooms").SessionMessages(project,incoming.SessionId).Length==2 &&
                Read<bool>("_sharedTab"),"received dialogue not loaded in shared tab");
            Click(Find<Button>(main,"LocalSessionsTab"));
            Check(Read<Guid>("_sessionId")==local.Id,"received shared session shown in local tab");
            var panel=Find<StackPanel>(main,"SessionsPanel");
            Check(panel.Children.OfType<Button>().Count()==1 && fake.Turns.Count==0,
                "unexpected local session or automatic inference");
            Console.WriteLine("PASS Shared sessions GUI tab filter, create/move/unshare, decline fetch/import, reviewed receiver opens stable session");
        }
        finally { main.Close(); Pump(); }
    }
}
