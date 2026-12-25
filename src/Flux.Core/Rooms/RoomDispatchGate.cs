namespace Flux.Core.Rooms;

/// <summary>One bounded inference slot across independently stored room services in a desktop process.</summary>
public sealed class RoomDispatchGate
{
    internal SemaphoreSlim Semaphore { get; } = new(1,1);
}
