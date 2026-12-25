using Avalonia.Controls;
using Avalonia.Threading;
using Flux.Core.Connections;
using Flux.Core.Rooms;
using Flux.Core.RemoteNodes;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    // Count saved LIVE conversation routes, not KV slots or concurrent requests.
    private int AssignedSessions(string model)
    {
        var configurations = _rooms.ModelConfigurations();
        return _service.SessionScopes().Count(s =>
        {
            var preferences = _preferences.Resolve(s.SessionId).Settings;
            if (!preferences.Live) return false;
            return configurations.TryGetValue(s.ProjectId, out var room)
                ? room.Members.Any(m => ModelFor(m, m.Id == room.ModeratorId, preferences) == model)
                : preferences.MainModel == model || preferences.WorkerModel == model;
        });
    }

    private RoomWorkload? RoomWorkloadFor(string model) =>
        _rooms.Workload().Concat(_projectRooms?.Workload()??[]).Where(x=>x.Model==model)
            .GroupBy(x=>x.Model).Select(g=>new RoomWorkload(g.Key,g.Sum(x=>x.ActiveRequests),g.Sum(x=>x.QueuedRequests))).FirstOrDefault();

    private static string CapacityText(FeatureUi ui, HardwareCapacity capacity)
    {
        string Number(long? bytes) => bytes is long value ? $"{value / (double)(1L << 30):0.0} GiB" : ui.T("미확인","Unknown");
        var ram = capacity.UnifiedMemory ? ui.T("가용 통합 메모리","Available unified memory") : ui.T("가용 RAM","Available RAM");
        var text = $"{ram} {Number(capacity.AvailableBytes)} / {Number(capacity.TotalBytes)}";
        if (capacity.AvailableIsEstimate) text += ui.T(" (추정)"," (estimate)");
        if (!capacity.UnifiedMemory)
            text += "\n" + ui.T("가용 전용 VRAM","Free dedicated VRAM") + $" {Number(capacity.AvailableDedicatedGpuBytes)} / {Number(capacity.DedicatedGpuBytes)}";
        return text;
    }

    private string LocalWorkloadText(FeatureUi ui, IManagedEngineCommands commands)
    {
        if (commands.Status() is not { } engine) return ui.T("로드된 관리형 모델 없음","No managed model loaded");
        var usage = commands.Usage();
        var room = RoomWorkloadFor(engine.RoomModel);
        string N(int? number) => number?.ToString() ?? ui.T("미확인","Unknown");
        var actual = usage?.RoomModel == engine.RoomModel ? usage : null;
        return ui.T("할당된 대화 세션","Assigned chat sessions") + $" {AssignedSessions(engine.RoomModel)} · " +
            ui.T("엔진 처리 중","Engine active") + $" {N(actual?.ActiveRequests)} · " +
            ui.T("엔진 대기","Engine queued") + $" {N(actual?.QueuedRequests)}\n" +
            ui.T("협업 요청 대기","Room requests queued") + $" {room?.QueuedRequests ?? 0}";
    }

    // A timer only while the relevant control is on-screen. Reads local counters, not network.
    private static void ObserveWorkload(TextBlock text, Func<string> sample)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Refresh()
        {
            try { text.Text = sample(); }
            catch { text.Text = UiLocale.F("상태 미확인","Status unknown"); }
        }
        timer.Tick += (_,_) => Refresh();
        text.AttachedToVisualTree += (_,_) => { Refresh(); timer.Start(); };
        text.DetachedFromVisualTree += (_,_) => timer.Stop();
        Refresh();
    }

    private static Action ObserveCapacity(TextBlock text, FeatureUi ui, Func<HardwareCapacity> read)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        bool attached = false, busy = false;
        int revision = 0;
        async void Refresh()
        {
            if (busy || !attached) return;
            busy = true;
            int current = revision;
            try
            {
                var sample = await Task.Run(read);
                if (attached && revision == current)
                    text.Text = CapacityText(ui,sample) + $" · {DateTime.Now:T}";
            }
            catch
            {
                if (attached && revision == current) text.Text = ui.T("가용 메모리 미확인","Available memory unknown");
            }
            finally { busy = false; }
        }
        text.Text = ui.T("메모리 확인 중…","Sampling memory…");
        timer.Tick += (_,_) => Refresh();
        text.AttachedToVisualTree += (_,_) => { attached = true; ++revision; Refresh(); timer.Start(); };
        text.DetachedFromVisualTree += (_,_) => { attached = false; ++revision; timer.Stop(); };
        return Refresh;
    }

    private sealed partial class ModelCenter
    {
        private Control LocalDeviceCard()
        {
            var capacity = _ui.Note("");
            capacity.Name = "LocalDeviceCapacity";
            var workload = _ui.Note("");
            workload.Name = "LocalDeviceWorkload";
            var model = _ui.Note("");
            model.Name = "LocalDeviceModel";
            var sampleMemory = ObserveCapacity(capacity,_ui,_main._readCapacity);
            ObserveWorkload(workload, () =>
            {
                var commands = _main.EngineCommands;
                var current = commands.Status();
                model.Text = current == null ? T("모델 없음","No model") : $"{current.Kind} · " +
                    (_main._engineConfig?.Model is {} path ? Path.GetFileName(path) : current.ModelId);
                return _main.LocalWorkloadText(_ui,commands);
            });
            var refresh = ActionButton("LocalDeviceRefresh",T("메모리 새로고침","Refresh memory"),sampleMemory);
            return _ui.Card(new StackPanel { Spacing=8, Children={
                _ui.Text(T("이 기기","This device"),15,bold:true), model, capacity, workload, refresh,
                _ui.Note(T("세션은 설정된 대화 수입니다. 실제 추론 슬롯·메모리 적재 개수와 다릅니다.",
                    "Assigned chats are not concurrent inference slots or copies of model weights.")) } });
        }

        private string RemoteDeviceTelemetryText(RemoteNodeInfo? node)
        {
            if (node?.State != RemoteNodeState.Online || node.Telemetry is not {} telemetry)
                return T("원격 메모리·세션 상태 미확인 · 검증된 수집 결과를 기다리는 중입니다.",
                    "Remote memory and sessions unknown. Waiting for a verified sample.");
            var model = RemoteReference.Encode(new RemoteModelTarget(node.NodeId,telemetry.ModelId));
            var workload = _main.RoomWorkloadFor(model);
            var m = telemetry.Memory;
            var sample = new HardwareCapacity(m.TotalBytes,m.AvailableBytes,m.UnifiedMemory,
                DedicatedGpuBytes:m.DedicatedGpuBytes,AvailableIsEstimate:m.AvailableIsEstimate,
                AvailableDedicatedGpuBytes:m.AvailableDedicatedGpuBytes);
            string N(int? n) => n?.ToString() ?? T("미확인","Unknown");
            return $"{telemetry.ModelId}\n" + CapacityText(_ui,sample) + "\n" +
                T("호스트 처리 중","Host active") + $" {N(telemetry.ActiveRequests)} · " +
                T("호스트 대기","Host queued") + $" {N(telemetry.QueuedRequests)}\n" +
                T("이 앱 할당 세션","Chats assigned in this app") + $" {_main.AssignedSessions(model)} · " +
                T("이 앱 협업 대기","Room requests queued in this app") + $" {workload?.QueuedRequests ?? 0}\n" +
                T("마지막 수집","Last sampled") + $" {telemetry.CheckedAt.ToLocalTime():G} · " +
                (DateTimeOffset.UtcNow - telemetry.CheckedAt > TimeSpan.FromSeconds(75) ? T("이전 값 · 새로고침 필요","Stale · refresh needed") : T("최근 수집됨","Recently sampled"));
        }
    }
}
