using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Flux.Core.RemoteNodes;
using Flux.Core.Rooms;
using Flux.Desktop;
using static SmokeUi;

internal static class RoomRouting
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static string Reference(Guid id) => $"remote:{id:N}:{FakeDevices.Alias}";
    private static T Read<T>(MainWindow main, string name) =>
        (T)(typeof(MainWindow).GetField(name, Hidden)?.GetValue(main) ?? throw new MissingFieldException(name));

    internal static void Run(MainWindow main, FakeDevices devices, Guid first, Guid second)
    {
        // A chosen verified remote route stages LIVE, but only explicit Save applies it.
        Click(Find<Button>(main, "ModelButton"));
        var settings = Modal(main);
        void PickDefaultRemote(string role)
        {
            Click(Find<Button>(settings,"DefaultsRemote"+role));
            var picker=Modal(settings);
            var choices=Find<ComboBox>(picker,"RemoteTargetDevices");
            choices.SelectedIndex=Row(choices,"Desk-A");Pump();
            var aliases=Find<ComboBox>(picker,"RemoteTargetModels");
            aliases.SelectedIndex=Row(aliases,FakeDevices.Alias);Pump();
            Click(Find<Button>(picker,"RemoteTargetUse"));
        }
        PickDefaultRemote("Main");PickDefaultRemote("Worker");
        Check(Find<ComboBox>(settings,"DefaultsMode").SelectedIndex==1 &&
            Find<TextBlock>(main,"HeaderMode").Text!.Contains("DEMO") && devices.Routes.Count==0,
            "remote picker stages LIVE without committed routing or network requests");
        Click(Find<Button>(settings,"DefaultsSave"));
        Until(()=>!settings.IsVisible);
        Check(Find<TextBlock>(main,"HeaderRoute").Text!.Contains(FakeDevices.Alias) &&
            Find<TextBlock>(main,"HeaderRoute").Text!.Contains("Desk-A") && devices.Routes.Count==0,
            "remote route summary shows verified device alias after explicit save only");
        // Use distinct local defaults so the two participant overrides are the only remote targets.
        Click(Find<Button>(main, "ModelButton"));
        settings = Modal(main);
        Find<ComboBox>(settings, "DefaultsMode").SelectedIndex = 1;
        Find<TextBox>(settings, "DefaultsMain").Text = "local-main";
        Find<TextBox>(settings, "DefaultsWorker").Text = "local-worker";
        Pump();
        Click(Find<Button>(settings, "DefaultsSave"));
        Until(() => !settings.IsVisible);
        Click(Find<Button>(main, "RoomButton"));
        var room = main.OwnedWindows.OfType<RoomWindow>().Single();
        Click(Find<Button>(room, "TeamButton"));
        var editor = Modal(room);
        void Assign(int index, string name, Guid id)
        {
            Click(Find<Button>(editor, "MemberRemote" + index));
            var picker = Modal(editor);
            var choices = Find<ComboBox>(picker, "RemoteTargetDevices");
            choices.SelectedIndex = Row(choices, name);
            Pump();
            var models = Find<ComboBox>(picker, "RemoteTargetModels");
            models.SelectedIndex = Row(models, FakeDevices.Alias);
            Pump();
            Click(Find<Button>(picker, "RemoteTargetUse"));
            Check(Find<TextBox>(editor, "MemberModel" + index).Text == Reference(id), "participant selection");
        }
        Assign(0, "Desk-B", second);
        Assign(1, "Desk-A", first);
        Click(Find<Button>(editor, "TeamSave"));
        Until(() => !editor.IsVisible);
        room.Close();
        Pump();
        var state = Read<RoomService>(main, "_rooms").Snapshot(Read<Guid>(main, "_projectId"));
        var a = state.Config.Members[0];
        var b = state.Config.Members[1];
        Check(a.Model == Reference(second) && b.Model == Reference(first), "participant targets lost during save");

        // Stop before the room scheduler. Inspect the actual approval result without running a local model.
        Task<IChatRoomProvider?> Prepare()
        {
            var method = typeof(MainWindow).GetMethod("PrepareRoomProviderAsync", Hidden)
                ?? throw new MissingMethodException("Missing preparation seam");
            return (Task<IChatRoomProvider?>)method.Invoke(main,
                new object[] { main, state, Read<Guid>(main, "_sessionId") })!;
        }
        IChatRoomProvider? Approve(bool approved, Action? duringReview = null)
        {
            int count = devices.Routes.Count;
            var pending = Prepare();
            Pump();
            var review = string.Join("\n", Modal(main).GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
            Check(review.Contains($"{a.Name} · {FakeDevices.Alias}\nDesk-B") &&
                review.Contains($"{b.Name} · {FakeDevices.Alias}\nDesk-A") &&
                !pending.IsCompleted && devices.Routes.Count == count, "review missing destinations or premature approval");
            duringReview?.Invoke();
            Answer(main, approved);
            Until(() => pending.IsCompleted);
            return pending.GetAwaiter().GetResult();
        }
        Check(Approve(false) == null && devices.Routes.Count == 0, "declined send created routes");
        var online = devices.Nodes[first];
        Reject(() => Approve(true, () => devices.Nodes[first] = online with
            { State = RemoteNodeState.Offline, Models = Array.Empty<string>() }));
        Check(devices.Routes.Count == 0, "approval accepted a device that went offline during review");
        devices.Nodes[first] = online;
        var provider = Approve(true);
        Check(provider != null && devices.Routes.Count == 1 && devices.Turns.Count == 0, "approved room preparation");
        (provider as IDisposable)?.Dispose();
        var routes = devices.Routes.Single();
        Check(routes.Count == 2 && routes[a.Id] == new RemoteModelTarget(second, FakeDevices.Alias) &&
            routes[b.Id] == new RemoteModelTarget(first, FakeDevices.Alias), "member/device bindings confused");

        var fallback = new DenyFallback();
        var transport = devices.LastProvider ?? throw new Exception("Missing approved mock transport");
        using var router = new RemoteRoomRouter(fallback, transport, routes);
        string Respond(RoomMember member, IChatRoomProvider? route = null) => (route ?? router).RespondAsync(
            new RoomTurnRequest("synthetic", member, Array.Empty<RoomMessage>(), false, 1, RoomDecisionMode.UserApproval),
            default).GetAwaiter().GetResult();
        Check(Respond(a) == "fixture-response" && Respond(b) == "fixture-response" &&
            devices.Turns.SequenceEqual(new[] { (a.Id, second, FakeDevices.Alias), (b.Id, first, FakeDevices.Alias) }),
            "alias conversion or participant routing");
        using (var detached = new RemoteRoomRouter(fallback, null, routes))
            Reject(() => Respond(a, detached));
        Reject(() => Respond(a with { Model = b.Model }));
        Reject(() => Respond(a with { Model = "api:unapproved" }));
        Reject(() => Respond(a with { Id = Guid.NewGuid() }));
        Reject(() => Respond(a with { Id = Guid.NewGuid(), Model = "REMOTE:malformed" }));
        Check(devices.Turns.Count == 2, "mismatched route reached remote service");

        void RequireInvalidation()
        {
            var count = devices.Routes.Count;
            Click(Find<Button>(main, "ModelButton"));
            var defaults = Modal(main);
            Click(Find<Button>(defaults, "DefaultsRemoteMain"));
            var picker = Modal(defaults);
            var choices = Find<ComboBox>(picker, "RemoteTargetDevices");
            Check(choices.ItemCount == 1 && Row(choices, "Desk-B") == 0, "invalid device still selectable");
            picker.Close();
            Pump();
            defaults.Close();
            Pump();
            var invalid = Prepare();
            Until(() => invalid.IsCompleted);
            Reject(() => invalid.GetAwaiter().GetResult());
            Check(devices.Routes.Count == count && fallback.Calls == 0, "stale route reached a provider");
        }
        var panel = OpenDevices(main, "Desk-A");
        devices.NextStatus = RemoteNodeState.Offline;
        Click(Find<Button>(panel, "RemoteCheck"));
        Answer(panel, true);
        Check(devices.Nodes[first].State == RemoteNodeState.Offline &&
            Find<ListBox>(panel, "RemoteAliases").ItemCount == 0, "offline aliases retained");
        panel.Close();
        Pump();
        Reject(() => Respond(b));
        RequireInvalidation();
        panel = OpenDevices(main, "Desk-A");
        devices.NextStatus = RemoteNodeState.Online;
        Click(Find<Button>(panel, "RemoteCheck"));
        Answer(panel, true);
        Check(devices.Nodes[first].State == RemoteNodeState.Online, "device did not return online");
        Click(Find<Button>(panel, "RemoteRevoke"));
        Check(devices.Revoked.SequenceEqual(new[] { first }) &&
            Find<ListBox>(panel, "RemoteAliases").ItemCount == 0 && !Find<Button>(panel, "RemoteCheck").IsEnabled,
            "revoke left selectable aliases or status access");
        panel.Close();
        Pump();
        Reject(() => Respond(b));
        RequireInvalidation();
        Check(Respond(a) == "fixture-response" && fallback.Calls == 0, "revocation affected another device");
    }

    private static Window OpenDevices(MainWindow main, string name)
    {
        Click(Find<Button>(main, "ModelButton"));
        var panel = Modal(main);
        Click(Find<Button>(panel, "ModelRemote"));
        Find<Expander>(panel,"RemoteConnectionManagement").IsExpanded=true;
        Pump();
        var nodes = Find<ListBox>(panel, "RemoteNodes");
        nodes.SelectedIndex = Row(nodes, name);
        Pump();
        return panel;
    }

    private static int Row(ItemsControl items, string name)
    {
        int index = Array.FindIndex(items.Items.Cast<object>().ToArray(), row => row.ToString()?.Contains(name) == true);
        Check(index >= 0, "missing device or alias");
        return index;
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Unexpected success for an invalidated remote target");
    }

    private sealed class DenyFallback : IChatRoomProvider
    {
        public string Name => "blocked";
        internal int Calls;
        public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken ct)
        {
            Calls++;
            throw new Exception("Remote request reached local or API fallback");
        }
    }
}
