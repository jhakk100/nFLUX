using Avalonia.Controls;
using Flux.Core.Connections;
using Flux.Desktop.Localization;
using System.Globalization;
using System.Text;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    /// <summary>Presentation only. Never opens a network connection, starts an engine,
    /// exposes an API key, or changes the saved/current collaboration route.</summary>
    private sealed record DefaultRouteLabel(string Model, string Source, string? Attention = null);

    // External MLX folders are never launch defaults. Keep only the library label for this worker.
    private (string RoomModel, string Name)? _externalMlxDisplay;

    private static string RouteAlias(string? value, string? fallback = null)
    {
        value = value?.Trim() ?? "";
        // Model identifiers can themselves be pasted URLs. Do not show embedded
        // URL credentials, query strings or paths in the compact route display.
        if (Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https")
            value = RouteHost(value);
        // A local absolute file path is not a model name. Only show the basename,
        // including paths with separators from another operating system.
        if (value.StartsWith('/') || value.StartsWith('\\') ||
            (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' &&
            value[2] is '/' or '\\'))
            value = value.TrimEnd('/','\\').Split('/','\\').LastOrDefault() ?? "";
        var text = new StringBuilder();
        int count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            if (count++ == 128) { text.Append('…'); break; }
            text.Append(rune.ToString());
        }
        return text.Length == 0 ? fallback ?? UiLocale.F("미선택","Not selected") : text.ToString();
    }

    private static string RouteHost(string? address)
        => Uri.TryCreate(address,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https"
            && uri.Host.Length > 0 ? (uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}")
            : UiLocale.F("주소 확인 필요","Check address");

    private DefaultRouteLabel DescribeDefaultRoute(string model, ProviderSettings settings)
    {
        if (string.IsNullOrWhiteSpace(model))
            return new(UiLocale.F("모델 미선택","No model"),"",UiLocale.F("모델 선택 필요","Choose a model"));
        if (ManagedLocalEngine.IsManagedModel(model))
        {
            var running = _engine?.Current;
            if (running == null || running.RoomModel != model)
                return new(UiLocale.F("로컬 모델","Local model"),UiLocale.F("이 기기","This device"),
                    UiLocale.F("엔진 정지 또는 선택 만료 · 다시 선택","Engine stopped or selection expired · reselect"));
            var alias = _engineConfig?.Model;
            if (string.IsNullOrWhiteSpace(alias))
                alias = running.Kind == ManagedEngineKind.MlxLm && _externalMlxDisplay is { } label &&
                    label.RoomModel == running.RoomModel ? label.Name : running.ModelId;
            return new(RouteAlias(alias),running.Kind+" · "+UiLocale.F("이 기기","This device"));
        }
        if (RemoteReference.IsRemote(model))
        {
            var target = RemoteReference.Decode(model);
            var node = Online(target);
            if (node == null)
                return new(RouteAlias(target?.ModelId),UiLocale.F("원격 기기","Remote device"),
                    UiLocale.F("원격 승인 또는 온라인 상태 확인 필요","Check remote approval or online status"));
            return new(RouteAlias(target!.ModelId),RouteAlias(node.Name)+" · "+UiLocale.F("원격","Remote"));
        }
        if (ModelReference.TryDecode(model,out var connectionId,out var raw))
        {
            var registry = Registry; // Local persisted metadata only; no network calls.
            var connection = registry.List().FirstOrDefault(item => item.Id == connectionId);
            if (connection == null)
                return new(RouteAlias(raw),UiLocale.F("등록 API","Registered API"),
                    UiLocale.F("등록 연결 없음","Connection missing"));
            var status = connection.RequiresToken && !registry.HasToken(connection.Id)
                ? UiLocale.F("메모리 API 키 필요","RAM API key required") : null;
            return new(RouteAlias(raw),RouteAlias(connection.Name)+" · "+RouteHost(connection.BaseUrl),status);
        }
        if (model.StartsWith("api:",StringComparison.Ordinal))
            return new(UiLocale.F("등록 API","Registered API"),"",UiLocale.F("모델 참조 확인 필요","Check model reference"));
        return new(RouteAlias(model),RouteHost(settings.BaseUrl));
    }

    private void RenderDefaultRoute()
    {
        if (_closed) return;
        var route = _preferences.Resolve(SelectedScope);
        var mode = C<TextBlock>("HeaderMode");
        var summary = C<TextBlock>("HeaderRoute");
        var scope = route.ScopeId.HasValue ? UiLocale.F("세션 전용","Session defaults") :
            UiLocale.F("전역 기본","Global defaults");
        bool attention = false;
        string tooltip;
        if (!route.Settings.Live)
        {
            mode.Text = "DEMO · "+scope;
            summary.Text = UiLocale.F("시뮬레이션 · 실제 추론 없음","Simulation · no real inference");
            tooltip = UiLocale.F("오프라인 DEMO · 모델 설정을 열어 실제 모델을 선택할 수 있습니다.",
                "Offline DEMO · open model settings to choose a real model.");
        }
        else
        {
            try
            {
                var primary = DescribeDefaultRoute(route.Settings.MainModel,route.Settings);
                var worker = route.Settings.MainModel == route.Settings.WorkerModel ? primary :
                    DescribeDefaultRoute(route.Settings.WorkerModel,route.Settings);
                attention = primary.Attention != null || worker.Attention != null;
                mode.Text = attention ? UiLocale.F("LIVE · 연결 확인 필요","LIVE · Check connection") : "LIVE · "+scope;
                summary.Text = primary == worker
                    ? primary.Model + " · " + primary.Source
                    : primary.Model + " / " + worker.Model;
                string Detail(DefaultRouteLabel label) => label.Model + " · " + label.Source +
                    (label.Attention == null ? "" : "\n" + label.Attention);
                tooltip = scope + "\n" + UiLocale.F("중재자 기본값","Moderator default") + ": " + Detail(primary) +
                    "\n" + UiLocale.F("참여자 기본값","Participant default") + ": " + Detail(worker) + "\n" +
                    UiLocale.F("다음 목표/수정에 적용되는 기본값입니다. 실제 연결·추론 성공은 미검증이며 참여자별 지정 모델이나 이미 승인된 협업 경로는 다를 수 있습니다.",
                        "Defaults for the next goal/revision. Connectivity and inference are unverified. Per-member choices and an already approved route may differ.");
            }
            catch
            {
                attention = true;
                mode.Text = UiLocale.F("LIVE · 연결 확인 필요","LIVE · Check connection");
                summary.Text = UiLocale.F("모델 설정 확인 필요","Check model settings");
                tooltip = UiLocale.F("저장된 기본 모델을 확인하지 못했습니다. DEMO로 자동 전환하지 않습니다.",
                    "Saved defaults could not be resolved. No automatic DEMO fallback.");
            }
        }
        mode.Foreground = Brush(route.Settings.Live && !attention ? "#B3CDFF" : "#E6B77D");
        summary.Foreground = mode.Foreground;
        C<Border>("HeaderModeBorder").Background = Brush(route.Settings.Live && !attention ? "#283144" : "#353026");
        ToolTip.SetTip(C<Button>("ModelButton"),tooltip+"\n"+UiLocale.F("클릭하여 모델 설정","Click to open model settings"));
    }
}
