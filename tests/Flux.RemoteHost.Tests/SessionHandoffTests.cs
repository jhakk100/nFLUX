using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Flux.Core;
using Flux.Core.Rooms;
using Flux.Core.RemoteNodes;
using Flux.RemoteHost;

internal static class SessionHandoffTests
{
    internal static async Task Run(X509Certificate2 ca,X509Certificate2 server,X509Certificate2 client,X509Certificate2 stranger)
    {
        var dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"nflux-sharing-"+Guid.NewGuid().ToString("N")));
        try
        {
            var a=new FluxService(Path.Combine(dir.FullName,"a-state.json"));
            var ar=new RoomService(Path.Combine(dir.FullName,"a-rooms.json"));
            var b=new FluxService(Path.Combine(dir.FullName,"b-state.json"));
            var br=new RoomService(Path.Combine(dir.FullName,"b-rooms.json"));
            var ap=a.Snapshot().Projects.Single().Id; var bp=b.Snapshot().Projects.Single().Id;
            var id=a.Snapshot().Sessions.Single().Id; var privateId=a.CreateSession(ap,"private");
            ar.EnsureRoom(ap); br.EnsureRoom(bp);
            await Complete(ar,ap,privateId,"other-session-marker");
            var asvc=new SessionHandoffService(a,ar); var bsvc=new SessionHandoffService(b,br);
            Reject<UnauthorizedAccessException>(()=>asvc.SetShared(ap,id,true));
            Reject<InvalidOperationException>(()=>asvc.Capture(privateId,true));
            asvc.SetShared(ap,id,true,true);
            await Complete(ar,ap,id,"A question");
            var one=asvc.Capture(id,true);
            Check(one.Revision==1 && one.Turns.Single().Goal=="A question" &&
                !Encoding.UTF8.GetString(SessionHandoffCodec.Encode(one)).Contains("other-session-marker"),
                "private session leaked or goal missing");
            Check(a.Snapshot().Sessions.Single(s=>s.Id==privateId).IsShared==false,"local chat classified automatically");
            var bad=one with { HeadSha256=new string('0',64) };
            Reject<InvalidOperationException>(()=>SessionHandoffCodec.Encode(bad));
            var json=Encoding.UTF8.GetString(SessionHandoffCodec.Encode(one));
            Reject<JsonException>(()=>SessionHandoffCodec.Decode(Encoding.UTF8.GetBytes(json.Replace("\"version\":1","\"version\":1,\"version\":1"))));
            Reject<JsonException>(()=>SessionHandoffCodec.Decode(Encoding.UTF8.GetBytes(json.Replace("\"version\":1","\"version\":1,\"workspaceFolder\":\"secret\""))));
            // Near the bounded response limit, base64's '+' must not be JSON escaped
            // into an accidental oversized response. Transfer independent synthetic text.
            var large=SessionHandoffCodec.Create(Guid.NewGuid(),Guid.NewGuid(),"large fixture",Enumerable.Range(0,21)
                .Select(_=>new HandoffTurn(Guid.NewGuid(),DateTimeOffset.UtcNow,new string('~',32_000),
                    Guid.NewGuid(),DateTimeOffset.UtcNow,new string('~',16_000))));
            Check(SessionHandoffCodec.Encode(large).Length>1_000_000,"large fixture too small");
            _=await Transfer(large,ca,server,client,stranger,checkRejections:false);
            var fetched=await Transfer(one,ca,server,client,stranger,checkRejections:true);
            Reject<UnauthorizedAccessException>(()=>bsvc.Import(bp,fetched));
            Check(bsvc.Import(bp,fetched,true)==HandoffOutcome.Imported &&
                b.Snapshot().Sessions.Single(s=>s.Id==id).IsShared &&
                br.SessionMessages(bp,id).Select(x=>x.Id).SequenceEqual(new[]{one.Turns[0].UserId,one.Turns[0].AssistantId}),
                "session imported into wrong ID/scope or transcript");
            Check(bsvc.Import(bp,fetched,true)==HandoffOutcome.AlreadyCurrent,"duplicate import not idempotent");

            var continued=await Complete(br,bp,id,"B question");
            Check(continued.Context.All(ctx=>ctx.Single().Goal=="A question"),"receiver did not continue actual room context");
            var two=bsvc.Capture(id,true);
            Check(two.OriginDeviceId==one.OriginDeviceId && two.SessionId==id && two.Revision==2 &&
                two.Turns[0]==one.Turns[0],"identity/prefix lost after receiver continuation");
            Reject<InvalidOperationException>(()=>bsvc.Import(bp,one,true)); // stale source cannot overwrite newer B
            var back=await Transfer(two,ca,server,client,stranger,checkRejections:false);
            Check(asvc.Import(ap,back,true)==HandoffOutcome.Appended && asvc.Capture(id,true).HeadSha256==two.HeadSha256,
                "B -> A append changed identity or transcript");
            Check(ar.SessionMessages(ap,privateId).Length==2 &&
                ar.SessionMessages(ap,id).Length==4,"other local session overwritten or copied");

            // Reopen both independent local stores. Imported room revisions must satisfy
            // the production room index loader after restart, not just display in memory.
            a=new FluxService(Path.Combine(dir.FullName,"a-state.json")); ar=new RoomService(Path.Combine(dir.FullName,"a-rooms.json"));
            b=new FluxService(Path.Combine(dir.FullName,"b-state.json")); br=new RoomService(Path.Combine(dir.FullName,"b-rooms.json"));
            asvc=new SessionHandoffService(a,ar); bsvc=new SessionHandoffService(b,br);
            Check(asvc.Capture(id,true).HeadSha256==two.HeadSha256 && bsvc.Capture(id,true).OriginDeviceId==one.OriginDeviceId,
                "restart lost stable session provenance");
            var aThird=await Complete(ar,ap,id,"A divergent");
            Check(aThird.Context.All(ctx=>ctx.Select(x=>x.Goal).SequenceEqual(new[]{"A question","B question"})),
                "returning origin could not continue both prior turns");
            await Complete(br,bp,id,"B divergent");
            var ah=asvc.Capture(id,true); var bh=bsvc.Capture(id,true);
            Reject<InvalidOperationException>(()=>asvc.Import(ap,bh,true));
            Check(asvc.Capture(id,true).HeadSha256==ah.HeadSha256 &&
                bsvc.Capture(id,true).HeadSha256==bh.HeadSha256,"divergent histories overwritten");
            asvc.SetShared(ap,id,false,true);
            Reject<InvalidOperationException>(()=>asvc.Capture(id,true));
            Reject<InvalidOperationException>(()=>asvc.Import(ap,bh,true));
            Check(a.Snapshot().Sessions.Single(s=>s.Id==id).IsShared==false &&
                ar.SessionMessages(ap,id).Length==6,"unshare deleted source or silently accepted remote");
            Console.WriteLine("PASS real bidirectional loopback mTLS shared session: A to B, B continuation, B to A append, A continuation; stable ID/origin and reload, no private history, stale/divergent/duplicate/unshare checks");
        }
        finally { dir.Delete(true); }
    }

    private static async Task<SessionHandoff> Transfer(SessionHandoff snapshot,X509Certificate2 ca,
        X509Certificate2 server,X509Certificate2 client,X509Certificate2 stranger,bool checkRejections)
    {
        var node=Guid.NewGuid();
        Reject<UnauthorizedAccessException>(()=>new RemoteSessionHost(node,snapshot));
        await using var host=new RemoteSessionHost(node,snapshot,true);
        Reject<UnauthorizedAccessException>(()=>host.ApproveDevice(client));
        host.ApproveDevice(client,true);
        await using var listener=await RemoteHttpsListener.StartSessionLoopbackForTestsAsync(host,server,ca);
        var endpoint=$"https://192.168.1.9:{listener.Endpoint.Port}/";
        string serverPin=RemoteNodeTransport.Fingerprint(server);
        HttpMessageHandler Transport(X509Certificate2 cert,string pin)
        {
            var handler=RemoteNodeTransport.Create(cert,pin);
            var policy=handler.SslOptions.CertificateChainPolicy!;
            policy.TrustMode=X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(ca); policy.RevocationMode=X509RevocationMode.NoCheck;
            handler.ConnectCallback=async (_,ct)=>
            {
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
                try { await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback,listener.Endpoint.Port),ct); return new NetworkStream(socket,true); }
                catch { socket.Dispose(); throw; }
            };
            return handler;
        }
        using var registry=new RemoteNodeRegistry((_,_)=>Transport(client,serverPin),TimeSpan.FromSeconds(8));
        registry.Register(node,"session host",endpoint,serverPin);
        await RejectAsync<UnauthorizedAccessException>(()=>registry.FetchSessionAsync(node,snapshot.SessionId,snapshot.HeadSha256,true));
        registry.Enable(node,client,true);
        await RejectAsync<UnauthorizedAccessException>(()=>registry.FetchSessionAsync(node,snapshot.SessionId,snapshot.HeadSha256));
        var online=await registry.CheckAsync(node);
        Check(online.State==RemoteNodeState.Online && online.Models.Count==0,"session-only host advertised an inference alias");
        if (checkRejections)
        {
            await RejectAsync<JsonException>(()=>registry.FetchSessionAsync(node,Guid.NewGuid(),snapshot.HeadSha256,true));
            await RejectAsync<JsonException>(()=>registry.FetchSessionAsync(node,snapshot.SessionId,new string('A',64),true));
            using var wrong=new HttpClient(Transport(stranger,serverPin)) { BaseAddress=new Uri(endpoint),Timeout=TimeSpan.FromSeconds(10) };
            await RejectAsync<HttpRequestException>(()=>RemoteNodeProtocol.SessionAsync(wrong,node,
                RemoteNodeTransport.Fingerprint(stranger),snapshot.SessionId,snapshot.HeadSha256,default));
            using var wrongPin=new HttpClient(Transport(client,new string('B',64))) { BaseAddress=new Uri(endpoint),Timeout=TimeSpan.FromSeconds(10) };
            await RejectAsync<HttpRequestException>(()=>RemoteNodeProtocol.SessionAsync(wrongPin,node,
                RemoteNodeTransport.Fingerprint(client),snapshot.SessionId,snapshot.HeadSha256,default));
        }
        var fetched=await registry.FetchSessionAsync(node,snapshot.SessionId,snapshot.HeadSha256,true);
        Check(SessionHandoffCodec.Encode(snapshot).SequenceEqual(SessionHandoffCodec.Encode(fetched)),"network bytes changed session");
        await listener.StopAsync();
        await RejectAsync<HttpRequestException>(()=>registry.FetchSessionAsync(node,snapshot.SessionId,snapshot.HeadSha256,true));
        return fetched;
    }

    private static async Task<Provider> Complete(RoomService rooms,Guid project,Guid session,string goal)
    {
        var provider=new Provider();
        await rooms.StartAsync(project,session,goal,provider);
        rooms.Approve(project);
        return provider;
    }
    private sealed class Provider : IChatRoomProvider
    {
        public string Name=>"synthetic local model";
        internal List<RoomContextPair[]> Context=[];
        public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Context.Add(request.SessionContext.ToArray());
            return Task.FromResult(request.Goal+" answer");
        }
    }
    private static void Check(bool value,string reason) { if (!value) throw new Exception(reason); }
    private static void Reject<T>(Action act) where T:Exception
    { try { act(); } catch(T) { return; } throw new Exception("Missing "+typeof(T).Name); }
    private static async Task RejectAsync<T>(Func<Task> act) where T:Exception
    { try { await act(); } catch(T) { return; } throw new Exception("Missing "+typeof(T).Name); }
}
