using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flux.Core.Models;

const string repo = "fixture/mlx-test";
string revision = new('a', 40);
var root = Path.Combine(Path.GetTempPath(), "nflux-mlx-fixture-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>();
var tests = new (string Name, Func<Task> Run)[] {
 ("reference-lifecycle", () => MlxReferences.Lifecycle(Fixture("refs"))),
 ("reference-gemma4-2896", () => MlxReferences.GemmaScale(Fixture("scale"))),
 ("reference-managed-overlap", () => MlxReferences.ManagedOverlap(Fixture("overlap"))),
 ("reference-changed", () => MlxReferences.Changed(Fixture("changed"))),
 ("reference-boundaries", () => MlxReferences.Boundaries(Fixture("boundaries"))),
 ("reference-revocation", () => MlxReferences.Revocation(Fixture("revoke"))),
 ("manifest-pinned", Pinned), ("manifest-adversarial", Adversarial),
 ("sharded-complete", Complete), ("local-structure", LocalStructure),
 ("approval-and-stale", Approval), ("hash-and-truncation", Corruption),
 ("no-overwrite", Existing), ("cancel-partial", CancelPartial),
 ("gemma4-structural-only", Gemma4Structure), ("gemma4-boundaries", Gemma4Boundaries),
 ("download-transport-errors", DownloadTransportErrors)
};
try {
 foreach(var test in tests) {
   try { await test.Run(); Console.WriteLine("PASS " + test.Name); }
   catch(Exception e) { failures.Add(test.Name); Console.Error.WriteLine("FAIL "+test.Name+": "+e); }
 }
 if(failures.Count != 0) throw new Exception(string.Join(", ", failures));
} finally { Directory.Delete(root, true); }

async Task DownloadTransportErrors() {
 using var f=Fixture("network-errors");
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 async Task Verify(HttpStatusCode? status) {
   try { await f.Catalog.DownloadMlxAsync(man,true); }
   catch(HttpRequestException ex) {
     Check(ex.StatusCode==status && ex.InnerException==null && !ex.ToString().Contains(FixtureHandler.SecretFixture));
     Check(!Directory.Exists(Path.Combine(f.Folder,man.DirectoryName)));
     return;
   }
   throw new Exception("Expected sanitized HTTP failure");
 }
 f.DownloadStatus=HttpStatusCode.Unauthorized; await Verify(HttpStatusCode.Unauthorized);
 f.DownloadStatus=HttpStatusCode.TooManyRequests; await Verify(HttpStatusCode.TooManyRequests);
 f.DownloadStatus=HttpStatusCode.PartialContent;
 await Reject<InvalidDataException>(()=>f.Catalog.DownloadMlxAsync(man,true));
 f.DownloadStatus=null;
 f.DownloadFailure=new HttpRequestException(FixtureHandler.SecretFixture,new IOException(FixtureHandler.SecretFixture),HttpStatusCode.BadGateway);
 await Verify(HttpStatusCode.BadGateway);
 f.DownloadFailure=new IOException(FixtureHandler.SecretFixture); await Verify(null);
 f.DownloadFailure=new OperationCanceledException();
 await Reject<TimeoutException>(()=>f.Catalog.DownloadMlxAsync(man,true));
 f.DownloadFailure=null; f.FailRead=true; await Verify(null); f.FailRead=false;
 using var late=new CancellationTokenSource();
 var result=await f.Catalog.DownloadMlxAsync(man,true,new FixtureProgress(p=>{
   if(p.Stage==ModelDownloadStage.Completed) late.Cancel();
 }),late.Token);
 Check(late.IsCancellationRequested && result.State==MlxBundleState.Complete && Directory.Exists(result.FullPath));
}
async Task Gemma4Structure() {
 using var f=Fixture("gemma4");
 f.Gemma4();
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 Check(man.ModelType=="gemma4" && man.Files.Count==8);
 var result=await f.Catalog.DownloadMlxAsync(man,true);
 Check(result.State==MlxBundleState.Complete && result.ModelType=="gemma4" && !result.CanRun);
 Check(File.ReadAllText(Path.Combine(result.FullPath,"chat_template.jinja")).Contains("{{"));
 Check((await f.Catalog.ValidateLocalMlxAsync(result.FullPath,true)).State==MlxBundleState.Complete);
}
async Task Gemma4Boundaries() {
 using var other=Fixture("gemma4-other-family");
 other.Files["chat_template.jinja"]=Encoding.UTF8.GetBytes("{{ data }}");
 await Reject<InvalidDataException>(()=>other.Catalog.GetMlxManifestAsync(repo,revision));
 other.Files.Remove("chat_template.jinja"); other.LibraryName="transformers";
 await Reject<InvalidDataException>(()=>other.Catalog.GetMlxManifestAsync(repo,revision));
 using var oversized=Fixture("gemma4-oversize");
 oversized.Gemma4(); oversized.Files["chat_template.jinja"]=new byte[(128<<10)+1];
 await Reject<InvalidDataException>(()=>oversized.Catalog.GetMlxManifestAsync(repo,revision));
 using var untagged=Fixture("gemma4-untagged");
 untagged.Gemma4(); untagged.TaggedMlx=false;
 await Reject<InvalidDataException>(()=>untagged.Catalog.GetMlxManifestAsync(repo,revision));
 using var badArch=Fixture("gemma4-bad-arch");
 badArch.Gemma4(); badArch.Architecture="Gemma4ForCausalLM";
 await Reject<InvalidDataException>(()=>badArch.Catalog.GetMlxManifestAsync(repo,revision));
 foreach(var path in new[]{"processor_config.json","chat_template.jinja"}) {
   using var corrupt=Fixture("gemma4-bad-"+path);
   corrupt.Gemma4();
   corrupt.Files[path]=path=="processor_config.json"
      ?Encoding.UTF8.GetBytes("{\"processor_class\":\"UntrustedProcessor\"}")
      :new byte[]{0xff,0xff};
   var man=await corrupt.Catalog.GetMlxManifestAsync(repo,revision);
   await Reject<InvalidDataException>(()=>corrupt.Catalog.DownloadMlxAsync(man,true));
   Check(!Directory.Exists(Path.Combine(corrupt.Folder,man.DirectoryName)));
 }
}
async Task Pinned() {
 using var f=Fixture("pinned");
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 Check(man.Revision==revision && man.RepoId==repo && man.Files.Count==6);
 Check(f.Requests.Single()==$"/api/models/{repo}/revision/{revision}?blobs=true");
 await Reject<ArgumentException>(()=>f.Catalog.GetMlxManifestAsync(repo,"main"));
 f.ResponseRevision=new string('b',40);
 await Reject<InvalidDataException>(()=>f.Catalog.GetMlxManifestAsync(repo,revision));
}
async Task Adversarial() {
 foreach(string path in new[]{"../evil.json","CONFIG.JSON","weights\u202e.safetensors","extra.py","model/extra.safetensors","bad\\file.json"}) {
    using var f=Fixture("bad-"+Guid.NewGuid().ToString("N"));
    f.Files[path]=[0,1];
    await Reject<InvalidDataException>(()=>f.Catalog.GetMlxManifestAsync(repo,revision));
 }
 using var gated=Fixture("gated"); gated.Gated=true;
 await Reject<InvalidDataException>(()=>gated.Catalog.GetMlxManifestAsync(repo,revision));
 using var custom=Fixture("custom"); custom.Custom=true;
 await Reject<InvalidDataException>(()=>custom.Catalog.GetMlxManifestAsync(repo,revision));
}
async Task Complete() {
 using var f=Fixture("complete");
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 var result=await f.Catalog.DownloadMlxAsync(man,true);
 Check(result.State==MlxBundleState.Complete && result.ModelType=="llama" && result.Files.Count==6);
 Check(result.Files.All(file=>file.Sha256!=null));
 Check(f.Requests.Skip(1).All(p=>p.StartsWith($"/{repo}/resolve/{revision}/")));
 var local=await f.Catalog.ValidateLocalMlxAsync(result.FullPath,true);
 Check(local.State==MlxBundleState.Complete && local.SizeBytes==result.SizeBytes && local.Files.All(file=>file.Sha256==null));
 Check((await f.Catalog.ListLocalMlxAsync()).Single().State==MlxBundleState.Complete);
}
async Task LocalStructure() {
 using var f=Fixture("layout");
 var directory=Path.Combine(f.Folder,"manual"); Directory.CreateDirectory(directory);
 foreach(var pair in f.Files) File.WriteAllBytes(Path.Combine(directory,pair.Key),pair.Value);
 Check((await f.Catalog.ValidateLocalMlxAsync(directory,true)).State==MlxBundleState.Complete);
 string shard=Path.Combine(directory,"model-00002-of-00002.safetensors");
 var original=File.ReadAllBytes(shard);
 File.Delete(shard);
 await Reject<InvalidDataException>(()=>f.Catalog.ValidateLocalMlxAsync(directory,true));
 File.WriteAllBytes(shard,original);
 string index=Path.Combine(directory,"model.safetensors.index.json");
 var prior=File.ReadAllBytes(index);
 File.WriteAllText(index,"{\"weight_map\":{\"a\":\"model-00001-of-00002.safetensors\",\"b\":\"../evil.safetensors\"}}");
 await Reject<InvalidDataException>(()=>f.Catalog.ValidateLocalMlxAsync(directory,true));
 File.WriteAllBytes(index,prior);
 File.WriteAllText(Path.Combine(directory,"tokenizer.json"),"{\"model\":{\"type\":\"BPE\",\"vocab\":{}}}");
 await Reject<InvalidDataException>(()=>f.Catalog.ValidateLocalMlxAsync(directory,true));
 File.WriteAllBytes(Path.Combine(directory,"tokenizer.json"),f.Files["tokenizer.json"]);
 File.WriteAllText(Path.Combine(directory,"config.json"),"{\"model_type\":\"llama\",\"auto_map\":{\"AutoModel\":\"custom.py\"}}");
 await Reject<InvalidDataException>(()=>f.Catalog.ValidateLocalMlxAsync(directory,true));
 File.WriteAllBytes(Path.Combine(directory,"config.json"),f.Files["config.json"]);
 File.WriteAllBytes(shard,Tensor("b",2)); // mismatched tensor offsets
 await Reject<InvalidDataException>(()=>f.Catalog.ValidateLocalMlxAsync(directory,true));
}
async Task Approval() {
 using var f=Fixture("approval");
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 await Reject<UnauthorizedAccessException>(()=>f.Catalog.DownloadMlxAsync(man));
 await Reject<UnauthorizedAccessException>(()=>f.Catalog.DownloadMlxAsync(man with {},true));
 await Reject<UnauthorizedAccessException>(()=>f.Catalog.ValidateLocalMlxAsync(f.Folder));
 f.Catalog.SetModelsDirectory(Path.Combine(f.Folder,"other"),true);
 await Reject<UnauthorizedAccessException>(()=>f.Catalog.DownloadMlxAsync(man,true));
 Check(f.Requests.Count==1);
}
async Task Corruption() {
 foreach(bool shortBody in new[]{false,true}) {
   using var f=Fixture("corrupt-"+shortBody);
   var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
   string name="model-00002-of-00002.safetensors";
   f.Override[name]=shortBody?f.Files[name][..^1]:(byte[])f.Files[name].Clone();
   if(!shortBody) f.Override[name][^1]^=1;
   await Reject<InvalidDataException>(()=>f.Catalog.DownloadMlxAsync(man,true));
   Check(!Directory.Exists(Path.Combine(f.Folder,man.DirectoryName)));
   Check((await f.Catalog.ListLocalMlxAsync()).Single().State==MlxBundleState.Partial);
 }
}
async Task Existing() {
 using var f=Fixture("exists");
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 string target=Path.Combine(f.Folder,man.DirectoryName); Directory.CreateDirectory(target);
 string sentinel=Path.Combine(target,"sentinel"); File.WriteAllText(sentinel,"preserve");
 await Reject<IOException>(()=>f.Catalog.DownloadMlxAsync(man,true));
 Check(File.ReadAllText(sentinel)=="preserve" && f.Requests.Count==1);
}
async Task CancelPartial() {
 using var f=Fixture("cancel");
 var man=await f.Catalog.GetMlxManifestAsync(repo,revision);
 using var cts=new CancellationTokenSource();
 f.BeforeFile=name=>{ if(name=="model-00002-of-00002.safetensors") cts.Cancel(); };
 await Reject<OperationCanceledException>(()=>f.Catalog.DownloadMlxAsync(man,true,ct:cts.Token));
 Check(!Directory.Exists(Path.Combine(f.Folder,man.DirectoryName)));
 Check((await f.Catalog.ListLocalMlxAsync()).Single().State==MlxBundleState.Partial);
 f.BeforeFile=null;
 var fresh=await f.Catalog.GetMlxManifestAsync(repo,revision);
 Check((await f.Catalog.DownloadMlxAsync(fresh,true)).State==MlxBundleState.Complete);
}
FixtureHandler Fixture(string name) => new(Path.Combine(root,name),repo,revision);
static void Check(bool ok) { if(!ok) throw new Exception("Assertion failed"); }
static async Task Reject<T>(Func<Task> action) where T:Exception {
 try { await action(); } catch(T) { return; }
 throw new Exception("Expected "+typeof(T).Name);
}
static byte[] Tensor(string name,int end=1) => FixtureHandler.Tensor(name,end);

sealed class FixtureProgress(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress> {
 public void Report(ModelDownloadProgress progress) => report(progress);
}
sealed class FixtureHandler : HttpMessageHandler {
 public const string SecretFixture="synthetic-signed-url-secret";
 public HttpStatusCode? DownloadStatus;
 public Exception? DownloadFailure;
 public bool FailRead;
 public readonly string Folder;
 public readonly ModelCatalog Catalog;
 public readonly Dictionary<string,byte[]> Files;
 public readonly Dictionary<string,byte[]> Override=new();
 public readonly List<string> Requests=new();
 public Action<string>? BeforeFile;
 public bool Gated,Custom;
 public bool TaggedMlx=true;
 public string LibraryName="mlx", Family="llama", Architecture="LlamaForCausalLM";
 public void Gemma4() {
   LibraryName="transformers"; Family="gemma4"; Architecture="Gemma4ForConditionalGeneration";
   Files["config.json"]=Encoding.UTF8.GetBytes("{\"model_type\":\"gemma4\",\"architectures\":[\"Gemma4ForConditionalGeneration\"],\"text_config\":{\"model_type\":\"gemma4_text\"}}");
   Files["processor_config.json"]=Encoding.UTF8.GetBytes("{\"processor_class\":\"Gemma4Processor\",\"image_processor\":{\"image_processor_type\":\"Gemma4ImageProcessor\"},\"feature_extractor\":{\"feature_extractor_type\":\"Gemma4AudioFeatureExtractor\"}}");
   Files["chat_template.jinja"]=Encoding.UTF8.GetBytes("{{ messages }}");
   Files["tokenizer_config.json"]=Encoding.UTF8.GetBytes("{\"tokenizer_class\":\"GemmaTokenizer\",\"chat_template\":\"{{ messages }}\",\"response_schema\":{\"type\":\"object\"}}");
 }
 public string ResponseRevision;
 readonly string repo,revision;
 readonly HttpClient client;
 public FixtureHandler(string folder,string repo,string revision) {
   Folder=folder; this.repo=repo; this.revision=revision; ResponseRevision=revision;
   Directory.CreateDirectory(folder);
   Files=new() {
    ["config.json"] = Encoding.UTF8.GetBytes("{\"model_type\":\"llama\",\"architectures\":[\"LlamaForCausalLM\"]}"),
    ["tokenizer.json"] = Encoding.UTF8.GetBytes("{\"model\":{\"type\":\"BPE\",\"vocab\":{\"a\":0}}}"),
    ["tokenizer_config.json"] = Encoding.UTF8.GetBytes("{\"tokenizer_class\":\"LlamaTokenizerFast\"}"),
    ["model.safetensors.index.json"] = Encoding.UTF8.GetBytes("{\"metadata\":{\"total_size\":2},\"weight_map\":{\"a\":\"model-00001-of-00002.safetensors\",\"b\":\"model-00002-of-00002.safetensors\"}}"),
    ["model-00001-of-00002.safetensors"] = Tensor("a"),
    ["model-00002-of-00002.safetensors"] = Tensor("b")
   };
   client=new HttpClient(this,disposeHandler:false);
   var ctor=typeof(ModelCatalog).GetConstructor(BindingFlags.Instance|BindingFlags.NonPublic,null,
       [typeof(HttpClient),typeof(string),typeof(Func<string,long>)],null)!;
   Catalog=(ModelCatalog)ctor.Invoke([client,folder,(Func<string,long>)(_=>1L<<40)]);
 }
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
   var u=request.RequestUri!;
   if(u.Scheme!="https" || u.Host!="huggingface.co") throw new Exception("Unexpected origin");
   Requests.Add(u.PathAndQuery);
   if(u.AbsolutePath==$"/api/models/{repo}/revision/{revision}") {
     string json=JsonSerializer.Serialize(new {
       id=repo,sha=ResponseRevision,@private=false,gated=Gated,tags=Custom?new[]{"mlx","custom_code"}:TaggedMlx?new[]{"mlx"}:Array.Empty<string>(),
       library_name=LibraryName, config=new { model_type=Family, architectures=new[]{Architecture} },
       siblings=Files.Select(p=>new {rfilename=p.Key,size=p.Value.Length,sha256=Convert.ToHexString(SHA256.HashData(p.Value)).ToLowerInvariant()})
     });
     return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json)});
   }
   string prefix=$"/{repo}/resolve/{revision}/";
   if(!u.AbsolutePath.StartsWith(prefix)) throw new Exception("Unexpected route");
   string name=Uri.UnescapeDataString(u.AbsolutePath[prefix.Length..]);
   BeforeFile?.Invoke(name); ct.ThrowIfCancellationRequested();
   if(DownloadFailure is { } failure) throw failure;
   if(DownloadStatus is { } status) return Task.FromResult(new HttpResponseMessage(status) {
     ReasonPhrase=SecretFixture,Content=new StringContent(SecretFixture) });
   return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
     Content=FailRead ? new StreamContent(new BrokenRead(Files[name])) : new ByteArrayContent(Override.GetValueOrDefault(name,Files[name]))});
 }
 public static byte[] Tensor(string name,int end=1) {
   byte[] json=Encoding.UTF8.GetBytes("{\""+name+"\":{\"dtype\":\"U8\",\"shape\":[1],\"data_offsets\":[0,"+end+"]}}");
   byte[] data=new byte[8+json.Length+1];
   BinaryPrimitives.WriteInt64LittleEndian(data,json.Length);
   json.CopyTo(data,8); data[^1]=42;
   return data;
 }
 sealed class BrokenRead(byte[] bytes):MemoryStream(bytes,writable:false) {
   public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default) =>
     ValueTask.FromException<int>(new IOException(SecretFixture));
 }
 protected override void Dispose(bool disposing) { if(disposing) client.Dispose(); base.Dispose(disposing); }
}
