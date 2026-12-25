using Avalonia;
using Avalonia.Headless;
using Avalonia.Skia;
using Avalonia.Threading;
using Flux.Core.Rooms;
using Flux.Core.Sandbox;
using Flux.Desktop;
AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
static void Pump(int ms) { using var c=new CancellationTokenSource(ms); Dispatcher.UIThread.MainLoop(c.Token); }
if (args.Contains("--artifact",StringComparer.Ordinal))
{
    var temp = Directory.CreateTempSubdirectory("nflux-artifact-preview-");
    try
    {
        var service=new RoomService(Path.Combine(temp.FullName,"rooms.json"));
        var id=Guid.NewGuid();service.EnsureRoom(id);
        service.StartAsync(id,"Synthetic demonstration: draft a simple text file.",new PreviewProvider()).GetAwaiter().GetResult();
        var room=service.Snapshot(id);
        var source=room.Messages.First(x=>x.Kind==RoomMessageKind.Member);
        var proposal=ArtifactProposalParser.Parse(source,room.Revision).Proposal ?? throw new Exception("No proposal");
        var window=new ArtifactReviewWindow(service,id,proposal,runtimeDiscovery:()=>Array.Empty<SandboxRuntimeAvailability>());
        window.Show(); Pump(650);
        using(var screenshot=window.CaptureRenderedFrame()) screenshot?.Save(args.FirstOrDefault(x=>x!="--artifact")??"nflux-artifact-preview.png");
        window.Close();
    }
    finally { temp.Delete(true); }
}
else
{
    var w=new MainWindow(); w.Show(); Pump(800);
    using(var screenshot=w.CaptureRenderedFrame()) screenshot?.Save(args.Length>0?args[0]:"nflux-preview.png");
    w.Close();
}
sealed class PreviewProvider : IChatRoomProvider
{
    public string Name => "Synthetic demo preview";
    public Task<string> RespondAsync(RoomTurnRequest request,CancellationToken ct)=>
        Task.FromResult("파일 초안 예시입니다. 아직 실제 파일을 만들지 않았습니다.\n```nflux-artifact\n{\"description\":\"간단한 Python 파일 초안\",\"files\":[{\"relativePath\":\"examples/hello.py\",\"text\":\"# Synthetic proposal\\nprint('Hello, nflux!')\\n\"}]}\n```");
}
