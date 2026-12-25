using System.Net;
using System.Security.Cryptography.X509Certificates;
using Flux.Core;
using Flux.Core.Connections;
using Flux.Core.RemoteNodes;
using Flux.RemoteHost;

namespace Flux.Node;

/// <summary>Explicit, foreground, session-only offer. No engine, discovery or persisted grants.</summary>
internal static class SessionShareCommand
{
    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        try
        {
            var (options,path)=Parse(args);
            var bytes=ReadSnapshot(path);
            var snapshot=SessionHandoffCodec.Decode(bytes);
            // The CLI requires explicit flags, and prints the exact snapshot identity again
            // before binding a socket; no dialogue plaintext or local file path is logged.
            Console.WriteLine($"Selected session {snapshot.SessionId:D} · {snapshot.Revision} completed turns · SHA-256 {snapshot.HeadSha256}");
            var platform=new NodePlatform();
            using var server=platform.OpenServer(options);
            using var client=NodeIdentity.ReadClient(options,platform);
            NodeIdentity.Validate(options,platform,server,client);
            await using var offer=new RemoteSessionHost(options.Id,snapshot,userApproved:true);
            offer.ApproveDevice(client,userApproved:true);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            await using var listener=await RemoteHttpsListener.StartSessionAsync(offer,options.Address,options.Port,server,true,deadline.Token);
            Console.WriteLine($"Session-only share {options.Id:D} · {listener.Endpoint} · expires in 10 minutes. Ctrl+C to stop.");
            try { await Task.Delay(Timeout.InfiniteTimeSpan,deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 0; }
        catch { Console.Error.WriteLine("Session sharing unavailable. Check exact snapshot, approved client, local IP, certificates and approval flags. No model started."); return 2; }
    }

    internal static (NodeOptions Identity,string Snapshot) Parse(string[] args)
    {
        if (args.Length<1 || args[0]!="share-session") throw new ArgumentException();
        var values=new Dictionary<string,string>(StringComparer.Ordinal);
        var flags=new HashSet<string>(StringComparer.Ordinal);
        for (int i=1;i<args.Length;i++)
        {
            var key=args[i];
            if (key is "--approve-session" or "--approve-client" or "--approve-listen")
            { if (!flags.Add(key)) throw new ArgumentException(); continue; }
            if (key is not ("--node-id" or "--bind" or "--port" or "--server-sha256" or "--client-der" or "--client-sha256" or "--snapshot") ||
                ++i>=args.Length || args[i].Length is 0 or >4096 || args[i].Any(char.IsControl) ||
                args[i].StartsWith("--",StringComparison.Ordinal) || !values.TryAdd(key,args[i])) throw new ArgumentException();
        }
        if (values.Count!=7 || flags.Count!=3 || !Guid.TryParseExact(values["--node-id"],"D",out var id) ||
            !IPAddress.TryParse(values["--bind"],out var address) || address.ToString()!=values["--bind"] ||
            !ushort.TryParse(values["--port"],out var port) || port==0) throw new ArgumentException();
        string server=values["--server-sha256"].ToUpperInvariant(),client=values["--client-sha256"].ToUpperInvariant();
        if (server==client || client.Length!=64 || !client.All(char.IsAsciiHexDigit)) throw new ArgumentException();
        using var validator=new RemoteNodeRegistry();
        validator.Register(id,"session-only",new UriBuilder("https",address.ToString(),port).Uri.AbsoluteUri,server);
        var der=LocalPath(values["--client-der"]);
        if (!new[]{".der",".cer"}.Contains(Path.GetExtension(der),StringComparer.OrdinalIgnoreCase)) throw new ArgumentException();
        var snapshot=LocalPath(values["--snapshot"]);
        if (!snapshot.EndsWith(".nflux-session.json",StringComparison.OrdinalIgnoreCase)) throw new ArgumentException();
        // Identity helper uses only address, pins and public DER. This dummy model value
        // is never passed to a managed engine or inference host.
        var identity=new NodeOptions(id,address,port,"session-only",new(ManagedEngineKind.LlamaCpp,"unused","unused"),
            server,der,client,false);
        return (identity,snapshot);
    }

    private static string LocalPath(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith("//") || value.StartsWith(@"\\") ||
            (OperatingSystem.IsWindows() && value.AsSpan(2).Contains(':'))) throw new ArgumentException();
        var result=Path.GetFullPath(value);
        if (result.StartsWith("//") || result.StartsWith(@"\\") ||
            (OperatingSystem.IsMacOS() && (result.StartsWith("/Volumes/",StringComparison.OrdinalIgnoreCase) ||
                                          result.StartsWith("/Network/",StringComparison.OrdinalIgnoreCase))) ||
            (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(result)!).DriveType!=DriveType.Fixed))
            throw new ArgumentException();
        return result;
    }

    internal static byte[] ReadSnapshot(string path)
    {
        var item=new FileInfo(LocalPath(path));
        for (FileSystemInfo? entry=item;entry!=null;entry=entry is FileInfo f ? f.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes&FileAttributes.ReparsePoint)!=0) throw new ArgumentException();
        if (!item.Exists || (item.Attributes&(FileAttributes.Directory|FileAttributes.Device))!=0 ||
            item.Length is <=0 or >SessionHandoffCodec.MaxBytes) throw new ArgumentException();
        using var input=item.OpenRead();
        if (!input.CanSeek || input.Length is <=0 or >SessionHandoffCodec.MaxBytes) throw new ArgumentException();
        var bytes=new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte()!=-1) throw new ArgumentException();
        return bytes;
    }
}
