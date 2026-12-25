using System.Text.Json;
using Flux.Cli;
using Flux.Core.Rooms;

// The entry point always speaks UTF-8. Initialize the test harness before
// replacing Console streams with in-memory inputs/outputs on Windows.
Console.InputEncoding = new System.Text.UTF8Encoding(false);
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var root = Path.Combine(AppContext.BaseDirectory, $"cli-tests-{Guid.NewGuid():N}");
try
{
    await Smoke().WaitAsync(TimeSpan.FromSeconds(30));
    await EngineSessionTests.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

async Task Smoke()
{
    var help = await Command("help");
    Check(help.Contains("room resume") && help.Contains("room approve"), "help");
    await Command("engine start", 2);
    await Command("room start --api-key private-detail", 2);
    var adapters = (await Json("engine list")).GetProperty("adapters").EnumerateArray().ToArray();
    Check(adapters.Select(x => x.GetProperty("kind").GetString()).SequenceEqual(
        new[] { "LlamaCpp", "Flm", "MlxLm" }), "exact adapter list");
    Check(!(await Json("engine status")).GetProperty("running").GetBoolean(), "unexpected engine");
    Check(!Directory.Exists(root), "help/invalid command/engine query initialized profile");
    using (var engineLease = CliApplication.AcquireLease(root, "engine.lock"))
    {
        bool blocked = false;
        try { using var otherLease = CliApplication.AcquireLease(root, "engine.lock"); }
        catch (IOException) { blocked = true; }
        Check(blocked, "duplicate CLI engine lease");
    }
    Check((await Json("status")).GetProperty("projects").GetInt32() == 1, "initial profile");
    var first = (await Json("list")).GetProperty("projects")[0];
    var other = first.GetProperty("sessions")[0].GetProperty("id").GetGuid();
    var created = await Json("project create smoke");
    var pid = created.GetProperty("projectId").GetGuid();
    var sid = created.GetProperty("sessionId").GetGuid();
    Check((await Json("project list")).GetProperty("projects").GetArrayLength() == 2, "project persistence");
    Check((await Json($"room status {pid}")).GetProperty("phase").GetString() == "Idle", "room idle");
    await Command($"room start {pid} {other} 0", 3, "wrong session");
    await Command($"room start {pid} {sid} 0", 2, new string('x', 32001));
    var proposed = await Json($"room start {pid} {sid} 0", "first goal");
    Check(proposed.GetProperty("phase").GetString() == "AwaitingUser" &&
        proposed.GetProperty("finalDecision").ValueKind == JsonValueKind.Null, "auto-approved");
    var old = proposed.GetProperty("proposalId").GetGuid();
    await Command($"room approve {pid} {sid} 1 {Guid.NewGuid()}", 3);
    await Command($"room cancel {pid} {sid} 0", 3);
    await Command($"room approve {pid} {other} 1 {old}", 3);
    var revised = await Json($"room revise {pid} {sid} 1", "new goal");
    Check(revised.GetProperty("revision").GetInt32() == 2, "revision");
    await Command($"room approve {pid} {sid} 2 {old}", 3);
    await Command($"room cancel {pid} {sid} 2");
    var retry = await Json($"room resume {pid} {sid} 2");
    var proposal = retry.GetProperty("proposalId").GetGuid();
    var approved = await Json($"room approve {pid} {sid} 3 {proposal}");
    Check(approved.GetProperty("phase").GetString() == "Completed", "approval");
    await Command($"room override {pid} {sid} 3", 3, "stale decision");
    var decision = approved.GetProperty("decisionId").GetGuid();
    var final = await Json($"room override {pid} {sid} 3 {decision}", "manual");
    Check(final.GetProperty("finalDecision").GetString() == "manual", "manual decision");
    await Command($"room override {pid} {sid} 3 {decision}", 3, "stale again");
    Console.WriteLine("PASS CLI profile, projects, room revision, approval, cancel, resume and override");

    using var stop = new CancellationTokenSource();
    var running = Command($"room start {pid} {sid} 3", 130, "stop now", stop.Token);
    try { await Command("status", 4); }
    finally { stop.Cancel(); }
    await running;
    Check((await Json($"room status {pid}")).GetProperty("phase").GetString() == "Cancelled", "interrupt");

    var path = Path.Combine(root, "cli-rooms.json");
    var rooms = new RoomService(path);
    await rooms.StartAsync(pid, sid, "mock timeout", new FakeTimeout());
    var failed = await Json($"room status {pid}");
    var id = failed.GetProperty("failureId").GetGuid();
    await Command($"room resume {pid} {sid} 5", 3);
    await Command($"room resume {pid} {sid} 5 {Guid.NewGuid()}", 3);
    var resumed = await Json($"room resume {pid} {sid} 5 {id}");
    Check(resumed.GetProperty("revision").GetInt32() == 5 &&
        resumed.GetProperty("phase").GetString() == "AwaitingUser", "wrong failure recovery");
    await Command($"room cancel {pid} {sid} 5");
    rooms = new RoomService(path);
    var config = rooms.Snapshot(pid).Config;
    rooms.Configure(pid, config with { Members = config.Members.Select(m => m with { Model = "other" }).ToArray() });
    await Command($"room start {pid} {sid} 5", 3, "must not run");
    Check(new RoomService(path).Snapshot(pid).Revision == 5, "non-demo fallback");
    Console.WriteLine("PASS CLI profile lock, cancellation, failure ID and refusal of non-demo room");
}

async Task<JsonElement> Json(string command, string input = "")
{
    using var doc = JsonDocument.Parse(await Command(command, 0, input));
    return doc.RootElement.Clone();
}

async Task<string> Command(string command, int expected = 0, string input = "", CancellationToken ct = default)
{
    using var stdout = new StringWriter();
    using var stderr = new StringWriter();
    using var stdin = new StringReader(input);
    string[] argv = ["--data-dir", root, .. command.Split(' ')];
    int code;
    if (ct.CanBeCanceled)
        code = await CliApplication.RunAsync(argv, stdin, stdout, stderr, ct);
    else
    {
        var original = (Console.In, Console.Out, Console.Error);
        try
        {
            Console.SetIn(stdin);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            code = await CliEntryPoint.Main(argv);
        }
        finally
        {
            Console.SetIn(original.In);
            Console.SetOut(original.Out);
            Console.SetError(original.Error);
        }
    }
    Check(code == expected, $"expected {expected}, got {code} ({command.Split(' ')[0]})");
    Check(!stdout.ToString().Contains("private-detail") && !stderr.ToString().Contains("private-detail"), "raw data leaked");
    return stdout.ToString();
}

static void Check(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
}

internal sealed class FakeTimeout : IChatRoomProvider
{
    public string Name => "mock";
    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct) =>
        request.IsModerator ? throw new TimeoutException("private-detail") : Task.FromResult("member");
}
