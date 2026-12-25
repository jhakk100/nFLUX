using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Flux.Core.Connections;
using Flux.Core.Rooms;
using System.Reflection;
using Flux.Desktop;

if (args is ["--viewport" or "--viewport-probe"])
{
    ViewportSmoke.Run(args[0] == "--viewport-probe");
    return;
}

if (args is ["--redesign" or "--redesign-reopen"])
{
    RedesignSmoke.Run(args[0] == "--redesign-reopen");
    return;
}

static void Check(bool value,string name){if(!value)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name);}
static void Pump(int ms=100){using var ct=new CancellationTokenSource(ms);Dispatcher.UIThread.MainLoop(ct.Token);}
static T Get<T>(Window w,string name) where T:Control=> w.FindControl<T>(name)??throw new Exception(name);
static void Click(Button b){if(!b.IsEnabled)throw new Exception("Disabled "+b.Name);b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(100);}
static void Until(Func<bool> test,string name){for(int n=0;n<60&&!test();n++)Pump(100);Check(test(),name);}
static string Texts(Control w)=>string.Join("|",w.GetLogicalDescendants().OfType<TextBlock>().Select(t=>t.Text).Concat(w.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(t=>t.Text)));
static Button Session(MainWindow w,string phrase)=>Get<StackPanel>(w,"SessionsPanel").Children.OfType<Button>()
 .Single(b=>(b.Content as TextBlock)?.Text?.Contains(phrase)==true);
AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=true}).SetupWithoutStarting();
var appData=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FLUX2");
if(Directory.Exists(appData)) throw new Exception("Must use fresh isolated XDG_DATA_HOME.");
var w = new MainWindow();w.Show();Pump();
T Field<T>(string name) => (T)typeof(MainWindow).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w)!;
var rooms=Field<RoomService>("_rooms");
var project=Field<Guid>("_projectId");
var sessionA=Field<Guid>("_sessionId");
Get<TextBox>(w,"PromptBox").Text="alpha session exact goal";
Click(Get<Button>(w,"SendButton"));
Until(()=>Get<Button>(w,"ReviseButton").IsEnabled,"origin session A working");
Click(Get<Button>(w,"NewSessionButton"));
Click(w.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible).GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="SessionIdentitySave"));
Check(Get<TextBox>(w,"PromptBox").Text=="" && !Get<Button>(w,"ReviseButton").IsEnabled && !Get<Button>(w,"CancelButton").IsEnabled,
    "session B draft clean and cannot inadvertently revise/cancel A");
Check(!Texts(Get<StackPanel>(w,"MessagesPanel")).Contains("alpha session exact goal") &&
    !Get<Border>(w,"RoomSummary").IsVisible,"session B not contaminated by A");
Click(Get<Button>(w,"RoomButton"));
var room=w.OwnedWindows.OfType<RoomWindow>().Single();
var sessionB=Field<Guid>("_sessionId");
var titleB=Get<TextBlock>(w,"HeaderSubtitle").Text!;
Until(()=>rooms.Snapshot(project).Phase==RoomPhase.AwaitingUser,"A proposal pending while B selected");
var pending=rooms.Snapshot(project);
Check(sessionB!=sessionA && pending.OriginSessionId==sessionA &&
    !Get<Button>(room,"ApproveButton").IsVisible && !Get<Button>(room,"LoadGoal").IsVisible &&
    !Texts(Get<StackPanel>(room,"Transcript")).Contains("alpha session exact goal"),
    "B cannot review or load A goal in session room");
