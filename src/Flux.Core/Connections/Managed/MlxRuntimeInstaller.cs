using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Flux.MlxRuntime.Tests")]
namespace Flux.Core.Connections;

// Structured, bounded diagnostic only: no exception messages, URLs, filesystem paths,
 // redirect tokens, child stderr or private environment values cross the UI boundary.
public enum MlxRuntimePhase { Setup, PythonDownload, PythonExtract, PythonNative, PythonSignature, WheelDownload, PipInstall, NativeSignatures, PipCheck, ProbeBeforeMove, Promote, ProbeAfterMove, ReadyMarker, Cleanup }
public enum MlxRuntimeFailure { InvalidPin, RedirectRejected, RedirectLimit, MissingRedirect, HttpStatus, Network, SizeMismatch, HashMismatch, ArchivePath, ArchiveDuplicate, ArchiveBounds, ArchiveTruncated, ArchiveLink, ArchiveType, NativeBinary, ChildExit, Storage, Permission, Validation, Unexpected }
public sealed class MlxRuntimeInstallException : Exception
{
    public MlxRuntimePhase Phase { get; }
    public MlxRuntimeFailure Reason { get; }
    public int? WheelIndex { get; }
    public int? ExitCode { get; }
    public long? ExpectedBytes { get; }
    public long? ActualBytes { get; }
    internal MlxRuntimeInstallException(MlxRuntimePhase phase,MlxRuntimeFailure reason,int? wheelIndex=null,int? exitCode=null,long? expectedBytes=null,long? actualBytes=null)
        : base("MLX runtime installation failed.")
        => (Phase,Reason,WheelIndex,ExitCode,ExpectedBytes,ActualBytes)=(phase,reason,wheelIndex,exitCode,expectedBytes,actualBytes);
}

internal sealed class MlxRuntimeValidationException : IOException
{
    internal MlxRuntimeFailure Reason { get; }
    internal int? ExitCode { get; }
    internal long? ExpectedBytes { get; }
    internal long? ActualBytes { get; }
    internal MlxRuntimeValidationException(MlxRuntimeFailure reason,int? exitCode=null,long? expectedBytes=null,long? actualBytes=null)
        : base("MLX runtime validation failed.") => (Reason,ExitCode,ExpectedBytes,ActualBytes)=(reason,exitCode,expectedBytes,actualBytes);
}

/// <summary>Explicit, version-locked, app-private portable Python+MLX runtime. Never modifies system Python.</summary>
public sealed partial class MlxRuntimeInstaller
{
    private readonly string _root;
    private static readonly SemaphoreSlim Gate = new(1,1);
    private const long GiB = 1L << 30;
    private const long MaxExtracted = 512L << 20;
    public static bool PlatformSupported => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    public MlxRuntimeInstaller(string root) => _root = Path.GetFullPath(root);
    public string Destination => Path.Combine(_root,MlxRuntimePlan.RuntimeDirectory);
    private string PythonPath => Path.Combine(Destination,"python","bin","python3.11");
    private string ReadyMarker => Path.Combine(Destination,"nflux-runtime-ready");
    private static string ManifestId => MlxRuntimePlan.Python.Sha256+"\n"+string.Join("\n",MlxRuntimePlan.Wheels.Select(x=>x.Sha256));

