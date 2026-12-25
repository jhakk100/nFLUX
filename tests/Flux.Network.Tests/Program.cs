using System.Net;
using System.Text;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;
using Flux.Core.Skills;

var directory = Path.Combine(Path.GetTempPath(), "nflux-network-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    await ModelOptions(directory);
    await ModelOutputErrors(directory);
    await RoomDiagnostics(directory);
    await DiagnosticLimits(directory);
    await ModelReliability(directory);
    await RejectRevokedCompletion(directory);
    var file = Path.Combine(directory, "connections.json");
    const string keyA = "local-secret-token-A";
    const string keyB = "external-secret-token-B";
    Guid idB;
    var fake = new QueueHandler(
        Json("{\"data\":[{\"id\":\"gemma4-it:12b\"},{\"id\":\"gemma4-it:12b\"},{\"id\":\"local-secret-token-A\"}]}"),
        Completion("OK"), Completion("registered external answer"), Completion("registered local answer"),
        new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(keyB) },
        Json("{\"data\":[{\"id\":\"model-b\"}]}"));
    using (var reg = new ApiConnectionRegistry(file, fake))
    {
        Assert(reg.List().Count == 0, "Empty registry");
        var a = reg.Register("FLM", "http://localhost:52625/v1", requiresToken: true);
        Throws<ArgumentException>(() => reg.Register("Not opted", "https://api.example.com/v1"));
        Throws<ArgumentException>(() => reg.Register("Remote HTTP", "http://api.example.com/v1", true));
        Throws<ArgumentException>(() => reg.Register("Private", "https://192.168.1.2/v1", true));
        Throws<ArgumentException>(() => reg.Register("Userinfo", "https://test:pass@api.example.com/v1", true));
        Throws<ArgumentException>(() => reg.Register("Query", "https://api.example.com/v1?key=secret", true));
        var b = reg.Register("External test", "https://api.example.com/platform/v1", true, true);
        idB = b.Id;
        await ThrowsAsync<InvalidOperationException>(() => reg.ListModelsAsync(a.Id));
        Assert(fake.Records.Count == 0, "Registration and missing credential must not call HTTP");
        reg.SetToken(a.Id, keyA);
        reg.SetToken(b.Id, keyB);
        Assert(reg.HasToken(a.Id) && reg.HasToken(b.Id), "Key flags");
        var models = await reg.ListModelsAsync(a.Id);
        Assert(models.SequenceEqual(new[] { "gemma4-it:12b" }), "Dedup and guard echoed token");
        var result = await reg.TestAsync(b.Id, "model-b");
        Assert(result.Contains("OK"), "Test actual response");
        var reference = ModelReference.Encode(b.Id, "provider/model:b");
        Assert(ModelReference.TryDecode(reference, out var parsed, out var raw) && parsed == b.Id && raw == "provider/model:b", "Model reference roundtrip");
        Assert(ModelReference.Display(reference) == raw, "Model reference display");
        var legacy = new LegacyProvider();
        using var routed = new RegisteredRoomProvider(reg, legacy, true);
        var speaker = new RoomMember(Guid.NewGuid(),"Reviewer",reference,"Review");
        var turn = new RoomTurnRequest("Test",speaker,[],false,1,RoomDecisionMode.UserApproval);
        Assert(await routed.RespondAsync(turn,default) == "registered external answer", "External registered route");
        Assert(await routed.RespondAsync(turn with { Speaker = speaker with { Model = ModelReference.Encode(a.Id,"gemma4-it:12b") } },default) == "registered local answer", "Local registered route");
        Assert(await routed.RespondAsync(turn with { Speaker = speaker with { Model = "old-model" } },default) == "legacy", "Legacy fallback");
        using (var demo = new RegisteredRoomProvider(reg, legacy, false))
            Assert((await demo.RespondAsync(turn,default)).Contains("데모"), "Demo bypasses registered network");
        await ThrowsAsync<ArgumentException>(() => routed.RespondAsync(turn with { Speaker = speaker with { Model = "api:bad-reference" } },default));
        var error = await ThrowsAsync<InvalidOperationException>(() => reg.ListModelsAsync(b.Id));
        Assert(!error.Message.Contains(keyB) && error.Message.Contains("401"), "HTTP failure redacted");
        Assert((await reg.ListModelsAsync(b.Id)).Single() == "model-b", "Second connection models");
        Assert(fake.Records.Count == 6, "Unexpected request count");
        Assert(fake.Records[0].Uri == "http://127.0.0.1:52625/v1/models" && fake.Records[0].Bearer == keyA, "Local endpoint/key");
        Assert(fake.Records[1].Uri == "https://api.example.com/platform/v1/chat/completions" && fake.Records[1].Bearer == keyB, "External exact endpoint/key");
        Assert(fake.Records[2].Body.Contains("provider/model:b") && fake.Records[2].Bearer == keyB, "External participant model");
        Assert(fake.Records[3].Body.Contains("gemma4-it:12b") && fake.Records[3].Bearer == keyA, "Local participant model");
        Assert(fake.Records.All(x => !x.Body.Contains(keyA) && !x.Body.Contains(keyB)), "Never put auth in prompt");
        Assert(!File.ReadAllText(file).Contains(keyA) && !File.ReadAllText(file).Contains(keyB), "Never persist auth");
        if (!OperatingSystem.IsWindows())
        {
            Assert(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                "Fresh registration metadata must be private on Unix");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        reg.Update(a.Id, "changed", "http://127.0.0.1:1234/v1", requiresToken:true);
        if (!OperatingSystem.IsWindows())
            Assert(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                "Atomic registration update repairs broader legacy metadata permissions");
        Assert(!reg.HasToken(a.Id), "Changing endpoint clears auth");
        Assert(reg.Remove(a.Id), "Remove");
        await ThrowsAsync<InvalidOperationException>(() => routed.RespondAsync(turn with { Speaker = speaker with { Model = ModelReference.Encode(a.Id,"removed") } },default));
    }
    using(var restored = new ApiConnectionRegistry(file,new QueueHandler()))
    {
        Assert(restored.List().Single().Id == idB, "Persistent metadata identity");
        Assert(!restored.HasToken(idB), "No token restored from disk");
        await ThrowsAsync<InvalidOperationException>(() => restored.TestAsync(idB,"model-b"));
    }

    // A confirmed room run freezes destinations. Registry edits or other references cannot redirect it.
    var pinFake = new QueueHandler(Completion("pinned result"));
    using (var pin = new ApiConnectionRegistry(Path.Combine(directory, "pin.json"), pinFake))
    {
        var original = pin.Register("Pinned", "https://api.example.com/v1", true);
        var unselected = pin.Register("Unselected", "https://other.example.com/v1", true);
        var model = ModelReference.Encode(original.Id, "test-model");
        var member = new RoomMember(Guid.NewGuid(), "Reviewer", model, "Review");
        var turn = new RoomTurnRequest("Test",member,[],false,1,RoomDecisionMode.UserApproval);
        using var routed = new RegisteredRoomProvider(pin,new LegacyProvider(),true,
            new Dictionary<Guid,ApiConnection>{{original.Id,original}});
        await ThrowsAsync<InvalidOperationException>(() => routed.RespondAsync(turn with {
            Speaker=member with {Model=ModelReference.Encode(unselected.Id,"test-model")}},default));
        pin.Update(original.Id,"Changed","https://changed.example.com/v1",true);
        await ThrowsAsync<InvalidOperationException>(() => routed.RespondAsync(turn,default));
        Assert(pinFake.Records.Count == 0, "Unselected or changed destination rejected before request");
        pin.Update(original.Id, original.Name, original.BaseUrl, true);
        Assert(await routed.RespondAsync(turn,default)=="pinned result" && pinFake.Records.Count==1 &&
            pinFake.Records[0].Uri=="https://api.example.com/v1/chat/completions","Confirmed exact endpoint only");
    }

    // Public web read: approval checked before request, network response remains untrusted, no redirects.
    var webFake = new QueueHandler(
        new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("<html><script>bad()</script><p>Hello &amp; world</p></html>",Encoding.UTF8,"text/html")},
        new HttpResponseMessage(HttpStatusCode.Redirect){Headers={Location=new Uri("http://127.0.0.1:8080/private")}},
        new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(new string('x', 270_000),Encoding.UTF8,"text/plain")});
    using(var web = new PublicUrlReadSkill(webFake))
    {
        var unapproved = await web.ExecuteAsync(Request("web.read","url","https://example.com",false),default);
        Assert(!unapproved.Success && webFake.Records.Count==0,"Web approval gate");
        foreach(var blocked in new[]{"http://localhost","http://127.1","http://10.0.0.1","http://169.254.169.254","http://100.64.10.1","http://[::1]","http://[::ffff:192.168.0.1]","http://[fc00::1]","http://example.com:4444","http://x.local"})
            Assert(!(await web.ExecuteAsync(Request("web.read","url",blocked),default)).Success, "Blocked public-web destination: " + blocked);
        Assert(webFake.Records.Count==0,"No requests to forbidden destinations");
        var result = await web.ExecuteAsync(Request("web.read","url","https://example.com"),default);
        Assert(result.Success && result.Message.Contains("Hello & world") && !result.Message.Contains("bad()"),"Safe public HTML text");
        Assert(!(await web.ExecuteAsync(Request("web.read","url","https://example.com/redirect"),default)).Success,"No redirect");
        Assert(!(await web.ExecuteAsync(Request("web.read","url","https://example.com/large"),default)).Success,"Size bound");
        Assert(webFake.Records.All(r => r.Method=="GET" && r.Bearer is null),"GET only / no authorization");
    }

    // MCP supports legacy Streamable HTTP SSE; only metadata methods and session header are used.
    var init = Json("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{\"tools\":{}}}}");
    init.Headers.Add("Mcp-Session-Id","session-test");
    var sse = new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(
        "data: {\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"sampling/createMessage\"}\n\n" +
        "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"tools\":[{\"name\":\"unreal_read\",\"description\":\"read metadata\"}]}}\n\n",
        Encoding.UTF8,"text/event-stream")};
    var mcpFake = new QueueHandler(init,new HttpResponseMessage(HttpStatusCode.Accepted),sse);
    using(var mcp = new McpListToolsSkill(mcpFake))
    {
        Assert(!(await mcp.ExecuteAsync(Request("mcp.tools.list","endpoint","http://127.0.0.1:8000/mcp",false),default)).Success, "MCP approval");
        Assert(!(await mcp.ExecuteAsync(Request("mcp.tools.list","endpoint","https://example.com/mcp"),default)).Success,"MCP loopback only");
        Assert(mcpFake.Records.Count==0,"No rejected MCP call");
        var result = await mcp.ExecuteAsync(Request("mcp.tools.list","endpoint","http://localhost:8000/mcp"),default);
        Assert(result.Success && result.Message.Contains("unreal_read"), "MCP list SSE result");
        Assert(mcpFake.Records.Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("method").GetString())
            .SequenceEqual(new[]{"initialize","notifications/initialized","tools/list"}),"MCP method allowlist");
        Assert(mcpFake.Records[1].Session=="session-test" && mcpFake.Records[2].Session=="session-test"
            && mcpFake.Records[2].Protocol=="2025-03-26","MCP negotiated session/version");
        Assert(mcpFake.Records.All(r=>r.Uri=="http://127.0.0.1:8000/mcp" && r.Bearer is null),"MCP local destination only");
    }
    var modernFake = new QueueHandler(Json("{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"tools\":[]}}"));
    using(var modern = new McpListToolsSkill(modernFake))
    {
        var result = await modern.ExecuteAsync(new SkillRequest("mcp.tools.list",
            new Dictionary<string,string>{{"endpoint","http://127.0.0.1:8000/mcp"},{"protocol","2026-07-28"}},true),default);
        Assert(result.Success && modernFake.Records.Single().Protocol=="2026-07-28" &&
            modernFake.Records.Single().Body.Contains("tools/list"),"Modern MCP metadata list only");
    }
    using(var webCancel = new PublicUrlReadSkill(new DelayHandler()))
    using(var cts = new CancellationTokenSource(20))
        await ThrowsAsync<OperationCanceledException>(() => webCancel.ExecuteAsync(Request("web.read","url","https://example.com"),cts.Token));
    // Actual optional image adapters use selected media and a registered destination; never fetch a result URL.
    var png64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aLNsAAAAASUVORK5CYII=";
    var png = Convert.FromBase64String(png64);
    var selected = Path.Combine(directory, "selected.png");
    File.WriteAllBytes(selected, png);
    var invalid = Path.Combine(directory, "invalid.jpg");
    File.WriteAllText(invalid, "not an image");
    var stage = Path.Combine(directory,"private-stage");
    var imageFake = new QueueHandler(Completion("A tiny test image."),
        Json(JsonSerializer.Serialize(new { data = new[] { new { b64_json = png64 } } })),
        Json(JsonSerializer.Serialize(new { data = new[] { new { b64_json = png64 } } })),
        Json("{\"data\":[{\"url\":\"https://external.example.com/image.png\"}]}"),
        Json("{\"data\":[{\"b64_json\":\"!!!\"}]}"));
    using(var imageRegistry = new ApiConnectionRegistry(Path.Combine(directory,"image-connections.json"),imageFake))
    {
        var registered=imageRegistry.Register("Explicit image provider","https://vision.example.com/v1",true,true);
        imageRegistry.SetToken(registered.Id,"image-secret-key");
        imageRegistry.SetModelOptions(registered.Id,"test-vision","low",1536);
        imageRegistry.SetModelOptions(registered.Id,"test-image","none",2048);
        var describe = new ImageDescribeAiSkill(imageRegistry);
        var gen = new ImageGenerateAiSkill(imageRegistry,stage);
        var imageArgs = new Dictionary<string,string>{{"connectionId",registered.Id.ToString()},{"modelId","test-vision"},{"path",selected},{"prompt","Describe."}};
        Assert(!(await describe.ExecuteAsync(new SkillRequest("image.describe.ai",imageArgs,false),default)).Success &&
               imageFake.Records.Count==0,"Photo upload explicit approval required");
        var badArgs=new Dictionary<string,string>(imageArgs){{"ignored","x"}};
        badArgs["path"]=invalid;
        Assert(!(await describe.ExecuteAsync(new SkillRequest("image.describe.ai",badArgs,true),default)).Success &&
               imageFake.Records.Count==0,"Invalid photo signature not uploaded");
        var description = await describe.ExecuteAsync(new SkillRequest("image.describe.ai",imageArgs,true),default);
        Assert(description.Success && description.Message.Contains("tiny test image"),"Actual image description API");
        Assert(imageRegistry.GetRecentDiagnostics(registered.Id, "test-vision").Single() is
            { Operation: ModelOperation.ImageDescription, Outcome: ModelOutcome.Success, RequestedMaxTokens: 1536 },
            "only the explicitly approved vision request produced a diagnostic");
        using var vision = JsonDocument.Parse(imageFake.Records[0].Body);
        Assert(vision.RootElement.GetProperty("max_tokens").GetInt32() == 1536 &&
            vision.RootElement.GetProperty("reasoning_effort").GetString() == "low", "vision chat options");
        Assert(imageFake.Records[0].Uri=="https://vision.example.com/v1/chat/completions" &&
               imageFake.Records[0].Body.Contains("data:image/png;base64,") &&
               JsonDocument.Parse(imageFake.Records[0].Body).RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString() == "data:image/png;base64,"+png64,"Photo sent as embedded data to exact endpoint");
        var genArgs = new Dictionary<string,string>{{"connectionId",registered.Id.ToString()},{"modelId","test-image"},{"prompt","Make a small test icon."},{"size","512x512"}};
        Assert(!(await gen.ExecuteAsync(new SkillRequest("image.generate.ai",genArgs,false),default)).Success &&
               imageFake.Records.Count==1,"Image generation approval");
        var result1=await gen.ExecuteAsync(new SkillRequest("image.generate.ai",genArgs,true),default);
        var result2=await gen.ExecuteAsync(new SkillRequest("image.generate.ai",genArgs,true),default);
        Assert(result1.Success && result2.Success && result1.OutputPath!=result2.OutputPath &&
            result1.OutputPath!.StartsWith(stage+Path.DirectorySeparatorChar,StringComparison.Ordinal) &&
            File.ReadAllBytes(result1.OutputPath).SequenceEqual(png),"Unique staged image result with matching bytes");
        Assert(!(await gen.ExecuteAsync(new SkillRequest("image.generate.ai",genArgs,true),default)).Success,"Reject returned URL only");
        Assert(!(await gen.ExecuteAsync(new SkillRequest("image.generate.ai",genArgs,true),default)).Success,"Reject invalid base64");
        Assert(Directory.GetFiles(stage).Length==2 && imageFake.Records.Count==5,"No extra staged files or URL fetch");
        Assert(imageFake.Records.Skip(1).All(r => !r.Body.Contains("reasoning_effort") && !r.Body.Contains("max_tokens")),
            "completion options excluded from image generation");
        Assert(imageFake.Records.Skip(1).All(r=>r.Uri=="https://vision.example.com/v1/images/generations" && r.Body.Contains("b64_json")),"Generation endpoint and format");
        Assert(imageFake.Records.All(r=>r.Bearer=="image-secret-key" && !r.Body.Contains("image-secret-key")),"Image API credential only in exact auth header");
    }
    Console.WriteLine("PASS: Explicit image description/generation, format/size/approval guards, exact endpoint, private staging, no URL fetch.");
    Console.WriteLine("PASS: API registry persistence, RAM-only keys, endpoint opt-in, per-participant model routing, demo gate, redacted errors, API listing/test, public URL SSRF literals/approval/redirect/size, MCP list-only legacy SSE + stateless modern, cancellation.");
}
finally { Directory.Delete(directory,true); }

