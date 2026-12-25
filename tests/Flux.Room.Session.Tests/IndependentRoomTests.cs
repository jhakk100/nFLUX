using Flux.Core.Rooms;
using System.Text.Json.Nodes;
internal static class IndependentRoomTests
{
    public static async Task Run(string root)
    {
        var gate=new RoomDispatchGate();var project=Guid.NewGuid();
        string ordinaryPath=Path.Combine(root,"individual.json"),projectPath=Path.Combine(root,"project-room.json");
        var ordinary=new RoomService(ordinaryPath,gate); var projectRoom=new RoomService(projectPath,gate);
        ordinary.EnsureRoom(project);
        var empty=projectRoom.EnsureProjectRoom(project);
        Check(empty.Config.AutoRoster&&empty.Config.Members.Length==0,"empty project default has no phantom roles");
        try{_=projectRoom.StartAsync(project,"unconfigured fixture",new Fast());throw new Exception("empty room started");}catch(InvalidOperationException){}
        var a=Guid.NewGuid();var b=Guid.NewGuid();
        var roles=new[]{new RoomMember(a,"FE-1","fixture","frontend"){BoundSessionId=a},new RoomMember(b,"BE-1","fixture","backend"){BoundSessionId=b}};
        projectRoom.Configure(project,new RoomConfig(roles,b,RoomDecisionMode.UserApproval,1){AutoRoster=true});
        try{_=projectRoom.StartAsync(project,a,"must not use individual origin",new Fast());throw new Exception("origin accepted");}catch(InvalidOperationException){}
        var slow=new Slow();var oldRun=ordinary.StartAsync(project,a,"individual goal",slow);await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var next=new Fast();var projectRun=projectRoom.StartAsync(project,"project goal",next);
        await Task.Delay(100);Check(next.Calls==0,"cross-store request remains queued");
        ordinary.Cancel(project,1);await oldRun.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(100);Check(next.Calls==0,"cancellation drain holds shared inference slot");
        slow.Reply.TrySetResult("drained");await projectRun.WaitAsync(TimeSpan.FromSeconds(5));
        var state=projectRoom.Snapshot(project);
        Check(next.Calls==2&&state.Phase==RoomPhase.AwaitingUser&&state.OriginSessionId==null&&state.FinalDecision==null,"dedicated project room actual inference and explicit approval");
        Check(ordinary.Snapshot(project).Goal=="individual goal"&&ordinary.Snapshot(project).Phase==RoomPhase.Cancelled,"ordinary room unchanged");
        var reopened=new RoomService(projectPath,gate);Check(reopened.Snapshot(project).Config.AutoRoster&&reopened.Snapshot(project).Phase==RoomPhase.AwaitingUser,"project room reopen");
        var proposal=reopened.Snapshot(project).Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal);
        reopened.Approve(project,1,proposal.Id);
        Check(reopened.Snapshot(project).Phase==RoomPhase.Completed&&ordinary.SessionMessages(project,a).All(m=>m.Content!="project goal"),"independent project transcript and user approval");
        var disk=JsonNode.Parse(File.ReadAllText(projectPath))!;
        Check(disk["Version"]!.GetValue<int>()==6,"project room schema 6");
        disk["Version"]=5;var bad=Path.Combine(root,"project-old-room.json");File.WriteAllText(bad,disk.ToJsonString());
        try{_=new RoomService(bad);throw new Exception("old app accepted dedicated room");}catch(IOException){}
        Console.WriteLine("PASS independent empty room, exact roles, separate origin/history, shared cancellation/drain gate, approval/reopen");
    }
    static void Check(bool condition,string name){if(!condition)throw new Exception(name);}
    sealed class Fast:IChatRoomProvider
    {public int Calls;public string Name=>"fixture";public Task<string> RespondAsync(RoomTurnRequest r,CancellationToken ct){Interlocked.Increment(ref Calls);return Task.FromResult("fixture reply");}}
    sealed class Slow:IChatRoomProvider
    {public TaskCompletionSource<bool> Entered{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);public TaskCompletionSource<string> Reply{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Name=>"fixture";public Task<string> RespondAsync(RoomTurnRequest r,CancellationToken ct){Entered.TrySetResult(true);return Reply.Task;}}
}
