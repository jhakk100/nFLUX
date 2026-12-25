using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Flux.Core;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;

namespace Flux.Desktop;

public sealed record RemoteIdentity(string Name, string Sha256);

// The UI and headless fixtures receive only public identity labels and fingerprints.
public interface IRemoteDevices : IDisposable
{
    RemoteNodeInfo Register(Guid nodeId,string name,string endpoint,string serverCertificateSha256);
    RemoteNodeInfo[] List();
    Task<DiscoveredNode[]> DiscoverAsync(CancellationToken ct = default) => Task.FromResult(Array.Empty<DiscoveredNode>());
    RemoteIdentity[] ListCertificates();
    void Enable(Guid nodeId,string clientSha256,bool userApproved = false);
    void Disable(Guid nodeId);
    void Remove(Guid nodeId);
    Task<RemoteNodeInfo> CheckAsync(Guid nodeId,CancellationToken ct = default);
    Task<RemoteNodeInfo> RefreshTelemetryAsync(Guid nodeId, bool userApproved = false, CancellationToken ct = default) =>
        Task.FromResult(List().Single(n => n.NodeId == nodeId));
    Task<RemoteNodeInfo> RefreshDeviceAsync(Guid nodeId, bool userApproved = false, CancellationToken ct = default) =>
        Task.FromResult(List().Single(n => n.NodeId == nodeId));
    Task<SessionHandoff> FetchSessionAsync(Guid nodeId,Guid sessionId,string headSha256,bool userApproved=false,
        CancellationToken ct=default) => Task.FromException<SessionHandoff>(new NotSupportedException());
    IChatRoomProvider CreateRoomProvider(IReadOnlyDictionary<Guid,RemoteModelTarget> targets,bool userApproved = false);
}

internal sealed class RemoteDevices : IRemoteDevices
{
    private readonly RemoteNodeRegistry _registry = new();
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    public RemoteNodeInfo Register(Guid nodeId,string name,string endpoint,string serverCertificateSha256) =>
        _registry.Register(nodeId,name,endpoint,serverCertificateSha256);
    public RemoteNodeInfo[] List() => _registry.List();
    public Task<DiscoveredNode[]> DiscoverAsync(CancellationToken ct = default) => RemoteDiscovery.DiscoverAsync(ct);
    public void Disable(Guid nodeId) => _registry.Disable(nodeId);
    public void Remove(Guid nodeId) => _registry.Remove(nodeId);
    public Task<RemoteNodeInfo> CheckAsync(Guid nodeId,CancellationToken ct = default) =>
        _registry.CheckAsync(nodeId,ct);
    public Task<RemoteNodeInfo> RefreshTelemetryAsync(Guid nodeId, bool userApproved = false, CancellationToken ct = default) =>
        _registry.RefreshTelemetryAsync(nodeId,userApproved,ct);
    public Task<RemoteNodeInfo> RefreshDeviceAsync(Guid nodeId, bool userApproved = false, CancellationToken ct = default) =>
        _registry.RefreshDeviceAsync(nodeId,userApproved,ct);
    public Task<SessionHandoff> FetchSessionAsync(Guid nodeId,Guid sessionId,string headSha256,bool userApproved=false,
        CancellationToken ct=default) => _registry.FetchSessionAsync(nodeId,sessionId,headSha256,userApproved,ct);
    public IChatRoomProvider CreateRoomProvider(IReadOnlyDictionary<Guid,RemoteModelTarget> targets,bool userApproved = false) =>
        _registry.CreateRoomProvider(targets,userApproved);
    public void Dispose() => _registry.Dispose();

    private static IEnumerable<X509Certificate2> ClientIdentities()
    {
        using var store = new X509Store(StoreName.My,StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var certificates = store.Certificates;
        try
        {
            foreach (var certificate in certificates)
            {
                if (!certificate.HasPrivateKey || certificate.NotBefore > DateTime.Now || certificate.NotAfter <= DateTime.Now)
                    continue;
                if (!certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                    .SelectMany(extension => extension.EnhancedKeyUsages.Cast<Oid>())
                    .Select(oid => oid.Value).SequenceEqual(new[] { ClientAuth })) continue;
                if (certificate.Extensions.OfType<X509KeyUsageExtension>().Any(extension =>
                        !extension.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))) continue;
                yield return certificate;
            }
        }
        finally { foreach (var certificate in certificates) certificate.Dispose(); }
    }

    public RemoteIdentity[] ListCertificates() => ClientIdentities().Select(cert =>
        new RemoteIdentity(cert.GetNameInfo(X509NameType.SimpleName,false),
            cert.GetCertHashString(HashAlgorithmName.SHA256))).DistinctBy(x => x.Sha256).ToArray();

    public void Enable(Guid nodeId,string clientSha256,bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        foreach (var cert in ClientIdentities())
        {
            if (!string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256),clientSha256,StringComparison.Ordinal)) continue;
            using var chain = new X509Chain();
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuth));
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            if (!chain.Build(cert)) throw new CryptographicException();
            _registry.Enable(nodeId,cert,userApproved:true);
            return;
        }
        throw new CryptographicException();
    }
}

internal static class RemoteReference
{
    public static bool IsRemote(string value) => value.StartsWith("remote:",StringComparison.OrdinalIgnoreCase);
    public static string Encode(RemoteModelTarget target) => $"remote:{target.NodeId:N}:{target.ModelId}";
    public static RemoteModelTarget? Decode(string value)
    {
        if (!IsRemote(value)) return null;
        var parts = value.Split(':');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[1],"N",out var id) || id == Guid.Empty ||
            parts[2].Length is < 1 or > 80 || !char.IsAsciiLetterOrDigit(parts[2][0]) ||
            parts[2].Contains("..",StringComparison.Ordinal) ||
            !parts[2].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return null;
        return new RemoteModelTarget(id,parts[2]);
    }
}

/// <summary>Routes already-resolved room models. A remote reference can never use the local branch.</summary>
public sealed class RemoteRoomRouter(IChatRoomProvider local,IChatRoomProvider? remote,
    IReadOnlyDictionary<Guid,RemoteModelTarget> targets) : IChatRoomProvider, IDisposable
{
    private readonly Dictionary<Guid,RemoteModelTarget> _targets = new(targets);
    private bool _disposed;
    public string Name => _targets.Count == 0 ? local.Name : "LIVE · nflux";
    public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        cancellationToken.ThrowIfCancellationRequested();
        var model = request.Speaker.Model;
        if (_targets.TryGetValue(request.Speaker.Id,out var target))
        {
            if (remote == null || RemoteReference.Decode(model) != target) throw InvalidTarget();
            return remote.RespondAsync(request with { Speaker = request.Speaker with { Model = target.ModelId } },cancellationToken);
        }
        if (RemoteReference.IsRemote(model)) throw InvalidTarget();
        return local.RespondAsync(request,cancellationToken);
    }
    private static InvalidOperationException InvalidTarget() => new(Localization.UiLocale.F(
        "참여자의 원격 모델 승인이 일치하지 않습니다.","The remote model does not match the approved participant route."));
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        (local as IDisposable)?.Dispose();
        if (!ReferenceEquals(remote,local)) (remote as IDisposable)?.Dispose();
    }
}
