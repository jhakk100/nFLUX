using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;

internal static class MlxManagedTests
{
    internal static async Task RunAsync()
    {
        var root = Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && (root.StartsWith("/var/") || root.StartsWith("/tmp/"))) root = "/private" + root;
        var dir = Directory.CreateDirectory(Path.Combine(root, "nflux mlx synthetic " + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var python = Path.Combine(dir,"python3.13");
            File.WriteAllBytes(python, [0xcf,0xfa,0xed,0xfe,0x0c,0,0,1,0,0,0,0]); // inert ARM64 magic
            var model = Directory.CreateDirectory(Path.Combine(dir,"local model & path")).FullName;
            File.WriteAllText(Path.Combine(model,"config.json"), """{"model_type":"gemma4","max_position_embeddings":131072}""");
            File.WriteAllText(Path.Combine(model,"tokenizer_config.json"), """{"chat_template":"fixture"}""");
            File.WriteAllText(Path.Combine(model,"tokenizer.json"), "{}");
            byte[] header = Encoding.UTF8.GetBytes("""{"x":{"dtype":"F32","shape":[1],"data_offsets":[0,4]}}""");
            using (var w = File.Create(Path.Combine(model,"model.safetensors")))
            {
                byte[] sizeHeader = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(sizeHeader,(ulong)header.Length);
                w.Write(sizeHeader); w.Write(header); w.Write(new byte[4]);
            }
            var conf = new ManagedEngineConfig(ManagedEngineKind.MlxLm,python,model);
            Reject<PlatformNotSupportedException>(() => EngineAdapter.Create(conf,false,true,false));
            var adapter = (MlxLmAdapter)EngineAdapter.Create(conf,false,true,true);
            var start = adapter.Server(0);
            Check(start.ArgumentList.SequenceEqual(new[] {"-I","-u","-c",MlxWorkerScript.Source,model,"4096","1280",adapter.ModelId}) &&
                start.FileName == python && !start.UseShellExecute && start.RedirectStandardInput && start.Environment["HF_HUB_OFFLINE"]=="1" &&
                start.Environment["TRANSFORMERS_OFFLINE"]=="1" && !start.Environment.ContainsKey("PYTHONPATH") &&
                !start.Environment.ContainsKey("HF_TOKEN"), "fixed trusted local Python argv and offline environment");
            Reject<ArgumentException>(() => adapter.Server(1234));
            Reject<ArgumentException>(() => EngineAdapter.Create(conf with { Model = "org/model" },false,true,true));
            Reject<ArgumentException>(() => EngineAdapter.Create(conf with { ReasoningEffort = "high" },false,true,true));
            File.WriteAllText(Path.Combine(model,"unsafe.py"), "never execute");
            Reject<ArgumentException>(() => EngineAdapter.Create(conf,false,true,true));
            File.Delete(Path.Combine(model,"unsafe.py"));
            File.WriteAllText(Path.Combine(model,"config.json"), """{"model_type":"gemma4","auto_map":{"AutoModel":"custom.Model"}}""");
            Reject<ArgumentException>(() => EngineAdapter.Create(conf,false,true,true));
            File.WriteAllText(Path.Combine(model,"config.json"), """{"model_type":"gemma4"}""");
            File.WriteAllText(Path.Combine(model,"model.safetensors.index.json"), """{"weight_map":{"x":"../outside.safetensors"}}""");
            Reject<ArgumentException>(() => EngineAdapter.Create(conf,false,true,true));
            File.Delete(Path.Combine(model,"model.safetensors.index.json"));

            var runtime = new Runtime();
            await using var engine = new ManagedLocalEngine(runtime,TimeSpan.FromSeconds(3),TimeSpan.FromMilliseconds(5));
            var commands = new ManagedEngineCommands(engine);
            Check(commands.List().Any(d => d.Kind==ManagedEngineKind.MlxLm && d.PlatformSupported), "explicit Apple Silicon capability");
            await RejectAsync<UnauthorizedAccessException>(() => commands.StartAsync(conf,false));
            Check(runtime.Starts==0,"no implicit start");
            var info = await commands.StartAsync(conf,true);
            Check(info.Port==0 && info.SupportsRequestSeed && info.ModelId.StartsWith("nflux-mlx-") && !info.ToString().Contains(model) && runtime.Starts==1 &&
                  engine.Current==info && runtime.Child!.Calls==0, "owned pipe readiness no HTTP socket, path or inference");
            Check(await commands.StartAsync(conf,true)==info && runtime.Starts==1,"reuse one load");
            var turn = new RoomTurnRequest("goal A",new RoomMember(Guid.NewGuid(),"worker",info.RoomModel,"review"),[],false,1,RoomDecisionMode.UserApproval);
            Check(await commands.RunAsync(turn,true)=="OK" && runtime.Child!.Calls==1,"OpenAI compatible in-process turn");
            Check(commands.LatestCompletion() is { Operation:ModelOperation.Participant, Outcome:ModelOutcome.Success,
                FinishReason:ModelFinishReason.Stop, RequestedMaxTokens:768, PromptTokens:32, CompletionTokens:2,
                TotalTokens:34, ReasoningTokens:null }, "validated MLX counts reach ordinary completion diagnostics");
            UsageReplyTests(adapter.ModelId);
            Check(runtime.Child!.Seeds.SequenceEqual(new int?[]{null}), "default worker request has no seed");
            foreach (var seed in new[]{123,456,123})
                Check(await engine.RespondAsync(turn with { SamplingSeed=seed }, default)=="OK","seeded worker request");
            Check(runtime.Child.Seeds.SequenceEqual(new int?[]{null,123,456,123}),"distinct and replay seed exact on owned pipe");
            await RejectAsync<ArgumentOutOfRangeException>(()=>engine.RespondSeededAsync(turn,-1,default));
            Check(runtime.Child.Calls==4,"negative seed blocked");
            // Exercise strict transport (not just the worker) against synthetic owned child.
            using(var pipeChild=new Child(adapter.ModelId,false,false))
            {
                await pipeChild.PrepareAsync(adapter.ModelId,default);
                using var http=new HttpClient(new MlxPipeTransport(pipeChild,adapter));
                foreach(var seedJson in new[]{"-1","null","true","1.2","2147483648","\"1\"","1,\"seed\":2"})
                {
                    var body=$$"""{"model":"{{adapter.ModelId}}","messages":[{"role":"user","content":"fixture"}],"max_tokens":2,"temperature":0.2,"stream":false,"seed":{{seedJson}}}""";
                    using var response=await http.PostAsync(MlxPipeTransport.BaseAddress+"/chat/completions",new StringContent(body,Encoding.UTF8,"application/json"));
                    Check(response.StatusCode==HttpStatusCode.BadRequest && pipeChild.Calls==0,"invalid seed rejected before pipe");
                }
            }
            Console.WriteLine("PASS: MLX bounded seeded transport, default omission and exact replay seed");
            await RejectAsync<InvalidOperationException>(() => commands.RunAsync(turn with {Speaker=turn.Speaker with {Model="managed:wrong"}},true));
            runtime.Child!.Length = true;
            var length = await RejectAsync<ModelOutputException>(() => commands.RunAsync(turn,true));
            Check(length.Reason==ModelOutputFailure.TokenLimit && commands.MlxDiagnostic()==null,"typed length failure is not worker failure");
            Check(commands.LatestCompletion() is { Outcome:ModelOutcome.TokenLimit, FinishReason:ModelFinishReason.Length,
                RequestedMaxTokens:768, PromptTokens:32, CompletionTokens:2, TotalTokens:34, ReasoningTokens:null } &&
                runtime.Child!.Calls==5, "length keeps usage, remains failure and never retries");
            runtime.Child.Length=false;
            runtime.Child.BadContext=true;
            await RejectAsync<InvalidOperationException>(() => commands.RunAsync(turn,true));
            Check(engine.Current==null && runtime.Child.Killed &&
                commands.MlxDiagnostic() is { Phase:MlxWorkerPhase.Turn, Outcome:MlxWorkerOutcome.FrameRejected },
                "invalid worker token count poisons and kills; diagnostic survives sanitization");
            await engine.StopAsync();
            Check(commands.MlxDiagnostic()?.Outcome==MlxWorkerOutcome.FrameRejected,"cleanup retains original diagnostic");
            var next = await commands.StartAsync(conf,true);
            Check(next.ModelId!=info.ModelId && next.RoomModel!=info.RoomModel && commands.MlxDiagnostic()==null,"new alias/session clears old diagnostic");
            runtime.Child!.Block=true;
            using var cancelled = new CancellationTokenSource();
            var pending=commands.RunAsync(turn with {Speaker=turn.Speaker with {Model=next.RoomModel}},true,cancelled.Token);
            await runtime.Child.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancelled.Cancel();
            await RejectAsync<OperationCanceledException>(() => pending);
            Check(runtime.Child.Killed && engine.Current==null &&
                commands.MlxDiagnostic() is { Phase:MlxWorkerPhase.Turn, Outcome:MlxWorkerOutcome.Cancelled },
                "cancellation invalidates child, no replay");
            await engine.StopAsync();
            var stopped = await commands.StartAsync(conf,true);
            await commands.StopAsync(stopped.RoomModel);
            Check(commands.MlxDiagnostic() is { Phase:MlxWorkerPhase.Stop, Outcome:MlxWorkerOutcome.Stopped },
                "ordinary stop confirmed only after release");
            var wrong = new Runtime { WrongReady=true };
            await using var wrongEngine = new ManagedLocalEngine(wrong,TimeSpan.FromSeconds(2),TimeSpan.FromMilliseconds(5));
            await RejectAsync<InvalidOperationException>(() => wrongEngine.StartAsync(conf));
            Check(wrong.Child!.Killed && wrongEngine.Current==null &&
                wrongEngine.LastMlxDiagnostic is { Phase:MlxWorkerPhase.Ready, Outcome:MlxWorkerOutcome.ReadyFailed },
                "foreign readiness denied with bounded ready failure");

            var slow = new Runtime { BlockReady=true };
            await using var slowEngine = new ManagedLocalEngine(slow,TimeSpan.FromMilliseconds(200),TimeSpan.FromMilliseconds(5));
            await RejectAsync<TimeoutException>(() => slowEngine.StartAsync(conf));
            Check(slow.Child!.Killed && slowEngine.LastMlxDiagnostic is { Phase:MlxWorkerPhase.Ready, Outcome:MlxWorkerOutcome.Timeout },
                "startup deadline preserved as timeout, not autonomous crash");

            var extra = new Runtime();
            await using var extraEngine = new ManagedLocalEngine(extra,TimeSpan.FromSeconds(2),TimeSpan.FromMilliseconds(5));
            var extraInfo=await extraEngine.StartAsync(conf);
            extra.Child!.TimeoutTurn=true;
            await RejectAsync<TimeoutException>(()=>extraEngine.RespondAsync(
                turn with {Speaker=turn.Speaker with {Model=extraInfo.RoomModel}},default));
            Check(extraEngine.LastMlxDiagnostic is {Phase:MlxWorkerPhase.Turn,Outcome:MlxWorkerOutcome.Timeout},
                "turn timeout preserved after transport sanitization");
            await extraEngine.StopAsync();

            await extraEngine.StartAsync(conf);
            extra.Child!.FailStopWait=true;
            await RejectAsync<InvalidOperationException>(()=>extraEngine.StopAsync());
            Check(extraEngine.LastMlxDiagnostic is {Phase:MlxWorkerPhase.Stop,Outcome:MlxWorkerOutcome.StopUnconfirmed},
                "unconfirmed stop retains current handle");
            extra.Child.FailStopWait=false;
            await extraEngine.StopAsync();
            Check(extraEngine.LastMlxDiagnostic is {Phase:MlxWorkerPhase.Stop,Outcome:MlxWorkerOutcome.Stopped},
                "successful cleanup retry updates unconfirmed stop without a replacement process");

            using var framed = new MemoryStream();
            await MlxPipeProcess.WriteFrameAsync(framed, [1,2,3], default);
            framed.Position=0;
            Check((await MlxPipeProcess.ReadFrameAsync(framed,default)).SequenceEqual(new byte[]{1,2,3}),"bounded frame round trip");
            using var oversized = new MemoryStream([0,4,0,1]);
            await RejectAsync<InvalidDataException>(() => MlxPipeProcess.ReadFrameAsync(oversized,default));
            using var shortFrame = new MemoryStream([0,0,0,3,1]);
            await RejectAsync<EndOfStreamException>(() => MlxPipeProcess.ReadFrameAsync(shortFrame,default));

            await NativeDiagnosticsAsync();
            Console.WriteLine("PASS: MLX managed stdio fake startup, approval, fixed offline argv, local-only config, lease, no socket, typed output, identity, bounds, cancellation.");
        }
        finally { Directory.Delete(dir,true); }
    }
    private static void UsageReplyTests(string alias)
    {
        const string id = "12345678901234567890123456789012";
        const string answer = "  간단한 답변 \"test\" \n 그대로  ";
        byte[] Frame(object prompt, object generated, string reason = "stop", string content = answer) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "reply", id, alias, status = 200,
                result = new { choices = new[] { new { finish_reason = reason, message = new { content } } } },
                prompt_tokens = prompt, generated_tokens = generated
            });
        using (var http = MlxPipeTransport.ParseReply(Frame(32,2),id,alias,768,4096))
        using (var doc = JsonDocument.Parse(http.Content.ReadAsStringAsync().GetAwaiter().GetResult()))
        {
            var root = doc.RootElement;
            Check(root.EnumerateObject().Count()==2 &&
                root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()==answer &&
                root.GetProperty("choices")[0].GetProperty("finish_reason").GetString()=="stop",
                "exact public content and finish preserved");
            var usage = root.GetProperty("usage");
            Check(usage.EnumerateObject().Count()==3 &&
                usage.GetProperty("prompt_tokens").GetInt32()==32 &&
                usage.GetProperty("completion_tokens").GetInt32()==2 &&
                usage.GetProperty("total_tokens").GetInt32()==34 &&
                !usage.TryGetProperty("reasoning_tokens",out _), "only three validated token counts published");
        }
        using (var http = MlxPipeTransport.ParseReply(Frame(3328,768,"length",""),id,alias,768,4096))
        using (var doc = JsonDocument.Parse(http.Content.ReadAsStringAsync().GetAwaiter().GetResult()))
        {
            Check(doc.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32()==4096,
                "length usage within exact context bound");
            Reject<ModelOutputException>(()=>ModelHttp.FinalText(doc,768,default));
        }
        foreach (var counts in new (object Prompt,object Generated)[] {
            (-1,2),(0,2),(32,-1),(32,0),(3329,1),(32,769),(int.MaxValue,1),(32,int.MaxValue),
            ("32",2),(32,"2"),(32.5,2),(32,2.5),(long.MaxValue,2) })
            Reject<InvalidDataException>(()=>MlxPipeTransport.ParseReply(Frame(counts.Prompt,counts.Generated),id,alias,768,4096));
        var goodFrame=Encoding.UTF8.GetString(Frame(32,2));
        foreach (var malformed in new[] {
            goodFrame.Replace("\"prompt_tokens\":32,", ""),
            goodFrame.Replace("\"prompt_tokens\":32", "\"prompt_tokens\":32,\"prompt_tokens\":1"),
            goodFrame.Replace("\"result\":{", "\"result\":{\"usage\":{\"prompt_tokens\":1},") })
            Reject<InvalidDataException>(()=>MlxPipeTransport.ParseReply(Encoding.UTF8.GetBytes(malformed),id,alias,768,4096));
        // Even the theoretical int boundary cannot overflow a diagnostic total.
        using (var http=MlxPipeTransport.ParseReply(Frame(int.MaxValue-1,1),id,alias,1,int.MaxValue))
        using (var doc=JsonDocument.Parse(http.Content.ReadAsStringAsync().GetAwaiter().GetResult()))
            Check(doc.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32()==int.MaxValue,
                "safe bounded total at integer edge");
        var missing = JsonSerializer.SerializeToUtf8Bytes(new { kind="reply",id,alias,status=400 });
        using(var denied=MlxPipeTransport.ParseReply(missing,id,alias,768,4096))
            Check(denied.StatusCode==HttpStatusCode.BadRequest &&
                !denied.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("usage"),
                "rejection does not fabricate usage");
        Console.WriteLine("PASS: MLX usage bridge exact content, length, positive bounded counts and malformed rejection");
    }

    // Real process handles and pipes with inert stdlib Python only, on the isolated
    // Linux fixture environment. Never import MLX, open a model, or probe user processes.
    private static async Task NativeDiagnosticsAsync()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3")) return;
        string alias = "nflux-mlx-" + new string('a',32);
        var ready = "import os,sys,json,struct,time\n" +
            "b=json.dumps(dict(kind='ready',alias=sys.argv[1],context=4096)).encode()\n" +
            "os.write(1,struct.pack('>I',len(b))+b)\n";
        MlxPipeProcess Start(string script)
        {
            var start = new ProcessStartInfo("/usr/bin/python3")
            { UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
            foreach(var arg in new[]{"-I","-B","-S","-u","-c",script,alias}) start.ArgumentList.Add(arg);
            return new MlxPipeProcess(start);
        }
        async Task Run(string script,Func<MlxPipeProcess,CancellationToken,Task> test)
        {
            using var pipe = Start(script);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await test(pipe,timeout.Token); }
            finally
            {
                pipe.Kill();
                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await pipe.WaitAsync(finish.Token);
            }
        }
        await Run("import sys; sys.exit(71)",async (pipe,ct)=>{
            Check(await pipe.WaitAsync(ct)==71,"fixture exited");
            await RejectAsync<InvalidOperationException>(()=>pipe.PrepareAsync(alias,ct));
            Check(pipe.Diagnostic() is {Phase:MlxWorkerPhase.Ready,Outcome:MlxWorkerOutcome.UnexpectedExit,
                ExitCode:71,ExitObservedAfterTerminationRequest:false},"natural pre-readiness exit code retained before kill");
        });
        // The child waits for a successful synthetic exchange after readiness before
        // exiting, so the test cannot race startup on a heavily loaded CI host.
        await Run(ready+"sys.stdin.buffer.read(5)\nos.write(1,struct.pack('>I',1)+b'X')\nsys.exit(72)",async (pipe,ct)=>{
            await pipe.PrepareAsync(alias,ct);
            Check((await pipe.ExchangeAsync([1],ct)).SequenceEqual(new byte[]{88}),"fixture exchange completed");
            Check(await pipe.WaitAsync(ct)==72,"fixture exited after readiness");
            Check(pipe.Diagnostic() is {Phase:MlxWorkerPhase.Idle,Outcome:MlxWorkerOutcome.UnexpectedExit,
                ExitCode:72,ExitObservedAfterTerminationRequest:false},"natural idle exit code");
        });
        await Run(ready+"sys.stdin.buffer.read(4)\nos.write(1,b'BAD!')\ntime.sleep(30)",async (pipe,ct)=>{
            await pipe.PrepareAsync(alias,ct);
            await RejectAsync<InvalidDataException>(()=>pipe.ExchangeAsync([1,2,3],ct));
            var code=await pipe.WaitAsync(ct);
            Check(pipe.Diagnostic() is {Phase:MlxWorkerPhase.Turn,Outcome:MlxWorkerOutcome.FrameRejected,
                ExitObservedAfterTerminationRequest:true} report && report.ExitCode==code,
                "native fd1 frame corruption retained distinctly, only post-request exit code");
        });
        await Run(ready+"sys.stdin.buffer.read(4)\ntime.sleep(30)",async (pipe,ct)=>{
            await pipe.PrepareAsync(alias,ct);
            using var cancel=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending=pipe.ExchangeAsync([1],cancel.Token);
            cancel.Cancel();
            try { await pending; throw new Exception("canceled fixture returned"); }
            catch (Exception ex) when (cancel.IsCancellationRequested && ex is OperationCanceledException or IOException) { }
            var code=await pipe.WaitAsync(ct);
            Check(pipe.Diagnostic() is {Phase:MlxWorkerPhase.Turn,Outcome:MlxWorkerOutcome.Cancelled,
                ExitObservedAfterTerminationRequest:true} report && report.ExitCode==code,
                "cancel is not a natural crash; verified post-request code");
        });
        Console.WriteLine("PASS: owned MLX fixture process natural exit, ready/idle phase, native fd1 frame failure and cancellation");
    }

    private static void Check(bool ok,string label) { if (!ok) throw new Exception(label); }
    private static void Reject<T>(Action action) where T:Exception
    { try { action(); } catch(T) { return; } throw new Exception("expected "+typeof(T).Name); }
    private static async Task<T> RejectAsync<T>(Func<Task> action) where T:Exception
    { try { await action(); } catch(T e) { return e; } throw new Exception("expected "+typeof(T).Name); }

    private sealed class Runtime:IEngineRuntime
    {
        public bool Windows=>false;
        public bool Mac=>true;
        public bool MacArm64=>true;
        public int Starts;
        public bool WrongReady,BlockReady;
        public Child? Child;
        public int ChoosePort()=>throw new Exception("MLX must not choose port");
        public IEngineProcess Start(ProcessStartInfo s,bool captureCatalog)=>throw new Exception("wrong process path");
        public HttpMessageHandler Transport()=>throw new Exception("MLX must not use network");
        public IMlxEngineProcess StartMlx(ProcessStartInfo start)
        {
            Starts++;
            return Child=new Child(start.ArgumentList.Last(),WrongReady,BlockReady);
        }
    }
    private sealed class Child(string alias,bool wrong,bool blockReady):IMlxEngineProcess
    {
        public int Calls;
        public List<int?> Seeds { get; } = [];
        public bool Killed,Length,BadContext,Block,TimeoutTurn,FailStopWait;
        public bool Ready {get;private set;}
        public bool HasExited=>Killed;
        public TaskCompletionSource Entered {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool OwnsListener(int p)=>throw new Exception("not a socket");
        public Task<byte[]> ReadCatalogAsync(CancellationToken ct)=>throw new NotSupportedException();
        public async Task PrepareAsync(string expected,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if(blockReady) await Task.Delay(Timeout.Infinite,ct);
            if(wrong || expected!=alias) throw new InvalidDataException();
            Ready=true;
        }
        public async Task<byte[]> ExchangeAsync(byte[] request,CancellationToken ct)
        {
            Check(Ready&&!Killed,"live synthetic pipe"); Calls++;
            using var doc=JsonDocument.Parse(request);
            var r=doc.RootElement; var input=r.GetProperty("request");
            Seeds.Add(input.TryGetProperty("seed",out var seed) ? seed.GetInt32() : null);
            Check(input.GetProperty("model").GetString()==alias &&
                input.GetProperty("max_tokens").GetInt32()<=1280 &&
                input.GetProperty("stream").ValueKind==JsonValueKind.False,"bounded explicit model");
            if(Block) { Entered.TrySetResult(); await Task.Delay(Timeout.Infinite,ct); }
            if(TimeoutTurn) throw new TimeoutException();
            return JsonSerializer.SerializeToUtf8Bytes(new {
                kind="reply",id=r.GetProperty("id").GetString(),alias,status=200,
                result=new {choices=new[]{new {finish_reason=Length?"length":"stop", message=new {content=Length?"":"OK"}}}},
                prompt_tokens=BadContext?5000:32,generated_tokens=2
            });
        }
        private MlxWorkerDiagnostic? _diagnostic;
        public MlxWorkerDiagnostic? Diagnostic()=>_diagnostic;
        public void InvalidateProtocol(){ _diagnostic=new(MlxWorkerPhase.Turn,MlxWorkerOutcome.FrameRejected); Kill(); }
        public void Invalidate()=>Kill();
        public void Kill(){ Killed=true; Ready=false; }
        public Task<int> WaitAsync(CancellationToken ct){
            ct.ThrowIfCancellationRequested();
            if(FailStopWait) throw new TimeoutException();
            return Task.FromResult(0);
        }
        public void Dispose() {}
    }
}
