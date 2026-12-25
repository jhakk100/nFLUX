using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Flux.Core;
using Flux.Core.Connections;
using Flux.Core.Rooms;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Flux.Cli.Tests")]

namespace Flux.Cli;

public static class CliApplication
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    private const string Help = """
        nflux-cli [--data-dir <절대경로>] <명령>
        help | status | list | project list | project create <이름>
        room status <project>
        room start   <project> <session> <rev>             표준입력 한 줄에 목표
        room revise  <project> <session> <rev>             표준입력 한 줄에 수정 목표
        room resume  <project> <session> <rev> [failureId]
        room cancel  <project> <session> <rev>
        room approve <project> <session> <rev> <proposalId>
        room override <project> <session> <rev> [decisionId]   표준입력 한 줄에 직접 결정
        engine list | engine status                       현재 CLI 프로세스 조회
        engine start --kind llama-cpp|flm|mlx-lm --exe <절대경로> --model <GGUF 경로, FLM 태그 또는 MLX 폴더> --approve-start
          같은 프로세스에서 engine status, engine run --instance <ID> --approve-run 다음 줄에 질문,
          engine stop --instance <ID> --approve-stop 또는 EOF로 종료합니다.

        room은 별도 프로필의 오프라인 데모입니다. engine start는 직접 선택한 실행 파일과 모델을 시작합니다.
        신뢰하는 실행 파일만 승인하세요. FLM 자체의 네트워크 사용 가능성이 있습니다.
        mlx-lm은 Apple Silicon Mac의 신뢰한 ARM64 Python과 완전한 로컬 모델 폴더만 사용하며, 비공개 표준입출력으로 실행합니다.
        list에서 프로젝트와 세션 ID, room status에서 현재 revision과 승인 ID를 확인하세요.
        실행 중 Ctrl+C로 중지합니다. 중재안은 명시적으로 승인해야 합니다.
        """;

    public static Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error,
        CancellationToken ct = default)
        => ExecuteAsync(args, input, output, error, null, ct);

    internal static async Task<int> ExecuteAsync(string[] args, TextReader input, TextWriter output, TextWriter error,
        IManagedEngineCommands? injected, CancellationToken ct)
    {
        int Fail(int code, string message) { error.WriteLine(message); return code; }
        void Print(object item) => output.WriteLine(JsonSerializer.Serialize(item, Json));
        try
        {
            ct.ThrowIfCancellationRequested();
            string? root = null;
            if (args is ["--data-dir", var path, ..])
            {
                if (!Path.IsPathFullyQualified(path)) throw new ArgumentException();
                root = Path.GetFullPath(path);
                args = args[2..];
            }
            if (args is [] or ["help" or "--help" or "-h"])
            {
                output.WriteLine(Help);
                return 0;
            }
            if (args is ["engine", ..])
            {
                try
                {
                    // Independent CLI processes can otherwise each acquire an in-process
                    // managed engine. Retain the user-level lease through engine disposal.
                    using var engineLease = injected == null && args is ["engine", "start", .., "--approve-start"]
                        ? AcquireLease(DefaultRoot, "engine.lock") : null;
                    await using var engine = injected == null ? new ManagedLocalEngine() : null;
                    var commands = injected ?? new ManagedEngineCommands(engine!);
                    return await EngineSession.RunAsync(args, commands, input, Print, Fail, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Fail(130, "엔진 세션을 중지했습니다."); }
                catch (Exception) { return Fail(6, "엔진 명령이 실패했습니다. 다른 CLI 실행 여부, 실행 파일과 모델을 확인하세요."); }
            }

            if (args is not (["status"] or ["list"] or ["project"] or ["project", "list"] or
                ["project", "create", _] or ["room", "status", _] or
                ["room", "start" or "revise" or "resume" or "cancel" or "override", _, _, _] or
                ["room", "resume" or "approve" or "override", _, _, _, _])) throw new ArgumentException();

            // Opening Core services recovers interrupted runs. Hold a profile-wide lease first
            // so another invocation cannot mark this process's active room interrupted.
            root ??= DefaultRoot;
            using var lease = AcquireLease(root, "cli.lock");
            var core = new FluxService(Path.Combine(root, "cli-state.json"));
            var state = core.Snapshot();
            if (args is ["status"])
            {
                Print(new { mode = "offline-demo", projects = state.Projects.Length, sessions = state.Sessions.Length });
                return 0;
            }
            if (args is ["project", "create", var name])
            {
                if (name.Any(char.IsControl) || name.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException();
                var projectId = core.CreateProject(name);
                var sessionId = core.CreateSession(projectId);
                Print(new { projectId, sessionId });
                return 0;
            }
            if (args[0] is "list" or "project")
            {
                Print(new { projects = state.Projects.Select(p => new
                {
                    p.Id, p.Name, sessions = state.Sessions.Where(s => s.ProjectId == p.Id).Select(s => new { s.Id, s.Title })
                }) });
                return 0;
            }

            var project = Id(args[2]);
            if (!state.Projects.Any(p => p.Id == project)) throw new InvalidOperationException();
            var rooms = new RoomService(Path.Combine(root, "cli-rooms.json"));
            var room = rooms.EnsureRoom(project);
            var action = args[1];
            if (action != "status")
            {
                var session = Id(args[3]);
                if (!int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out int rev))
                    throw new ArgumentException();
                if (room.Revision != rev || !state.Sessions.Any(s => s.Id == session && s.ProjectId == project) ||
                    (action != "start" && room.OriginSessionId != session))
                    throw new InvalidOperationException();
                ct.ThrowIfCancellationRequested();
                if ((action is "start" or "revise" or "resume") &&
                    (room.Config.DecisionMode != RoomDecisionMode.UserApproval || room.Config.Members.Any(m => m.Model != "demo")))
                    return Fail(3, "데모 전용 CLI에서 다른 모델이나 자율 결정을 대신 실행할 수 없습니다.");
                var demo = new RoomDemoProvider();
                switch (action)
                {
                    case "start":
                        await rooms.StartAsync(project, session, await ReadTextAsync(input, 32000, ct), demo, ct);
                        break;
                    case "revise":
                        await rooms.ReviseAsync(project, rev, await ReadTextAsync(input, 32000, ct), demo, ct);
                        break;
                    case "resume":
                        if (args.Length == 6)
                            await rooms.ResumeFailedTurnAsync(project, rev, Id(args[5]), demo, ct);
                        else if (room.FailedTurn != null)
                            return Fail(3, "현재 실패한 차례의 failureId를 지정하세요.");
                        else await rooms.ResumeAsync(project, rev, demo, ct);
                        break;
                    case "cancel":
                        if (room.Phase is not (RoomPhase.WaitingForModel or RoomPhase.AwaitingUser) && room.FailedTurn is null)
                            throw new InvalidOperationException();
                        rooms.Cancel(project, rev);
                        break;
                    case "approve":
                        rooms.Approve(project, rev, Id(args[5]));
                        break;
                    case "override":
                        rooms.Override(project, rev, args.Length == 6 ? Id(args[5]) : null,
                            await ReadTextAsync(input, 16000, ct));
                        break;
                    default: throw new ArgumentException();
                }
                room = rooms.Snapshot(project);
            }
            Print(new
            {
                mode = "offline-demo", room.ProjectId, sessionId = room.OriginSessionId, room.Revision, room.Phase,
                room.CanContinue, failureId = room.FailedTurn?.Id, failureKind = room.FailedTurn?.Kind,
                failedMemberId = room.FailedTurn?.MemberId, room.WaitingForMemberId,
                proposalId = room.Phase == RoomPhase.AwaitingUser ? room.Messages[^1].Id : (Guid?)null,
                decisionId = room.Revisions.LastOrDefault()?.DecisionMessageId,
                room.Proposal, room.FinalDecision
            });
            if (ct.IsCancellationRequested) return 130;
            return action != "status" && room.Phase == RoomPhase.Failed ? 5 : 0;
        }
        catch (OperationCanceledException) { return Fail(130, "실행을 중지했습니다."); }
        catch (ArgumentException) { return Fail(2, "명령 또는 입력을 확인하세요. nflux-cli help"); }
        catch (InvalidOperationException) { return Fail(3, "프로젝트·세션·리비전 또는 승인 대상을 다시 확인하세요."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Fail(4, "저장소를 열거나 저장하지 못했습니다. 실행 중인 CLI와 파일 상태를 확인하세요."); }
        catch (Exception) { return Fail(1, "명령을 처리하지 못했습니다."); }
    }

    private static Guid Id(string text) => Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty
        ? id : throw new ArgumentException();

    private static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nflux-cli");

    internal static FileStream AcquireLease(string root, string fileName)
    {
        if (!Path.IsPathFullyQualified(root)) throw new IOException();
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        return new FileStream(Path.Combine(root, fileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static async Task<string> ReadTextAsync(TextReader input, int max, CancellationToken ct)
    {
        var buffer = new char[max + 1];
        int length = 0;
        while (length < buffer.Length)
        {
            var count = await input.ReadAsync(buffer.AsMemory(length), ct);
            if (count == 0) break;
            var end = Array.FindIndex(buffer, length, count, c => c is '\r' or '\n');
            if (end >= 0) { length = end; break; }
            length += count;
        }
        if (length == 0 || length > max) throw new ArgumentException();
        ct.ThrowIfCancellationRequested();
        return new string(buffer, 0, length);
    }
}
