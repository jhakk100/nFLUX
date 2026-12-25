using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Flux.Core.Sandbox;

internal static class SandboxRuntimeDiscovery
{
    // No invocation, installation, daemon start, or PATH-based executable execution.
    public static IReadOnlyList<SandboxRuntimeAvailability> Detect()
        => Enum.GetValues<SandboxRuntimeKind>().Select(kind =>
        {
            var path = Candidates(kind).FirstOrDefault(File.Exists);
            return new SandboxRuntimeAvailability(kind, path,
                path is null ? "설치된 CLI를 찾지 못했습니다." :
                kind == SandboxRuntimeKind.Podman && !OperatingSystem.IsLinux()
                    ? "CLI는 설치되어 있으나 이 OS의 로컬 Podman 머신 연결은 아직 지원하지 않습니다."
                    : "CLI 발견 (데몬·이미지 실행 가능 여부는 미확인).");
        }).ToArray();

    private static IEnumerable<string> Candidates(SandboxRuntimeKind kind)
    {
        var binary = kind == SandboxRuntimeKind.Docker ? "docker" : "podman";
        if (OperatingSystem.IsWindows())
        {
            // Docker Desktop's documented per-user installation path (no PATH lookup).
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (kind == SandboxRuntimeKind.Docker && Path.IsPathFullyQualified(local))
                yield return Path.Combine(local, "Programs", "DockerDesktop", "resources", "bin", "docker.exe");
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(pf))
            {
                if (kind == SandboxRuntimeKind.Docker)
                    yield return Path.Combine(pf, "Docker", "Docker", "resources", "bin", "docker.exe");
                else
                {
                    yield return Path.Combine(pf, "RedHat", "Podman", "podman.exe");
                    yield return Path.Combine(pf, "Podman", "podman.exe");
                }
            }
            yield break;
        }
        if (OperatingSystem.IsMacOS())
        {
            if (kind == SandboxRuntimeKind.Docker)
                yield return "/Applications/Docker.app/Contents/Resources/bin/docker";
            yield return "/opt/homebrew/bin/" + binary;
        }
        yield return "/usr/bin/" + binary;
        yield return "/usr/local/bin/" + binary;
    }
}

internal sealed class CliSandboxRunner : ISandboxContainerRunner
{
    private sealed record Connection(string Exe, string WorkDirectory, string[] Prefix);
    private sealed record CliResult(int ExitCode, string Stdout, string Stderr)
    {
        public string Log => SandboxWorkflow.BoundLog(Stdout + "\n" + Stderr);
    }