    public string? ReadyPython()
    {
        try
        {
            if (!PlatformSupported || !MlxRuntimePlan.Available || !File.Exists(ReadyMarker)) return null;
            CheckPath(Destination); CheckPath(Path.GetDirectoryName(PythonPath)!);
            var marker = new FileInfo(ReadyMarker);
            if (marker.LinkTarget != null || marker.Length > 65536 || File.ReadAllText(ReadyMarker) != ManifestId) return null;
            return File.Exists(PythonPath) && new FileInfo(PythonPath).LinkTarget == null && MlxLmAdapter.NativeArm64(PythonPath) ? PythonPath : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public async Task<string> InstallAsync(bool approved, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (!approved) throw new UnauthorizedAccessException("Runtime download and execution requires explicit approval.");
        if (!OperatingSystem.IsMacOS() || !PlatformSupported || !MlxRuntimePlan.Available) throw new PlatformNotSupportedException("Verified runtime plan unavailable.");
        if(_root.StartsWith("/Volumes/",StringComparison.OrdinalIgnoreCase) || _root.StartsWith("/Network/",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Runtime requires an internal local profile.");
        if (!await Gate.WaitAsync(0,cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("An install is already active.");
        string? stage = null;
        bool moved = false;
        var phase=MlxRuntimePhase.Setup;
        int? wheelIndex=null;
        try
        {
            if (ReadyPython() is { } ready) return ready;
            if (Directory.Exists(Destination) || File.Exists(Destination)) throw new IOException("An existing private runtime directory was not verified; it was preserved.");
            CheckPath(_root);
            Directory.CreateDirectory(_root, UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            CheckPath(_root);
            // Bounded disk reservation before any download. The wheel manifest is baked in.
            var cap = checked(MlxRuntimePlan.Python.Bytes + MlxRuntimePlan.Wheels.Sum(w=>w.Bytes));
            if(cap > 2*GiB || new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace < checked(3*cap+GiB))
                throw new IOException("Insufficient disk space for runtime download, extraction and installation.");
            stage = Path.Combine(_root,".install-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var ct = deadline.Token;
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, UseProxy=false, ConnectTimeout=TimeSpan.FromSeconds(15) })
                { Timeout=Timeout.InfiniteTimeSpan };
            phase=MlxRuntimePhase.PythonDownload;
            progress?.Report("python-download");
            var archive = Path.Combine(stage,MlxRuntimePlan.Python.Name);
            await Download(http,MlxRuntimePlan.Python,archive,ct).ConfigureAwait(false);
            phase=MlxRuntimePhase.PythonExtract;
            progress?.Report("python-extract");
            await ExtractPinnedPythonArchiveAsync(archive,stage,ct).ConfigureAwait(false);
            File.Delete(archive);
            phase=MlxRuntimePhase.PythonNative;
            progress?.Report("python-native");
            var python = Path.Combine(stage,"python","bin","python3.11");
            CheckPath(Path.GetDirectoryName(python)!);
            if (!File.Exists(python) || new FileInfo(python).LinkTarget != null || !MlxLmAdapter.NativeArm64(python))
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.NativeBinary);
            phase=MlxRuntimePhase.PythonSignature;
            progress?.Report("python-signature");
            await Run("/usr/bin/codesign",stage,ct,"--verify","--strict","--",python).ConfigureAwait(false);
            var wheels = Path.Combine(stage,"wheels");
            Directory.CreateDirectory(wheels,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            int i=0;
            foreach (var wheel in MlxRuntimePlan.Wheels)
            {
                phase=MlxRuntimePhase.WheelDownload;
                wheelIndex=++i;
                progress?.Report($"wheel-download {i}/{MlxRuntimePlan.Wheels.Count}");
                await Download(http,wheel,Path.Combine(wheels,wheel.Name),ct).ConfigureAwait(false);
            }
            wheelIndex=null;
            phase=MlxRuntimePhase.PipInstall;
            progress?.Report("install");
            var requirements = Path.Combine(stage,"runtime-lock.txt");
            // Only local, reviewed wheel filenames and hashes. Pip cannot contact any index.
            File.WriteAllLines(requirements,MlxRuntimePlan.Wheels.Select(w=>w.Name+" --hash=sha256:"+w.Sha256));
            await Run(python,wheels,ct,"-I","-m","pip","--isolated","--disable-pip-version-check","install",
                "--no-index","--no-deps","--only-binary=:all:","--require-hashes","--no-cache-dir","-r",requirements).ConfigureAwait(false);
            phase=MlxRuntimePhase.NativeSignatures;
            progress?.Report("native-signatures");
            await VerifyNativePackages(stage,ct).ConfigureAwait(false);
            phase=MlxRuntimePhase.PipCheck;
            progress?.Report("pip-check");
            await Run(python,stage,ct,"-I","-m","pip","--isolated","--disable-pip-version-check","check").ConfigureAwait(false);
            phase=MlxRuntimePhase.ProbeBeforeMove;
            progress?.Report("probe-before");
            await Probe(python,stage,ct).ConfigureAwait(false);
            phase=MlxRuntimePhase.Promote;
            progress?.Report("promote");
            Directory.Delete(wheels,true); File.Delete(requirements);
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage,Destination); moved = true; stage = null;
            // Verify relocated portable distribution again before marking ready.
            phase=MlxRuntimePhase.ProbeAfterMove;
            progress?.Report("probe-after");
            await Probe(PythonPath,Destination,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            phase=MlxRuntimePhase.ReadyMarker;
            File.WriteAllText(ReadyMarker,ManifestId);
            if (ReadyPython() != PythonPath) throw new InvalidDataException("Runtime readiness marker not validated.");
            moved = false;
            progress?.Report("ready");
            return PythonPath;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw Diagnostic(phase,wheelIndex,ex); }
        finally
        {
            // Only paths created by this transaction; existing runtime is never deleted.
            try { if (moved) Directory.Delete(Destination,true); else if(stage != null && Directory.Exists(stage)) Directory.Delete(stage,true); }
            catch(Exception ex) { throw Diagnostic(MlxRuntimePhase.Cleanup,null,ex); }
            finally { Gate.Release(); }
        }
    }

    internal static MlxRuntimeInstallException Diagnostic(MlxRuntimePhase phase,int? wheelIndex,Exception ex)
    {
        if(ex is MlxRuntimeValidationException validation)
            return new MlxRuntimeInstallException(phase,validation.Reason,wheelIndex,validation.ExitCode,validation.ExpectedBytes,validation.ActualBytes);
        var reason=ex switch
        {
            HttpRequestException {StatusCode:not null}=>MlxRuntimeFailure.HttpStatus,
            HttpRequestException=>MlxRuntimeFailure.Network,
            UnauthorizedAccessException=>MlxRuntimeFailure.Permission,
            InvalidDataException=>MlxRuntimeFailure.Validation,
            IOException=>MlxRuntimeFailure.Storage,
            _=>MlxRuntimeFailure.Unexpected
        };
        return new MlxRuntimeInstallException(phase,reason,wheelIndex,ex is HttpRequestException {StatusCode:{} status} ? (int)status : null);
    }

    private static async Task VerifyNativePackages(string stage,CancellationToken ct)
    {
        var site=Path.Combine(stage,"python","lib","python3.11","site-packages");
        int checkedFiles=0, natives=0;
        foreach(var file in Directory.EnumerateFiles(site,"*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint}))
        {
            ct.ThrowIfCancellationRequested();
            if(++checkedFiles>100_000) throw new InvalidDataException("Package file count exceeds limit.");
            using var f=File.OpenRead(file);
            if(f.Length<4) continue;
            byte[] head=new byte[4]; f.ReadExactly(head);
            uint magic=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head);
            if(magic is not (0xcffaedfe or 0xcafebabe or 0xcafebabf or 0xcefaedfe or 0xfeedfacf or 0xfeedface)) continue;
            if(++natives>512 || !MlxLmAdapter.NativeArm64(file)) throw new InvalidDataException("Unknown native package binary architecture.");
            await Run("/usr/bin/codesign",stage,ct,"--verify","--strict","--",file).ConfigureAwait(false);
        }
        if(natives==0) throw new InvalidDataException("No native MLX binaries were verified.");
    }

    private static async Task Probe(string python,string cwd,CancellationToken ct) =>
        await Run(python,cwd,ct,"-I","-c","import sys,platform,importlib.metadata as m; import mlx.core as mx; import mlx_lm; assert sys.version_info[:3]==(3,11,18) and platform.machine()=='arm64'; assert m.version('mlx')=='0.32.2' and m.version('mlx-metal')=='0.32.2' and m.version('mlx-lm')=='0.32.2'; assert mx.metal.is_available(); x=mx.array([1])+1; mx.eval(x); assert x.item()==2").ConfigureAwait(false);

    private static async Task Run(string python,string cwd,CancellationToken ct,params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        using var proc = new Process { StartInfo=new ProcessStartInfo(python){ WorkingDirectory=cwd,UseShellExecute=false,
            RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true,CreateNoWindow=true } };
        proc.StartInfo.Environment.Clear();
        proc.StartInfo.Environment["PATH"]="/usr/bin:/bin";
        proc.StartInfo.Environment["HOME"]=cwd;
        proc.StartInfo.Environment["TMPDIR"]=cwd;
        proc.StartInfo.Environment["HF_HUB_OFFLINE"]="1";
        proc.StartInfo.Environment["TRANSFORMERS_OFFLINE"]="1";
        proc.StartInfo.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"]="1";
        foreach(var a in args) proc.StartInfo.ArgumentList.Add(a);
        if (!proc.Start()) throw new IOException("Runtime process could not start.");
        proc.StandardInput.Close();
        // Drain output without retaining arbitrary package text, no secrets in logs.
        var output=proc.StandardOutput.BaseStream.CopyToAsync(Stream.Null,ct);
        var errors=proc.StandardError.BaseStream.CopyToAsync(Stream.Null,ct);
        try { await proc.WaitForExitAsync(ct).ConfigureAwait(false); await Task.WhenAll(output,errors).ConfigureAwait(false); }
        catch { if(!proc.HasExited) { proc.Kill(true); await proc.WaitForExitAsync().ConfigureAwait(false); } throw; }
        if(proc.ExitCode!=0) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ChildExit,exitCode:proc.ExitCode);
    }

    internal static async Task Download(HttpClient http,MlxRuntimeFile item,string target,CancellationToken ct)
    {
        if (!Regex.IsMatch(item.Name,@"\A[A-Za-z0-9_.+-]{1,240}\z") || !Regex.IsMatch(item.Sha256,@"\A[a-f0-9]{64}\z") ||
            item.Bytes <= 0 || item.Bytes > GiB)
            throw new MlxRuntimeValidationException(MlxRuntimeFailure.InvalidPin);
        Uri uri=new(item.Url);
        for(int hops=0;hops<5;hops++)
        {
            if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "files.pythonhosted.org"))
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.RedirectRejected);
            using var response=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Moved or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
            {
                uri = response.Headers.Location is { } next ? new Uri(uri,next) : throw new MlxRuntimeValidationException(MlxRuntimeFailure.MissingRedirect);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if(response.Content.Headers.ContentLength is long length && (length!=item.Bytes)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.SizeMismatch,expectedBytes:item.Bytes,actualBytes:length);
            await using var input=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write};
            if(!OperatingSystem.IsWindows()) options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            await using var file=new FileStream(target,options);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[64*1024]; long total=0;
            while(true)
            {
                int n=await input.ReadAsync(buffer,ct).ConfigureAwait(false); if(n==0) break;
                total+=n; if(total>item.Bytes) throw new MlxRuntimeValidationException(MlxRuntimeFailure.SizeMismatch,expectedBytes:item.Bytes,actualBytes:total);
                hash.AppendData(buffer,0,n); await file.WriteAsync(buffer.AsMemory(0,n),ct).ConfigureAwait(false);
            }
            if(total!=item.Bytes) throw new MlxRuntimeValidationException(MlxRuntimeFailure.SizeMismatch,expectedBytes:item.Bytes,actualBytes:total);
            if(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()!=item.Sha256)
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.HashMismatch);
            return;
        }
        throw new MlxRuntimeValidationException(MlxRuntimeFailure.RedirectLimit);
    }

    private static void CheckPath(string dir)
    {
        for(var at=new DirectoryInfo(dir);at!=null;at=at.Parent)
            if(at.LinkTarget!=null || (at.Exists && (at.Attributes&FileAttributes.ReparsePoint)!=0))
                throw new IOException("Runtime paths may not contain symlinks.");
    }

    // The upstream archive is hash-verified before extraction. Additional containment,
    // duplicate, size, count, and link checks protect the destination even on damaged input.
    internal static void ExtractVerifiedArchive(string archive,string folder,CancellationToken ct)
    {
        if(OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var root=Path.GetFullPath(folder);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deferred=new List<(string Path,string Target,bool Hard)>();
        long bytes=0; int count=0;
        string Safe(string raw)
        {
            var name=raw.TrimEnd('/');
            if(name.Length==0 || name.Length>1024 || name.Contains('\\') || name.Any(char.IsControl) ||
               name.Split('/').Any(x=>x.Length==0 || x=="." || x=="..") || !(name=="python" || name.StartsWith("python/",StringComparison.Ordinal)))
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchivePath);
            var full=Path.GetFullPath(Path.Combine(root,name));
            if(!full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchivePath);
            return full;
        }
        using var stream=File.OpenRead(archive); using var gzip=new GZipStream(stream,CompressionMode.Decompress);
        using var tar=new TarReader(gzip);
        while(tar.GetNextEntry(copyData:false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if(++count>50000) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveBounds);
            var path=Safe(entry.Name);
            if(!seen.Add(path)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveDuplicate);
            if(entry.EntryType==TarEntryType.Directory) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if(entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                var target=entry.LinkName;
                if(string.IsNullOrEmpty(target) || target.Length>1024 || target.StartsWith("/") || target.Contains('\\') || target.Any(char.IsControl)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchivePath);
                var destination=entry.EntryType==TarEntryType.HardLink ? Safe(target) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!,target));
                if(!destination.StartsWith(Path.Combine(root,"python")+Path.DirectorySeparatorChar,StringComparison.Ordinal)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchivePath);
                deferred.Add((path,destination,entry.EntryType==TarEntryType.HardLink)); continue;
            }
            if(entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveType);
            if(entry.Length<0 || entry.Length>MaxExtracted-bytes) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveBounds);
            bytes+=entry.Length;
            using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write))
            {
                var source=entry.DataStream; byte[] buffer=new byte[65536]; long remaining=entry.Length;
                while(remaining>0)
                {
                    ct.ThrowIfCancellationRequested();
                    int n=source?.Read(buffer,0,(int)Math.Min(buffer.Length,remaining))??0;
                    if(n==0) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveTruncated);
                    file.Write(buffer,0,n); remaining-=n;
                }
            }
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            if((entry.Mode&(UnixFileMode.UserExecute|UnixFileMode.GroupExecute|UnixFileMode.OtherExecute))!=0) mode|=UnixFileMode.UserExecute;
            File.SetUnixFileMode(path,mode);
        }
        // No symlink exists while archive entries are written. Resolve links to verified
        // regular members only, copying hardlinks rather than creating unsafe aliases.
        foreach(var link in deferred.OrderByDescending(x=>x.Hard))
        {
            ct.ThrowIfCancellationRequested();
            if(File.Exists(link.Path) || Directory.Exists(link.Path) || new FileInfo(link.Path).LinkTarget!=null) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveLink);
            CheckPath(Path.GetDirectoryName(link.Target)!);
            if(link.Hard)
            {
                if(!File.Exists(link.Target) || new FileInfo(link.Target).LinkTarget!=null) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveLink);
                bytes+=new FileInfo(link.Target).Length; if(bytes>MaxExtracted) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveBounds);
                File.Copy(link.Target,link.Path); File.SetUnixFileMode(link.Path,File.GetUnixFileMode(link.Target));
            }
            else
            {
                if(!File.Exists(link.Target) && !Directory.Exists(link.Target)) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveLink);
                if(new FileInfo(link.Target).LinkTarget!=null) throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveLink);
                File.CreateSymbolicLink(link.Path,Path.GetRelativePath(Path.GetDirectoryName(link.Path)!,link.Target));
            }
        }
    }
}
