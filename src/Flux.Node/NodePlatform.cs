using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Flux.Core.RemoteNodes;
using Flux.RemoteHost;

namespace Flux.Node;

// Only the console entry point constructs the production platform. No test switches in argv.
internal interface INodePlatform
{
    X509Certificate2 OpenServer(NodeOptions options);
    byte[] ReadClientDer(string path);
    bool Trusted(X509Certificate2 certificate, string purpose);
    Task<Func<Task>> ListenAsync(RemoteInferenceHost host, NodeOptions options,
        X509Certificate2 server, CancellationToken ct);
}

internal sealed class NodePlatform : INodePlatform
{
    public X509Certificate2 OpenServer(NodeOptions options)
    {
        // Inspect local interface assignments only. Never probe peers or resolve a host name.
        if (!NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up &&
            n.GetIPProperties().UnicastAddresses.Any(ip => ip.Address.Equals(options.Address))))
            throw new InvalidOperationException();

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var all = store.Certificates;
        try
        {
            var selected = all.Cast<X509Certificate2>().Single(c =>
                c.GetCertHashString(HashAlgorithmName.SHA256) == options.ServerPin && c.HasPrivateKey);
            return new X509Certificate2(selected);
        }
        finally
        {
            foreach (var cert in all) cert.Dispose();
        }
    }

    public byte[] ReadClientDer(string path)
    {
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new ArgumentException();
        var file = new FileInfo(path);
        for (FileSystemInfo? item = file; item != null; item = item is FileInfo f ? f.Directory : ((DirectoryInfo)item).Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException();
        // Reject empty, oversized and non-regular-looking paths before opening. On Unix a FIFO's
        // length is zero and opening it synchronously would wait indefinitely for a writer.
        // The existing post-open size check is still required for the owner-controlled local path.
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0 ||
            file.Length is <= 0 or > 65536) throw new ArgumentException();
        using var stream = file.OpenRead();
        if (!stream.CanSeek || stream.Length is <= 0 or > 65536) throw new ArgumentException();
        var der = new byte[checked((int)stream.Length)];
        stream.ReadExactly(der);
        if (stream.ReadByte() != -1) throw new ArgumentException();
        return der;
    }

    public bool Trusted(X509Certificate2 certificate, string purpose)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.System;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(purpose));
        return chain.Build(certificate);
    }

    public async Task<Func<Task>> ListenAsync(RemoteInferenceHost host, NodeOptions options,
        X509Certificate2 server, CancellationToken ct)
    {
        var listener = await RemoteHttpsListener.StartAsync(host, options.Address, options.Port,
            server, userApproved: true, ct: ct);
        IDisposable? discovery = null;
        try
        {
            if (options.Discover) discovery = RemoteDiscovery.StartResponder(options.Address,options.Id,
                checked((ushort)options.Port),options.ServerPin,ct);
            // Discovery stops first; HTTPS stop revokes grants and drains inference.
            return async () =>
            {
                try { discovery?.Dispose(); }
                finally { await listener.StopAsync(); }
            };
        }
        catch
        {
            discovery?.Dispose();
            await listener.StopAsync();
            throw;
        }
    }
}

internal static class NodeIdentity
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1", ClientAuth = "1.3.6.1.5.5.7.3.2";

    internal static X509Certificate2 ReadClient(NodeOptions options, INodePlatform platform)
    {
        var der = platform.ReadClientDer(options.ClientDer);
        if (der.Length is 0 or > 65536 || Convert.ToHexString(SHA256.HashData(der)) != options.ClientPin ||
            X509Certificate2.GetCertContentType(der) != X509ContentType.Cert)
            throw new CryptographicException();
        var certificate = new X509Certificate2(der);
        if (!certificate.HasPrivateKey && certificate.RawData.AsSpan().SequenceEqual(der)) return certificate;
        certificate.Dispose();
        throw new CryptographicException();
    }

    internal static void Validate(NodeOptions options, INodePlatform platform,
        X509Certificate2 server, X509Certificate2 client)
    {
        if (!server.HasPrivateKey || server.GetCertHashString(HashAlgorithmName.SHA256) != options.ServerPin ||
            client.GetCertHashString(HashAlgorithmName.SHA256) != options.ClientPin ||
            server.GetPublicKey().AsSpan().SequenceEqual(client.GetPublicKey()) ||
            !server.MatchesHostname(options.Address.ToString(), allowWildcards: false, allowCommonName: false) ||
            !ValidLeaf(server, ServerAuth) || !ValidLeaf(client, ClientAuth) ||
            !platform.Trusted(server, ServerAuth) || !platform.Trusted(client, ClientAuth))
            throw new CryptographicException();
    }

    private static bool ValidLeaf(X509Certificate2 cert, string purpose)
    {
        var usage = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        return cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now &&
            !cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority) &&
            usage != null && usage.EnhancedKeyUsages.Count == 1 && usage.EnhancedKeyUsages[0].Value == purpose;
    }
}
