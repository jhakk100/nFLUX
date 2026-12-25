using Flux.Core.Rooms;
var dir = Path.Combine(Path.GetTempPath(),"nflux-local-check-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
try
{
    var id = Guid.NewGuid();
    var room = new RoomService(Path.Combine(dir,"rooms.json"));
    var state = room.EnsureRoom(id);
    var model = args.Length>=1?args[0]:"gemma4-it:12b";
    var endpoint = args.Length>=2?args[1]:"http://127.0.0.1:52625/v1";
    var participants = state.Config.Members.Take(2).Select(m=>m with{Model=model}).ToArray();
    var moderator = participants[1];
    room.Configure(id,new RoomConfig(participants,moderator.Id,RoomDecisionMode.UserApproval,1));
    using var provider = new RoomOpenAiProvider(endpoint,timeout:TimeSpan.FromSeconds(90));
    var watch = System.Diagnostics.Stopwatch.StartNew();
    room.Changed += () => {
        var s=room.Snapshot(id);
        Console.WriteLine($"state={s.Phase} messages={s.Messages.Length} waiting={s.WaitingForMemberId}");
    };
    using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(150));
    await room.StartAsync(id,"Answer the tiny arithmetic problem 1 + 1. Each participant should give one short sentence. The moderator should give only the final numerical answer.",provider,ct.Token);
    var staged=room.Snapshot(id);
    foreach(var msg in staged.Messages.Where(m=>m.Kind is RoomMessageKind.Member or RoomMessageKind.ModeratorProposal))
        Console.WriteLine($"{msg.Kind}: {msg.Content}");
    if(staged.Phase!=RoomPhase.AwaitingUser)
    {
        Console.Error.WriteLine($"Expected AwaitingUser, was {staged.Phase}; error={staged.Error}");
        Environment.ExitCode=1;return;
    }
    if(staged.Messages.Count(m=>m.Kind==RoomMessageKind.Member)!=1 ||
       staged.Messages.Count(m=>m.Kind==RoomMessageKind.ModeratorProposal)!=1)throw new Exception("unexpected turns");
    room.Approve(id);
    var result=room.Snapshot(id);
    if(result.Phase!=RoomPhase.Completed || string.IsNullOrWhiteSpace(result.FinalDecision))throw new Exception("approval did not complete");
    Console.WriteLine($"PASS real local room, elapsed {watch.Elapsed.TotalSeconds:F2}s, decision={result.FinalDecision}");
}
finally{Directory.Delete(dir,true);}