static async Task ModelOptions(string directory)
{
    const string model = "gemma4-it:12b";
    const string endpoint = "http://127.0.0.1:52625/v1";
    const string secret = "fake-token-do-not-store";
    var path = Path.Combine(directory, "options.json");
    var fake = new QueueHandler(Enumerable.Range(0, 17).Select(_ => Completion("OK")).ToArray());
    using var registry = new ApiConnectionRegistry(path, fake);
    var id = registry.Register("FLM", endpoint).Id;
    var other = registry.Register("Other", "https://api.example.org/v1", true).Id;
    registry.SetToken(id, secret);
    var speaker = new RoomMember(Guid.NewGuid(), "review", ModelReference.Encode(id, model), "review");
    var turn = new RoomTurnRequest("goal", speaker, [], false, 1, RoomDecisionMode.UserApproval);
    using var room = new RegisteredRoomProvider(registry, new LegacyProvider(), true);
    int calls = 0;
    void CheckBody(string name, int tokens, string? effort)
    {
        Assert(fake.Records.Count == ++calls, "one request per explicit call");
        var request = fake.Records[^1];
        using var json = JsonDocument.Parse(request.Body);
        var root = json.RootElement;
        Assert(request.Method == "POST" && request.Uri.EndsWith("/chat/completions") &&
            root.EnumerateObject().Count() == (effort == null ? 5 : 6) &&
            root.GetProperty("model").GetString() == name && root.GetProperty("max_tokens").GetInt32() == tokens &&
            root.GetProperty("temperature").GetDouble() == 0.2 && !root.GetProperty("stream").GetBoolean() &&
            root.GetProperty("messages").GetArrayLength() == 2 &&
            (effort == null ? !root.TryGetProperty("reasoning_effort", out _) :
                root.GetProperty("reasoning_effort").GetString() == effort), "exact chat fields and option types");
    }

    await registry.TestAsync(id, model);
    CheckBody(model, 64, null);
    await room.RespondAsync(turn, default);
    CheckBody(model, 768, null);
    await room.RespondAsync(turn with { IsModerator = true }, default);
    CheckBody(model, 1280, null);
    foreach (var effort in new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max" })
    {
        registry.SetModelOptions(id, model, effort);
        await registry.TestAsync(id, model);
        CheckBody(model, 64, effort);
    }
    registry.SetModelOptions(id, model, maxTokens: 128);
    await registry.TestAsync(id, model);
    CheckBody(model, 128, null);
    registry.SetModelOptions(id, model, "none", 4096);
    foreach (var invalid in new[] { "", "LOW", "none ", "off", "false", "no_think" })
        Throws<ArgumentException>(() => registry.SetModelOptions(id, model, invalid));
    foreach (var invalid in new[] { -1, 0, 127, 4097, int.MaxValue })
        Throws<ArgumentOutOfRangeException>(() => registry.SetModelOptions(id, model, "low", invalid));
    Throws<ArgumentException>(() => registry.SetModelOptions(id, secret, "none"));
    Throws<ArgumentException>(() => registry.SetModelOptions(id, speaker.Model, "none"));
    Throws<ArgumentException>(() => registry.SetModelOptions(id, "external:cloud", maxTokens: 256));
    await room.RespondAsync(turn, default);
    CheckBody(model, 4096, "none");
    await room.RespondAsync(turn with { IsModerator = true }, default);
    CheckBody(model, 4096, "none");
    await registry.TestAsync(id, "Gemma4-it:12b");
    CheckBody("Gemma4-it:12b", 64, null);
    await registry.TestAsync(other, model);
    CheckBody(model, 64, null);
    registry.Update(id, "Renamed", endpoint);
    var stored = File.ReadAllText(path);
    Assert(!stored.Contains(secret), "no credential in options");
    using (var reopened = new ApiConnectionRegistry(path, new QueueHandler()))
        Assert(!reopened.HasToken(id) && reopened.GetModelOptions(id, model) is { ReasoningEffort: "none", MaxTokens: 4096 },
            "explicit settings survive rename and restart");
    var invalidPath = Path.Combine(directory, "invalid-options.json");
    foreach (var bad in new[] { stored.Replace("\"none\"", "\"fake\""), stored.Replace("4096", "4097") })
    {
        File.WriteAllText(invalidPath, bad);
        Throws<InvalidOperationException>(() => { using var rejected = new ApiConnectionRegistry(invalidPath, new QueueHandler()); });
        Assert(File.ReadAllText(invalidPath) == bad, "invalid stored settings left untouched");
    }
    registry.SetModelOptions(id, model);
    await registry.TestAsync(id, model);
    CheckBody(model, 64, null);
    registry.SetModelOptions(id, model, "none", 2048);
    registry.Update(id, "Replacement", "http://localhost:1234/v1");
    Assert(registry.GetRecentDiagnostics(id, model).Count == 0, "clear diagnostics on destination change");
    await registry.TestAsync(id, model);
    CheckBody(model, 64, null);
    Assert(!File.ReadAllText(path).Contains("modelOptions"), "no persisted defaults after destination change");
    Console.WriteLine("PASS: per-connection model options, bounds, persistence and exact chat JSON.");
}

static async Task ModelOutputErrors(string directory)
{
    const string model = "test-model";
    const string endpoint = "http://127.0.0.1:52625/v1";
    var fake = new QueueHandler(
        Json("""{"choices":[{"finish_reason":"length","message":{"content":null,"reasoning_content":"hidden"}}]}"""),
        Json("""{"choices":[{"finish_reason":"length","message":{"content":"partial","reasoning_content":"hidden"}}]}"""),
        Json("""{"choices":[{"finish_reason":"stop","message":{"reasoning_content":"hidden"}}]}"""),
        Json("""{"choices":[{"finish_reason":"stop","message":{"content":null,"reasoning_content":"hidden"}}]}"""),
        Json("""{"choices":[{"finish_reason":"stop","message":{"content":"  ","reasoning_content":"hidden"}}]}"""),
        new(HttpStatusCode.GatewayTimeout) { Content = new StringContent("hidden") },
        new(HttpStatusCode.BadRequest) { Content = new StringContent("hidden") },
        Json("""{"choices":[{"finish_reason":"stop","message":{"content":"public","reasoning_content":"hidden"}}]}"""));
    using var registry = new ApiConnectionRegistry(Path.Combine(directory, "output.json"), fake);
    var id = registry.Register("Test", endpoint).Id;
    registry.SetModelOptions(id, model, "none", 2048);
    for (int i = 0; i < 5; i++)
    {
        var ex = await ThrowsAsync<ModelOutputException>(() => registry.TestAsync(id, model));
        Assert(ex.Reason == (i < 2 ? ModelOutputFailure.TokenLimit : ModelOutputFailure.EmptyFinalContent) &&
            ex.RequestedMaxTokens == 2048 && ex.Message.Contains("짧은 답변") && ex.Message.Contains("추론") &&
            !ex.ToString().Contains("hidden") && !ex.ToString().Contains("partial") && fake.Records.Count == i + 1,
            "public answer only, safe actionable failure, no replay");
    }
    var timeout = await ThrowsAsync<TimeoutException>(() => registry.TestAsync(id, model));
    Assert(timeout.Message.Contains("504") && !timeout.ToString().Contains("hidden") && fake.Records.Count == 6,
        "timeout distinguished from missing content");
    var bad = await ThrowsAsync<InvalidOperationException>(() => registry.TestAsync(id, model));
    Assert(bad.Message.Contains("400") && !bad.ToString().Contains("hidden") && fake.Records.Count == 7,
        "unsupported options never trigger a fallback resend");
    var answer = await registry.TestAsync(id, model);
    Assert(answer.EndsWith("public") && !answer.Contains("hidden") && fake.Records.Count == 8, "only public content returned");
    var reports = registry.GetRecentDiagnostics(id, model);
    Assert(reports.Count == 8 && reports.All(d => d.Operation == ModelOperation.ConnectionTest &&
        d.RequestedMaxTokens == 2048 && d.Elapsed >= TimeSpan.Zero && d.TotalTokens == null) &&
        reports[0] is { Outcome: ModelOutcome.Success, FinishReason: ModelFinishReason.Stop, HttpStatusCode: 200 } &&
        reports[1] is { Outcome: ModelOutcome.HttpError, FinishReason: ModelFinishReason.Missing, HttpStatusCode: 400 } &&
        reports[2] is { Outcome: ModelOutcome.Timeout, HttpStatusCode: 504 } &&
        reports.Skip(3).Take(3).All(d => d.Outcome == ModelOutcome.EmptyFinalContent) &&
        reports.Skip(6).All(d => d.Outcome == ModelOutcome.TokenLimit && d.FinishReason == ModelFinishReason.Length),
        "per-attempt diagnostics newest first, missing counts are not zero");
    using var cts = new CancellationTokenSource();
    var late = new ScenarioHandler((_, _) => { cts.Cancel(); return Completion("late"); });
    using var cancelled = new ApiConnectionRegistry(Path.Combine(directory, "cancel-options.json"), late);
    var local = cancelled.Register("Cancel", endpoint).Id;
    cancelled.SetModelOptions(local, model, "none", 2048);
    var cancel = await ThrowsAsync<OperationCanceledException>(() => cancelled.TestAsync(local, model, cts.Token));
    Assert(cancel.CancellationToken == cts.Token && late.Calls == 1, "caller cancellation takes precedence without replay");
    Assert(cancelled.GetRecentDiagnostics(local, model).Single().Outcome == ModelOutcome.Cancelled, "cancellation classification");
    Console.WriteLine("PASS: length, missing public content, timeout, cancellation and no fallback inference.");
}

static async Task RoomDiagnostics(string directory)
{
    const string marker = "test-secret-470";
    var file = Path.Combine(directory, "room-connections.json");
    var rooms = Path.Combine(directory, "room-diagnostics.json");
    var fake = new QueueHandler(Completion("First public answer"), Json("""
        {"choices":[{"finish_reason":"length","message":{"content":"partial-private","reasoning_content":"hidden-private"}}],
         "usage":{"prompt_tokens":300,"completion_tokens":2048,"total_tokens":2348,
                  "completion_tokens_details":{"reasoning_tokens":2047}}}
        """));
    using var registry = new ApiConnectionRegistry(file, fake);
    var connection = registry.Register("Room", "http://localhost:52625/v1", requiresToken: true);
    var id = connection.Id;
    registry.SetToken(id, marker);
    registry.SetModelOptions(id, "second", "none", 2048);
    var service = new RoomService(rooms);
    var project = Guid.NewGuid();
    service.EnsureRoom(project);
    RoomMember Member(string model) => new(Guid.NewGuid(), model, ModelReference.Encode(id, model), "review");
    RoomMember[] members = [Member("first"), Member("second"), Member("moderator")];
    service.Configure(project, new RoomConfig(members, members[2].Id, RoomDecisionMode.UserApproval, 1));
    using var routed = new RegisteredRoomProvider(registry, new LegacyProvider(), true,
        new Dictionary<Guid, ApiConnection> { [id] = connection });
    await service.StartAsync(project, Guid.NewGuid(), "synthetic-room-goal", routed);
    var state = service.Snapshot(project);
    Assert(state.Phase == RoomPhase.Failed && state.Messages.Count(m => m.Kind == RoomMessageKind.Member) == 1 &&
        state.Proposal == null && fake.Records.Count == 2 && registry.GetRecentDiagnostics(id, "moderator").Count == 0,
        "room stops after failed participant without replay or moderator");
    Assert(registry.GetRecentDiagnostics(id, "first").Single() is
        { Operation: ModelOperation.Participant, Outcome: ModelOutcome.Success, RequestedMaxTokens: 768 },
        "first participant uses defaults");
    var report = registry.GetRecentDiagnostics(id, "second").Single();
    Assert(report is { Operation: ModelOperation.Participant, Outcome: ModelOutcome.TokenLimit, HttpStatusCode: 200,
        FinishReason: ModelFinishReason.Length, RequestedMaxTokens: 2048, PromptTokens: 300, CompletionTokens: 2048,
        TotalTokens: 2348, ReasoningTokens: 2047 }, "FLM length with reasoning count and explicit budget");
    using var sent = JsonDocument.Parse(fake.Records[1].Body);
    Assert(sent.RootElement.GetProperty("max_tokens").GetInt32() == report.RequestedMaxTokens &&
        sent.RootElement.GetProperty("reasoning_effort").GetString() == "none", "matches actual participant request");
    var metadata = JsonSerializer.Serialize(report);
    var persisted = File.ReadAllText(rooms) + File.ReadAllText(file);
    foreach (var forbidden in new[] { marker, "partial-private", "hidden-private", "reasoning_content" })
        Assert(!metadata.Contains(forbidden) && !persisted.Contains(forbidden), "no private room data in diagnostics or storage");
    Assert(!metadata.Contains("synthetic-room-goal") && !persisted.Contains("reasoningTokens"), "diagnostics are RAM-only");
    using var reopened = new ApiConnectionRegistry(file, new QueueHandler());
    Assert(reopened.GetRecentDiagnostics(id, "second").Count == 0, "no diagnostics after restart");
    Console.WriteLine("PASS: registered session room reports the failing participant without saving private output.");
}

static async Task DiagnosticLimits(string directory)
{
    const string model = "synthetic";
    var fake = new ScenarioHandler((i, _) => i switch
    {
        1 => Json("""{"choices":[{"finish_reason":"private-marker","message":{"content":"secret"}}]}"""),
        2 => Json("""{"choices":[{"message":{"content":"OK"}}],"usage":{"prompt_tokens":"private-marker","completion_tokens":-1,"total_tokens":3000000000,"completion_tokens_details":{"reasoning_tokens":0}}}"""),
        3 => throw new HttpRequestException("private-marker"),
        4 => Json("private-marker"),
        5 => Completion(new string('x', 2001)),
        6 => Completion("private-marker"),
        7 => Json("""{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}],"usage":{"reasoning_tokens":12}}"""),
        _ => Completion("OK")
    });
    using var registry = new ApiConnectionRegistry(Path.Combine(directory, "limits.json"), fake);
    var id = registry.Register("local", "http://localhost:1234/v1").Id;
    registry.SetToken(id, "private-marker");
    await ThrowsAsync<InvalidOperationException>(() => registry.TestAsync(id, model));
    await registry.TestAsync(id, model);
    for (int i = 0; i < 4; i++)
        await ThrowsAsync<InvalidOperationException>(() => registry.TestAsync(id, model));
    var reports = registry.GetRecentDiagnostics(id, model);
    Assert(reports.Count == 6 && reports[0].Outcome == ModelOutcome.Rejected &&
        reports[1].Outcome == ModelOutcome.ResponseTooLarge && reports[2].Outcome == ModelOutcome.InvalidResponse &&
        reports[3] is { Outcome: ModelOutcome.TransportError, HttpStatusCode: null } &&
        reports[4] is { Outcome: ModelOutcome.Success, FinishReason: ModelFinishReason.Missing, PromptTokens: null,
            CompletionTokens: null, TotalTokens: null, ReasoningTokens: 0 } &&
        reports[5] is { Outcome: ModelOutcome.InvalidResponse, FinishReason: ModelFinishReason.Other } &&
        !JsonSerializer.Serialize(reports).Contains("private-marker"), "untrusted finish and usage values never copied");
    for (int i = 0; i < 64; i++) await registry.TestAsync(id, model);
    var latest = registry.GetRecentDiagnostics(id, model);
    Assert(fake.Calls == 70 && latest.Count == 64 && latest.All(d => d.Outcome == ModelOutcome.Success) &&
        latest[^1].ReasoningTokens == 12 && latest[^1].TotalTokens == null &&
        reports.Count == 6, "bounded history, optional flat count and independent snapshots");
    registry.SetToken(id, null);
    Assert(registry.GetRecentDiagnostics(id, model).Count == 0, "clearing credentials clears diagnostics");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => registry.TestAsync(id, model, cancelled.Token));
    Assert(fake.Calls == 70 && registry.GetRecentDiagnostics(id, model).Count == 0, "no phantom attempt on prior cancellation");
}

