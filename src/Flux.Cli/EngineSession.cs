using Flux.Core.Connections.Flm;
using System.Text;
using Flux.Core.Connections;
using Flux.Core.Rooms;

namespace Flux.Cli;

internal static class EngineSession
{
    internal static async Task<int> RunAsync(string[] args, IManagedEngineCommands commands, TextReader input,
        Action<object> print, Func<int, string, int> fail, CancellationToken ct)
    {
        if (args is ["engine", "list"])
        {
            print(new { adapters = commands.List() });
            return 0;
        }
        if (args is ["engine", "status"])
        {
            var running = commands.Status() != null;
            if (commands.MlxDiagnostic() is { } report) print(new { scope = "current-cli-process", running, diagnostic = report });
            else print(new { scope = "current-cli-process", running });
            return 0;
        }
        if (args is ["engine", "start", "--kind", _, "--exe", _, "--model", _])
            return fail(3, "실행 파일과 모델을 검토하고 --approve-start로 승인하세요.");
        if (args is not ["engine", "start", "--kind", "llama-cpp" or "flm" or "mlx-lm", "--exe", _,
            "--model", _, "--approve-start"])
            return fail(2, "엔진 명령을 확인하세요. nflux-cli help");
        var exe = args[5];
        var model = args[7];
        if (!LocalPath(exe) || string.IsNullOrWhiteSpace(model) || model.Length > 4096 || model.Any(char.IsControl) ||
            ((args[3] is "llama-cpp" or "mlx-lm") && !LocalPath(model)) || (args[3] == "flm" && model.StartsWith('-')))
            return fail(2, "엔진 명령을 확인하세요. nflux-cli help");
        if (commands.Status() != null) return fail(3, "이미 실행 중인 엔진은 인수할 수 없습니다.");
        var kind = args[3] switch
        {
            "flm" => ManagedEngineKind.Flm,
            "mlx-lm" => ManagedEngineKind.MlxLm,
            _ => ManagedEngineKind.LlamaCpp
        };
        if (!commands.List().Any(d => d.Kind == kind && d.PlatformSupported))
            return fail(6, "현재 OS에서 지원하지 않는 엔진입니다.");
        ct.ThrowIfCancellationRequested();
        // MLX uses the existing private pipe adapter, not an HTTP server. No install/download or fallback.
        // Conservative fixed context/output and no reasoning request fields for this text-only CLI.
        var config = kind == ManagedEngineKind.MlxLm
            ? new ManagedEngineConfig(kind, exe, model, ContextSize: 4096, ReasoningEffort: null, MaxTokens: 768)
            : new ManagedEngineConfig(kind, exe, model);
        MlxWorkerDiagnostic? published = null;
        void WorkerDiagnostic()
        {
            if (kind == ManagedEngineKind.MlxLm && commands.MlxDiagnostic() is { } report && report != published)
            {
                published = report;
                print(new { state = "worker-diagnostic", diagnostic = report });
            }
        }
        ManagedEngineInfo current;
        try { current = await commands.StartAsync(config, approved: true, ct: ct); }
        catch (FlmStartupTimeoutException ex) when (!ct.IsCancellationRequested)
        {
            return fail(6, $"FLM Timeout ({ex.Stage}) · {ex.Message}");
        }
        catch (FlmStartupException ex) when (!ct.IsCancellationRequested)
        {
            return fail(6, $"FLM ({ex.Stage}) · {ex.Message}");
        }
        catch { WorkerDiagnostic(); throw; }
        var instance = current.RoomModel;
        bool stopped = false;
        bool unresolvedTurnFailure = false;
        int SessionResult() => unresolvedTurnFailure ? fail(6, "마지막 모델 요청은 답변 없이 실패했습니다.") : 0;
        void Ready()
        {
            if (kind == ManagedEngineKind.MlxLm) print(new { state = "ready", kind, instance, transport = "private-stdio" });
            else print(new { state = "ready", kind, instance });
        }
        try
        {
            if (current.Kind != kind || !ManagedLocalEngine.IsManagedModel(instance) || commands.Status() != current ||
                (kind == ManagedEngineKind.MlxLm && current.Port != 0))
                return fail(3, "시작한 엔진을 확인할 수 없습니다.");
            ct.ThrowIfCancellationRequested();
            Ready();
            while (true)
            {
                var command = await ReadLineAsync(input, 256, ct);
                if (command == null) return SessionResult();
                if (commands.Status() != current) { WorkerDiagnostic(); return fail(3, "세션의 엔진이 변경되었습니다."); }
                var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words is ["engine", "status"])
                {
                    Ready();
                    continue;
                }
                if (words is not ["engine", "run" or "stop", "--instance", _, ..] || words.Length > 5)
                    return fail(2, "engine status, run 또는 stop 명령을 확인하세요.");
                bool stop = words[1] == "stop";
                if (words[3] != instance || words.Length != 5 || words[4] != (stop ? "--approve-stop" : "--approve-run"))
                    return fail(3, "현재 실행 ID와 작업별 명시적 승인이 필요합니다.");
                if (stop)
                {
                    await commands.StopAsync(instance);
                    stopped = true;
                    if (kind == ManagedEngineKind.MlxLm && commands.MlxDiagnostic() is { } report)
                        print(new { state = "stopped", diagnostic = report });
                    else print(new { state = "stopped" });
                    return SessionResult();
                }

                print(new { state = "awaiting-input" });
                var prompt = await ReadLineAsync(input, 32000, ct);
                if (string.IsNullOrWhiteSpace(prompt)) return fail(2, "질문 한 줄을 입력하세요.");
                if (commands.Status() != current) { WorkerDiagnostic(); return fail(3, "세션의 엔진이 변경되었습니다."); }
                ct.ThrowIfCancellationRequested();
                var speaker = new RoomMember(Guid.NewGuid(), "CLI", instance, "사용자의 질문에 공개 답변만 제공합니다.");
                var request = new RoomTurnRequest(prompt, speaker, [], false, 1, RoomDecisionMode.UserApproval);
                var previousCompletion = commands.LatestCompletion();
                ModelCompletionDiagnostic? TurnCompletion()
                {
                    var latest = commands.LatestCompletion();
                    // No completed POST means no diagnostic for this turn. Never
                    // attribute an earlier successful/failed request to this one.
                    return latest == previousCompletion ? null : latest;
                }
                string answer;
                try
                {
                    answer = await commands.RunAsync(request, approved: true, ct: ct);
                }
                catch (ModelOutputException ex) when (!ct.IsCancellationRequested &&
                    kind != ManagedEngineKind.MlxLm && commands.Status() == current)
                {
                    // These exceptions are derived from a complete HTTP response,
                    // not a timeout/transport failure with unknown server activity.
                    // Preserve this owned engine for the next explicitly approved
                    // command; never replay the previous request or call a fallback.
                    unresolvedTurnFailure = true;
                    print(new { state = "turn-failed", reason = ex.Reason.ToString(),
                        requestedMaxTokens = ex.RequestedMaxTokens, canRunAgain = true,
                        diagnostic = TurnCompletion(), message = ex.Message });
                    continue;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var diagnostic = TurnCompletion();
                    // Only typed, bounded fields; no exception text or provider body.
                    print(new { state = "turn-failed",
                        reason = ex is ModelOutputException output ? output.Reason.ToString() :
                            ex is TimeoutException ? "Timeout" : diagnostic?.Outcome.ToString() ?? "Unknown",
                        canRunAgain = false, diagnostic,
                        message = "모델 요청을 완료하지 못했습니다. 엔진 상태를 확인하세요. 자동 재전송하지 않았습니다." });
                    throw;
                }
                ct.ThrowIfCancellationRequested();
                if (commands.Status() != current || string.IsNullOrWhiteSpace(answer) || answer.Length > 4000)
                {
                    WorkerDiagnostic();
                    return fail(6, "현재 실행의 완전한 답변을 확인할 수 없습니다.");
                }
                unresolvedTurnFailure = false;
                print(new { state = "answered", answer });
            }
        }
        catch (InvalidDataException) { return fail(2, "명령 또는 질문이 너무 깁니다."); }
        catch { WorkerDiagnostic(); throw; }
        finally
        {
            // The command owns only its newly started instance. Never target an arbitrary PID or a replacement.
            if (!stopped && commands.Status() == current)
            {
                try { await commands.StopAsync(instance); }
                catch { WorkerDiagnostic(); throw; }
            }
        }
    }

    private static bool LocalPath(string path) => path.Length is > 0 and <= 4096 && Path.IsPathFullyQualified(path)
        && !path.Any(char.IsControl) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal);

    // Console.In can block synchronously. Cancellation must still reach the owner's finally block.
    private static Task<string?> ReadLineAsync(TextReader input, int max, CancellationToken ct) =>
        Task.Run<string?>(() =>
        {
            var value = new StringBuilder();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int c = input.Read();
                if (c == -1 && value.Length == 0) return null;
                if (c == -1 || c == '\n')
                {
                    if (value.Length > 0 && value[^1] == '\r') value.Length--;
                    if (value.Length > max) throw new InvalidDataException();
                    return value.ToString();
                }
                if ((value.Length >= max && c != '\r') || value.Length > max) throw new InvalidDataException();
                value.Append((char)c);
            }
        }, ct).WaitAsync(ct);
}
