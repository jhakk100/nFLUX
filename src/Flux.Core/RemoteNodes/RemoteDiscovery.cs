using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Flux.Core.RemoteNodes;

/// <summary>Unauthenticated same-subnet discovery hint only. It never grants model access.</summary>
public sealed record DiscoveredNode(Guid NodeId, IPAddress Address, int Port, string ServerSha256);

public static class RemoteDiscovery
{
    public const int Port = 39389;
    public static readonly IPAddress Group = IPAddress.Parse("239.255.67.203");
    private const int PacketSize = 96;
    private static ReadOnlySpan<byte> Magic => "NFLUXD1!"u8;

    internal static bool Lan(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }

    internal static bool SameSubnet(IPAddress local, IPAddress mask, IPAddress peer)
    {
        if (!Lan(local) || !Lan(peer) || mask.AddressFamily != AddressFamily.InterNetwork) return false;
        var m = mask.GetAddressBytes();
        // No all-network mask or noncontiguous mask.
        uint number = BinaryPrimitives.ReadUInt32BigEndian(m);
        uint inv = ~number;
        if (number == 0 || (inv & unchecked(inv + 1)) != 0) return false;
        var l = local.GetAddressBytes(); var r = peer.GetAddressBytes();
        return l.Where((b,i) => (b & m[i]) != (r[i] & m[i])).Count() == 0;
    }

