using Flux.Core.Rooms;
internal static class DependencyPlannerTests
{
    public static void Run()
    {
        var roles=Enumerable.Range(0,9).Select(i=>{var id=Guid.NewGuid();return new RoomMember(id,"R-"+i,"fixture","role"){BoundSessionId=id};}).ToArray();
        var config=new RoomConfig(roles,roles[^1].Id,RoomDecisionMode.UserApproval,1){AutoRoster=true,DirectedDialogue=true};
        var history=new List<RoomMessage>();
        for(int i=0;i<8;i++)
        {
            var step=RoomDependencyPlanner.Next(config,history);
            Check(step.MemberId==roles[i].Id&&!step.FollowupQuestionId.HasValue,"initial fixed base order");
            history.Add(Message(step,roles,i==7?Ask(roles[0]):null));
        }
        var question=history[^1];
        var followup=RoomDependencyPlanner.Next(config,history);
        Check(followup.MemberId==roles[0].Id&&followup.FollowupQuestionId==question.Id&&!followup.IsModerator,"exact late reverse question dispatched");
        var frozen=history.ToArray();
        history.Add(Message(followup,roles,reply:Reply(question,RoomDirectedReplyStatus.Answered)));
        Check(RoomDependencyPlanner.Next(config,history).IsModerator,"one dedicated answer unlocks moderator");
        Check(RoomDependencyPlanner.Next(config,frozen)==followup,"replay reproduces pending target");
        var blocked=Message(followup,roles,reply:Reply(question,RoomDirectedReplyStatus.Blocked));
        Check(RoomDependencyPlanner.Next(config,[..frozen,blocked]).Block==RoomDependencyBlock.UnansweredRequired,"explicit block no retry");
        Check(RoomDependencyPlanner.Next(config,[..frozen,Message(followup,roles)]).Block==RoomDependencyBlock.UnansweredRequired,"missing typed answer no retry");
        Reject(()=>RoomDependencyPlanner.Next(config,[..frozen,Message(followup,roles) with {FollowupQuestionId=Guid.NewGuid()}]));
        Reject(()=>RoomDependencyPlanner.Next(config,[..frozen,Message(followup,roles,Ask(roles[1]))]));
        Reject(()=>RoomDependencyPlanner.Next(config,[..frozen,Message(followup,roles) with {MemberId=roles[1].Id}]));
        var malformed=Message(followup,roles) with{DirectedRejected=true};
        Check(RoomDependencyPlanner.Next(config,[..frozen,malformed]).Block==RoomDependencyBlock.InvalidMetadata,"malformed followup stops");
        // Last-turn optional questions do not trigger paid followups.
        Check(RoomDependencyPlanner.Next(config,[..frozen[..^1],question with{DirectedQuestion=question.DirectedQuestion! with{Required=false}}]).IsModerator,"optional no automatic extra");
        // Two dedicated opportunities per worker, not unlimited model loops.
        history.Clear();var base0=RoomDependencyPlanner.Next(config,history);history.Add(Message(base0,roles));
        for(int i=1;i<=3;i++)
        {
            var baseTurn=RoomDependencyPlanner.Next(config,history);Check(baseTurn.MemberId==roles[i].Id,"base turns continue after dependency");
            var ask=Message(baseTurn,roles,Ask(roles[0]));history.Add(ask);
            var extra=RoomDependencyPlanner.Next(config,history);
            if(i==3)Check(extra.Block==RoomDependencyBlock.BudgetExhausted,"third ask target cap");
            else{Check(extra.MemberId==roles[0].Id&&extra.FollowupQuestionId==ask.Id,"targeted followup");history.Add(Message(extra,roles,reply:Reply(ask,RoomDirectedReplyStatus.Answered)));}
        }
        // Two rounds: do not add a call if a regular later slot is available.
        var two=config with{Rounds=2};
        history.Clear();
        for(int i=0;i<8;i++)
        {
            var step=RoomDependencyPlanner.Next(two,history);history.Add(Message(step,roles,i==7?Ask(roles[0]):null));
        }
        var next=RoomDependencyPlanner.Next(two,history);
        Check(next.MemberId==roles[0].Id&&next.Round==2&&next.FollowupQuestionId==null,"regular later opportunity avoids extra");
        foreach(bool demandNinth in new[]{false,true})
        {
            history.Clear();
            for(int i=0;i<8;i++)
            {
                var step=RoomDependencyPlanner.Next(two,history);
                history.Add(Message(step,roles,Ask(roles[i^1])));
            }
            int extras=0;
            while(true)
            {
                var step=RoomDependencyPlanner.Next(two,history);
                if(step.IsModerator||step.Block!=RoomDependencyBlock.None)
                {
                    Check(extras==8&&(demandNinth?step.Block==RoomDependencyBlock.BudgetExhausted:step.IsModerator),"aggregate eight-call limit");
                    break;
                }
                if(step.FollowupQuestionId is Guid id)
                {
                    extras++;history.Add(Message(step,roles,reply:Reply(history.Single(m=>m.Id==id),RoomDirectedReplyStatus.Answered)));
                }
                else history.Add(Message(step,roles,demandNinth&&step.MemberId==roles[7].Id?Ask(roles[0]):null));
                Check(history.Count<=24,"total worker turn bound");
            }
        }
        Reject(()=>RoomDependencyPlanner.Next(config with{AutoRoster=false},[]));
        Console.WriteLine("PASS pure dependency scheduler exact reverse target, replay, regular opportunity, no-answer/block, metadata and per-role cap");
    }
    static RoomDirectedQuestion Ask(RoomMember target)=>new(target.Id,target.Name,"specific dependency",true);
    static RoomDirectedReply Reply(RoomMessage question,RoomDirectedReplyStatus status)=>new(question.Id,question.MemberId!.Value,question.Author,status,"fixture result");
    static RoomMessage Message(RoomDependencyStep step,RoomMember[] roles,RoomDirectedQuestion? ask=null,RoomDirectedReply? reply=null)
        =>new(Guid.NewGuid(),1,roles.Single(r=>r.Id==step.MemberId).Name,RoomMessageKind.Member,"fixture",DateTimeOffset.UtcNow,step.MemberId)
        {FollowupQuestionId=step.FollowupQuestionId,DirectedQuestion=ask,DirectedReply=reply};
    static void Check(bool b,string m){if(!b)throw new Exception(m);}
    static void Reject(Action a){try{a();}catch(ArgumentException){return;}throw new Exception("expected checkpoint rejection");}
}
