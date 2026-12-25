using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Flux.Core.Rooms;
using Flux.Core.Sandbox;
using Flux.Desktop;
static void Check(bool b,string title){if(!b)throw new Exception(title);Console.WriteLine("PASS: "+title);}
static void Pump(int ms=100){using var ct=new CancellationTokenSource(ms);Dispatcher.UIThread.MainLoop(ct.Token);}
static T Named<T>(Window w,string n) where T:Control=>w.GetLogicalDescendants().OfType<T>().FirstOrDefault(c=>c.Name==n)??w.FindControl<T>(n)??throw new Exception(n);
static Button Caption(Window w,string caption)=>w.GetLogicalDescendants().OfType<Button>().Single(b=>Equals(b.Content,caption));
static void Click(Button b){if(!b.IsEnabled)throw new Exception("disabled "+b.Content);b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();}
static Window Modal(Window w)=>w.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
static void Until(Func<bool> check){for(int i=0;i<60&&!check();i++)Pump();if(!check())throw new Exception("Timed out");}
var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
if(!local.StartsWith(Path.GetTempPath(),StringComparison.Ordinal)||Directory.Exists(Path.Combine(local,"FLUX2"))) throw new Exception("Use clean temp XDG_DATA_HOME.");
AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=true}).SetupWithoutStarting();
var temp=Directory.CreateTempSubdirectory("nflux-artifact-ui-");
try {
 var room=new RoomService(Path.Combine(temp.FullName,"room.json"));var id=Guid.NewGuid();room.EnsureRoom(id);
 var work=room.StartAsync(id,"test proposal",new ProposalProvider());Until(()=>work.IsCompleted);work.GetAwaiter().GetResult();
 var state=room.Snapshot(id);var message=state.Messages.First(m=>m.Kind==RoomMessageKind.Member);
 var proposal=ArtifactProposalParser.Parse(message,state.Revision).Proposal??throw new Exception("missing parser result");
 var artifactRoot=Path.Combine(local,"FLUX2","ArtifactProposals");
 var viewer=new RoomWindow(room,id,()=>new ProposalProvider());
 viewer.Show();Pump();
 var reviewButton=viewer.GetLogicalDescendants().OfType<Button>().First(b=>b.Content?.ToString()?.Contains("새 파일 제안 검토")==true);
 Click(reviewButton);
 Check(Modal(viewer) is ArtifactReviewWindow && !Directory.Exists(artifactRoot),"public model message opens actual review window without staging");
 Modal(viewer).Close();Pump();viewer.Close();Pump();
 var unavailable=new ArtifactReviewWindow(room,id,proposal,runtimeDiscovery:()=>Array.Empty<SandboxRuntimeAvailability>());
 unavailable.Show();Pump();
 var check=unavailable.GetLogicalDescendants().OfType<CheckBox>().Single();check.IsChecked=true;
 Named<TextBox>(unavailable,"ArtifactImage").Text="sha256:"+new string('a',64);Pump();
 Check(!Named<Button>(unavailable,"ArtifactPrepare").IsEnabled && !Directory.Exists(artifactRoot),"no runtime: review visible, preparation disabled, no disk writes");
 unavailable.Close(); Pump();
 var installed=new[]{new SandboxRuntimeAvailability(SandboxRuntimeKind.Docker,"/synthetic/fake-docker","synthetic only")};
 var review=new ArtifactReviewWindow(room,id,proposal,runtimeDiscovery:()=>installed);
 review.Show();Pump();
 Named<TextBox>(review,"ArtifactImage").Text="sha256:"+new string('a',64);
 Check(!Named<Button>(review,"ArtifactPrepare").IsEnabled,"must select a proposed file");
 review.GetLogicalDescendants().OfType<CheckBox>().Single().IsChecked=true;Pump();
 Click(Named<Button>(review,"ArtifactPrepare"));
 var consent=Modal(review);
 Check(!Directory.Exists(artifactRoot),"review prompt has not staged files");
 Click(Caption(consent,"취소"));
 Check(!Directory.Exists(artifactRoot),"declined proposal stages nothing");
 Click(Named<Button>(review,"ArtifactPrepare"));
 Click(Caption(Modal(review),"승인된 입력 준비"));
 Until(()=>review.OwnedWindows.OfType<SandboxWindow>().Any(x=>x.IsVisible));
 var sandbox=review.OwnedWindows.OfType<SandboxWindow>().Single(x=>x.IsVisible);
 Check(Directory.Exists(artifactRoot)&&Directory.EnumerateFiles(artifactRoot,"artifact-manifest.json",SearchOption.AllDirectories).Count()==1,"exact owner-approved manifest staged privately");
 Check(!Named<Button>(sandbox,"SandboxAddInput").IsEnabled&&!Named<Button>(sandbox,"SandboxGenerate").IsEnabled,"locked plan and no generation before staging");
 // Supersede the source while its sandbox is still open. No user intent to promote old content.
 var rev=room.ReviseAsync(id,state.Revision,"new goal",new ProposalProvider());Until(()=>rev.IsCompleted);rev.GetAwaiter().GetResult();
 Click(Named<Button>(sandbox,"SandboxStage"));
 Check(!Named<Button>(sandbox,"SandboxGenerate").IsEnabled &&
    Named<SelectableTextBlock>(sandbox,"SandboxError").Text!.Contains("변경"),"stale proposal blocked before sandbox staging");
 sandbox.Close();Pump();review.Close();Pump();
 Check(!Directory.EnumerateFiles(artifactRoot,"artifact-manifest.json",SearchOption.AllDirectories).Any(),"owned manifest cleaned after sandbox closed");
 Console.WriteLine("Artifact UI smoke passed; no real runtimes or model calls.");
}
finally {temp.Delete(true);}
sealed class ProposalProvider:IChatRoomProvider{
 public string Name=>"demo";
 public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)=>Task.FromResult("Synthetic only\n```nflux-artifact\n{\"description\":\"one simple markdown file\",\"files\":[{\"relativePath\":\"hello.md\",\"text\":\"# Hello\\n\"}]}\n```");
}
