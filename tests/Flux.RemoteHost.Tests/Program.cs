using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;
using Flux.RemoteHost;

using RSA caKey = RSA.Create(2048);
var caReq = new CertificateRequest("CN=synthetic test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
using var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
using var server = Issue(ca, "server", true);
using var client = Issue(ca, "approved", false);
using var stranger = Issue(ca, "unapproved", false);
using RSA otherKey = RSA.Create(2048);
var otherReq = new CertificateRequest("CN=untrusted test CA", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
otherReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
otherReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
using var otherCa = otherReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
using var untrusted = Issue(otherCa, "approved hash but untrusted chain", false);
var engine = new FakeEngine();
var node = Guid.NewGuid();
await using var host = new RemoteInferenceHost(node, engine);
var config = new ManagedEngineConfig(ManagedEngineKind.LlamaCpp, "never-open", "never-load");
await RejectAsync<UnauthorizedAccessException>(() => RemoteHttpsListener.StartAsync(host, IPAddress.Parse("192.168.1.9"), 9443, server));
await RejectAsync<ArgumentException>(() => RemoteHttpsListener.StartAsync(host, IPAddress.Any, 9443, server, true));
await RejectAsync<ArgumentException>(() => RemoteHttpsListener.StartAsync(host, IPAddress.Loopback, 9443, server, true));
await RejectAsync<ArgumentException>(() => RemoteHttpsListener.StartAsync(host, IPAddress.Parse("8.8.8.8"), 9443, server, true));
host.Enable("public", engine.Info.RoomModel, config, true);
host.ApproveDevice(client, true);
host.ApproveDevice(untrusted, true);
await using var listener = await RemoteHttpsListener.StartLoopbackForTestsAsync(host, server, ca);
await RejectAsync<InvalidOperationException>(() => RemoteHttpsListener.StartLoopbackForTestsAsync(host, server, ca));
var port = listener.Endpoint.Port;
Check(listener.Endpoint.Host == "127.0.0.1", "test bound outside loopback");
var endpoint = new Uri($"https://192.168.1.9:{port}/");
HttpClient Make(X509Certificate2 cert, string? pin = null, bool omit = false)
{
    var h = RemoteNodeTransport.Create(cert, pin ?? RemoteNodeTransport.Fingerprint(server));
    if (omit) h.SslOptions.ClientCertificates!.Clear();
    var policy = h.SslOptions.CertificateChainPolicy!;
    policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
    policy.CustomTrustStore.Add(ca);
    policy.RevocationMode = X509RevocationMode.NoCheck;
    h.ConnectCallback = async (_, ct) =>
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct); return new NetworkStream(socket, true); }
        catch { socket.Dispose(); throw; }
    };
    return new HttpClient(h) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(15) };
}
var hash = RemoteNodeTransport.Fingerprint(client);
using var approved = Make(client);
Check((await RemoteNodeProtocol.StatusAsync(approved, node, hash, default)).Single() == "public", "real status");
using var usageLink = Make(client);
var initialUsage = await RemoteNodeProtocol.TelemetryAsync(usageLink,node,hash,default);
Check(initialUsage.ModelId == "public" && initialUsage.ActiveRequests == 0 && initialUsage.QueuedRequests == 0,
    "idle aggregate telemetry");
using (var unrelated = Make(stranger))
    await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.TelemetryAsync(unrelated,node,
        RemoteNodeTransport.Fingerprint(stranger),default));
using (var wrong = Make(client, new string('A', 64)))
    await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.StatusAsync(wrong, node, hash, default));
using (var bad = Make(stranger))
    await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.StatusAsync(bad, node, RemoteNodeTransport.Fingerprint(stranger), default));
using (var untrustedLink = Make(untrusted))
    await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.StatusAsync(untrustedLink, node, RemoteNodeTransport.Fingerprint(untrusted), default));
using (var missing = Make(client, omit: true))
    await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.StatusAsync(missing, node, hash, default));

