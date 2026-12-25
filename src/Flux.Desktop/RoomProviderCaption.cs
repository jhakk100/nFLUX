using Flux.Core.Connections;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

/// <summary>Route type only, using reviewed metadata. Never displays raw model refs, endpoint strings or credentials.</summary>
public static class RoomProviderCaption
{
    public static string Managed(ManagedEngineKind? kind)=>kind switch
    {
        ManagedEngineKind.MlxLm=>UiLocale.F("로컬 MLX","Local MLX"),
        ManagedEngineKind.Flm=>UiLocale.F("로컬 FLM","Local FLM"),
        ManagedEngineKind.LlamaCpp=>UiLocale.F("로컬 llama.cpp","Local llama.cpp"),
        _=>UiLocale.F("로컬 엔진 종류 미확인","Local engine type unknown")
    };
    public static string Registered(ApiConnection connection)=>
        Uri.TryCreate(connection.BaseUrl,UriKind.Absolute,out var uri)&&(uri.Scheme is "http" or "https")&&uri.IsLoopback?UiLocale.F("로컬 등록 API","Local registered API"):
        Uri.TryCreate(connection.BaseUrl,UriKind.Absolute,out uri)&&uri.Scheme=="https"?UiLocale.F("외부 등록 API","External registered API"):
        UiLocale.F("등록 경로 미확인","Registered route unknown");

    public static string Approved(bool managedSelected,ManagedEngineKind? managedKind,IEnumerable<ApiConnection> registered,bool remote,bool directLocal)
    {
        var parts=new List<string>();
        if(managedSelected)parts.Add(Managed(managedKind));
        parts.AddRange(registered.Select(Registered).Distinct());
        if(remote)parts.Add(UiLocale.F("원격 기기","Remote device"));
        if(directLocal)parts.Add(UiLocale.F("로컬 직접 연결","Direct local connection"));
        return "LIVE · "+(parts.Count==0?UiLocale.F("실행 경로 미확인","Run route unknown"):string.Join(" + ",parts.Distinct()));
    }
}
