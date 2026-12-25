using Flux.Core.Connections;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;
using Flux.Desktop;
using static SmokeUi;

internal sealed class NoFallback : HttpMessageHandler, IChatRoomProvider
{
    private int _calls;
    public string Name => "Blocked fallback";

    internal void Verify(string home, string model)
    {
        using var registry = new ApiConnectionRegistry(Path.Combine(home, "test-api.json"), this);
        using var registered = new RegisteredRoomProvider(registry, this, liveEnabled: true);
        using var router = new RemoteRoomRouter(registered, this, new Dictionary<Guid, RemoteModelTarget>());
        var turn = new RoomTurnRequest("offline", new RoomMember(Guid.NewGuid(), "member", model, "review"),
            Array.Empty<RoomMessage>(), false, 1, RoomDecisionMode.UserApproval);
        try { router.RespondAsync(turn, default).GetAwaiter().GetResult(); }
        catch (InvalidOperationException)
        {
            Check(_calls == 0, "unavailable managed model contacted a fallback");
            return;
        }
        throw new Exception("unavailable managed model was accepted");
    }

    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
    {
        _calls++;
        throw new Exception("Unexpected local or remote fallback");
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        _calls++;
        throw new Exception("Unexpected registered API call");
    }
}
