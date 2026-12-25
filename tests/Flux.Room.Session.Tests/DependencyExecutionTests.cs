using Flux.Core.Rooms;
using System.Text.Json;
using System.Text.Json.Nodes;
internal static class DependencyExecutionTests
{
    static RoomMember Role(string tag){var id=Guid.NewGuid();return new(id,tag,"fixture","role"){BoundSessionId=id};}
    public static async Task Run(string root)
    {
        var a=Role("FE-1");var b=Role("BE-1");var mod=Role("SUPER");
        var config=new RoomConfig([a,b,mod],mod.Id,RoomDecisionMode.UserApproval,1){AutoRoster=true,DirectedDialogue=true,DependencyFollowup=true};
        foreach(var mode in new[]{"answer","blocked","empty-metadata","malformed"})
        {
            string path=Path.Combine(root,"follow-"+mode+".json");var project=Guid.NewGuid();
            var svc=new RoomService(path);svc.EnsureProjectRoom(project);svc.Configure(project,config);
            var fake=new Probe(a.Id,b.Id,mode);
            await svc.StartAsync(project,"dependency fixture",fake);
            var state=svc.Snapshot(project);
            Check(fake.Calls.Count==(mode=="answer"?4:3)&&fake.Calls[2].FollowupQuestionId.HasValue&&fake.Calls[2].Speaker.Id==a.Id&&
                fake.Calls[2].Dialogue!.Inbox.Length==1,"actual exact dedicated role call");
            var question=state.Messages.Single(m=>m.DirectedQuestion!=null);
            var answer=state.Messages.Single(m=>m.FollowupQuestionId.HasValue);
            Check(answer.FollowupQuestionId==question.Id&&answer.MemberId==a.Id&&state.Revisions[0].DependencyFollowup,"durable exact question stamp");
            Check(mode=="answer"?state.Phase==RoomPhase.AwaitingUser&&state.FinalDecision==null&&answer.DirectedReply?.Status==RoomDirectedReplyStatus.Answered:
                state.Phase==RoomPhase.Failed&&state.Proposal==null&&!state.CanContinue,"required unresolved stops moderator, approval remains explicit");
            var restored=new RoomService(path);Check(restored.Snapshot(project).Messages.SequenceEqual(state.Messages),"reopen exact typed history");
            var json=JsonNode.Parse(File.ReadAllText(path))!;Check(json["Version"]!.GetValue<int>()==7,"dependency archive schema");
            if(mode=="answer")
            {
                var forged=JsonNode.Parse(File.ReadAllText(path))!;
                forged["Rooms"]![0]!["Messages"]![0]!["FollowupQuestionId"]=question.Id.ToString();
                string forgedPath=path+".forged-goal";File.WriteAllText(forgedPath,forged.ToJsonString());
                try{_=new RoomService(forgedPath);throw new Exception("followup stamp on user goal accepted");}catch(IOException){}
            }
            if(mode=="answer")
            {
                restored.Approve(project,1,state.Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal).Id);
                restored.Configure(project,config with{DependencyFollowup=false});
                Check(JsonNode.Parse(File.ReadAllText(path))!["Version"]!.GetValue<int>()==7,"historical followup retained after disabling");
            }
            json["Version"]=6;string bad=path+".old";File.WriteAllText(bad,json.ToJsonString());
            try{_=new RoomService(bad);throw new Exception("old schema accepted");}catch(IOException){}
        }
        // Simulate a crash with an in-flight dedicated reply. Committed speeches replay, not re-run.
        var heldPath=Path.Combine(root,"follow-crash.json");var id=Guid.NewGuid();var held=new RoomService(heldPath);
        held.EnsureProjectRoom(id);held.Configure(id,config);
        var slow=new Probe(a.Id,b.Id,"hold");
        var running=held.StartAsync(id,"held fixture",slow);await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var waiting=held.Snapshot(id);Check(waiting.WaitingForMemberId==a.Id&&waiting.WaitingForQuestionId.HasValue,"waiting exact question persisted");
        var crash=heldPath+".copy";File.Copy(heldPath,crash);
        var replay=new RoomService(crash);Check(replay.Snapshot(id).CanContinue&&replay.Snapshot(id).Phase==RoomPhase.Interrupted,"interrupted waiting checkpoint");
        var resumed=new Probe(a.Id,b.Id,"answer");
        await replay.ResumeAsync(id,1,resumed);
        Check(resumed.Calls.Count==2&&resumed.Calls[0].FollowupQuestionId==waiting.WaitingForQuestionId&&
            replay.Snapshot(id).Messages.Take(waiting.Messages.Length).SequenceEqual(waiting.Messages),"explicit resume exact target, no committed speech duplicate");
        held.Cancel(id,1);await running;slow.Release.TrySetResult("late fixture");
        Check(held.Snapshot(id).Phase==RoomPhase.Cancelled&&held.Snapshot(id).Messages.All(m=>m.Content!="late fixture"),"cancelled dependency discards late reply");
        var retryPath=Path.Combine(root,"follow-failure.json");var retryProject=Guid.NewGuid();
        var retryRoom=new RoomService(retryPath);retryRoom.EnsureProjectRoom(retryProject);retryRoom.Configure(retryProject,config);
        await retryRoom.StartAsync(retryProject,"recoverable fixture",new Probe(a.Id,b.Id,"timeout"));
        var failed=retryRoom.Snapshot(retryProject);
        Check(failed.Phase==RoomPhase.Failed&&failed.CanContinue&&failed.FailedTurn?.FollowupQuestionId.HasValue==true&&
            failed.Messages.All(m=>!m.FollowupQuestionId.HasValue),"failed uncommitted question is reviewable, no fake speech");
        var recover=new RoomService(retryPath);
        var recoveredProbe=new Probe(a.Id,b.Id,"answer");
        await recover.ResumeFailedTurnAsync(retryProject,1,failed.FailedTurn!.Id,recoveredProbe);
        Check(recoveredProbe.Calls.Count==2&&recoveredProbe.Calls[0].FollowupQuestionId==failed.FailedTurn.FollowupQuestionId&&
            recover.Snapshot(retryProject).Messages.Take(failed.Messages.Length).SequenceEqual(failed.Messages),"explicit failed-turn repair replays exact uncommitted question");
        Console.WriteLine("PASS actual bounded followup execution, exact waiting, answer/block/no-metadata, archive and crash resume/cancel");
    }
    static void Check(bool ok,string msg){if(!ok)throw new Exception(msg);}
    sealed class Probe(Guid first,Guid second,string mode):IChatRoomProvider
    {
        public List<RoomTurnRequest> Calls{get;}=[];
        public TaskCompletionSource<bool> Entered{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name=>"fixture";
        public Task<string> RespondAsync(RoomTurnRequest r,CancellationToken ct)
        {
            Calls.Add(r);Check(r.DependencyFollowup,"request mode");
            if(r.IsModerator)return Task.FromResult("proposal");
            if(r.FollowupQuestionId is Guid q)
            {
                Check(r.Speaker.Id==first&&r.Dialogue!.Inbox.Single().QuestionMessageId==q,"dedicated inbox");
                if(mode=="hold"){Entered.TrySetResult(true);return Release.Task;}
                if(mode=="timeout")return Task.FromException<string>(new TimeoutException("fixture"));
                if(mode=="empty-metadata")return Task.FromResult("unstructured response");
                if(mode=="malformed")return Task.FromResult(Fence(new {ask=new{to=second,question="new question",required=true}}));
                return Task.FromResult(Fence(new{reply=new{question_id=q,status=mode=="blocked"?"blocked":"answered",answer="fixture answer"}}));
            }
            if(r.Speaker.Id==second)return Task.FromResult(Fence(new{ask=new{to=first,question="late dependency",required=true}}));
            return Task.FromResult("first speech");
        }
        static string Fence(object o)=>"public speech\n```nflux-dialogue\n"+JsonSerializer.Serialize(o)+"\n```";
    }
}
