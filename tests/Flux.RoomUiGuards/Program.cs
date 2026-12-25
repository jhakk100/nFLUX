using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Flux.Core.Rooms;
using Flux.Core;
using System.Reflection;
using Flux.Core.Skills;
using Flux.Core.Connections;
using System.Net;
using System.Text;
using System.Text.Json;
using Flux.Desktop;
static void Check(bool a,string l){if(!a)throw new Exception("FAIL "+l);Console.WriteLine("PASS "+l);}
static void Pump(int ms){using var ct=new CancellationTokenSource(ms); Dispatcher.UIThread.MainLoop(ct.Token);}
static T Find<T>(Window w,string n) where T:Control=>w.FindControl<T>(n)??throw new Exception("missing "+n);
static void Click(Window w,string n)=>Find<Button>(w,n).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
static void Until(Func<bool> predicate,string label){for(int i=0;i<50&&!predicate();i++)Pump(100);Check(predicate(),label);}
AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=true}).SetupWithoutStarting();
var folder = Path.Combine(Path.GetTempPath(),"nflux-room-ui-guard-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
try
{
 var statePath=Path.Combine(folder,"rooms.json");
 var service=new RoomService(statePath);
 var id=Guid.NewGuid();
 var room=service.EnsureRoom(id);
 var slow=new Delayed(); int providerNumber=0; int reviews=0;
 var catalog=new SkillInfo[]{new("pdf.read","PDF","Read specified file",SkillRisk.LocalRead,true)};
 SkillProposalParseResult Parse(RoomMessage m,int revision)=>SkillProposalParser.Parse(m,revision,catalog);
 var window=new RoomWindow(service,id,()=>providerNumber++==0?slow:new Fast(), Parse,(_,_)=>{reviews++;return Task.CompletedTask;});
 window.Show();Pump(200);
 Find<TextBox>(window,"Direction").Text="old goal";
 Click(window,"DirectionButton");
 Until(()=>slow.Entered.Task.IsCompleted,"slow local model is visibly waiting");
 Check(service.Snapshot(id).Phase==RoomPhase.WaitingForModel,"backend waiting state");
 Find<TextBox>(window,"Direction").Text="new user goal";
 Click(window,"DirectionButton");Pump(100);
 Check(service.Snapshot(id).Revision==2 && service.Snapshot(id).Goal=="new user goal","user revision takes precedence");
 slow.Reply.SetResult("late obsolete response\n```nflux-skill\n{\"skill\":\"pdf.read\",\"description\":\"Read selected file\",\"args\":{}}\n```");
 Until(()=>service.Snapshot(id).Phase==RoomPhase.AwaitingUser,"new revision reaches approval");
 var current=service.Snapshot(id);
 Check(!current.Messages.Any(m=>m.Content.Contains("late obsolete")),"late response is discarded");
 Check(window.GetLogicalDescendants().OfType<Button>().All(b=>!(b.Content?.ToString()?.Contains("제안된 스킬 검토")==true||b.Content?.ToString()?.Contains("Review suggested skill")==true)),"obsolete skill proposal cannot enable review");
 Check(reviews==0 && Directory.GetFiles(folder).Length==1,"no execution or artifact promotion");
 Click(window,"ApproveButton");
 Until(()=>service.Snapshot(id).Phase==RoomPhase.Completed,"user approves current revision");
 window.Close();Pump(100);
 var restored=new RoomService(statePath).Snapshot(id);
 Check(restored.Goal=="new user goal" && restored.Phase==RoomPhase.Completed && !restored.Messages.Any(m=>m.Content.Contains("late obsolete")),"persisted room preserves user decision, no stale reply");
 Console.WriteLine("Room UI authority guard complete");

 // MainWindow uses a new isolated profile; no real provider/model or external network.
 var profile=Path.Combine(folder,"queue-profile");Directory.CreateDirectory(profile);
 var program=typeof(MainWindow).Assembly.GetType("Flux.Desktop.Program")!;
 program.GetField("_profile",BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,profile);
 var main=new MainWindow();main.Show();Pump(200);
 RoomService Rooms(MainWindow m)=>(RoomService)typeof(MainWindow).GetField("_rooms",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(m)!;
 Guid Field(MainWindow m,string n)=>(Guid)typeof(MainWindow).GetField(n,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(m)!;
 void Switch(MainWindow m,Guid sid)
 {
     typeof(MainWindow).GetMethod("SwitchSession",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(m,new object[]{sid});
     Pump(100);
 }
 var project=Field(main,"_projectId");var sessionA=Field(main,"_sessionId");var roomService=Rooms(main);
 var slowQueue=new Delayed();
 var firstRun=roomService.StartAsync(project,sessionA,"in progress owner",slowQueue);
 Until(()=>slowQueue.Entered.Task.IsCompleted,"queue fixture owner busy");
 Click(main,"NewSessionButton");Pump(100);
 var naming=main.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
 naming.GetLogicalDescendants().OfType<TextBox>().Single(x=>x.Name=="SessionRoleTag").Text="BE-2";
 naming.GetLogicalDescendants().OfType<TextBox>().Single(x=>x.Name=="SessionFreeTitle").Text="모델 연결";
 naming.GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="SessionIdentitySave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(100);
 var sessionB=Field(main,"_sessionId");
 Check(sessionA!=sessionB && Find<TextBlock>(main,"HeaderSubtitle").Text=="BE-2 - 모델 연결",
    "secondary session selected with independent role tag and title");
 var prompt=Find<TextBox>(main,"PromptBox");var send=Find<Button>(main,"SendButton");
 Check(send.IsEnabled && (send.Content?.ToString()?.Contains("대기 등록")==true||send.Content?.ToString()=="Queue goal"),
    "other session can explicitly queue locally");
 prompt.Text="queued secondary goal";Click(main,"SendButton");Pump(100);
 Check(prompt.IsReadOnly && !send.IsEnabled && Find<Button>(main,"QueueCancelButton").IsVisible &&
    roomService.Snapshot(project).OriginSessionId==sessionA &&
    roomService.Snapshot(project).Revision==1,"queue freezes composer, no new revision");
 Switch(main,sessionA);Switch(main,sessionB);
 Check(prompt.Text=="queued secondary goal" && prompt.IsReadOnly,"queue restored across session switch");
 Click(main,"QueueCancelButton");Pump(100);
 Check(!prompt.IsReadOnly && prompt.Text=="queued secondary goal" &&
    new QueuedGoalStore(Path.Combine(profile,"queued-goals.json")).Get(project,sessionB)==null,"cancel returns editable draft and removes durable queue");
 Click(main,"SendButton");Pump(100);
 // Stop the original run explicitly; no queued goal should auto-start.
 roomService.Cancel(project,1);slowQueue.Reply.TrySetResult("obsolete");
 Until(()=>firstRun.IsCompleted,"owner cancellation drains");
 Check(roomService.Snapshot(project).Phase==RoomPhase.Cancelled && roomService.Snapshot(project).Revision==1,
    "free room does not automatically dispatch queued goal");
 Check(send.IsEnabled && (send.Content?.ToString()?.Contains("대기 목표 시작")==true||send.Content?.ToString()=="Start queued goal"),
    "user can explicitly start queued goal when free");
 main.Close();Pump(200);
 var reopened=new MainWindow();reopened.Show();Pump(200);Switch(reopened,sessionB);
 Check(Find<TextBox>(reopened,"PromptBox").Text=="queued secondary goal" &&
    Find<TextBox>(reopened,"PromptBox").IsReadOnly && Find<Button>(reopened,"SendButton").IsEnabled,
    "queued text and explicit action restored after app reopen");
 Click(reopened,"SendButton");
 var reopenedRooms=Rooms(reopened);
 Until(()=>reopenedRooms.Snapshot(project).Phase==RoomPhase.AwaitingUser,"queued demo started only after click and requires normal approval");
 Check(reopenedRooms.Snapshot(project).OriginSessionId==sessionB && reopenedRooms.Snapshot(project).Goal=="queued secondary goal" &&
     new QueuedGoalStore(Path.Combine(profile,"queued-goals.json")).Get(project,sessionB)==null,
     "queue clears only after committed room goal");
 var queuedRoom=reopenedRooms.Snapshot(project);
 reopenedRooms.Approve(project,queuedRoom.Revision,queuedRoom.Messages.Last(m=>m.Kind==RoomMessageKind.ModeratorProposal).Id);
 Until(()=>reopenedRooms.Snapshot(project).Phase==RoomPhase.Completed,"queued collaboration completes only after approval");
 // Stale labels must never silently change intent: normal Send cannot queue
 // and a Queue-labelled click cannot start inference when the room just freed.
 Find<TextBox>(reopened,"PromptBox").Text="stale button draft";
 var newSlow=new Delayed();
 var newOwnerRun=reopenedRooms.StartAsync(project,sessionA,"new owner",newSlow);
 var busyRevision=reopenedRooms.Snapshot(project).Revision;
 Click(reopened,"SendButton"); // No dispatcher pump since the room changed.
 Check(new QueuedGoalStore(Path.Combine(profile,"queued-goals.json")).Get(project,sessionB)==null &&
     reopenedRooms.Snapshot(project).Revision==busyRevision,"stale normal Send never silently registers queue");
 reopenedRooms.Cancel(project,busyRevision);
 Click(reopened,"SendButton"); // Last rendered label was Queue, room is now free.
 Check(new QueuedGoalStore(Path.Combine(profile,"queued-goals.json")).Get(project,sessionB)==null &&
     reopenedRooms.Snapshot(project).Revision==busyRevision &&
     reopenedRooms.Snapshot(project).Phase==RoomPhase.Cancelled &&
     Find<TextBox>(reopened,"PromptBox").Text=="stale button draft","stale Queue label never starts inference");
 newSlow.Reply.TrySetResult("obsolete");Until(()=>newOwnerRun.IsCompleted,"stale label fixture drained");
 // A role tag is separately editable, and explicit bindings use that stable
 // session UUID instead of title/display text.
 void EditRole(Guid sid,string tag,string title)
 {
     Switch(reopened,sid);Click(reopened,"EditSessionNameButton");Pump(100);
     var editor=reopened.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
     editor.GetLogicalDescendants().OfType<TextBox>().Single(x=>x.Name=="SessionRoleTag").Text=tag;
     editor.GetLogicalDescendants().OfType<TextBox>().Single(x=>x.Name=="SessionFreeTitle").Text=title;
     editor.GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="SessionIdentitySave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(100);
     Check(Field(reopened,"_sessionId")==sid && Find<TextBlock>(reopened,"HeaderSubtitle").Text==tag+" - "+title,
         "edit role tag/title preserves stable session");
 }
 EditRole(sessionA,"FE-1","화면 구성");
 EditRole(sessionB,"BE-3","모델 연결");
 Click(reopened,"RoomButton");Pump(100);
 var linkedRoom=reopened.OwnedWindows.OfType<RoomWindow>().Single();
 Click(linkedRoom,"TeamButton");Pump(100);
 var team=linkedRoom.OwnedWindows.OfType<Window>().Single();
 void Bind(int index,string tag)
 {
     var control=team.GetLogicalDescendants().OfType<ComboBox>().Single(x=>x.Name=="MemberSession"+index);
     control.SelectedItem=control.Items.Cast<object>().Single(x=>x.ToString()==tag);Pump(30);
 }
 team.GetLogicalDescendants().OfType<ComboBox>().Single(x=>x.Name=="TeamParticipantCount").SelectedIndex=7;Pump(100);
 Bind(1,"FE-1");Bind(2,"BE-3");
 team.GetLogicalDescendants().OfType<CheckBox>().Single(x=>x.Name=="DirectedDialogue").IsChecked=true;
 team.GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="TeamSave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(100);
 var configured=reopenedRooms.Snapshot(project).Config;
 Check(configured.DirectedDialogue && configured.Members.Length==9 && configured.Members.Any(m=>m.Id==sessionA&&m.BoundSessionId==sessionA&&m.Name=="FE-1") &&
     configured.Members.Any(m=>m.Id==sessionB&&m.BoundSessionId==sessionB&&m.Name=="BE-3"),"nine explicit participants and team session binding by UUID");
 var storedSeedSessions=new FluxService(Path.Combine(profile,"state.json")).Snapshot().Sessions;
 Check(configured.Members.All(m=>m.SamplingSeed.HasValue) &&
     configured.Members.Select(m=>m.SamplingSeed).Distinct().Count()==configured.Members.Length &&
     configured.Members.Where(m=>m.BoundSessionId.HasValue).All(m=>storedSeedSessions.Single(s=>s.Id==m.Id).SamplingSeed==m.SamplingSeed),
     "team save uses distinct manual and exact bound-session seeds");
 linkedRoom.Close();reopened.Close();Pump(200);
 Console.WriteLine("MainWindow explicit queued-goal and role identity UI checks complete");

 var qRooms=new RoomService(Path.Combine(folder,"role-ui.json"));
 var qProject=Guid.NewGuid();var fe=Guid.NewGuid();var be=Guid.NewGuid();var sup=Guid.NewGuid();
 qRooms.EnsureRoom(qProject);
 qRooms.Configure(qProject,new RoomConfig([new(sup,"SUPER","demo","moderator"){BoundSessionId=sup},
     new(fe,"FE-1","demo","frontend"){BoundSessionId=fe},new(be,"BE-2","demo","backend"){BoundSessionId=be}],
     sup,RoomDecisionMode.ModeratorAutonomy,1){DirectedDialogue=true});
 var roleWindow=new RoomWindow(qRooms,qProject,()=>new BlockedDialogue(fe,be));
 roleWindow.Show();Pump(100);
 Find<TextBox>(roleWindow,"Direction").Text="fixture goal";
 Click(roleWindow,"DirectionButton");
 Until(()=>qRooms.Snapshot(qProject).Phase==RoomPhase.Failed,"required role blocker visibly stops autonomy");
 string dialogueText=string.Join("|",roleWindow.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(x=>x.Text));
 Check(dialogueText.Contains("BE-2")&&dialogueText.Contains("fixture dependency")&&dialogueText.Contains("fixture blocker")&&
     !Find<Button>(roleWindow,"ApproveButton").IsVisible&&Find<Button>(roleWindow,"DecideButton").IsVisible,
     "direct question and blocker rendered, user decision remains available");
 roleWindow.Close();Pump(100);
 // Automatic roster uses only child IDs, including >9 and shared; no inference.
 var rosterSource=new FluxService(Path.Combine(folder,"auto-roster-core.json"));
 var rosterProject=rosterSource.CreateProject("roster project");
 var outsider=rosterSource.CreateProject("other project");rosterSource.CreateSession(outsider,"foreign","OUTSIDE");
 var aRoster=rosterSource.CreateSession(rosterProject,"model link","BE-1");
 var bRoster=rosterSource.CreateSession(rosterProject,"UI","FE-1");
 var rosterRooms=new RoomService(Path.Combine(folder,"auto-roster-room.json"));rosterRooms.EnsureRoom(rosterProject);
 var rosterSnapshot=rosterSource.ProjectRoster(rosterProject);
 var ar=rosterSnapshot.Children[0];var br=rosterSnapshot.Children[1];
 rosterRooms.Configure(rosterProject,new RoomConfig([new(ar.SessionId,"BE-1","demo","backend"){BoundSessionId=ar.SessionId,SamplingSeed=ar.SamplingSeed},
     new(br.SessionId,"FE-1","demo","frontend"){BoundSessionId=br.SessionId,SamplingSeed=br.SamplingSeed}],br.SessionId,RoomDecisionMode.UserApproval,1));
 var pendingFake=new Delayed();
 var activeRosterRun=rosterRooms.StartAsync(rosterProject,aRoster,"legacy frozen fixture",pendingFake);
 Until(()=>pendingFake.Entered.Task.IsCompleted,"legacy active room exists for automatic roster fixture");
 var originalPlan=rosterRooms.Snapshot(rosterProject).Config.Members.ToArray();int accidentalCalls=0;
 ProjectRosterView View()=>ProjectRosterView.Build(rosterSource.ProjectRoster(rosterProject),rosterRooms.Snapshot(rosterProject),
   id=>id==aRoster?"own-selected-model":null,(id,model)=>"configured fixture");
 var autoRoom=new RoomWindow(rosterRooms,rosterProject,()=>{accidentalCalls++;return new Fast();},
   rosterSource:rosterSource,projectRoster:View);
 autoRoom.Show();Pump(120);
 Click(autoRoom,"TeamButton");Pump(120);
 var rosterModal=autoRoom.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
 rosterSource.RenameSession(aRoster,"model renamed","BE-2");
 for(int i=1;i<=9;i++)rosterSource.CreateSession(rosterProject,"extra "+i,"EXTRA-"+i);
 Pump(250);
 var rendered=rosterModal.GetLogicalDescendants().OfType<TextBlock>().Where(t=>t.Name=="RosterMember").Select(t=>t.Text).ToArray();
 Check(rendered.Length==11&&rendered.Contains("BE-2 - model renamed")&&rendered.All(x=>!x!.Contains("OUTSIDE")),"auto roster updates open modal after rename/create and shows all over limit");
 Check(View().Members.Any(m=>m.Child.SessionId==aRoster&&m.Pending&&m.Model=="own-selected-model")&&View().Members.Count(m=>m.Pending)==10 &&
    rosterRooms.Snapshot(rosterProject).Config.Members.SequenceEqual(originalPlan),"pending roster doesn't mutate active execution or borrow origin model");
 rosterModal.Close();Pump(80);
 Find<TextBox>(autoRoom,"Direction").Text="must not dispatch legacy plan";
 Click(autoRoom,"DirectionButton");Pump(80);
 Check(accidentalCalls==0&&rosterRooms.Snapshot(rosterProject).Revision==1&&!Find<Button>(autoRoom,"DirectionButton").IsEnabled,
     "automatic roster inspection starts no model and cannot misleadingly dispatch legacy plan");
 rosterRooms.Cancel(rosterProject,1);pendingFake.Reply.TrySetResult("drained");
 Until(()=>activeRosterRun.IsCompleted,"auto roster fixture drains after user stop");
 autoRoom.Close();Pump(100);
 // Real MainWindow dedicated store + exact per-session registered routes, synthetic HTTP transport.
 var dedicatedProfile=Path.Combine(folder,"dedicated-profile");Directory.CreateDirectory(dedicatedProfile);
 program.GetField("_profile",BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,dedicatedProfile);
 var dedicatedMain=new MainWindow();
 var core=(FluxService)typeof(MainWindow).GetField("_service",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(dedicatedMain)!;
 var prefs=(SessionModelPreferences)typeof(MainWindow).GetField("_preferences",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(dedicatedMain)!;
 var dedicatedStore=(RoomService)typeof(MainWindow).GetField("_projectRooms",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(dedicatedMain)!;
 var legacyStore=Rooms(dedicatedMain);
 var dedicatedProject=core.CreateProject("dedicated fixture");
 var dA=core.CreateSession(dedicatedProject,"frontend","FE-1");var dB=core.CreateSession(dedicatedProject,"backend","BE-1");
 var foreignProject=core.CreateProject("foreign project");core.CreateSession(foreignProject,"foreign title","FE-1");
 var personalProject=core.Snapshot().Projects.Single(x=>x.IsPersonal).Id;
 core.CreateSession(personalProject,"personal excluded","PRIVATE");
 string[] SidebarMembers()=>Find<StackPanel>(dedicatedMain,"WorkersPanel").GetLogicalDescendants().OfType<TextBlock>()
    .Where(x=>x.Name=="ProjectRosterSidebarMember").Select(x=>x.Text??"").ToArray();
 var handler=new DedicatedTransport();
 var registry=new ApiConnectionRegistry(Path.Combine(dedicatedProfile,"fixture-connections.json"),handler);
 var apiA=registry.Register("A","http://127.0.0.1:11001/v1",requiresToken:true);
 var apiB=registry.Register("B","http://127.0.0.1:11002/v1",requiresToken:true);
 registry.SetToken(apiA.Id,"fixture-alpha-token");registry.SetToken(apiB.Id,"fixture-beta-token");
 typeof(MainWindow).GetField("_apiRegistry",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(dedicatedMain,registry);
 prefs.SetCustom(dA,new ProviderSettings{Live=true,MainModel=ModelReference.Encode(apiA.Id,"frontend-fixture")});
 prefs.SetCustom(dB,new ProviderSettings{Live=true,MainModel=ModelReference.Encode(apiB.Id,"backend-fixture")});
 dedicatedMain.Show();Pump(180);
 typeof(MainWindow).GetMethod("SelectProject",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(dedicatedMain,new object[]{dedicatedProject});Pump(100);
 Click(dedicatedMain,"PanelButton");Pump(100);
 Check(SidebarMembers().SequenceEqual(new[]{"FE-1 - frontend","BE-1 - backend"})&&handler.Requests.Count==0&&
    Find<StackPanel>(dedicatedMain,"WorkersPanel").GetLogicalDescendants().OfType<TextBlock>().All(t=>!t.Text!.Contains("DEMO")),
    "main project participant panel reflects exact child role tags, not legacy DEMO or foreign/personal roles");
 Click(dedicatedMain,"RoomButton");Pump(100);
 var dedicated=dedicatedMain.OwnedWindows.OfType<RoomWindow>().Single();
 Check(dedicatedStore.Snapshot(dedicatedProject).Config.Members.Length==0&&handler.Requests.Count==0,"main creates dedicated room with no phantom participants or model calls");
 Click(dedicated,"TeamButton");Pump(100);
 var dm=dedicated.OwnedWindows.OfType<Window>().Single(x=>x.IsVisible);
 dm.GetLogicalDescendants().OfType<Button>().Single(x=>x.Name=="ProjectModeratorPick"&&Equals(x.Tag,dB)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(100);
 Check(dedicatedStore.Snapshot(dedicatedProject).Config.Members.Select(m=>m.Id).SequenceEqual(new[]{dA,dB})&&handler.Requests.Count==0,
    "explicit moderator selects exact automatic child roster, no call");
 dm.Close();Pump(50);
 Find<TextBox>(dedicated,"Direction").Text="project-only-fixture";
 Click(dedicated,"DirectionButton");
 Until(()=>dedicatedStore.Snapshot(dedicatedProject).Phase==RoomPhase.AwaitingUser,"actual independent registered project run awaits user");
 var providerHint=Find<TextBlock>(dedicated,"ProviderHint").Text!;
 Check((providerHint.Contains("로컬 등록 API")||providerHint.Contains("Local registered API"))&&
     !providerHint.Contains("127.0.0.1")&&!providerHint.Contains("fixture-alpha-token")&&!providerHint.Contains("외부"),
     "actual approved local registered route caption, no endpoint or credentials");
 var mlxCaption=RoomProviderCaption.Approved(true,ManagedEngineKind.MlxLm,[],false,false);
 Check(mlxCaption.Contains("MLX")&&!mlxCaption.Contains("API")&&RoomProviderCaption.Approved(true,ManagedEngineKind.Flm,[],false,false).Contains("FLM")&&
    RoomProviderCaption.Approved(true,ManagedEngineKind.LlamaCpp,[],false,false).Contains("llama.cpp")&&
    !RoomProviderCaption.Approved(true,null,[],false,false).Contains("MLX"),
    "managed route captions use actual backend, unknown not guessed");
 Check(handler.Requests.Count==2&&handler.Requests[0].Port==11001&&handler.Requests[0].Model=="frontend-fixture"&&handler.Requests[0].Auth=="fixture-alpha-token"&&
    handler.Requests[1].Port==11002&&handler.Requests[1].Model=="backend-fixture"&&handler.Requests[1].Auth=="fixture-beta-token"&&
    handler.Requests.All(r=>!r.Body.Contains("fixture-alpha-token")&&!r.Body.Contains("fixture-beta-token")),
    "per-child registered models and credentials routed separately without prompt leakage");
 Check(legacyStore.Snapshot(dedicatedProject).Revision==0&&dedicatedStore.Snapshot(dedicatedProject).OriginSessionId==null,
    "independent project run does not touch individual room or session history");
 Click(dedicated,"ApproveButton");Pump(100);
 Check(dedicatedStore.Snapshot(dedicatedProject).Phase==RoomPhase.Completed,"user confirms dedicated project result");
 // Consent preview must refuse a changed roster without dispatch.
 var externalApi=registry.Register("external fixture","https://example.org/v1",true);
 prefs.SetCustom(dA,new ProviderSettings{Live=true,MainModel=ModelReference.Encode(externalApi.Id,"external-model")});
 Find<TextBox>(dedicated,"Direction").Text="review fixture";
 Click(dedicated,"DirectionButton");Pump(180);
 var consent=dedicated.OwnedWindows.OfType<Window>().Single(w=>w.IsVisible);
 var preview=string.Join("|",consent.GetLogicalDescendants().OfType<TextBlock>().Select(t=>t.Text));
 Check(preview.Contains("example.org")&&!preview.Contains("fixture-alpha-token")&&handler.Requests.Count==2,"dedicated external consent preview identifies destination without secrets");
 var newChild=core.CreateSession(dedicatedProject,"next child","BE-2");
 consent.Close(true);Pump(200);
 Check(handler.Requests.Count==2&&dedicatedStore.Snapshot(dedicatedProject).Revision==1,"roster mutation during consent prevents any dispatch");
 prefs.SetCustom(dA,new ProviderSettings{Live=true,MainModel=ModelReference.Encode(apiA.Id,"frontend-fixture")});
 prefs.SetCustom(newChild,new ProviderSettings{Live=true,MainModel=ModelReference.Encode(apiB.Id,"backend-fixture")});
 handler.PauseNext=true;
 Find<TextBox>(dedicated,"Direction").Text="next revision fixture";
 Click(dedicated,"DirectionButton");
 Until(()=>handler.Paused.Task.IsCompleted,"actual dedicated room waits for controlled fixture");
 var frozen=dedicatedStore.Snapshot(dedicatedProject).Config.Members;
 var future=core.CreateSession(dedicatedProject,"future","FE-2");
 Pump(120);
 Check(frozen.Length==3&&dedicatedStore.Snapshot(dedicatedProject).Config.Members.SequenceEqual(frozen)&&
    Find<TextBlock>(dedicated,"RosterSummary").Text!.Contains("4"),"new child immediately visible while live revision remains frozen");
 Pump(120);
 Check(SidebarMembers().Length==4&&SidebarMembers().Contains("FE-2 - future")&&
    Find<StackPanel>(dedicatedMain,"WorkersPanel").GetLogicalDescendants().OfType<TextBlock>().Any(t=>t.Text!.Contains("다음 리비전 대기")||t.Text.Contains("Pending next revision")),
    "main sidebar updates active dedicated roster with new pending child");
 handler.Release.TrySetResult(true);
 Until(()=>dedicatedStore.Snapshot(dedicatedProject).Phase==RoomPhase.AwaitingUser,"controlled dedicated revision completes");
 Check(dedicatedStore.Snapshot(dedicatedProject).Messages.Where(m=>m.Revision==2).All(m=>m.MemberId!=future),
    "pending child not injected into active transcript");
 Click(dedicated,"ApproveButton");Pump(80);
 // Opt-in bounded late-role answer from the actual dedicated window; no hidden extra calls.
 prefs.SetCustom(future,new ProviderSettings{Live=true,MainModel=ModelReference.Encode(apiA.Id,"frontend-fixture")});
 Click(dedicated,"TeamButton");Pump(100);
 var optDialog=dedicated.OwnedWindows.OfType<Window>().Single(w=>w.IsVisible);
 var followToggle=optDialog.GetLogicalDescendants().OfType<CheckBox>().Single(x=>x.Name=="DependencyFollowupToggle");
 Check(followToggle.IsEnabled&&followToggle.IsChecked==false,"dedicated followup explicit opt-in");
 followToggle.IsChecked=true;followToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump(120);
 Check(dedicatedStore.Snapshot(dedicatedProject).Config.DependencyFollowup&&handler.Requests.Count>2,"opt-in saves setting without inference");
 optDialog.Close();Pump(60);
 int beforeFollow=handler.Requests.Count;
 handler.DependencyTarget=dA;handler.DependencyAsker=future;handler.PauseFollowup=true;
 Find<TextBox>(dedicated,"Direction").Text="late question fixture";
 Click(dedicated,"DirectionButton");
 Until(()=>handler.FollowupPaused.Task.IsCompleted,"actual late question routes to designated peer");
 var waitingFollow=dedicatedStore.Snapshot(dedicatedProject);
 Check(waitingFollow.WaitingForMemberId==dA&&waitingFollow.WaitingForQuestionId.HasValue&&
    Find<TextBlock>(dedicated,"RoomStatus").Text!.Contains("FE-1")&&handler.Requests.Count==beforeFollow+4,
    "exact followup waits for addressed role before moderator");
 handler.FollowupRelease.TrySetResult(true);
 Until(()=>dedicatedStore.Snapshot(dedicatedProject).Phase==RoomPhase.AwaitingUser,"followup reply permits moderator proposal");
 Check(handler.Requests.Count==beforeFollow+5&&dedicatedStore.Snapshot(dedicatedProject).Messages.Count(m=>m.Revision==3&&m.FollowupQuestionId.HasValue)==1,
    "one targeted extra rather than repeating team, user approval still required");
 Click(dedicated,"ApproveButton");Pump(80);
 handler.FailFollowupOnce=true;
 int beforeFailure=handler.Requests.Count;
 Find<TextBox>(dedicated,"Direction").Text="failed followup fixture";
 Click(dedicated,"DirectionButton");
 Until(()=>dedicatedStore.Snapshot(dedicatedProject).FailedTurn!=null,"actual project followup fails recoverably with no automatic retry");
 var failedFollow=dedicatedStore.Snapshot(dedicatedProject);
 Check(failedFollow.FailedTurn!.FollowupQuestionId.HasValue&&handler.Requests.Count==beforeFailure+4&&Find<Button>(dedicated,"ResumeProjectButton").IsVisible,
    "exact failed question visible for explicit resume");
 var pendingNew=core.CreateSession(dedicatedProject,"pending during failure","FE-3");Pump(80);
 Click(dedicated,"ResumeProjectButton");
 Until(()=>dedicatedStore.Snapshot(dedicatedProject).Phase==RoomPhase.AwaitingUser,"resume frozen question even with new pending child");
 Check(handler.Requests.Count==beforeFailure+6&&dedicatedStore.Snapshot(dedicatedProject).Config.Members.All(m=>m.Id!=pendingNew)&&
    dedicatedStore.Snapshot(dedicatedProject).Messages.Count(m=>m.Revision==4&&m.FollowupQuestionId.HasValue)==1,
    "explicit resume only re-infers failed turn then moderator, does not inject pending child");
 Click(dedicated,"ApproveButton");Pump(80);
 dedicated.Close();Pump(80);
 for(int i=0;i<6;i++)core.CreateSession(dedicatedProject,"extra "+i,"EXTRA-"+i);
 Pump(160);
 Check(SidebarMembers().Length==11&&Find<TextBlock>(dedicatedMain,"GoalStatus").Text!.Contains("9"),
    "main sidebar shows every child over nine, explicit execution limit");
 typeof(MainWindow).GetMethod("SelectProject",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(dedicatedMain,new object[]{foreignProject});Pump(100);
 Check(SidebarMembers().SequenceEqual(new[]{"FE-1 - foreign title"}),"project switch with same role tag retains exact project identity");
 typeof(MainWindow).GetMethod("SelectProject",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(dedicatedMain,new object[]{personalProject});Pump(100);
 Check(SidebarMembers().Length==0&&Find<TextBlock>(dedicatedMain,"ParticipantPanelTitle").Text!.Contains("개인"),
    "personal workspace retains distinct legacy participant presentation");
 dedicatedMain.Close();Pump(100);


}
finally{Directory.Delete(folder,true);}
sealed class Delayed : IChatRoomProvider {
 public string Name=>"delayed-ignored-cancellation";
 public TaskCompletionSource<bool> Entered {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public TaskCompletionSource<string> Reply {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct){Entered.TrySetResult(true);return Reply.Task;}
}
sealed class Fast : IChatRoomProvider {
 public string Name=>"fast-mock";
 public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)=>Task.FromResult(request.IsModerator?"current decision":"current participant");
}

sealed class BlockedDialogue(Guid fe,Guid be):IChatRoomProvider
{
 public string Name=>"fixture";
 public Task<string> RespondAsync(RoomTurnRequest r,CancellationToken ct)
 {
     if(r.IsModerator) throw new Exception("moderator should never run with unresolved required question");
     if(r.Speaker.Id==fe)
         return Task.FromResult("질문합니다.\n```nflux-dialogue\n"+System.Text.Json.JsonSerializer.Serialize(
             new{ask=new{to=be,question="fixture dependency",required=true}})+"\n```");
     var q=r.Dialogue!.Inbox.Single();
     return Task.FromResult("답변할 수 없습니다.\n```nflux-dialogue\n"+System.Text.Json.JsonSerializer.Serialize(
         new{reply=new{question_id=q.QuestionMessageId,status="blocked",answer="fixture blocker"}})+"\n```");
 }
}

sealed class DedicatedTransport:HttpMessageHandler
{
 public List<(int Port,string Model,string? Auth,string Body)> Requests{get;}=[];
 public bool PauseNext;
 public Guid? DependencyTarget,DependencyAsker;public bool PauseFollowup,FailFollowupOnce;
 public TaskCompletionSource<bool> FollowupPaused{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public TaskCompletionSource<bool> FollowupRelease{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public TaskCompletionSource<bool> Paused{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public TaskCompletionSource<bool> Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
 {
   var body=await request.Content!.ReadAsStringAsync(ct);using var json=JsonDocument.Parse(body);
   Requests.Add((request.RequestUri!.Port,json.RootElement.GetProperty("model").GetString()!,request.Headers.Authorization?.Parameter,body));
   if(PauseNext){PauseNext=false;Paused.TrySetResult(true);await Release.Task.WaitAsync(ct);}
   string answer="fixture reply";
   using var input=JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
   if(input.RootElement.TryGetProperty("followup_question_id",out var q)&&q.ValueKind==JsonValueKind.String)
   {
      if(FailFollowupOnce){FailFollowupOnce=false;return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{choices=new[]{new{message=new{content="partial fixture"},finish_reason="length"}}}),Encoding.UTF8,"application/json")};}
      if(PauseFollowup){PauseFollowup=false;FollowupPaused.TrySetResult(true);await FollowupRelease.Task.WaitAsync(ct);}
      answer="public dedicated answer\n```nflux-dialogue\n"+JsonSerializer.Serialize(new{reply=new{question_id=q.GetGuid(),status="answered",answer="actual dependency answer"}})+"\n```";
   }
   else if(DependencyAsker.HasValue&&input.RootElement.GetProperty("speaker").GetProperty("id").GetGuid()==DependencyAsker)
      answer="public question\n```nflux-dialogue\n"+JsonSerializer.Serialize(new{ask=new{to=DependencyTarget,question="actual late dependency",required=true}})+"\n```";
   return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{choices=new[]{new{message=new{content=answer},finish_reason="stop"}}}),Encoding.UTF8,"application/json")};
 }
}