    public async Task<SandboxContainerResult> RunAsync(SandboxContainerRequest request, CancellationToken ct)
    {
        SandboxWorkflow.ValidateSpec(request.Spec);
        var spec = request.Spec;
        var runtime = SandboxRuntimeDiscovery.Detect().Single(r => r.Runtime == spec.Runtime);
        if (!runtime.Installed)
            return new(null, false, "", $"{spec.Runtime} CLI가 설치되어 있지 않습니다. 호스트에서 대신 실행하지 않습니다.");
        if (spec.Runtime == SandboxRuntimeKind.Podman && !OperatingSystem.IsLinux())
            return new(null, false, "", "이 OS의 Podman 머신 연결은 아직 지원하지 않습니다. 로컬 Docker Linux 컨테이너가 필요합니다.");

        SandboxFiles.CheckNoLinks(request.InputDirectory);
        SandboxFiles.CheckNoLinks(request.OutputDirectory);
        if (SandboxFiles.Within(request.InputDirectory, request.OutputDirectory) ||
            SandboxFiles.Within(request.OutputDirectory, request.InputDirectory))
            throw new IOException("컨테이너 입력/출력 폴더는 분리되어야 합니다.");
        if (request.InputDirectory.Contains(',') || request.OutputDirectory.Contains(',') || request.InputDirectory.Contains('"') || request.OutputDirectory.Contains('"') ||
            request.InputDirectory.Any(char.IsControl) || request.OutputDirectory.Any(char.IsControl))
            throw new IOException("마운트 경로에 지원되지 않는 문자가 포함되어 있습니다.");

        var cliDir = Path.Combine(Path.GetDirectoryName(request.OutputDirectory)!, "cli-" + request.Stage.ToString().ToLowerInvariant());
        Directory.CreateDirectory(cliDir);
        SandboxFiles.CheckNoLinks(cliDir);
        var prefix = new List<string>();
        if (spec.Runtime == SandboxRuntimeKind.Docker)
        {
            prefix.AddRange(["--config", cliDir]);
            var socket = DockerSocket();
            if (socket is null)
                return new(null, false, "", "로컬 Docker 엔진 소켓을 찾지 못했습니다. 데몬을 자동 시작하지 않습니다.");
            prefix.AddRange(["--host", socket]);
        }
        else
            prefix.Add("--remote=false");
        var connection = new Connection(runtime.ExecutablePath!, cliDir, prefix.ToArray());

        CliResult image;
        try
        {
            image = await TimedAsync(connection, ["image", "inspect", "--format",
                "{{.Id}}|{{.Os}}|{{json .Config.Volumes}}", spec.Image], 15, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, false, "", SandboxWorkflow.BoundLog("로컬 이미지 확인 실패: " + ex.Message));
        }
        if (image.ExitCode != 0)
            return new(null, false, image.Log, "로컬 이미지/데몬 확인 실패. 이미지를 다운로드하거나 데몬을 자동 시작하지 않습니다.");
        var info = image.Stdout.Trim().Split('|');
        if (info.Length != 3 || info[1] != "linux" || info[2] is not ("null" or "{}") ||
            !Regex.IsMatch(info[0], @"^(?:sha256:)?[a-fA-F0-9]{64}$"))
            return new(null, false, "", "Linux 이미지 ID와 VOLUME 없음이 확인되지 않아 실행하지 않습니다.");
        var imageId = info[0].StartsWith("sha256:") ? info[0] : "sha256:" + info[0];
        var name = "flux-sandbox-" + request.JobId.ToString("N") + "-" + (request.Stage == SandboxStage.Generation ? "g" : "v");
        var labelValue = request.JobId.ToString("N") + ":" + request.Stage.ToString();
        var args = new List<string>
        {
            "container", "create", "--name", name, "--label", "io.flux.sandbox.job=" + labelValue,
            "--pull", "never", "--network", "none", "--ipc", "none", "--read-only",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--user", "1000:1000", "--no-healthcheck", "--log-driver", "none", "--restart", "no",
            "--memory", spec.Limits.MemoryMiB.ToString(CultureInfo.InvariantCulture) + "m",
            "--memory-swap", spec.Limits.MemoryMiB.ToString(CultureInfo.InvariantCulture) + "m",
            "--cpus", spec.Limits.Cpu.ToString(CultureInfo.InvariantCulture),
            "--pids-limit", spec.Limits.Pids.ToString(CultureInfo.InvariantCulture),
            "--tmpfs", "/tmp:rw,nosuid,nodev,noexec,size=64m",
            "--mount", "type=bind,src=" + request.InputDirectory + ",dst=/input,readonly",
            "--mount", "type=bind,src=" + request.OutputDirectory + ",dst=/output",
            "--workdir", "/output", "--env", "HOME=/tmp", "--env", "TMPDIR=/tmp",
            "--entrypoint", spec.Executable, imageId
        };
        args.AddRange(spec.Arguments);

        string log = "";
        string? error = null;
        int? exitCode = null;
        bool cleanupVerified = false;
        bool attemptedCreate = false;
        try
        {
            attemptedCreate = true;
            var created = await TimedAsync(connection, args, 20, ct).ConfigureAwait(false);
            log = created.Stderr;
            if (created.ExitCode != 0 || !Regex.IsMatch(created.Stdout.Trim(), @"^[a-fA-F0-9]{64}$"))
                throw new IOException("격리 컨테이너 생성 실패.");

            using var stageTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stageTimeout.CancelAfter(TimeSpan.FromSeconds(spec.Limits.TimeoutSeconds));
            var execution = ProcessAsync(connection, ["container", "start", "--attach", name], stageTimeout.Token);
            string? growthError = null;
            while (!execution.IsCompleted)
            {
                await Task.WhenAny(execution, Task.Delay(400)).ConfigureAwait(false);
                if (execution.IsCompleted) break;
                try { SandboxFiles.CheckGrowth(request.OutputDirectory); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex)
                {
                    growthError = "출력 안전 제한 위반: " + ex.Message;
                    stageTimeout.Cancel();
                    break;
                }
            }
            CliResult start;
            try { start = await execution.ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                throw new IOException(growthError ?? "컨테이너 실행 취소 또는 시간 제한 초과.");
            }
            log += "\n" + start.Log;
            var state = await TimedAsync(connection, ["container", "inspect", "--format",
                "{{.State.Running}}|{{.State.ExitCode}}|{{.State.OOMKilled}}", name], 10, ct).ConfigureAwait(false);
            var parts = state.Stdout.Trim().Split('|');
            if (state.ExitCode != 0 || parts.Length != 3 || parts[0] != "false" ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) || parts[2] != "false")
                throw new IOException("컨테이너 종료 상태가 확인되지 않았거나 메모리 제한을 초과했습니다.");
            exitCode = code;
            if (start.ExitCode != 0 || code != 0)
            {
                error = $"컨테이너 실행 실패 (exit {code}, CLI {start.ExitCode}).";
                if (exitCode == 0) exitCode = null;
            }
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? "컨테이너 실행 취소 또는 시간 제한 초과." : SandboxWorkflow.BoundLog(ex.Message);
            exitCode = null;
        }
        finally
        {
            if (attemptedCreate)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var label = await ProcessAsync(connection, ["container", "inspect", "--format",
                        "{{index .Config.Labels \"io.flux.sandbox.job\"}}", name], cleanup.Token).ConfigureAwait(false);
                    if (label.ExitCode == 0 && label.Stdout.Trim() == labelValue)
                    {
                        var removed = await ProcessAsync(connection, ["container", "rm", "--force", name], cleanup.Token).ConfigureAwait(false);
                        cleanupVerified = removed.ExitCode == 0;
                    }
                }
                catch (Exception) { cleanupVerified = false; }
                if (!cleanupVerified)
                    error = SandboxWorkflow.BoundLog((error ?? "") +
                        $" 컨테이너 정리 확인 불가 ({name}). 파일 승격을 금지합니다.");
            }
        }
        return new SandboxContainerResult(exitCode, cleanupVerified, SandboxWorkflow.BoundLog(log), error);
    }

    private static string? DockerSocket()
    {
        if (OperatingSystem.IsWindows()) return "npipe:////./pipe/docker_engine";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(home))
        {
            var desktop = Path.Combine(home, ".docker", "run", "docker.sock");
            if (File.Exists(desktop)) return "unix://" + desktop;
        }
        return File.Exists("/var/run/docker.sock") ? "unix:///var/run/docker.sock" : null;
    }

    private static async Task<CliResult> TimedAsync(Connection connection, IReadOnlyList<string> args, int seconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await ProcessAsync(connection, args, timeout.Token).ConfigureAwait(false);
    }

    private static async Task<CliResult> ProcessAsync(Connection connection, IReadOnlyList<string> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = connection.Exe, WorkingDirectory = connection.WorkDirectory,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in connection.Prefix) psi.ArgumentList.Add(arg);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        foreach (var key in psi.Environment.Keys.ToArray())
            if (key.StartsWith("DOCKER_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CONTAINER_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CONTAINERS_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("PODMAN_", StringComparison.OrdinalIgnoreCase) ||
                key.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("REGISTRY_AUTH_FILE", StringComparison.OrdinalIgnoreCase))
                psi.Environment.Remove(key);

        using var process = Process.Start(psi) ?? throw new IOException("컨테이너 CLI를 시작하지 못했습니다.");
        var stdout = CaptureAsync(process.StandardOutput, ct);
        var stderr = CaptureAsync(process.StandardError, ct);
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(ct).ConfigureAwait(false);
            return new CliResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception) { }
            _ = Task.WhenAll(stdout, stderr).ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<string> CaptureAsync(StreamReader reader, CancellationToken ct)
    {
        const int limit = 32_768;
        var output = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            var remaining = limit - output.Length;
            if (remaining > 0) output.Append(buffer, 0, Math.Min(remaining, count));
        }
        return output.ToString();
    }
}