    internal static byte[] Query(ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != 16) throw new ArgumentException();
        var bytes = new byte[PacketSize];
        Magic.CopyTo(bytes); bytes[8] = 1; nonce.CopyTo(bytes.AsSpan(9,16));
        return bytes;
    }

    internal static byte[]? Reply(ReadOnlySpan<byte> query, Guid id, ushort port, string pin)
    {
        if (query.Length != PacketSize || !query[..8].SequenceEqual(Magic) || query[8] != 1 ||
            query[25..].IndexOfAnyExcept((byte)0) >= 0 || id == Guid.Empty || port == 0 ||
            pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)) return null;
        var bytes = new byte[PacketSize];
        Magic.CopyTo(bytes); bytes[8] = 2; query.Slice(9,16).CopyTo(bytes.AsSpan(9,16));
        id.TryWriteBytes(bytes.AsSpan(25,16));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(41,2),port);
        Convert.FromHexString(pin).CopyTo(bytes,43);
        return bytes;
    }

    internal static DiscoveredNode? Parse(ReadOnlySpan<byte> data, ReadOnlySpan<byte> nonce, IPAddress peer)
    {
        if (data.Length != PacketSize || !data[..8].SequenceEqual(Magic) || data[8] != 2 ||
            !data.Slice(9,16).SequenceEqual(nonce) || !Lan(peer) || data[75..].IndexOfAnyExcept((byte)0) >= 0) return null;
        var id = new Guid(data.Slice(25,16));
        var port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(41,2));
        if (id == Guid.Empty || port == 0) return null;
        return new(id,peer,port,Convert.ToHexString(data.Slice(43,32)));
    }

    internal static (IPAddress Address, IPAddress Mask)[] Interfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast &&
            n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => Lan(a.Address) && a.IPv4Mask != null)
        .Select(a => (a.Address,a.IPv4Mask!)).Distinct().Take(8).ToArray();

    /// <summary>One bounded query per local private IPv4 interface, no unicast scanning or auto-enrollment.</summary>
    public static async Task<DiscoveredNode[]> DiscoverAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var token = timeout.Token;
        var nonce = RandomNumberGenerator.GetBytes(16);
        var interfaces = Interfaces();
        var tasks = interfaces.Select(async a =>
        {
            var found = new List<DiscoveredNode>();
            try
            {
                using var udp = new UdpClient(new IPEndPoint(a.Address,0));
                udp.Client.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastInterface,a.Address.GetAddressBytes());
                udp.Client.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastTimeToLive,1);
                await udp.SendAsync(Query(nonce),new IPEndPoint(Group,Port),token);
                for (int packets=0; packets<64 && found.Count<32; packets++)
                {
                    var response = await udp.ReceiveAsync(token);
                    if (!SameSubnet(a.Address,a.Mask,response.RemoteEndPoint.Address)) continue;
                    if (Parse(response.Buffer,nonce,response.RemoteEndPoint.Address) is {} node) found.Add(node);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (SocketException) { }
            return found;
        });
        var results = await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();
        // A spoofed/conflicting identity is never silently resolved.
        return FilterCandidates(results.SelectMany(x => x));
    }

    // Discovery is unauthenticated. Reject all ambiguous identifiers, endpoint/pin
    // aliases and malformed hints rather than picking a winner; never merge trust.
    public static DiscoveredNode[] FilterCandidates(IEnumerable<DiscoveredNode> hints)
    {
        var rows=hints.Take(256).Where(n=>n.NodeId!=Guid.Empty && Lan(n.Address) &&
            n.Port is >=1 and <=65535 && n.ServerSha256 is {Length:64} &&
            n.ServerSha256.All(char.IsAsciiHexDigit))
            .Select(n=>n with { ServerSha256=n.ServerSha256.ToUpperInvariant() }).Distinct().ToArray();
        var ids=rows.GroupBy(n=>n.NodeId).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        var endpoints=rows.GroupBy(n=>(n.Address,n.Port)).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        var pins=rows.GroupBy(n=>n.ServerSha256,StringComparer.Ordinal).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.Ordinal);
        return rows.Where(n=>!ids.Contains(n.NodeId) && !endpoints.Contains((n.Address,n.Port)) &&
            !pins.Contains(n.ServerSha256)).Take(32).ToArray();
    }

    /// <summary>Optional advertisement for the specific owner-approved node only.</summary>
    public static IDisposable StartResponder(IPAddress address,Guid id,ushort port,string pin,CancellationToken stop)
    {
        var network = Interfaces().SingleOrDefault(x => x.Address.Equals(address));
        if(network.Address is null) throw new ArgumentException("LAN discovery requires a private IPv4 multicast interface.");
        var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            // Bind multicast receive socket; never add a firewall rule. No address reuse.
            udp.Client.Bind(new IPEndPoint(IPAddress.Any,Port));
            udp.JoinMulticastGroup(Group,address);
            udp.Client.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastInterface,address.GetAddressBytes());
            return new Responder(udp,address,network.Mask,id,port,pin,stop);
        }
        catch { udp.Dispose(); throw; }
    }

    private sealed class Responder : IDisposable
    {
        private readonly UdpClient _udp;
        private readonly CancellationTokenSource _stop;
        private readonly Task _run;
        internal Responder(UdpClient udp,IPAddress local,IPAddress mask,Guid id,ushort port,string pin,CancellationToken stopping)
        {
            _udp=udp; _stop=CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _run=Run(local,mask,id,port,pin,_stop.Token);
        }
        private async Task Run(IPAddress local,IPAddress mask,Guid id,ushort port,string pin,CancellationToken token)
        {
            long window=Environment.TickCount64; int sent=0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var message=await _udp.ReceiveAsync(token);
                    if (!SameSubnet(local,mask,message.RemoteEndPoint.Address) ||
                        Reply(message.Buffer,id,port,pin) is not {} packet) continue;
                    if (Environment.TickCount64-window>=60_000) { window=Environment.TickCount64; sent=0; }
                    if (sent>=64) continue;
                    sent++; // bounded response rate; reply no larger than query
                    await _udp.SendAsync(packet,message.RemoteEndPoint,token);
                }
            }
            catch (Exception ex) when(ex is SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        public void Dispose()
        {
            _stop.Cancel(); _udp.Dispose();
            _ = _run.ContinueWith(_ => _stop.Dispose(),TaskScheduler.Default);
        }
    }
}
