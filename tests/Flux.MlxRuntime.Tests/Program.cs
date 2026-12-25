using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Flux.Core.Connections;

var root=Path.Combine(Path.GetTempPath(),"nflux-runtime-fixture-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    await RuntimeSetupTests.Run(root);
    Check(MlxRuntimePlan.Available && MlxRuntimePlan.Wheels.Count==40 &&
        MlxRuntimePlan.Wheels.Sum(w=>w.Bytes)==103580183 && MlxRuntimePlan.Python.Bytes==24648928,"exact reviewed pins");
    Check(MlxRuntimePlan.Wheels.All(w=>w.Url.StartsWith("https://files.pythonhosted.org/",StringComparison.Ordinal)&&w.Name.EndsWith(".whl")&&w.Sha256.Length==64),"only binary PyPI wheels");
    var service=new MlxRuntimeInstaller(Path.Combine(root,"private"));
    await Reject<UnauthorizedAccessException>(()=>service.InstallAsync(false,null,default));
    Check(!Directory.Exists(Path.Combine(root,"private")) && service.ReadyPython()==null,"no unapproved operation");
    if(!MlxRuntimeInstaller.PlatformSupported)
        await Reject<PlatformNotSupportedException>(()=>service.InstallAsync(true,null,default));
    Check(!Directory.Exists(Path.Combine(root,"private")),"unsupported platform never installs");
    var body=new byte[]{1,2,3,4};
    var pin=new MlxRuntimeFile("fake.whl","https://files.pythonhosted.org/fake.whl",Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(),body.Length);
    using var http=new HttpClient(new Stub(body));
    await MlxRuntimeInstaller.Download(http,pin,Path.Combine(root,"ok"),default);
    Check(File.ReadAllBytes(Path.Combine(root,"ok")).SequenceEqual(body),"pinned download fixture");
    await Reject<MlxRuntimeValidationException>(()=>MlxRuntimeInstaller.Download(http,pin with {Sha256=new string('0',64)},Path.Combine(root,"bad"),default));
    await Reject<MlxRuntimeValidationException>(()=>MlxRuntimeInstaller.Download(http,pin with {Bytes=3},Path.Combine(root,"size"),default));
    await Reject<MlxRuntimeValidationException>(()=>MlxRuntimeInstaller.Download(http,pin with {Url="https://example.invalid/fake.whl"},Path.Combine(root,"host"),default));
    var cancel=new CancellationTokenSource(); cancel.Cancel();
    await Reject<OperationCanceledException>(()=>MlxRuntimeInstaller.Download(new HttpClient(new Stub(body)),pin,Path.Combine(root,"canceled"),cancel.Token));
    var diagnostic=MlxRuntimeInstaller.Diagnostic(MlxRuntimePhase.PythonDownload,null,new MlxRuntimeValidationException(MlxRuntimeFailure.SizeMismatch,expectedBytes:5,actualBytes:3));
    Check(diagnostic.Phase==MlxRuntimePhase.PythonDownload && diagnostic.Reason==MlxRuntimeFailure.SizeMismatch &&
        diagnostic.ExpectedBytes==5 && diagnostic.ActualBytes==3 && diagnostic.InnerException==null,"sanitized bounded diagnostic");
    var hidden=MlxRuntimeInstaller.Diagnostic(MlxRuntimePhase.PipInstall,null,new InvalidDataException("secret-path-token"));
    Check(hidden.Reason==MlxRuntimeFailure.Validation && !hidden.ToString().Contains("secret-path-token"),"raw error text not leaked");
    Console.WriteLine("PASS reviewed lock, unsupported/approval guard, pinned synthetic download/hash/size/host/cancel and diagnostics");
    if(!OperatingSystem.IsWindows())
    {
        string Archive(string label,params TarEntry[] entries)
        {
            var file=Path.Combine(root,label+".tar.gz");
            using var f=File.Create(file); using var zip=new GZipStream(f,CompressionMode.Compress);
            using var tar=new TarWriter(zip);
            foreach(var e in entries) tar.WriteEntry(e);
            return file;
        }
        PaxTarEntry TextEntry(string path)=>new(TarEntryType.RegularFile,path){DataStream=new MemoryStream(body),Mode=UnixFileMode.UserRead|UnixFileMode.UserExecute};
        string Folder(string label){var path=Path.Combine(root,label);Directory.CreateDirectory(path);return path;}
        var path=Folder("good");
        var good=Archive("good",TextEntry("python/bin/python3.11"),new PaxTarEntry(TarEntryType.SymbolicLink,"python/bin/python3"){LinkName="python3.11"});
        MlxRuntimeInstaller.ExtractVerifiedArchive(good,path,default);
        var wrongPinned=Folder("wrong-pinned");
        await Reject<MlxRuntimeValidationException>(()=>MlxRuntimeInstaller.ExtractPinnedPythonArchiveAsync(good,wrongPinned,default));
        Check(!Directory.EnumerateFileSystemEntries(wrongPinned).Any(),"unpinned archive never extracted");
        Check(File.ReadAllBytes(Path.Combine(path,"python/bin/python3.11")).SequenceEqual(body) &&
            new FileInfo(Path.Combine(path,"python/bin/python3")).LinkTarget=="python3.11","safe portable link and file");
        await Reject<MlxRuntimeValidationException>(()=>Task.Run(()=>MlxRuntimeInstaller.ExtractVerifiedArchive(Archive("traversal",TextEntry("python/../../escape")),Folder("traversal"),default)));
        await Reject<MlxRuntimeValidationException>(()=>Task.Run(()=>MlxRuntimeInstaller.ExtractVerifiedArchive(Archive("link",new PaxTarEntry(TarEntryType.SymbolicLink,"python/bad"){LinkName="../../escape"}),Folder("link"),default)));
        await Reject<MlxRuntimeValidationException>(()=>Task.Run(()=>MlxRuntimeInstaller.ExtractVerifiedArchive(Archive("collision",TextEntry("python/X"),TextEntry("python/x")),Folder("collision"),default)));
        Check(!File.Exists(Path.Combine(root,"escape")),"no escape");
        Console.WriteLine("PASS bounded tar extraction, executable mode, internal link, traversal/escape/case collision rejection");
        if(args is ["--verified-archive",var actualArchive])
        {
            using var stream=File.OpenRead(actualArchive);
            Check(stream.Length==MlxRuntimePlan.Python.Bytes && Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()==MlxRuntimePlan.Python.Sha256,"exact upstream archive");
            await MlxRuntimeInstaller.ExtractPinnedPythonArchiveAsync(actualArchive,Folder("actual"),default);
            var tampered=Path.Combine(root,"tampered-pinned.tar.gz");
            File.Copy(actualArchive,tampered);
            using(var change=new FileStream(tampered,FileMode.Open,FileAccess.ReadWrite))
            {change.Position=123; int original=change.ReadByte();change.Position=123;change.WriteByte((byte)(original^1));}
            var rejectFolder=Folder("tampered-pinned");
            await Reject<MlxRuntimeValidationException>(()=>MlxRuntimeInstaller.ExtractPinnedPythonArchiveAsync(tampered,rejectFolder,default));
            Check(!Directory.EnumerateFileSystemEntries(rejectFolder).Any(),"same-size tampered archive never extracted");
            Check(File.Exists(Path.Combine(root,"actual","python","bin","python3.11")),"exact native path");
            Console.WriteLine("PASS pinned actual portable Python archive extraction (not executed)");
        }
    }
}
finally { Directory.Delete(root,true); }
static void Check(bool condition,string name){if(!condition)throw new Exception(name);}
static async Task Reject<T>(Func<Task> work) where T:Exception { try{await work();}catch(T){return;}throw new Exception("expected "+typeof(T).Name); }
sealed class Stub(byte[] content):HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(content)});
    }
}
