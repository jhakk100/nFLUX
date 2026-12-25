using System.Security.Cryptography;

namespace Flux.Core.Connections;

public sealed partial class MlxRuntimeInstaller
{
    private sealed record ArchiveItem(string Path,bool Link,long Bytes,string HashOrTarget,bool Execute);
    private const int PinnedFileCount=2130,PinnedLinkCount=10;
    private const long PinnedUnpackedBytes=67_055_716;

    // Use native tar only for this exact immutable upstream artifact. Generic extractor
    // remains strict; .NET 8 TarReader exposes stale padding following NUL terminators in
    // this upstream archive and later fails numeric parsing. We do not normalize or
    // accept arbitrary tar with embedded NUL. The independently generated manifest
    // enumerates every regular member's size/hash/mode and every symbolic link.
    internal static async Task ExtractPinnedPythonArchiveAsync(string archive,string stage,CancellationToken ct)
    {
        if(OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        ct.ThrowIfCancellationRequested();
        using(var stream=File.OpenRead(archive))
        {
            if(stream.Length!=MlxRuntimePlan.Python.Bytes)
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.SizeMismatch,expectedBytes:MlxRuntimePlan.Python.Bytes,actualBytes:stream.Length);
            var digest=await SHA256.HashDataAsync(stream,ct).ConfigureAwait(false);
            if(Convert.ToHexString(digest).ToLowerInvariant()!=MlxRuntimePlan.Python.Sha256)
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.HashMismatch);
        }
        // Before tar runs, independently validate the entire pinned manifest, all
        // expected parent paths, exact file/byte count, case collisions, and links.
        var items=ParseArchiveManifest(MlxPythonArchiveManifest.Entries);
        var parents=ParentDirectories(items.Keys);
        var unpack=Path.Combine(stage,".python-unpack-"+Guid.NewGuid().ToString("N"));
        if(Directory.Exists(unpack)||File.Exists(unpack)||new DirectoryInfo(unpack).LinkTarget!=null)throw new IOException("Private extraction directory collision.");
        Directory.CreateDirectory(unpack,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        try
        {
            CheckPath(unpack);
            // /usr/bin/tar, not user PATH or shell. The only archive permitted above has an
            // exact hash and an independently reviewed file manifest. No permissions or
            // ownership are restored from archive beyond ordinary modes, normalized below.
            await Run("/usr/bin/tar",unpack,ct,"-xzf",Path.GetFullPath(archive),"-C",unpack,
                "--no-same-owner","--no-same-permissions").ConfigureAwait(false);
            await VerifyExtracted(unpack,items,parents,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Directory.Move(Path.Combine(unpack,"python"),Path.Combine(stage,"python"));
        }
        finally { if(Directory.Exists(unpack))Directory.Delete(unpack,true); }
    }

    private static Dictionary<string,ArchiveItem> ParseArchiveManifest(string manifest)
    {
        var items=new Dictionary<string,ArchiveItem>(StringComparer.Ordinal);
        var insensitive=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total=0;int files=0,links=0;
        foreach(var line in manifest.Split('\n'))
        {
            var fields=line.Split('\t');
            if(fields.Length is not (3 or 5))throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveType);
            var name=fields[0];
            ValidatePinnedPath(name);
            if(!insensitive.Add(name))throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveDuplicate);
            if(fields is [_, "F",var size,var hash,var mode]&&
                long.TryParse(size,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out long bytes)&&
                bytes>=0&&bytes<=MaxExtracted&&hash is{Length:64}&&hash.All(char.IsAsciiHexDigit)&&mode is "0" or "1")
            {
                total=checked(total+bytes);files++;items.Add(name,new(name,false,bytes,hash,mode=="1"));
            }
            else if(fields is [_,"L",var target]&&target.Length>0&&target.Length<=1024&&!target.StartsWith('/')&&
                !target.Contains('\\')&&!target.Any(char.IsControl))
            { links++;items.Add(name,new(name,true,0,target,false)); }
            else throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveType);
            if(total>MaxExtracted||files>PinnedFileCount||links>PinnedLinkCount)
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveBounds);
        }
        if(files!=PinnedFileCount||links!=PinnedLinkCount||total!=PinnedUnpackedBytes)
            throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveBounds);
        var parents=ParentDirectories(items.Keys);
        if(parents.Any(p=>insensitive.Contains(p)))throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveDuplicate);
        foreach(var item in items.Values.Where(x=>x.Link))
        {
            // Resolve only against synthetic root, never write or traverse actual links.
            var relative=Path.GetRelativePath("/nflux-pinned-root",Path.GetFullPath(Path.Combine("/nflux-pinned-root",Path.GetDirectoryName(item.Path)!,item.HashOrTarget)));
            ValidatePinnedPath(relative);
            if(!items.TryGetValue(relative,out var target)||target.Link)
                throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveLink);
        }
        return items;
    }

    private static void ValidatePinnedPath(string name)
    {
        if(name.Length is <8 or >1024||!name.StartsWith("python/",StringComparison.Ordinal)||
            name.Contains('\\')||name.Any(char.IsControl)||name.Split('/').Any(x=>x.Length==0||x=="."||x==".."))
            throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchivePath);
    }
    private static HashSet<string> ParentDirectories(IEnumerable<string> names)
    {
        var parents=new HashSet<string>(StringComparer.Ordinal);
        foreach(var name in names)
            for(var p=Path.GetDirectoryName(name);!string.IsNullOrEmpty(p);p=Path.GetDirectoryName(p))parents.Add(p);
        return parents;
    }
    private static async Task VerifyExtracted(string unpack,Dictionary<string,ArchiveItem> items,HashSet<string> parents,CancellationToken ct)
    {
        if(OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        var pending=new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(unpack));
        var filesSeen=new HashSet<string>(StringComparer.Ordinal);
        var dirsSeen=new HashSet<string>(StringComparer.Ordinal);
        while(pending.TryPop(out var dir))
        {
            foreach(var entry in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                var relative=Path.GetRelativePath(unpack,entry.FullName);
                var link=entry.LinkTarget;
                if(link!=null)
                {
                    if(!items.TryGetValue(relative,out var expected)||!expected.Link||link!=expected.HashOrTarget||
                        !filesSeen.Add(relative))throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveLink);
                    continue; // never follow a link
                }
                if(entry is DirectoryInfo child)
                {
                    if(!parents.Contains(relative)||!dirsSeen.Add(relative))throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchivePath);
                    File.SetUnixFileMode(child.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                    pending.Push(child);continue;
                }
                if(entry is not FileInfo file||!items.TryGetValue(relative,out var item)||item.Link||
                    !filesSeen.Add(relative)||file.Length!=item.Bytes)
                    throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveType);
                var mode=File.GetUnixFileMode(file.FullName);
                if((mode&(UnixFileMode.SetUser|UnixFileMode.SetGroup|UnixFileMode.StickyBit))!=0 ||
                    ((mode&UnixFileMode.UserExecute)!=0)!=item.Execute)
                    throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveType);
                await using var stream=file.OpenRead();
                if(Convert.ToHexString(await SHA256.HashDataAsync(stream,ct).ConfigureAwait(false)).ToLowerInvariant()!=item.HashOrTarget)
                    throw new MlxRuntimeValidationException(MlxRuntimeFailure.HashMismatch);
                File.SetUnixFileMode(file.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|
                    (item.Execute?UnixFileMode.UserExecute:0));
            }
        }
        if(filesSeen.Count!=items.Count||dirsSeen.Count!=parents.Count)
            throw new MlxRuntimeValidationException(MlxRuntimeFailure.ArchiveBounds);
    }
}
