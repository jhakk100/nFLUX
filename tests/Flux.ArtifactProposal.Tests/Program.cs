using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flux.Core.Rooms;
using Flux.Core.Sandbox;

static void Check(bool value,string name)
{
    if (!value) throw new Exception("Failed: " + name);
    Console.WriteLine("PASS: " + name);
}
static void Reject(Action action, string name)
{
    try { action(); }
    catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException) { Console.WriteLine("PASS: " + name); return; }
    throw new Exception("Unexpected acceptance: " + name);
}
static RoomMessage Source(string body,int revision=1,RoomMessageKind kind=RoomMessageKind.Member) =>
    new(Guid.NewGuid(),revision,"Model",kind,body,DateTimeOffset.UtcNow,Guid.NewGuid());
static string Block(object data) => "```nflux-artifact\n"+JsonSerializer.Serialize(data)+"\n```";
static RoomMessage Proposal(params (string name,string text)[] files) =>
    Source(Block(new {description="Small proposal",files=files.Select(x=>new {relativePath=x.name,text=x.text})}));
static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
static bool Rejected(RoomMessage m,int rev=1) => ArtifactProposalParser.Parse(m,rev).Status==ArtifactProposalStatus.Rejected;
string image = "sha256:"+new string('a',64);
const string py = "/usr/local/bin/python3";
var source = Proposal(("docs/notes.md","Hello 한글\n"),("src/main.py","raise RuntimeError('never run me')\n"),("config.json","{\"ok\":true}"));
var parsed = ArtifactProposalParser.Parse(source,1);
Check(parsed.Status==ArtifactProposalStatus.Ready && parsed.Proposal!.Files.Length==3 &&
    parsed.Proposal.SourceSha256==Sha(Encoding.UTF8.GetBytes(source.Content)) &&
    parsed.Proposal.Files[0].Sha256==Sha(Encoding.UTF8.GetBytes("Hello 한글\n")), "current public proposal exact UTF-8 hashes");
Check(ArtifactProposalParser.Parse(Source("No proposal"),1).Status==ArtifactProposalStatus.None, "ordinary model response is not a proposal");
Check(Rejected(source,2)&&Rejected(source with {Kind=RoomMessageKind.User})&&Rejected(source with {Kind=RoomMessageKind.System})&&
    Rejected(source with {MemberId=null}), "stale, user/system and no-member proposals rejected");
Check(Rejected(Source(Block(new {description="x",files=new[]{new {relativePath="a.txt",text="x"}},approved=true})))&&
    Rejected(Source(Block(new {description="x",files=new[]{new {relativePath="a.txt",text="x",command="run"}}})))&&
    Rejected(Source("```nflux-artifact\n{\"description\":\"a\",\"description\":\"b\",\"files\":[{\"relativePath\":\"a.txt\",\"text\":\"x\"}]}\n```")),
    "unknown, approval, command and duplicate JSON fields rejected");
Check(Rejected(source with {Content=source.Content+"\n"+source.Content}) &&
    Rejected(source with {Content=source.Content.Replace("```nflux-artifact"," ```nflux-artifact")}) &&
    Rejected(source with {Content=source.Content+"x".PadLeft(6100,'x')}), "multiple/indented fences and source bound");
foreach (string bad in new[]{"../x.txt","/tmp/x.py","C:/x.txt","folder/x.txt:ads","a\\b.txt","folder/.hidden.txt","CON.txt","foo.exe","folder./a.txt","a//b.txt","x\u200b.txt","cafe\u0301.txt"})
    Check(Rejected(Proposal((bad,"x"))),"reject unsafe path "+bad);
Check(Rejected(Proposal(("A/x.txt","x"),("a/y.txt","y"))) &&
    Rejected(Proposal(("a.py","x"),("a.py/x.txt","y"))) &&
    Rejected(Proposal(("same.txt","a"),("SAME.txt","b"))) &&
    Rejected(Proposal(("a.txt","a"),("b.txt","b"),("c.txt","c"),("d.txt","d"))) &&
    Rejected(Proposal(("a.txt","bad\0text"))), "case collision, file-directory collision, file count, control text");
