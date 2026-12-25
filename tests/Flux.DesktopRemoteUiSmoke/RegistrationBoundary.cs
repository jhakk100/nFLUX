using System.Reflection;
using Flux.Core.RemoteNodes;
using static SmokeUi;

internal static class RegistrationBoundary
{
    internal static readonly Guid Device = Guid.NewGuid();
    internal const string Address = "https://192.168.42.7:9443";
    internal static readonly string Pin = string.Concat(Enumerable.Repeat("ABCDEF09", 8));

    internal static void Run()
    {
        int attempts = 0;
        Func<Guid, string, HttpMessageHandler> deny = (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("Unexpected transport creation");
        };
        var ctor = typeof(RemoteNodeRegistry).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, new[] { deny.GetType(), typeof(TimeSpan) }, null)
            ?? throw new MissingMethodException("Missing offline registry seam");
        using var registry = (RemoteNodeRegistry)ctor.Invoke(new object[] { deny, TimeSpan.FromSeconds(1) });
        var registered = registry.Register(Device, "test-device", Address, Pin);
        Check(registered.State == RemoteNodeState.Disabled && registered.Models.Count == 0 &&
            registered.LastChecked == null && !registered.ToString().Contains(Pin), "registration granted trust or disclosed pin");
        var targets = new Dictionary<Guid, RemoteModelTarget> { [Guid.NewGuid()] = new(Device, "shared") };
        Reject(() => registry.Enable(Device, null!, userApproved: false));
        Reject(() => registry.CreateRoomProvider(targets, userApproved: false));
        Reject(() => registry.CreateRoomProvider(targets, userApproved: true));
        var status = registry.CheckAsync(Device).GetAwaiter().GetResult();
        Check(status.State == RemoteNodeState.Disabled && status.LastChecked == null && attempts == 0,
            "unapproved registry opened transport");
        registry.Disable(Device);
        Reject(() => registry.CreateRoomProvider(targets, userApproved: true));
        Check(attempts == 0, "revoked registration created a transport");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Unapproved remote operation succeeded");
    }
}