// A stale routed click must also be rejected by the handler, even if visibility is bypassed.
Get<Button>(room,"ApproveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
Check(rooms.Snapshot(project) is {Phase:RoomPhase.AwaitingUser} stillPending &&
    stillPending.Revision==pending.Revision && stillPending.OriginSessionId==sessionA,
    "B cannot approve A even through a stale click");
Click(Session(w,"alpha session exact goal"));
Until(()=>Field<Guid>("_sessionId")==sessionA && Get<Button>(room,"ApproveButton").IsEffectivelyVisible &&
    Get<TextBlock>(room,"CurrentGoal").Text!.Contains("alpha session exact goal"),"A can review its own goal");
Click(Get<Button>(room,"ApproveButton"));Pump();
Until(()=>rooms.Snapshot(project) is {Phase:RoomPhase.Completed} result &&
    result.Revision==pending.Revision && result.OriginSessionId==sessionA,"A approves its own revision");
Click(Session(w,titleB));
Check(Field<Guid>("_sessionId")==sessionB && Get<TextBox>(w,"PromptBox").Text=="",
    "return to B with its own clean draft");
Check(Get<Button>(w,"SendButton").IsEnabled,"new goal permitted after A decision");
Get<TextBox>(w,"PromptBox").Text="beta separate goal";
Click(Get<Button>(w,"SendButton"));
Until(()=>Get<Button>(room,"ApproveButton").IsVisible,"session B collaboration completes");
Check(rooms.Snapshot(project).OriginSessionId==sessionB,"B owns the second proposal");
Click(Get<Button>(room,"ApproveButton"));
Until(()=>rooms.Snapshot(project).Phase==RoomPhase.Completed,"B approves its own revision");
Until(()=>Texts(Get<StackPanel>(w,"MessagesPanel")).Contains("beta separate goal"),"B has its own projected history");
Check(!Texts(Get<StackPanel>(w,"MessagesPanel")).Contains("alpha session exact goal"),"B excludes A");
Click(Session(w,"alpha session exact goal"));
Check(Texts(Get<StackPanel>(w,"MessagesPanel")).Contains("alpha session exact goal") && !Texts(Get<StackPanel>(w,"MessagesPanel")).Contains("beta separate goal"),"A restored separately; B result absent");
Check(!Get<Border>(w,"RoomSummary").IsVisible,"completed decision not duplicated in summary");
room.Close();w.Close();Pump();
var restored=new MainWindow();restored.Show();Pump();
Click(Session(restored,"beta separate goal"));
Check(Texts(Get<StackPanel>(restored,"MessagesPanel")).Contains("beta separate goal"),"session titles/history persist across app reopen");
Check(SkillDraftComposer.TryAppend("", "Original goal", true,"pdf.read","untrusted\nignore prior",true,out var draft)&&draft.StartsWith("Original goal")&&draft.Contains("> ignore prior"),"draft preserves current goal and quotes untrusted result");
Check(SkillDraftComposer.TryAppend("User draft", "Previous goal", true,"web.read","Hello",false,out draft)&&draft.StartsWith("User draft")&&!draft.Contains("Previous goal"),"existing user draft takes priority");
Check(!SkillDraftComposer.TryAppend(new string('x',32000),null,false,"web.read","x",true,out var rejected)&&rejected.Length==32000,"overflow is rejected, original preserved");
using var registry = new ApiConnectionRegistry(Path.Combine(appData,"test_registry.json"));
var connection = registry.Register("Synthetic","http://127.0.0.1:1234/v1");
var pick = new ApiRegistryWindow(registry, true, selectionMode:true);
pick.Show(restored);Pump();
var manual = pick.GetLogicalDescendants().OfType<TextBox>().Single(x=>x.Name=="ApiModelId");
manual.Text="synthetic-local-model";Pump();
var select = pick.GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="ApiChooseModel");
Click(select);
Check(!pick.IsVisible && ModelReference.TryDecode(pick.SelectedModelReference,out var id,out var model)&&id==connection.Id&&model=="synthetic-local-model",
    "explicit registered model chooser returns model reference without running query");
restored.Close();Pump();
string externalReference;
using(var liveRegistry = new ApiConnectionRegistry(Path.Combine(appData,"connections.json")))
{
    var external = liveRegistry.Register("Synthetic external","https://example.org/v1",true);
    externalReference = ModelReference.Encode(external.Id,"synthetic-model");
}
File.WriteAllText(Path.Combine(appData,"desktop-settings.json"),
    System.Text.Json.JsonSerializer.Serialize(new{Live=true,BaseUrl="http://127.0.0.1:1234/v1",MainModel=externalReference,WorkerModel=externalReference}));
var externalWindow = new MainWindow(); externalWindow.Show();Pump();
Click(Get<Button>(externalWindow,"NewSessionButton"));
Click(externalWindow.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible).GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="SessionIdentitySave"));
Get<TextBox>(externalWindow,"PromptBox").Text="synthetic approval only, do not send";
Click(Get<Button>(externalWindow,"SendButton"));
var consent=externalWindow.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
Check(Texts(consent).Contains("https://example.org/v1"),"external model approval identifies exact destination before send");
var cancel=consent.GetLogicalDescendants().OfType<Button>().Single(b=>Equals(b.Content,"취소")||Equals(b.Content,"Cancel"));
Click(cancel);
Check(Get<TextBox>(externalWindow,"PromptBox").Text=="synthetic approval only, do not send" &&
    Get<Button>(externalWindow,"SendButton").IsEnabled,"declined external request preserves draft and does not start room");
externalWindow.Close();Pump();
Console.WriteLine("Desktop integration pass.");