var preview = ArtifactSandboxPreparation.Preview(source,1,["docs/notes.md","src/main.py"],SandboxRuntimeKind.Docker,image,py);
Check(preview.Files.Length==2 && preview.Generation.Arguments.SequenceEqual(["-I","-B","-S","-c",ArtifactSandboxPreparation.GeneratorScript]) &&
    preview.Validation.Arguments[4]==ArtifactSandboxPreparation.ValidatorScript &&
    preview.Validation.Arguments[5].Contains("src/main.py") && !preview.Validation.Arguments[5].Contains("config.json"),
    "only selected files bound to immutable image and fixed trusted scripts");
Check(ArtifactSandboxPreparation.ValidatorScript.Contains("ast.parse(text") && ArtifactSandboxPreparation.ValidatorScript.Contains("json.loads(text")
    && !ArtifactSandboxPreparation.ValidatorScript.Contains("exec(") && !ArtifactSandboxPreparation.ValidatorScript.Contains("eval("),
    "validator parses syntax without invoking generated code");
Reject(()=>ArtifactSandboxPreparation.Preview(source,1,["missing.txt"],SandboxRuntimeKind.Docker,image,py),"unknown selection rejected");
Reject(()=>ArtifactSandboxPreparation.Preview(source,1,["src/main.py","src/main.py"],SandboxRuntimeKind.Docker,image,py),"duplicate selection rejected");
Reject(()=>ArtifactSandboxPreparation.Preview(source,1,["src/main.py"],SandboxRuntimeKind.Docker,"python:latest",py),"mutable image tag rejected");
Reject(()=>ArtifactSandboxPreparation.Preview(source,1,["src/main.py"],SandboxRuntimeKind.Docker,image,"/bin/sh"),"non-Python or shell executable rejected");
var root = Path.Combine(Path.GetTempPath(),"nflux-artifact-test-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    string privateRoot=Path.Combine(root,"private");
    Reject(()=>ArtifactSandboxPreparation.Prepare(source,1,new(preview,false),privateRoot),"unapproved proposal not staged");
    Reject(()=>ArtifactSandboxPreparation.Prepare(source,2,new(preview,true),privateRoot),"stale revision not staged");
    Reject(()=>ArtifactSandboxPreparation.Prepare(source with {Content=source.Content+"\nupdated"},1,new(preview,true),privateRoot),"changed source hash not staged");
    Reject(()=>ArtifactSandboxPreparation.Prepare(source with {MemberId=Guid.NewGuid()},1,new(preview,true),privateRoot),"changed source member not staged");
    Reject(()=>ArtifactSandboxPreparation.Prepare(source,1,new(preview with {Validation=preview.Validation with {Arguments=["-c","print('bad')"]}},true),privateRoot),
        "tampered validator not staged");
    Check(!Directory.Exists(privateRoot),"rejected previews never write a manifest");
    using (var plan=ArtifactSandboxPreparation.Prepare(source,1,new(preview,true),privateRoot))
    {
        Check(File.Exists(plan.Input.SourcePath)&&Sha(File.ReadAllBytes(plan.Input.SourcePath))==plan.ExpectedInputSha256&&
            plan.ExpectedOutput.SequenceEqual(preview.Files),"approval stages exact private manifest hash");
        var inputText=File.ReadAllText(plan.Input.SourcePath);
        Check(inputText.Contains("raise RuntimeError")&&!inputText.Contains("config.json"),"manifest carries literal text only for selected files");
        var runner=new FakeRunner();
        var workflow=new SandboxWorkflow(Path.Combine(root,"sandbox"),runner);
        var job=workflow.CreateJob(plan.Generation,plan.Validation,[plan.Input]);
        plan.VerifyCopiedInput(job.Snapshot()); Check(runner.Calls==0,"copied approved manifest verified without execution");
        var run=workflow.PreviewRun(job,SandboxStage.Generation);
        try { await workflow.GenerateAsync(job,new(job.Id,SandboxStage.Generation,"wrong",true)); throw new Exception("bad consent"); }
        catch(InvalidOperationException) { Check(runner.Calls==0,"generation requires separate exact run consent"); }
        var result=await workflow.GenerateAsync(job,new(job.Id,SandboxStage.Generation,run.Fingerprint,true));
        plan.VerifyCandidate(result); Check(result.State==SandboxJobState.Generated&&runner.Calls==1,"fake generation exact approved output verified");
        var val=workflow.PreviewRun(job,SandboxStage.Validation);
        result=await workflow.ValidateAsync(job,new(job.Id,SandboxStage.Validation,val.Fingerprint,true));
        plan.VerifyCandidate(result); Check(result.State==SandboxJobState.Validated&&runner.Calls==2,"separate fake validation exact candidate verified");
        var project=Directory.CreateDirectory(Path.Combine(root,"project")).FullName;
        var promotion=workflow.PreviewPromotion(job,project,["src/main.py"]);
        try { await workflow.PromoteAsync(job,new(promotion,false)); throw new Exception("bad promotion"); }
        catch(InvalidOperationException) { Check(!Directory.EnumerateFileSystemEntries(project).Any(),"no project write without separate promotion consent"); }

        var tamperedRunner=new FakeRunner{Tamper=true};
        var tamperedWorkflow=new SandboxWorkflow(Path.Combine(root,"bad-sandbox"),tamperedRunner);
        var tamperedJob=tamperedWorkflow.CreateJob(plan.Generation,plan.Validation,[plan.Input]);
        var badRun=tamperedWorkflow.PreviewRun(tamperedJob,SandboxStage.Generation);
        var badResult=await tamperedWorkflow.GenerateAsync(tamperedJob,new(tamperedJob.Id,SandboxStage.Generation,badRun.Fingerprint,true));
        Reject(()=>plan.VerifyCandidate(badResult),"host manifest check rejects altered generated text");
        var badValidate=tamperedWorkflow.PreviewRun(tamperedJob,SandboxStage.Validation);
        var badState=await tamperedWorkflow.ValidateAsync(tamperedJob,new(tamperedJob.Id,SandboxStage.Validation,badValidate.Fingerprint,true));
        Check(badState.State==SandboxJobState.Failed,"validation contract rejects changed hash");
    }
    Check(!Directory.EnumerateFileSystemEntries(privateRoot).Any(),"dispose cleans only its private staged manifest");
}
finally { Directory.Delete(root,true); }
Console.WriteLine("Artifact proposal tests passed; no real container or generated program executed.");

