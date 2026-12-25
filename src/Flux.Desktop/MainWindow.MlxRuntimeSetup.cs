using Avalonia;
using Avalonia.Controls;
using Flux.Core.Connections;

namespace Flux.Desktop;

public sealed partial class MainWindow
{
    private MlxRuntimeInstaller PrivateMlx => new(ProfilePath("mlx-runtime"));
    private string? PrivateMlxPython() => PrivateMlx.ReadyPython();

    private static string SafeMlxFailure(FeatureUi ui,MlxRuntimeInstallException error)
    {
        // Fixed enums and bounded numeric fields only; no paths, URL/query tokens,
        // arbitrary error message or child output shown or logged.
        var label=error.Reason switch
        {
            MlxRuntimeFailure.SizeMismatch=>ui.T("파일 크기 불일치","File size mismatch"),
            MlxRuntimeFailure.HashMismatch=>ui.T("SHA-256 불일치","SHA-256 mismatch"),
            MlxRuntimeFailure.RedirectRejected or MlxRuntimeFailure.RedirectLimit or MlxRuntimeFailure.MissingRedirect=>ui.T("다운로드 주소 검증 실패","Download redirect rejected"),
            MlxRuntimeFailure.HttpStatus or MlxRuntimeFailure.Network=>ui.T("네트워크 요청 실패","Network request failed"),
            MlxRuntimeFailure.ChildExit=>ui.T("설치·검증 프로세스 실패","Install/verification process failed"),
            MlxRuntimeFailure.ArchivePath or MlxRuntimeFailure.ArchiveDuplicate or MlxRuntimeFailure.ArchiveBounds or MlxRuntimeFailure.ArchiveTruncated or MlxRuntimeFailure.ArchiveLink or MlxRuntimeFailure.ArchiveType=>ui.T("압축 파일 안전성 검증 실패","Archive safety validation failed"),
            MlxRuntimeFailure.NativeBinary=>ui.T("ARM64 실행 파일 확인 실패","ARM64 executable validation failed"),
            MlxRuntimeFailure.Storage or MlxRuntimeFailure.Permission=>ui.T("저장 공간 또는 권한 확인 필요","Check storage or permissions"),
            _=>ui.T("런타임 검증 실패","Runtime validation failed")
        };
        return label+" · "+error.Phase+"/"+error.Reason+
            (error.WheelIndex is int wheel ? $" · {wheel}/{MlxRuntimePlan.Wheels.Count}" : "")+
            (error.ExitCode is int code ? $" · code {code}" : "")+
            (error.ExpectedBytes is long expected && error.ActualBytes is long actual ? $" · {actual:N0}/{expected:N0} B" : "")+
            "\n"+ui.T("런타임은 준비되지 않았습니다.","Runtime not ready.");
    }