byte[] status = JsonSerializer.SerializeToUtf8Bytes(new { nodeId = node, requestId = Guid.NewGuid() });
byte[] Turn(string alias, int tokens) => JsonSerializer.SerializeToUtf8Bytes(new {
    nodeId = node, requestId = Guid.NewGuid(), model = alias, maxTokens = tokens, goal = "mock prompt",
    round = 1, isModerator = false, name = "worker", role = "review", decisionMode = "UserApproval",
    history = Array.Empty<object>(), sessionContext = Array.Empty<object>()
});
async Task Expect(int code, string route, byte[] body, Action<HttpRequestMessage>? edit = null)
{
    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint + route) { Content = new ByteArrayContent(body) };
    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    edit?.Invoke(req);
    using var rsp = await approved.SendAsync(req);
    Check((int)rsp.StatusCode == code, $"{route}: expected {code}, got {rsp.StatusCode}");
    if(code != 200) Check((await rsp.Content.ReadAsByteArrayAsync()).Length == 0, "error leaked response");
}
await Expect(200, "nflux/v1/status", status, r => r.Headers.TryAddWithoutValidation("X-Client-Certificate", "spoof"));
await Expect(409, "nflux/v1/status", status);
await Expect(409, "nflux/v1/telemetry", status);
await Expect(400, "nflux/v1/telemetry", Turn("public",768));
await Expect(404, "nflux/v1/status?x=1", status);
await Expect(404, "nflux/v1/command", status);
await Expect(404, "nflux/v1/status", status, r => r.Method = HttpMethod.Get);
await RejectAsync<HttpRequestException>(() => Expect(404, "nflux/v1/status", status, r => r.Headers.Host = "spoof:1234"));
await Expect(415, "nflux/v1/status", status, r => r.Content!.Headers.ContentEncoding.Add("gzip"));
await Expect(413, "nflux/v1/status", new byte[128 * 1024+1]);
await Expect(403, "nflux/v1/infer", Turn("wrong", 768));
await Expect(400, "nflux/v1/infer", Turn("public", 999));
Check(engine.Count == 0, "bad request invoked inference");
await Expect(200, "nflux/v1/infer", Turn("public", 768));
Check(engine.Count == 1, "valid request missed inference");
var turn = new RoomTurnRequest("mock prompt", new RoomMember(Guid.NewGuid(), "worker", "public", "review"),
    [], false, 1, RoomDecisionMode.UserApproval);
Check(await RemoteNodeProtocol.InferAsync(approved, node, hash, turn, default) == "mock result", "real protocol response");
Check(engine.Count == 2, "production client inference missed engine");
engine.Block = true;
using var cancelling = new CancellationTokenSource();
var pending = approved.PostAsync("nflux/v1/infer", JsonContent(Turn("public", 768)), cancelling.Token);
await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
var runningUsage = await RemoteNodeProtocol.TelemetryAsync(usageLink,node,hash,default);
Check(runningUsage.ActiveRequests == 1 && runningUsage.QueuedRequests == 0 &&
    runningUsage.ModelId == "public" && engine.Count == 3, "telemetry must work while inference is busy without invoking it");
cancelling.Cancel();
await RejectAsync<OperationCanceledException>(() => pending);
await engine.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
await host.RevokeDeviceAsync(client).WaitAsync(TimeSpan.FromSeconds(5));
await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.StatusAsync(approved, node, hash, default));
host.ApproveDevice(client, true);
engine.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
engine.Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
var active = approved.PostAsync("nflux/v1/infer", JsonContent(Turn("public", 768)));
await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(12));
await engine.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
try
{
    using var revokedResponse = await active;
    Check(!revokedResponse.IsSuccessStatusCode && (await revokedResponse.Content.ReadAsByteArrayAsync()).Length == 0,
        "shutdown returned an approved inference result");
}
catch (HttpRequestException) { /* Connection aborted before the empty rejecting response. */ }
await listener.StopAsync();
await RejectAsync<HttpRequestException>(() => RemoteNodeProtocol.StatusAsync(approved, node, hash, default));
Console.WriteLine("PASS real loopback TLS: approved pin/status/infer/active telemetry, wrong pin/missing/unknown cert, spoof header, wrong route/host, replay, oversized and malformed request, wrong alias, disconnect, revoke, shutdown");

await SessionHandoffTests.Run(ca,server,client,stranger).WaitAsync(TimeSpan.FromSeconds(35));

static HttpContent JsonContent(byte[] body)
{
    var content = new ByteArrayContent(body);
    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    return content;
}
static X509Certificate2 Issue(X509Certificate2 ca, string name, bool server)
{
    using RSA key = RSA.Create(2048);
    var req = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, false));
    if(server)
    {
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Parse("192.168.1.9"));
        req.CertificateExtensions.Add(san.Build());
    }
    using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
    return cert.CopyWithPrivateKey(key);
}
static async Task RejectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new Exception("expected " + typeof(T).Name);
}
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class FakeEngine : IManagedEngineCommands
{
    internal ManagedEngineInfo Info = new(ManagedEngineKind.LlamaCpp, "internal", $"managed:{Guid.NewGuid():N}", 12345);
    internal int Count, Active;
    public ManagedEngineUsage? Usage() => new(Info.RoomModel,Volatile.Read(ref Active),0);
    internal bool Block;
    internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManagedEngineInfo Status() => Info;
    public async Task<string> RunAsync(RoomTurnRequest turn, bool approved, CancellationToken ct = default)
    {
        if (!approved || turn.Speaker.Model != Info.RoomModel) throw new Exception("unapproved inference");
        Interlocked.Increment(ref Count);
        Interlocked.Increment(ref Active);
        try
        {
            if (Block)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { Cancelled.TrySetResult(); }
            }
            return "mock result";
        }
        finally { Interlocked.Decrement(ref Active); }
    }
    public IReadOnlyList<ManagedEngineDescriptor> List() => throw new NotSupportedException();
    public Task<ManagedEngineInfo> StartAsync(ManagedEngineConfig config, bool approved, CancellationToken ct = default)
        => throw new NotSupportedException();
    public Task StopAsync(string expectedRoomModel) => throw new NotSupportedException();
}