sealed class FakeRunner : ISandboxContainerRunner
{
    public int Calls {get;private set;}
    public bool Tamper {get;init;}
    public Task<SandboxContainerResult> RunAsync(SandboxContainerRequest req,CancellationToken ct)
    {
        Calls++;
        if(req.Spec.Executable!="/usr/local/bin/python3"||req.Spec.Arguments[0]!="-I"||
            req.Spec.Arguments[1]!="-B"||req.Spec.Arguments[2]!="-S"||req.Spec.Arguments[3]!="-c")
            throw new Exception("Unexpected executable or arguments");
        if(req.Stage==SandboxStage.Generation)
        {
            if(req.Spec.Arguments[4]!=ArtifactSandboxPreparation.GeneratorScript)throw new Exception("Unexpected generator");
            using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(req.InputDirectory,"artifact-manifest.json")));
            foreach(var row in doc.RootElement.GetProperty("files").EnumerateArray())
            {
                string rel=row.GetProperty("relativePath").GetString()!;
                string dest=Path.Combine(req.OutputDirectory,rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                string content=row.GetProperty("text").GetString()!;
                File.WriteAllText(dest,Tamper?content+"altered":content,new UTF8Encoding(false));
            }
            return Task.FromResult(new SandboxContainerResult(0,true,"fake creation"));
        }
        if(req.Spec.Arguments[4]!=ArtifactSandboxPreparation.ValidatorScript)throw new Exception("Unexpected validator");
        using var expected=JsonDocument.Parse(req.Spec.Arguments[5]);
        var names=Directory.EnumerateFiles(req.InputDirectory,"*",SearchOption.AllDirectories).Select(p=>Path.GetRelativePath(req.InputDirectory,p).Replace('\\','/')).Order().ToArray();
        var rows=expected.RootElement.EnumerateArray().ToArray();
        bool same=names.SequenceEqual(rows.Select(r=>r.GetProperty("relativePath").GetString()!).Order());
        foreach(var row in rows)
        {
            var bytes=File.ReadAllBytes(Path.Combine(req.InputDirectory,row.GetProperty("relativePath").GetString()!));
            same &= bytes.LongLength==row.GetProperty("size").GetInt64() &&
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()==row.GetProperty("sha256").GetString();
        }
        return Task.FromResult(new SandboxContainerResult(same?0:1,true,"fake exact hash check"));
    }
}
