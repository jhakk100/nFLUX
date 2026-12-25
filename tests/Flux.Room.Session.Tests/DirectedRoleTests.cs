using Flux.Core.Rooms;
using System.Text.Json.Nodes;

internal static class DirectedRoleTests
{
    internal static async Task Run(string root)
    {
        foreach(var mode in new[]{"answer","handle","blocked","bad-id","bad-target","reverse","reverse-next-round"})
        {
            var path=Path.Combine(root,"directed-"+mode+".json");
            var id=Guid.NewGuid();var a=Guid.NewGuid();var b=Guid.NewGuid();var moderator=Guid.NewGuid();
            RoomMember[] roles=[new(moderator,"SUPER","demo","moderator"){BoundSessionId=moderator},
                new(a,"FE-1","demo","frontend"){BoundSessionId=a},new(b,"BE-2","demo","backend"){BoundSessionId=b}];
            var service=new RoomService(path);
            service.EnsureRoom(id);
            service.Configure(id,new RoomConfig(roles,moderator,mode is "answer" or "handle"?RoomDecisionMode.UserApproval:RoomDecisionMode.ModeratorAutonomy,
                mode=="reverse-next-round"?2:1){DirectedDialogue=true});
            var fixture=new DialogueFixture(a,b,mode);
            await service.StartAsync(id,a,"answer actual question",fixture).WaitAsync(TimeSpan.FromSeconds(5));
            var room=service.Snapshot(id);
            if(mode=="bad-target")
            {
                Check(room.Phase==RoomPhase.Failed && fixture.ModeratorCalls==0 &&
                    room.Messages.Any(m=>m.DirectedRejected && m.Content.Contains("public question")) &&
                    room.Messages.All(m=>m.DirectedQuestion==null) && room.Error!.Contains("형식"),
                    "unknown target metadata retained, blocks finalization rather than fabricating a reply");
                Check(new RoomService(path).Snapshot(id).Phase==RoomPhase.Failed,"invalid metadata preserved after restart");
                continue;
            }
            var question=room.Messages.Single(m=>m.DirectedQuestion!=null);
            Check(question.MemberId==(mode.StartsWith("reverse")?b:a) &&
                question.DirectedQuestion!.TargetMemberId==(mode.StartsWith("reverse")?a:b) &&
                question.DirectedQuestion.Required && question.Content.Contains("public question") &&
                !question.Content.Contains("nflux-dialogue"),"typed addressed question stable role IDs");
            if(mode is "answer" or "handle" or "reverse-next-round")
            {
                var reply=room.Messages.Single(m=>m.DirectedReply!=null);
                Check(reply.DirectedReply!.QuestionMessageId==question.Id && reply.MemberId==question.DirectedQuestion!.TargetMemberId &&
                    reply.DirectedReply.Status==RoomDirectedReplyStatus.Answered && RoomDirectedDialogue.Pending(room.Messages).Length==0 &&
                    fixture.ModeratorCalls==1,"only addressed role answers exact question");
                if(mode is "answer" or "handle")
                {
                    Check(room.Phase==RoomPhase.AwaitingUser,"user approval still required");
                    service.Approve(id,room.Revision,room.Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal).Id);
                }
                else Check(room.Phase==RoomPhase.Completed,"autonomy preserved after required question answered");
            }
            else
            {
                Check(room.Phase==RoomPhase.Failed && fixture.ModeratorCalls==0 &&
                    RoomDirectedDialogue.Pending(room.Messages).Single().Required &&
                    room.Error!.Contains("필수 역할 질문"),"required dependency blocks moderator, no auto finalization");
                if(mode=="bad-id") Check(room.Messages.Any(m=>m.DirectedRejected && m.Content.Contains("public unverified reply") &&
                    m.DirectedReply==null),"malformed reply retained as freeform, not authority");
                if(mode=="blocked") Check(RoomDirectedDialogue.Pending(room.Messages).Single().Blocked,"blocked reply remains unresolved");
                if(mode=="reverse") Check(fixture.NoFutureTarget,"reverse order no available slot visible");
            }
            Check(JsonNode.Parse(File.ReadAllText(path))!["Version"]!.GetValue<int>()==3,"directed archive version fail-closed old reader");
            var reopened=new RoomService(path).Snapshot(id);
            Check(reopened.Messages.Any(m=>m.Id==question.Id&&m.DirectedQuestion==question.DirectedQuestion),"typed question survives restart");
        }
        await RejectedHandleStopsRound(root);
        Console.WriteLine("PASS actual role-directed question/reply, exact IDs, reverse round, malformed preservation, blocker and user approval");
    }

    private static async Task RejectedHandleStopsRound(string root)
    {
        var project = Guid.NewGuid();
        var path = Path.Combine(root, "rejected-handle.json");
        RoomMember Role(string name, int seed)
        {
            var id = Guid.NewGuid();
            return new(id, name, "fixture", name) { BoundSessionId = id, SamplingSeed = seed };
        }
        var a = Role("FE-1", 1);
        var b = Role("BE-1", 2);
        var moderator = Role("SUPER", 3);
        var service = new RoomService(path);
        service.EnsureProjectRoom(project);
        service.Configure(project, new RoomConfig([a, b, moderator], moderator.Id, RoomDecisionMode.UserApproval, 2)
            { AutoRoster = true, DirectedDialogue = true });
        var provider = new DialogueFixture(a.Id, b.Id, "wrong-handle");
        await service.StartAsync(project, "review", provider);
        var state = service.Snapshot(project);
        Check(state.Messages[^1] is { DirectedRejected: true, DirectedReply: null, SenderRoleTag: "BE-1", RequestedSamplingSeed: 2 }
            && state.Messages[^1].Content.Contains("public handle reply"), "wrong handle was not preserved as untrusted speech");
        Check(provider.Calls == 2 && provider.ModeratorCalls == 0,
            $"irrecoverable reply triggered extra inference: calls={provider.Calls}, retry={state.CanContinue}");
        var reopened = new RoomService(path);
        var saved = reopened.Snapshot(project);
        Check(saved is { Phase: RoomPhase.Failed, CanContinue: false, FailedTurn: null, WaitingForMemberId: null,
                WaitingSince: null, Proposal: null, FinalDecision: null } &&
            saved.Messages.SequenceEqual(state.Messages) && saved.Revisions.Single().LastFailure == null,
            "misleading retry checkpoint after reopen");

        // Older builds could leave a retryable second-round timeout after this same rejected reply.
        var archive = JsonNode.Parse(File.ReadAllText(path))!;
        var room = archive["Rooms"]![0]!;
        var oldFailure = new RoomTurnFailure(Guid.NewGuid(), a.Id, a.Name, 2, false,
            RoomTurnFailureKind.Timeout, null, DateTimeOffset.UtcNow);
        room["PendingFailureId"] = oldFailure.Id;
        room["Revisions"]![0]!["LastFailure"] = System.Text.Json.JsonSerializer.SerializeToNode(oldFailure);
        var legacyPath = path + ".old";
        File.WriteAllText(legacyPath, archive.ToJsonString());
        var legacy = new RoomService(legacyPath);
        await legacy.ResumeFailedTurnAsync(project, saved.Revision, oldFailure.Id, provider);
        var stopped = new RoomService(legacyPath).Snapshot(project);
        Check(provider.Calls == 2 && stopped is { Phase: RoomPhase.Failed, CanContinue: false } &&
            stopped.Messages.SequenceEqual(saved.Messages), "legacy retry repeated a permanently blocked revision");

        reopened.Override(project, saved.Revision, null, "user resolution");
        Check(new RoomService(path).Snapshot(project).FinalDecision == "user resolution" && provider.Calls == 2,
            "explicit user resolution lost");
        Console.WriteLine("PASS rejected short handle stops the second round, preserves speech and explicit user resolution");
    }
    private static void Check(bool ok,string label){if(!ok)throw new Exception("directed role: "+label);}
    private sealed class DialogueFixture(Guid a,Guid b,string mode) : IChatRoomProvider
    {
        public string Name=>"fixture";
        public int Calls;
        public int ModeratorCalls;
        public bool NoFutureTarget;
        public Task<string> RespondAsync(RoomTurnRequest r,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++Calls > 2 && mode == "wrong-handle") throw new TimeoutException("unexpected second round");
            var context=r.Dialogue??throw new Exception("missing role context");
            if(r.IsModerator){ModeratorCalls++; return Task.FromResult("verified result");}
            if(context.Inbox.Length>0)
            {
                var q=context.Inbox.Single();
                Check(q.FromMemberId==(mode.StartsWith("reverse")?b:a),"inbox provenance");
                if(mode is "handle" or "wrong-handle")return ViaHandle(r,ct,mode=="wrong-handle");
                var status=mode=="blocked"?"blocked":"answered";
                var id=mode=="bad-id"?Guid.NewGuid():q.QuestionMessageId;
                return Task.FromResult("public unverified reply\n```nflux-dialogue\n"+System.Text.Json.JsonSerializer.Serialize(
                    new {reply=new {question_id=id,status,answer="fixture reason"}})+"\n```");
            }
            bool reverse=mode.StartsWith("reverse");
            if(r.Round==1 && r.Speaker.Id==(reverse?b:a))
            {
                var target=reverse?a:b;
                var peer=context.Peers.Single(x=>x.MemberId==target);
                if(reverse) NoFutureTarget=!peer.HasRemainingTurn;
                return Task.FromResult("public question\n```nflux-dialogue\n"+System.Text.Json.JsonSerializer.Serialize(
                    new {ask=new {to=mode=="bad-target"?Guid.NewGuid():target,question="dependency question",required=true}})+"\n```");
            }
            return Task.FromResult("public role speech");
        }
        private static async Task<string> ViaHandle(RoomTurnRequest request,CancellationToken ct,bool wrongHandle)
        {
            using var provider=new RoomOpenAiProvider("http://127.0.0.1:1234/v1",handler:new HandleResponse(wrongHandle));
            return await provider.RespondAsync(request with {Speaker=request.Speaker with {Model="fixture"}},ct);
        }
        private sealed class HandleResponse(bool wrongHandle) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
            {
                using var body=System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                using var input=System.Text.Json.JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                var handle=input.RootElement.GetProperty("dialogue").GetProperty("inbox")[0].GetProperty("replyHandle").GetString()!;
                Check(handle.Length<36,"actual turn carries short reply handle");
                if(wrongHandle)handle=handle[..^1]+(handle[^1]=='0'?'1':'0');
                var answer="public handle reply\n```nflux-dialogue\n"+System.Text.Json.JsonSerializer.Serialize(new {reply=new {question_id=handle,status="answered",answer="fixture reason"}})+"\n```";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(new {choices=new[]{new {finish_reason="stop",message=new{content=answer}}}}),
                    System.Text.Encoding.UTF8,"application/json")};
            }
        }
    }
}
