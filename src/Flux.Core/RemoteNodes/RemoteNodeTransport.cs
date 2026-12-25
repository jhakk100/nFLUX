using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Flux.Core.RemoteNodes;

internal static class RemoteNodeTransport
{
    internal static Uri ValidateEndpoint(string address)
    {
        // Only a canonical numeric authority. Never resolve names or accept normalized
        // path components, alternate IPv4 encodings, scoped IPv6 or embedded credentials.
        if (string.IsNullOrEmpty(address) || address.Length > 128 ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port < 1 || !IPAddress.TryParse(uri.IdnHost, out var ip) || !IsPrivate(ip))
            throw new ArgumentException("승인할 사설망 또는 Tailscale IP의 HTTPS 주소를 입력하세요.");
        var host = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
        var canonical = $"https://{host}:{uri.Port}";
        if (address != canonical && address != canonical + "/" &&
            !(uri.Port == 443 && (address == $"https://{host}" || address == $"https://{host}/")))
            throw new ArgumentException("기기 주소에 IP와 포트만 지정하세요.");
        return new Uri(canonical + "/");
    }

    internal static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length == 4)
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and <= 127);
        // Tailscale IPv6 ULA range, no scope or IPv4-mapped variants.
        return address.ScopeId == 0 && b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 &&
            b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
    }

    internal static string Fingerprint(X509Certificate certificate) =>
        certificate.GetCertHashString(HashAlgorithmName.SHA256);

    internal static SocketsHttpHandler Create(X509Certificate2 certificate, string pin)
    {
        var local = Fingerprint(certificate);
        return new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5), MaxConnectionsPerServer = 1,
            MaxResponseHeadersLength = 8, MaxResponseDrainSize = 0,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificates = new X509CertificateCollection { certificate },
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.Offline
                },
                RemoteCertificateValidationCallback = (_, remote, _, errors) =>
                    errors == SslPolicyErrors.None && remote != null && Fingerprint(remote) == pin
            },
            // A server that never asks for the client certificate must not receive a prompt.
            PlaintextStreamFilter = (context, _) =>
            {
                if (context.PlaintextStream is not SslStream ssl || !ssl.IsEncrypted || !ssl.IsSigned ||
                    !ssl.IsMutuallyAuthenticated || ssl.LocalCertificate is not { } sent ||
                    Fingerprint(sent) != local || ssl.RemoteCertificate is not { } peer || Fingerprint(peer) != pin)
                    throw new AuthenticationException("기기 상호 인증에 실패했습니다.");
                return ValueTask.FromResult<Stream>(ssl);
            }
        };
    }
}