static async Task ModelReliability(string directory)
{
    const string secret = "fake-private-value-493";
    const string endpoint = "https://api.example.org/compatible/v1";
    static HttpResponseMessage Models() => Json("""{"data":[{"id":"available"}]}""");
    static HttpResponseMessage Busy(int seconds) => new(HttpStatusCode.TooManyRequests)
    {
        Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) }
    };
    ApiConnectionRegistry Registry(HttpMessageHandler handler) =>
        new(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), handler);
    var retry = new QueueHandler(new(HttpStatusCode.ServiceUnavailable), Models(), Busy(0), Models(),
        new(HttpStatusCode.BadGateway), new(HttpStatusCode.ServiceUnavailable));
    using (var registry = Registry(retry))
    {
        var id = registry.Register("test", endpoint, true, true).Id;
        registry.SetToken(id, secret);
        for (int i = 0; i < 2; ++i)
            Assert((await registry.ListModelsAsync(id)).Single() == "available", "safe GET recovery");
        var busy = await ThrowsAsync<InvalidOperationException>(() => registry.ListModelsAsync(id));
        Assert(busy.Message.Contains("503") && retry.Records.Count == 6 && retry.Records.All(c =>
            c.Method == "GET" && c.Uri == endpoint + "/models" && c.Bearer == secret && c.Body == ""),
            "one retry per GET to same target, with same credential");
    }

    var transport = new ScenarioHandler((index, _) => index == 1
        ? throw new HttpRequestException(HttpRequestError.ConnectionError, secret) : Models());
    using (var registry = Registry(transport))
    {
        var id = registry.Register("loopback", "http://127.0.0.1:1234").Id;
        Assert((await registry.ListModelsAsync(id)).Single() == "available" && transport.Calls == 2,
            "transient failure before GET headers");
    }

    // Once response content starts, no retry even for model discovery.
    var broken = Models();
    broken.Content.Headers.ContentLength = 512;
    foreach (var response in new[] { Busy(60), new HttpResponseMessage(HttpStatusCode.Unauthorized),
        new HttpResponseMessage(HttpStatusCode.Redirect), Json("malformed " + secret), broken, Json(new string('x', 524289)) })
    {
        var handler = new QueueHandler(response, Models());
        using var registry = Registry(handler);
        var id = registry.Register("test", endpoint, true).Id;
        var failure = await ThrowsAsync<InvalidOperationException>(() => registry.ListModelsAsync(id));
        Assert(handler.Records.Count == 1 && !failure.ToString().Contains(secret), "non-retryable discovery");
    }

    var cancelled = new QueueHandler(Busy(2), Models());
    using (var registry = Registry(cancelled))
    using (var cts = new CancellationTokenSource())
    {
        var id = registry.Register("test", endpoint, true).Id;
        var pending = registry.ListModelsAsync(id, cts.Token);
        cts.Cancel();
        var error = await ThrowsAsync<OperationCanceledException>(() => pending);
        Assert(error.CancellationToken == cts.Token && cancelled.Records.Count == 1, "cancel during retry delay");
    }

    foreach (var changeAddress in new[] { false, true })
    {
        var handler = new QueueHandler(Busy(0), Models());
        using var registry = Registry(handler);
        var id = registry.Register("test", endpoint, true).Id;
        registry.SetToken(id, secret);
        var pending = registry.ListModelsAsync(id);
        if (changeAddress) registry.Update(id, "other", "https://other.example.org/v1", true);
        else registry.SetToken(id, null);
        await ThrowsAsync<InvalidOperationException>(() => pending);
        Assert(handler.Records.Count == 1, "revalidate approved target and credential before retry");
    }

    foreach (int code in new[] { 408, 429, 500, 502, 503, 504 })
    {
        var handler = new QueueHandler(new HttpResponseMessage((HttpStatusCode)code)
            { Content = new StringContent(secret), ReasonPhrase = secret }, Completion("duplicate"));
        using var registry = Registry(handler);
        var id = registry.Register("test", endpoint, true).Id;
        registry.SetToken(id, secret);
        var error = await ThrowsAsync<Exception>(() => registry.TestAsync(id, "model"));
        Assert(handler.Records.Count == 1 && handler.Records[0].Method == "POST"
            && (error is TimeoutException) == (code is 408 or 504) && error.Message.Contains(code.ToString())
            && !error.ToString().Contains(secret), "test request never replayed, status " + code);
    }
    var failed = new ScenarioHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, secret));
    using (var registry = Registry(failed))
    {
        var id = registry.Register("test", endpoint, true).Id;
        var reference = ModelReference.Encode(id, "model");
        using var provider = new RegisteredRoomProvider(registry, new LegacyProvider(), true);
        var turn = new RoomTurnRequest("goal", new RoomMember(Guid.NewGuid(), "reviewer", reference, "review"),
            [], false, 1, RoomDecisionMode.UserApproval);
        var ex = await ThrowsAsync<InvalidOperationException>(() => provider.RespondAsync(turn, default));
        Assert(!ex.ToString().Contains(secret) && failed.Calls == 1, "lost inference not retried or routed elsewhere");
        var generate = new ImageGenerateAiSkill(registry, Path.Combine(directory, "empty-stage"));
        var imageArgs = new Dictionary<string,string> { ["connectionId"] = id.ToString(), ["modelId"] = "image",
            ["prompt"] = "test icon", ["size"] = "512x512" };
        var result = await generate.ExecuteAsync(new SkillRequest("image.generate.ai", imageArgs, true), default);
        Assert(!result.Success && result.OutputPath == null && failed.Calls == 2 && !result.Message.Contains(secret),
            "failed image POST not replayed");
    }
    Console.WriteLine("PASS: model GET retry limits, cancellation, endpoint/key revocation, redaction and single POST.");
}

