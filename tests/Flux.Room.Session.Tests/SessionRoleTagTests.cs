using Flux.Core;
using Flux.Core.Rooms;

internal static class SessionRoleTagTests
{
    internal static async Task Run(string root)
    {
        var path=Path.Combine(root,"session-role-tags.json");
        var service=new FluxService(path);
        var project=service.Snapshot().Projects[0].Id;
        var legacy=service.Snapshot().Sessions[0];
        Check(legacy.RoleTag==null && service.SuggestRoleTag(project)=="S-1","legacy default session not guessed");
        var a=service.CreateSession(project,"모델 연결","be-2");
        var b=service.CreateSession(project,"화면 구성","FE-1");
        var other=service.CreateProject("other");
        var c=service.CreateSession(other,"other model","BE-2");
        Reject(()=>service.CreateSession(project,"duplicate","BE-2"));
        Reject(()=>service.CreateSession(project,"confusable","ＢＥ-2"));
        Reject(()=>service.RenameSession(b,"duplicate","be-2"));
        service.RenameSession(a,"모델 연결 수정");
        Check(service.Snapshot().Sessions.Single(s=>s.Id==a).RoleTag=="BE-2","title changes never change tag");
        service.RenameSession(a,"모델 연결","BE-3");
        var restored=new FluxService(path);
        var saved=restored.Snapshot().Sessions.Single(s=>s.Id==a);
        Check(saved.Id==a && saved.ProjectId==project && saved.Title=="모델 연결" && saved.RoleTag=="BE-3" &&
            SessionRoleTag.Display(saved.RoleTag,saved.Title)=="BE-3 - 모델 연결" &&
            restored.Snapshot().Sessions.Single(s=>s.Id==c).RoleTag=="BE-2","persistent separate label/title and project scope");
        var rooms=new RoomService(Path.Combine(root,"named-role-room.json"));
        rooms.EnsureRoom(project);
        RoomMember[] RoomMembers()=>[new(a,"BE-3","demo","backend"){BoundSessionId=a},
            new(b,"FE-1","demo","frontend"){BoundSessionId=b}];
        var members=RoomMembers();
        rooms.Configure(project,new RoomConfig(members,b,RoomDecisionMode.UserApproval,1));
        Reject(()=>rooms.Configure(project,new RoomConfig([members[0],members[1] with {Name="BE-3"}],b,RoomDecisionMode.UserApproval,1)));
        await rooms.StartAsync(project,a,"role-tag test",new Stub());
        var room=rooms.Snapshot(project);
        Check(room.Phase==RoomPhase.AwaitingUser &&
            room.Messages.Any(m=>m.MemberId==a&&m.Author=="BE-3"&&m.SenderRoleTag=="BE-3") &&
            room.Messages.Any(m=>m.MemberId==b&&m.Author=="FE-1"&&m.SenderRoleTag=="FE-1") &&
            room.Messages.All(m=>!m.Author.Contains("모델 연결")),"actual room provenance tag only");
        rooms=new RoomService(Path.Combine(root,"named-role-room.json"));
        Check(rooms.Snapshot(project).Messages.Any(m=>m.SenderRoleTag=="BE-3"&&m.MemberId==a),"tag and sender UUID restored");
        Console.WriteLine("PASS role tag uniqueness, validation, separate title, stable ID, scope and room sender");
    }
    private static void Check(bool ok,string label){if(!ok)throw new Exception(label);}
    private static void Reject(Action action)
    {
        try{action();}catch(Exception ex) when(ex is ArgumentException or InvalidOperationException){return;}
        throw new Exception("expected reject");
    }
    private sealed class Stub : IChatRoomProvider
    {
        public string Name=>"mock";
        public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)=>Task.FromResult("fixture");
    }
}
