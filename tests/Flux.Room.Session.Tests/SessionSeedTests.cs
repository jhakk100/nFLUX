using Flux.Core;
using Flux.Core.Rooms;
using System.Text.Json.Nodes;

internal static class SessionSeedTests
{
    public static async Task Run(string root)
    {
        var file=Path.Combine(root,"session-seeds.json");
        var svc=new FluxService(file);
        var project=svc.Snapshot().Projects[0].Id;
        var a=svc.CreateSession(project,"A","BE-1");
        var b=svc.CreateSession(project,"B","FE-1");
        var all=svc.Snapshot().Sessions;
        Check(all.All(s=>s.SamplingSeed>=0)&&all.Select(s=>s.SamplingSeed).Distinct().Count()==all.Length,"fresh seeds unique");
        var sa=all.Single(s=>s.Id==a).SamplingSeed!.Value;
        var sb=all.Single(s=>s.Id==b).SamplingSeed!.Value;
        svc.RenameSession(a,"new A","BE-2");
        svc=new FluxService(file);
        Check(svc.EnsureSamplingSeed(a)==sa,"seed persists through rename/reopen");
        var json=JsonNode.Parse(File.ReadAllText(file))!;
        Check(json["SchemaVersion"]!.GetValue<int>()==4,"personal marker and seed schema 4");
        var bad=Path.Combine(root,"duplicate-seeds.json");
        var arr=json["State"]!["Sessions"]!.AsArray();
        arr[0]!["SamplingSeed"]=sa;
        File.WriteAllText(bad,json.ToJsonString());
        Reject(()=>new FluxService(bad),"duplicate persisted seed");
        json["SchemaVersion"]=2;
        foreach(var projectNode in json["State"]!["Projects"]!.AsArray())projectNode!.AsObject().Remove("IsPersonal");
        File.WriteAllText(bad,json.ToJsonString());
        Reject(()=>new FluxService(bad),"seed in old schema");
        foreach(var s in arr)s!.AsObject().Remove("SamplingSeed");
        var legacy=Path.Combine(root,"legacy-seeds.json");
        File.WriteAllText(legacy,json.ToJsonString());
        var old=new FluxService(legacy);
        Check(old.Snapshot().Sessions.All(s=>s.SamplingSeed==null),"legacy preserved");
        var generated=old.EnsureSamplingSeed(a);
        Check(new FluxService(legacy).EnsureSamplingSeed(a)==generated,"explicit legacy generation stable");
        var rp=Path.Combine(root,"room-seeds.json");
        var room=new RoomService(rp);
        room.EnsureRoom(project);
        int sc=SamplingSeedGenerator.NewDistinct([sa,sb]);
        var mod=Guid.NewGuid();
        RoomMember[] members=[new(a,"BE-2","mock","backend"){BoundSessionId=a,SamplingSeed=sa},
            new(b,"FE-1","mock","frontend"){BoundSessionId=b,SamplingSeed=sb},
            new(mod,"MOD","mock","moderator"){SamplingSeed=sc}];
        var config=new RoomConfig(members,mod,RoomDecisionMode.UserApproval,2);
        room.Configure(project,config);
        Reject(()=>room.Configure(project,config with {Members=[members[0],members[1] with {SamplingSeed=sa},members[2]]}),"duplicate room seed");
        var fake=new Probe();
        await room.StartAsync(project,a,"seed test",fake);
        Check(fake.Requests.Count==5 && fake.Requests.All(r=>r.SamplingSeed==r.Speaker.SamplingSeed),"each turn receives its own stable seed");
        var restored=new RoomService(rp).Snapshot(project);
        Check(restored.Config.Members.Select(m=>m.SamplingSeed).SequenceEqual(members.Select(m=>m.SamplingSeed)),"room seed persisted");
        Check(restored.Messages.Where(m=>m.Kind is RoomMessageKind.Member or RoomMessageKind.ModeratorProposal)
            .All(m=>m.RequestedSamplingSeed==members.Single(x=>x.Id==m.MemberId).SamplingSeed &&
                m.SeedDisposition==RoomSamplingSeedDisposition.Unsupported),"request status not applied claim");
        var roomJson=JsonNode.Parse(File.ReadAllText(rp))!;
        Check(roomJson["Version"]!.GetValue<int>()==4,"room schema 4");
        roomJson["Version"]=3;
        var oldRoom=Path.Combine(root,"invalid-old-room-seed.json");File.WriteAllText(oldRoom,roomJson.ToJsonString());
        Reject(()=>new RoomService(oldRoom),"seeded history rejects old schema");
        var submittedPath=Path.Combine(root,"room-seeds-submitted.json");
        var submittedRoom=new RoomService(submittedPath);submittedRoom.EnsureRoom(project);submittedRoom.Configure(project,config);
        await submittedRoom.StartAsync(project,a,"submitted seed fixture",new Probe(RoomSamplingSeedDisposition.Submitted));
        var submitted=new RoomService(submittedPath).Snapshot(project);
        Check(submitted.Messages.Where(m=>m.Kind is RoomMessageKind.Member or RoomMessageKind.ModeratorProposal)
            .All(m=>m.RequestedSamplingSeed.HasValue && m.SeedDisposition==RoomSamplingSeedDisposition.Submitted),
            "successful seed submission disposition round-trips separately from unsupported");
        Console.WriteLine("PASS session/member sampling seed uniqueness, legacy, frozen turns, reopen and explicit unsupported/submitted status");
    }
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static void Reject(Action a,string name){try{a();}catch(Exception ex) when(ex is IOException or ArgumentException or InvalidOperationException){return;}throw new Exception("expected rejection: "+name);}
    sealed class Probe(RoomSamplingSeedDisposition disposition=RoomSamplingSeedDisposition.Unsupported):IChatRoomProvider,IRoomSamplingSeedSupport
    {
        public string Name=>"mock";
        public List<RoomTurnRequest> Requests{get;}=[];
        public bool IsSamplingSeedUnsupported(RoomTurnRequest request)=>disposition==RoomSamplingSeedDisposition.Unsupported;
        public RoomSamplingSeedDisposition GetSamplingSeedDisposition(RoomTurnRequest request)=>disposition;
        public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct){Requests.Add(request);return Task.FromResult("fixture");}
    }
}