static async Task RejectRevokedCompletion(string directory)
{
    // Release a successful response only after the request was accepted by the fake transport.
    // No sockets, external service, or real model are used.
    foreach (var mutation in new[] { "clear-token", "replace-token", "change-endpoint", "remove", "none" })
    {
        var fake = new GatedCompletionHandler();
        using var registry = new ApiConnectionRegistry(Path.Combine(directory, "late-" + mutation + ".json"), fake);
        var id = registry.Register("synthetic", "https://api.example.com/v1", true, true).Id;
        registry.SetToken(id, "synthetic-token");
        var pending = registry.TestAsync(id, "model");
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        switch (mutation)
        {
            case "clear-token": registry.SetToken(id, null); break;
            case "replace-token": registry.SetToken(id, "new-synthetic-token"); break;
            case "change-endpoint": registry.Update(id, "other", "https://other.example.org/v1", true, true); break;
            case "remove": Assert(registry.Remove(id), "registration removed"); break;
        }
        fake.Release.TrySetResult();
        if (mutation == "none")
            Assert((await pending).Contains("late synthetic response"), "unchanged connection accepts response");
        else
        {
            var failure = await ThrowsAsync<InvalidOperationException>(() => pending);
            Assert(!failure.ToString().Contains("late synthetic response") && !failure.ToString().Contains("synthetic-token"),
                "revoked late response is not exposed: " + mutation);
        }
        Assert(fake.Calls == 1, "revoked completion is never replayed: " + mutation);
    }
    Console.WriteLine("PASS: in-flight completion rejects revocation, replacement, destination edit and removal.");
}

