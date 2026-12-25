using Flux.Core.Rooms;
using System.Text.Json;
using System.Text.Json.Nodes;
internal static class ExtendedTeamTests
{
    public static async Task Run(string root)
    {
        foreach(bool answered in new[]{true,false})
        {
            var file=Path.Combine(root,"extended-team-"+answered+".json");
            var svc=new RoomService(file); var project=Guid.NewGuid(); svc.EnsureRoom(project);
            var roles=Enumerable.Range(1,4).Select(i=>"FE-"+i).Concat(Enumerable.Range(1,4).Select(i=>"BE-"+i)).Append("SUPER")
                .Select((tag,index)=>{var id=Guid.NewGuid();return new RoomMember(id,tag,"fixture","role "+tag){BoundSessionId=id,SamplingSeed=index};}).ToArray();
            var config=new RoomConfig(roles,roles[^1].Id,RoomDecisionMode.UserApproval, answered?2:1){DirectedDialogue=true};
            svc.Configure(project,config);
            try { svc.Configure(project,config with {Members=[..roles,new RoomMember(Guid.NewGuid(),"extra","fixture","extra")]}); throw new Exception("10 roles accepted"); }
            catch(ArgumentException){}
            var mock=new Probe(roles[0].Id,roles[7].Id);
            await svc.StartAsync(project,roles[0].Id,"role fixture",mock);
            var state=svc.Snapshot(project);
            Check(mock.WorkerCalls==(answered?16:8)&&mock.MaxConcurrent==1,"bounded serial calls");
            Check(state.Messages.Count(m=>m.Kind==RoomMessageKind.Member)==mock.WorkerCalls &&
                state.Messages.Where(m=>m.Kind==RoomMessageKind.Member).All(m=>roles.Any(r=>r.Id==m.MemberId&&r.Name==m.Author&&r.Name==m.SenderRoleTag)),
                "all eight role IDs and role-only authors preserved");
            var question=state.Messages.Single(m=>m.DirectedQuestion!=null);
            Check(question.MemberId==roles[7].Id&&question.DirectedQuestion!.TargetMemberId==roles[0].Id,"reverse exact routing");
            if(answered)
            {
                Check(mock.ModeratorCalls==1&&state.Phase==RoomPhase.AwaitingUser&&state.FinalDecision==null,"required response before moderator, no autoapproval");
                var reply=state.Messages.Single(m=>m.DirectedReply!=null);
                Check(reply.MemberId==roles[0].Id&&reply.DirectedReply!.QuestionMessageId==question.Id,"exact reverse reply");
            }
            else Check(mock.ModeratorCalls==0&&state.Phase==RoomPhase.Failed&&state.FinalDecision==null,"unresolved reverse blocks moderator");
            var reopened=new RoomService(file);Check(reopened.Snapshot(project).Config.Members.Length==9&&
                reopened.Snapshot(project).Messages.Length==state.Messages.Length,"extended state reopen");
            var json=JsonNode.Parse(File.ReadAllText(file))!;
            Check(json["Version"]!.GetValue<int>()==5,"version gate");
            json["Version"]=4;
            var bad=Path.Combine(root,"extended-old-"+answered+".json");File.WriteAllText(bad,json.ToJsonString());
            try { _=new RoomService(bad); throw new Exception("old archive accepted extended team"); }catch(IOException){}
            if(answered) { var stored=reopened.Snapshot(project);reopened.Approve(project,stored.Revision,stored.Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal).Id); }
            reopened.Configure(project,config with {Members=[roles[0],roles[^1]],DirectedDialogue=false});
            Check(new RoomService(file).Snapshot(project).Messages.Length>=state.Messages.Length &&
                JsonNode.Parse(File.ReadAllText(file))!["Version"]!.GetValue<int>()==5,"historical extended turns survive reduction");
        }
        Console.WriteLine("PASS eight explicit workers plus moderator, serial 16-turn cap, reverse reply, required block, authority, archive reopen");
    }
    static void Check(bool ok,string label){if(!ok)throw new Exception(label);}
    sealed class Probe(Guid first,Guid last):IChatRoomProvider
    {
        public string Name=>"fixture";public int WorkerCalls,ModeratorCalls,MaxConcurrent,Active;
        public async Task<string> RespondAsync(RoomTurnRequest r,CancellationToken ct)
        {
            MaxConcurrent=Math.Max(MaxConcurrent,Interlocked.Increment(ref Active));
            try
            {
                await Task.Yield(); ct.ThrowIfCancellationRequested();
                Check(r.ExtendedTeam,"extended request flag");
                if(r.IsModerator){ModeratorCalls++;return "proposal";}
                WorkerCalls++;Check(r.Dialogue?.Peers.Length==7,"all seven worker peers listed");
                if(r.Speaker.Id==last&&r.Round==1)
                    return Fence(new {ask=new {to=first,question="dependency",required=true}});
                if(r.Speaker.Id==first&&r.Dialogue!.Inbox.SingleOrDefault() is {} q)
                    return Fence(new {reply=new {question_id=q.QuestionMessageId,status="answered",answer="verified response"}});
                return "ordinary fixture speech";
            }finally{Interlocked.Decrement(ref Active);}
        }
        static string Fence(object o)=>"public fixture\n```nflux-dialogue\n"+JsonSerializer.Serialize(o)+"\n```";
    }
}
