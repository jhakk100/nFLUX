using Flux.Core.Connections;
using Flux.Core.Rooms;

var temp = Path.GetTempPath();
if (OperatingSystem.IsMacOS() && (temp.StartsWith("/var/") || temp.StartsWith("/tmp/"))) temp = "/private" + temp;
var folder = Directory.CreateTempSubdirectory("nflux-managed-");
var root = Path.Combine(temp, folder.Name);
try
{
    var file = Path.Combine(root, "flm.exe");
    File.WriteAllBytes(file, [0x4d, 0x5a, 0, 0]); // Inert header for production path validation.
    var config = new ManagedEngineConfig(ManagedEngineKind.Flm, file, MockRuntime.Tag);
    var runtime = new MockRuntime();
    await using var engine = new ManagedLocalEngine(runtime, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(5));
    IManagedEngineCommands commands = new ManagedEngineCommands(engine);
    using var blocked = new UnexpectedRoute();
    using var registry = new ApiConnectionRegistry(Path.Combine(root, "registry.json"), blocked);
    using var detached = new RegisteredRoomProvider(registry, blocked, liveEnabled: true);
    using var room = new RegisteredRoomProvider(registry, blocked, liveEnabled: true) { ManagedEngine = engine };

    async Task RejectReference(string model)
    {
        var before = (runtime.Starts, runtime.Requests, runtime.Kills);
        var turn = Turn(model);
        await Reject<InvalidOperationException>(() => room.RespondAsync(turn, default));
        await Reject<InvalidOperationException>(() => commands.RunAsync(turn, approved: true));
        Check(before == (runtime.Starts, runtime.Requests, runtime.Kills) && blocked.Calls == 0,
            "invalid reference triggered a side effect");
    }

    Check(commands.Status() is null, "initial status");
    await Reject<UnauthorizedAccessException>(() => commands.StartAsync(config, approved: false));
    Check(runtime.Starts == 0 && runtime.Requests == 0, "unapproved startup");
    await RejectReference($"managed:{Guid.NewGuid():N}");

    var starting = commands.StartAsync(config, approved: true);
    await Task.WhenAny(starting, runtime.Probing.Task).WaitAsync(TimeSpan.FromSeconds(12));
    if (starting.IsCompleted) await starting;
    Check(!starting.IsCompleted && commands.Status() is null, "published before readiness");
    runtime.Ready.SetResult();
    var first = await starting;
    Check(commands.Status() == first && runtime.Posts == 0, "ready without inference");
    var original = Turn(first.RoomModel);
    var requests = runtime.Requests;
    await Reject<UnauthorizedAccessException>(() => commands.RunAsync(original, approved: false));
    await Reject<InvalidOperationException>(() => detached.RespondAsync(original, default));
    Check(runtime.Requests == requests && blocked.Calls == 0, "unapproved or detached inference");
    Check(await commands.RunAsync(original, approved: true) == "OK" && runtime.Posts == 1, "approved run");

    runtime.Resident = false;
    await Reject<InvalidOperationException>(() => room.RespondAsync(original, default));
    Check(runtime.Posts == 1, "unloaded model received inference");
    runtime.Resident = true;
    await commands.StopAsync(first.RoomModel);
    Check(commands.Status() is null && runtime.Kills == 1, "stop");
    await RejectReference(first.RoomModel);

    var second = await commands.StartAsync(config, approved: true);
    Check(first.ModelId == second.ModelId && first.Port == second.Port && first.RoomModel != second.RoomModel,
        "restarting the same model must rotate the room reference");
    await RejectReference(first.RoomModel);
    await Reject<InvalidOperationException>(() => commands.StopAsync(first.RoomModel));
    Check(commands.Status() == second && runtime.Kills == 1, "stale stop affected new engine");
    Check(await room.RespondAsync(Turn(second.RoomModel), default) == "OK" && runtime.Posts == 2, "current room");
    runtime.Crashed = true;
    Check(commands.Status() is null, "unexpected exit");
    await RejectReference(second.RoomModel);
    Console.WriteLine("PASS managed engine consent, lifecycle and room reference isolation");
}
finally { folder.Delete(recursive: true); }

static RoomTurnRequest Turn(string model) => new("fixture", new RoomMember(Guid.NewGuid(), "author", model, "review"),
    Array.Empty<RoomMessage>(), false, 1, RoomDecisionMode.UserApproval);

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
}
