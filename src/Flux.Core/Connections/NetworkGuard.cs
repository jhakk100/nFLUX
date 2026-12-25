using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Flux.Core.Connections;

/// <summary>Shared transports; external DNS is resolved once and the checked public IP is connected directly.</summary>
internal static class NetworkGuard
{
    internal const int MaxApiBytes = 512 * 1024;
    internal static readonly HttpClient LocalClient = NewClient(CreateHandler(false));
    internal static readonly HttpClient PublicClient = NewClient(CreateHandler(true));

    internal static HttpClient NewClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    private static SocketsHttpHandler CreateHandler(bool publicOnly) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        MaxConnectionsPerServer = 4,
        ConnectCallback = publicOnly ? ConnectPublicAsync : ConnectLocalAsync
    };

    internal static bool IsLoopback(Uri uri) => uri.Host is "localhost" or "127.0.0.1" or "[::1]";

    internal static Uri ApiBase(string address, bool allowExternal)
    {
        var uri = Parse(address, allowQuery: false);
        if (IsLoopback(uri))
        {
            if (uri.AbsolutePath.TrimEnd('/') is not ("" or "/v1" or "/v1/chat/completions"))
                throw new ArgumentException("로컬 API 주소는 /v1 또는 /v1/chat/completions 형식으로 입력하세요.");
            return NormalizeLocal(uri, "/v1/");
        }

        if (!allowExternal || uri.Scheme != "https")
            throw new ArgumentException("외부 API는 HTTPS 주소와 명시적인 외부 연결 동의가 필요합니다.");
        ValidatePublicHost(uri);
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.Ordinal))
            path = path[..^"/chat/completions".Length];
        if (path.Length == 0) path = "/v1";
        return new UriBuilder(uri) { Path = path + "/" }.Uri;
    }

    internal static Uri PublicWeb(string address)
    {
        var uri = Parse(address, allowQuery: true);
        if ((uri.Scheme == "http" && uri.Port != 80) || (uri.Scheme == "https" && uri.Port != 443))
            throw new ArgumentException("웹 읽기는 일반 HTTP/HTTPS 포트(80/443)만 허용합니다.");
        ValidatePublicHost(uri);
        return uri;
    }

    internal static Uri LocalMcp(string address)
    {
        var uri = Parse(address, allowQuery: false);
        if (!IsLoopback(uri)) throw new ArgumentException("이 PC의 loopback MCP 주소만 지원합니다.");
        if (uri.AbsolutePath == "/") throw new ArgumentException("MCP 경로를 포함하세요. 예: http://127.0.0.1:8000/mcp");
        return NormalizeLocal(uri, uri.AbsolutePath);
    }

    private static Uri Parse(string address, bool allowQuery)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 2048 ||
            !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || (!allowQuery && uri.Query.Length != 0))
            throw new ArgumentException("사용자 정보나 프래그먼트가 없는 유효한 HTTP(S) 주소를 입력하세요.");
        return uri;
    }

    private static Uri NormalizeLocal(Uri uri, string path) =>
        new UriBuilder(uri) { Host = uri.Host == "[::1]" ? "[::1]" : (uri.Scheme == "https" ? uri.Host : "127.0.0.1"), Path = path }.Uri;

    private static void ValidatePublicHost(Uri uri)
    {
        var host = uri.IdnHost.Trim('[', ']').TrimEnd('.');
        if (IsLoopback(uri) || !host.Contains('.') && !host.Contains(':') ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("공개 인터넷 주소만 허용합니다.");
        if (IPAddress.TryParse(host, out var ip) && !IsPublic(ip))
            throw new ArgumentException("사설·로컬·예약 IP 주소 접근은 차단됩니다.");
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // Unspecified, private, loopback, shared carrier space, link-local, documentation,
            // benchmark, IETF special-use, deprecated relay, multicast and reserved ranges.
            return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224 &&
                !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
                !(b[0] == 169 && b[1] == 254) &&
                !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && (b[2] == 0 || b[2] == 2) || b[1] == 88 && b[2] == 99)) &&
                !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || b[1] == 51 && b[2] == 100)) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId != 0) return false;
        // Only global unicast; deny special purpose, documentation and IPv4 transition ranges.
        return (b[0] & 0xe0) == 0x20 &&
               !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 0x02 || b[2] == 0x0d && b[3] == 0xb8)) &&
               !(b[0] == 0x20 && b[1] == 0x02) &&
               !(b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0);
    }

    private static ValueTask<Stream> ConnectLocalAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        if (host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new HttpRequestException("Local-only connection refused.");
        var ips = host == "::1" ? new[] { IPAddress.IPv6Loopback } :
            host == "localhost" ? new[] { IPAddress.Loopback, IPAddress.IPv6Loopback } : new[] { IPAddress.Loopback };
        return ConnectAddressesAsync(ips, context.DnsEndPoint.Port, ct);
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var ips = IPAddress.TryParse(host, out var direct) ? new[] { direct } :
            await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        // Mixed public/private answers are rejected entirely, including DNS rebinding.
        if (ips.Length == 0 || ips.Any(i => !IsPublic(i)))
            throw new HttpRequestException("Non-public DNS address refused.");
        return await ConnectAddressesAsync(ips, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
    }

    private static async ValueTask<Stream> ConnectAddressesAsync(IEnumerable<IPAddress> ips, int port, CancellationToken ct)
    {
        foreach (var ip in ips)
        {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection unavailable.");
    }

    internal sealed class ResponseTooLargeException() : InvalidOperationException("응답 크기 제한을 초과했습니다.") { }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new ResponseTooLargeException();
        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = await input.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) break;
            if (buffer.Length + n > maxBytes) throw new ResponseTooLargeException();
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    internal static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var hint = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "인증 및 서비스 접근 권한을 확인하세요.",
            HttpStatusCode.NotFound => "서버 경로 또는 모델 ID를 확인하세요.",
            HttpStatusCode.BadRequest => "요청 형식과 모델 호환성을 확인하세요.",
            HttpStatusCode.TooManyRequests => "요청 한도를 확인한 후 다시 시도하세요.",
            _ => "서버 상태를 확인하세요."
        };
        // Never surface upstream headers, bodies, URLs or exception details in app state.
        throw new InvalidOperationException($"서버 요청 실패 (HTTP {(int)response.StatusCode}). {hint}");
    }

    internal static string SafeText(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return new string(text.Where(c => c is '\n' or '\r' or '\t' || !char.IsControl(c)).Take(max).ToArray());
    }
}
