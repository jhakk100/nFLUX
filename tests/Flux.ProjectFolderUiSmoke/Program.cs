using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flux.Desktop;
using Flux.Desktop.Localization;
using Flux.Core;
using System.Reflection;

static void Pump(int ms) { using var cts = new CancellationTokenSource(ms); Dispatcher.UIThread.MainLoop(cts.Token); }
static void Check(bool ok,string reason){if(!ok)throw new Exception(reason);Console.WriteLine("PASS "+reason);}
AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
if(!local.StartsWith(Path.GetTempPath(),StringComparison.Ordinal)||Directory.Exists(Path.Combine(local,"FLUX2")))throw new Exception("Use fresh test XDG_DATA_HOME.");
bool english=args.Length>0&&args[0]=="en";UiLocale.Instance.SetEnglish(english);
var screenshots=Directory.CreateTempSubdirectory("nflux-folder-preview-");
var w=new MainWindow();w.Width=900;w.Height=600;w.Show();Pump(450);
var service=(FluxService)typeof(MainWindow).GetField("_service",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w)!;
var project=service.Snapshot().Projects[0];
var folderButton=w.FindControl<Button>("ProjectFolderButton")!;
Check(folderButton.IsEffectivelyVisible, "folder button visible");
Check(w.FindControl<TextBlock>("ProjectFolderLabel")!.Text==(english?"+ Link project folder":"+ 프로젝트 폴더 연결"),"unbound label");
var dir=Path.Combine(screenshots.FullName,"synthetic-workspace");
Directory.CreateDirectory(dir);
service.SetProjectFolder(project.Id,dir);
typeof(MainWindow).GetMethod("Refresh",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(w,null);
Pump(200);
Check(w.FindControl<TextBlock>("ProjectFolderLabel")!.Text!.Contains("synthetic-workspace"),"bound name shown");
Check(ToolTip.GetTip(folderButton)!.ToString()!.Contains(dir),"full path in tooltip");
Check(new FluxService().GetValidProjectFolder(project.Id)==dir,"binding persisted");
w.FindControl<Button>("PanelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(200);
// At the redesigned narrow viewport, the panel temporarily collapses the sidebar.
Check(w.FindControl<Border>("RightPanel")!.IsEffectivelyVisible && !folderButton.IsEffectivelyVisible,
 "narrow collaboration panel collapses sidebar");
foreach(var name in new[]{"SkillButton","ModelButton","SendButton"}){
 var b=w.FindControl<Button>(name)!;var pt=b.TranslatePoint(new Point(0,0),w)!.Value;
 Check(b.IsEffectivelyVisible && pt.X>=0 && pt.Y>=0 && pt.X+b.Bounds.Width<=w.Width+.1 && pt.Y+b.Bounds.Height<=w.Height+.1,"within viewport: "+name);
}
foreach(var name in new[]{"ReviseButton","CancelButton"}) {
 var b=w.FindControl<Button>(name)!;
 Check(!b.IsEffectivelyVisible && !b.IsEnabled,"idle intervention action concealed and disabled: "+name);
}
w.FindControl<Button>("PanelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(200);
var folderPoint=folderButton.TranslatePoint(new Point(0,0),w)!.Value;
Check(folderButton.IsEffectivelyVisible && folderPoint.X>=0 && folderPoint.Y>=0 &&
 folderPoint.X+folderButton.Bounds.Width<=w.Width+.1 && folderPoint.Y+folderButton.Bounds.Height<=w.Height+.1,
 "closing panel restores visible folder button");
using(var image=w.CaptureRenderedFrame()){if(image is null)throw new Exception("No render");image.Save(args.Length>1?args[1]:Path.Combine(screenshots.FullName,"main.png"));}
folderButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(250);
var dialog=w.OwnedWindows.OfType<Window>().Single();
Check(dialog.Title==(english?"Link project folder":"프로젝트 폴더 연결"),"modal title");
var clear=dialog.GetVisualDescendants().OfType<Button>().Single(b=>b.Name=="ClearProjectFolder");
var choose=dialog.GetVisualDescendants().OfType<Button>().Single(b=>b.Name=="ChooseProjectFolder");
Check(clear.IsEnabled && choose.IsEnabled,"explicit unlink / pick actions");
using(var image=dialog.CaptureRenderedFrame()){if(image is null)throw new Exception("No modal render");image.Save(args.Length>2?args[2]:Path.Combine(screenshots.FullName,"modal.png"));}
clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(300);
Check(service.GetValidProjectFolder(project.Id)==null,"unlink clears path");
Check(new FluxService().GetValidProjectFolder(project.Id)==null,"unlink persisted");
Check(Directory.Exists(dir),"unlink does not delete folder");
Check(w.FindControl<TextBlock>("ProjectFolderLabel")!.Text==(english?"+ Link project folder":"+ 프로젝트 폴더 연결"),"unbound label restored");
w.Close();
