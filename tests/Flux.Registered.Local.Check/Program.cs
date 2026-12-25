using System.Diagnostics;
using System.Text;
using System.Net;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;
using Flux.Core.Skills;

// Fixed local-only synthetic test: never connect to a user API, cloud model or paid service.
Console.OutputEncoding = Encoding.UTF8;
// Offline mode exercises registration, discovery retry, conversation and approval without opening sockets.
bool mock = args is ["--mock"];
if (args.Length != 0 && !mock && args is not ["--web"])
{
    Console.Error.WriteLine("Expected no arguments, --mock or --web.");
    Environment.ExitCode = 2;
    return;
}
const string endpoint = "http://127.0.0.1:52625/v1";
const string model = "gemma4-it:12b";
const string dummy = "nflux-test-only-not-a-real-credential";
var tempRoot = Path.GetFullPath(Path.GetTempPath());
var dir = Path.GetFullPath(Path.Combine(tempRoot, "nflux-registered-check-" + Guid.NewGuid().ToString("N")));
if (!dir.StartsWith(Path.TrimEndingDirectorySeparator(tempRoot) + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
    throw new Exception("Temporary path outside the expected parent.");
Directory.CreateDirectory(dir);
var registryPath = Path.Combine(dir, "connections.json");
var roomsPath = Path.Combine(dir, "rooms.json");
try
{
    var synthetic = mock ? new SyntheticModel(endpoint, model, dummy) : null;
    using var registry = new ApiConnectionRegistry(registryPath, synthetic);
    Console.WriteLine(mock ? "OFFLINE MOCK: no model or network" : "LIVE LOOPBACK: FLM");
    var connection = registry.Register("FLM synthetic smoke test", endpoint, allowExternalHttps:false, requiresToken:false);
    // A dummy test marker is not a real credential and is only sent to this exact loopback endpoint.
    registry.SetToken(connection.Id, dummy);
    if(!registry.HasToken(connection.Id)) throw new Exception("RAM-only token missing.");
    using(var reopened = new ApiConnectionRegistry(registryPath, mock ? new SyntheticModel(endpoint, model, dummy) : null))
    {
        if(reopened.List().Single().Id != connection.Id || reopened.HasToken(connection.Id) ||
           File.ReadAllText(registryPath).Contains(dummy,StringComparison.Ordinal))
            throw new Exception("Registry persistence or RAM-only auth check failed.");
    }
    Console.WriteLine("PASS registry metadata persists; dummy token not persisted.");
    // Real cold starts may take longer than the previous 150 s aggregate smoke-test limit.
    using var ct = new CancellationTokenSource(mock ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(42));
    var watch = Stopwatch.StartNew();
    var models = await registry.ListModelsAsync(connection.Id,ct.Token);
    var listMs = watch.Elapsed.TotalMilliseconds;
    if (!models.Contains(model,StringComparer.Ordinal)) throw new Exception("Requested test model absent from API list.");
    Console.WriteLine($"PASS registered model list: {models.Count} available IDs incl. {model}; {listMs:F1} ms (FLM catalog may include not-installed entries).");
    watch.Restart();
    var smoke = await registry.TestAsync(connection.Id,model,ct.Token);
    if (string.IsNullOrWhiteSpace(smoke)) throw new Exception("Empty test response.");
    Console.WriteLine($"PASS registered chat test; {watch.Elapsed.TotalSeconds:F2}s");
    var room = new RoomService(roomsPath);
    var projectId = Guid.NewGuid();
    room.EnsureRoom(projectId);
    var reference = ModelReference.Encode(connection.Id, model);
    var participants = new RoomMember[]
    {
        new(Guid.NewGuid(),"Arithmetic reviewer",reference,"Independently answer 1+1 in one short sentence."),
        new(Guid.NewGuid(),"Second reviewer",reference,"Independently verify the arithmetic and answer in one short sentence."),
        new(Guid.NewGuid(),"Moderator",reference,"Propose the exact single digit answer, 2, with no other text.")
    };
    room.Configure(projectId,new RoomConfig(participants,participants[2].Id,RoomDecisionMode.UserApproval,1));
    using var routed = new RegisteredRoomProvider(registry, new NoFallbackProvider(), liveEnabled:true);
    room.Changed += () => {
        var snapshot = room.Snapshot(projectId);
        Console.WriteLine($"state={snapshot.Phase}; messages={snapshot.Messages.Length}");
    };
    watch.Restart();
    await room.StartAsync(projectId,
        "Solve the synthetic problem 1+1. Each of the two members: one short sentence in English. Moderator: output only the final digit, 2, with no punctuation or markdown.",
        routed,ct.Token);
    var staged = room.Snapshot(projectId);
    foreach(var msg in staged.Messages.Where(m=>m.Kind is RoomMessageKind.Member or RoomMessageKind.ModeratorProposal))
        Console.WriteLine($"{msg.Kind}: {msg.Content.Length} characters");
    if (staged.Phase != RoomPhase.AwaitingUser ||
        staged.Messages.Count(m=>m.Kind==RoomMessageKind.Member)!=2 ||
        staged.Messages.Count(m=>m.Kind==RoomMessageKind.ModeratorProposal)!=1 ||
        staged.Proposal?.Trim()!="2")
        throw new Exception($"Registered room did not produce exact proposal 2 in AwaitingUser: phase={staged.Phase}; error={staged.Error}");
    room.Approve(projectId); // Synthetic test-only approval of exact expected answer.
    var final = room.Snapshot(projectId);
    if(final.Phase!=RoomPhase.Completed || final.FinalDecision!="2" ||
       final.Config.Members.Any(m=>m.Model!=reference) || File.ReadAllText(roomsPath).Contains(dummy,StringComparison.Ordinal))
        throw new Exception("Room completion, selected model reference or secret persistence check failed.");
    var reloaded = new RoomService(roomsPath).Snapshot(projectId);
    if(reloaded.FinalDecision!="2" || reloaded.Phase!=RoomPhase.Completed)
        throw new Exception("Temporary stored result failed reload.");
    if (synthetic is not null && (synthetic.Lists != 2 || synthetic.Inferences != 4))
        throw new Exception("Expected two discovery attempts and exactly four distinct inferences.");
    if (synthetic is not null)
    {
        var reports = registry.GetRecentDiagnostics(connection.Id, model);
        if (!reports.Select(x => x.Operation).SequenceEqual(new[] { ModelOperation.Moderator,
                ModelOperation.Participant, ModelOperation.Participant, ModelOperation.ConnectionTest }) ||
            !reports.Select(x => x.RequestedMaxTokens).SequenceEqual(new[] { 1280, 768, 768, 64 }) ||
            reports.Any(x => x.Outcome != ModelOutcome.Success || x.HttpStatusCode != 200 ||
                x.FinishReason != ModelFinishReason.Stop || x.Elapsed <= TimeSpan.Zero))
            throw new Exception("Unexpected chat diagnostics or role budgets in approved room.");
    }
    Console.WriteLine($"PASS registered room (2 members + moderator + exact approval), {watch.Elapsed.TotalSeconds:F2}s, decision=2; legacy fallback unused; no stored auth.");
    registry.SetToken(connection.Id,null);
    if(registry.HasToken(connection.Id))throw new Exception("Dummy token not cleared.");

    // Explicit optional public test, independent from local model results; static public URL only.
    if(!mock && args.Contains("--web",StringComparer.Ordinal))
    {
        using var web = new PublicUrlReadSkill();
        using var webCt = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        watch.Restart();
        try
        {
            var result = await web.ExecuteAsync(new SkillRequest("web.read",
                new Dictionary<string,string>{{"url","https://example.org/"}},true),webCt.Token);
            var ok = result.Success && result.Message.Contains("Example Domain",StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"PUBLIC WEB {(ok?"PASS":"UNAVAILABLE/UNVERIFIED")}: {watch.Elapsed.TotalSeconds:F2}s; " +
                (ok?"Example Domain text returned":result.Success?"Expected example text not present":result.Message));
        }
        catch(OperationCanceledException){Console.WriteLine("PUBLIC WEB UNAVAILABLE: local network/time limit.");}
    }
}
catch(Exception ex)
{
    Console.Error.WriteLine("FAIL synthetic registered local check: "+ex.Message);
    Environment.ExitCode=1;
}
finally
{
    // Remove only this test's own known files, never the user's app workspaces.
    if(File.Exists(roomsPath)) File.Delete(roomsPath);
    if(File.Exists(registryPath)) File.Delete(registryPath);
    if(Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    Console.WriteLine($"Temporary test storage removed: {!Directory.Exists(dir)}");
}
sealed class NoFallbackProvider : IChatRoomProvider
{
    public string Name=>"no fallback permitted";
    public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct) =>
        throw new InvalidOperationException("Room attempted fallback instead of registered API.");
}

sealed class SyntheticModel(string root, string modelId, string expectedMarker) : HttpMessageHandler
{
    public int Lists { get; private set; }
    public int Inferences { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Headers.Authorization?.Parameter != expectedMarker)
            throw new Exception("Wrong test authorization.");
        if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == root + "/models")
        {
            if (++Lists == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return Json(new { data = new[] { new { id = modelId } } });
        }
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != root + "/chat/completions")
            throw new Exception("Unexpected inference route.");
        var input = await request.Content!.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(input);
        if (doc.RootElement.GetProperty("model").GetString() != modelId || input.Contains(expectedMarker))
            throw new Exception("Wrong model or leaked credential.");
        int index = ++Inferences;
        if (index > 1)
        {
            using var turn = JsonDocument.Parse(doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            if (turn.RootElement.GetProperty("history").GetArrayLength() != index - 2 ||
                turn.RootElement.GetProperty("moderator").GetBoolean() != (index == 4))
                throw new Exception("Duplicate or reordered turn.");
        }
        await Task.Delay(40, ct);
        var answer = index == 1 ? "OK" : "2";
        return Json(new { choices = new[] { new { finish_reason = "stop", message = new { content = answer } } } });
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