static SkillRequest Request(string skill,string key,string value,bool approved=true) => new(skill,new Dictionary<string,string>{{key,value}},approved);
static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK){Content=new StringContent(content,Encoding.UTF8,"application/json")};
static HttpResponseMessage Completion(string answer) => Json(JsonSerializer.Serialize(new { choices=new[]{new{message=new{content=answer},finish_reason="stop"}}}));
static void Assert(bool ok,string description){if(!ok)throw new Exception("FAIL: "+description);}
static void Throws<T>(Action action) where T:Exception { try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
static async Task<T> ThrowsAsync<T>(Func<Task> action) where T:Exception {try{await action();}catch(T ex){return ex;}throw new Exception("Expected "+typeof(T).Name);}

sealed class LegacyProvider : IChatRoomProvider
{
    public string Name => "test legacy";
    public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct) => Task.FromResult("legacy");
}
sealed record RequestRecord(string Method,string Uri,string? Bearer,string Body,string? Session,string? Protocol);
sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses=new(responses);
    public List<RequestRecord> Records {get;}=new();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var body=request.Content is null?"":await request.Content.ReadAsStringAsync(ct);
        Records.Add(new(request.Method.Method,request.RequestUri!.AbsoluteUri,request.Headers.Authorization?.Parameter,body,
            request.Headers.TryGetValues("Mcp-Session-Id",out var sid)?sid.Single():null,
            request.Headers.TryGetValues("MCP-Protocol-Version",out var version)?version.Single():null));
        return _responses.Dequeue();
    }
}
sealed class DelayHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    { await Task.Delay(TimeSpan.FromSeconds(10),ct); throw new Exception("Unexpected delayed success"); }
}

sealed class ScenarioHandler(Func<int,HttpRequestMessage,HttpResponseMessage> reply) : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(reply(++Calls, request));
    }
}

sealed class GatedCompletionHandler : HttpMessageHandler
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Calls { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"late synthetic response"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json")
        };
    }
}