    private async Task<string?> PreparePrivateMlxAsync(Window owner, FeatureUi ui)
    {
        if(!MlxRuntimeInstaller.PlatformSupported || !MlxRuntimePlan.Available) return null;
        if (!CanOfferInstall(ManagedEngineKind.MlxLm)) return null;
        var service=PrivateMlx;
        if(service.ReadyPython() is {} ready) return ready;
        var win=new Window
        {
            Title=ui.T("MLX 런타임 준비","Prepare MLX runtime"),
            Width=620,Height=570,MinWidth=460,MinHeight=390,
            WindowStartupLocation=WindowStartupLocation.CenterOwner
        };
        var panel=new StackPanel { Margin=new Thickness(22),Spacing=12 };
        win.Content=new ScrollViewer{Content=panel};
        panel.Children.Add(ui.Text(ui.T("앱 전용 MLX 런타임","App-owned MLX runtime"),21,bold:true));
        panel.Children.Add(ui.Note(MlxRuntimePlan.Version+"\n"+
            ui.T("Astral의 휴대용 CPython과 MLX 공식 PyPI 배포 파일을 사용합니다. 시스템 Python, PATH, 인증서 또는 관리자 설정을 변경하지 않습니다. 파일은 SHA-256 검증 후 사용자 권한으로 실행됩니다. 모델은 다운로드하거나 실행하지 않습니다.",
                "Uses Astral's portable CPython and MLX's official PyPI releases. No changes to system Python, PATH, certificates or administrator settings. Files are SHA-256 verified before running as your user. No model is downloaded or started.")+"\n"+
            service.Destination+"\n"+
            ui.T("다운로드 크기","Download size")+$" · {(MlxRuntimePlan.Python.Bytes+MlxRuntimePlan.Wheels.Sum(w=>w.Bytes))/(1024d*1024):N0} MiB"));
        panel.Children.Add(ui.Note(string.Join("\n",new[]{MlxRuntimePlan.Python}.Concat(MlxRuntimePlan.Wheels).Select(w=>
            $"{w.Name}\n{new Uri(w.Url).Host} · {w.Bytes:N0} B\nSHA-256 {w.Sha256}"))));
        var status=ui.Note(ui.T("설치 승인 후 시작합니다.","Installation starts only after approval."));
        status.Name="MlxRuntimeInstallStatus"; panel.Children.Add(status);
        var approve=ui.Button(ui.T("다운로드 및 설치 승인","Approve download and install"),"primary");
        approve.Name="MlxRuntimeInstallApprove";
        var cancel=ui.Button(ui.T("취소","Cancel"),"ghost"); cancel.Name="MlxRuntimeInstallCancel";
        panel.Children.Add(Buttons(cancel,approve));
        CancellationTokenSource? operation=null;
        win.Closing+=(_,e)=> { if(operation!=null) { e.Cancel=true; operation.Cancel(); status.Text=ui.T("취소 중…","Canceling…"); } };
        win.Closed+=(_,_)=>operation?.Cancel();
        cancel.Click+=(_,_)=> { if(operation!=null) { operation.Cancel(); status.Text=ui.T("취소 중…","Canceling…"); } else win.Close(); };
        approve.Click+=async(_,_)=>
        {
            if(operation!=null) return;
            using var source=new CancellationTokenSource(); operation=source;
            approve.IsEnabled=false;
            string? installed=null;
            try
            {
                var progress=new Progress<string>(phase=>
                {
                    if(operation!=source || source.IsCancellationRequested || !win.IsVisible) return;
                    status.Text=phase switch
                    {
                        "python-download"=>ui.T("Python 다운로드 및 해시 확인…","Downloading and checking Python…"),
                        "python-extract"=>ui.T("앱 전용 폴더에 압축 해제…","Extracting into app-private folder…"),
                        "python-native"=>ui.T("ARM64 Python 파일 검증…","Checking ARM64 Python binary…"),
                        "python-signature"=>ui.T("Python 서명 검증…","Verifying Python signature…"),
                        "native-signatures"=>ui.T("MLX 네이티브 패키지 서명 검증…","Verifying native MLX signatures…"),
                        "pip-check"=>ui.T("의존성 검사…","Checking dependencies…"),
                        "probe-before"=>ui.T("MLX Metal 동작 검사…","Checking MLX Metal…"),
                        "promote"=>ui.T("앱 전용 런타임 배치…","Placing app-private runtime…"),
                        "probe-after"=>ui.T("최종 위치에서 다시 검사…","Rechecking at final location…"),
                        "install"=>ui.T("검증된 패키지 오프라인 설치…","Installing verified packages offline…"),
                        "verify"=>ui.T("ARM64 및 MLX Metal 동작 확인…","Checking ARM64 and MLX Metal…"),
                        "ready"=>ui.T("런타임 준비 완료","Runtime ready"),
                        _=>ui.T("검증된 패키지 다운로드 ","Downloading verified package ")+phase.Split(' ').Last()
                    };
                });
                var probe=await SetupService.ProbeAsync(ManagedEngineKind.MlxLm,null,source.Token);
                source.Token.ThrowIfCancellationRequested();
                PublishSetup(probe);
                if (_closed || !win.IsVisible || !CanOfferInstall(ManagedEngineKind.MlxLm))
                {
                    status.Text=SetupCaption(probe);
                    return;
                }
                installed=await service.InstallAsync(true,progress,source.Token);
                PublishSetup(await ReadSetupAsync(ManagedEngineKind.MlxLm));
            }
            catch(OperationCanceledException) { status.Text=ui.T("설치가 취소되었거나 제한 시간을 초과했습니다.","Install canceled or timed out."); }
            catch(Exception ex)
            {
                status.Text=ex switch
                {
                    MlxRuntimeInstallException diagnostic=>SafeMlxFailure(ui,diagnostic),
                    System.Net.Http.HttpRequestException=>ui.T("다운로드 실패. 네트워크를 확인하세요.","Download failed. Check network access."),
                    InvalidDataException=>ui.T("해시, 형식 또는 MLX 동작 검증 실패. 런타임을 사용할 수 없습니다.","Hash, format or MLX validation failed. Runtime unavailable."),
                    IOException=>ui.T("저장 공간, 기존 런타임 폴더 또는 접근 권한을 확인하세요.","Check disk space, existing runtime folder or permissions."),
                    _=>ui.T("설치 실패. 운영체제와 권한을 확인하세요.","Install failed. Check platform and permissions.")
                };
            }
            finally{operation=null; approve.IsEnabled=true;}
            if(installed!=null) win.Close(installed);
        };
        return await win.ShowDialog<string?>(owner);
    }
}
