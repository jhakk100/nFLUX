using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Flux.Core.Sandbox;

public sealed class SandboxJob
{
    private readonly object _stateGate = new();
    private SandboxSnapshot _snapshot;
    internal SandboxJob(Guid owner, string root, SandboxRunSpec generation, SandboxRunSpec validation, SandboxSnapshot snapshot)
    { Owner = owner; Root = root; Generation = generation; Validation = validation; _snapshot = snapshot; }
    internal Guid Owner { get; }
    internal string Root { get; }
    internal SandboxRunSpec Generation { get; }
    internal SandboxRunSpec Validation { get; }
    internal SemaphoreSlim OperationGate { get; } = new(1, 1);
    public Guid Id => Snapshot().JobId;
    public SandboxSnapshot Snapshot() { lock (_stateGate) return _snapshot; }
    internal void Update(Func<SandboxSnapshot, SandboxSnapshot> change)
    { lock (_stateGate) _snapshot = change(_snapshot); }
}

/// <summary>Trusted desktop UI only. Approval, runtime, validation, and promotion remain separate.</summary>
public sealed class SandboxWorkflow
{
    private readonly Guid _owner = Guid.NewGuid();
    private readonly string _root;
    private readonly ISandboxContainerRunner _runner;

    public SandboxWorkflow(string? stagingRoot = null, ISandboxContainerRunner? runner = null)
    {
        stagingRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "Sandbox");
        if (!SandboxFiles.IsLocalAbsolutePath(stagingRoot)) throw new ArgumentException("작업 저장 위치는 절대 경로여야 합니다.");
        _root = Path.GetFullPath(stagingRoot);
        SandboxFiles.CheckNoLinks(_root, allowMissingLeaf: true);
        _runner = runner ?? new CliSandboxRunner();
    }

    public static IReadOnlyList<SandboxRuntimeAvailability> DetectRuntimes() => SandboxRuntimeDiscovery.Detect();

    public SandboxJob CreateJob(SandboxRunSpec generation, SandboxRunSpec validation, IReadOnlyList<SandboxInputFile> selectedInputs)
    {
        ArgumentNullException.ThrowIfNull(selectedInputs);
        ValidateSpec(generation); ValidateSpec(validation);
        Directory.CreateDirectory(_root);
        SandboxFiles.CheckNoLinks(_root);
        var id = Guid.NewGuid();
        var jobRoot = Path.Combine(_root, id.ToString("N"));
        if (Directory.Exists(jobRoot) || File.Exists(jobRoot)) throw new IOException("작업 ID 충돌.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(jobRoot);
        else Directory.CreateDirectory(jobRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SandboxFiles.CheckNoLinks(jobRoot);

        // Bind mounts expose only these subdirectories, not their private parent.
        foreach (var name in new[] { "input", "generation-output", "candidate", "validation-output" })
        {
            var folder = Path.Combine(jobRoot, name);
            Directory.CreateDirectory(folder);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(folder, name.EndsWith("-output")
                    ? (UnixFileMode)0x1ff : (UnixFileMode)0x1ed); // 0777 output, 0755 input/candidate
        }
        var input = SandboxFiles.CopyInputs(Path.Combine(jobRoot, "input"), selectedInputs);
        return new SandboxJob(_owner, jobRoot, generation, validation,
            new SandboxSnapshot(id, SandboxJobState.Staged, input, null, null, null, [], null));
    }

    public SandboxRunPreview PreviewRun(SandboxJob job, SandboxStage stage)
    {
        CheckOwner(job);
        var snapshot = job.Snapshot();
        SandboxRunSpec spec; SandboxManifest input;
        if (stage == SandboxStage.Generation && snapshot.State == SandboxJobState.Staged)
        { spec = job.Generation; input = snapshot.Input; }
        else if (stage == SandboxStage.Validation && snapshot.State == SandboxJobState.Generated && snapshot.Candidate is { } candidate)
        { spec = job.Validation; input = candidate; }
        else throw new InvalidOperationException("현재 단계에서는 실행을 승인할 수 없습니다.");
        var fingerprint = SandboxFiles.Fingerprint(new { snapshot.JobId, Stage = stage, Spec = spec, Input = input.Digest });
        return new SandboxRunPreview(snapshot.JobId, stage, spec, input, fingerprint);
    }

    public Task<SandboxSnapshot> GenerateAsync(SandboxJob job, SandboxRunConsent consent, CancellationToken ct = default)
        => RunStageAsync(job, SandboxStage.Generation, consent, ct);
    public Task<SandboxSnapshot> ValidateAsync(SandboxJob job, SandboxRunConsent consent, CancellationToken ct = default)
        => RunStageAsync(job, SandboxStage.Validation, consent, ct);

    private async Task<SandboxSnapshot> RunStageAsync(SandboxJob job, SandboxStage stage, SandboxRunConsent consent, CancellationToken ct)
    {
        CheckOwner(job); ArgumentNullException.ThrowIfNull(consent);
        await job.OperationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var preview = PreviewRun(job, stage);
            if (!consent.Approved || consent.JobId != preview.JobId || consent.Stage != stage || consent.Fingerprint != preview.Fingerprint)
                throw new InvalidOperationException("정확한 실행 내용에 대한 사용자 승인이 없습니다.");
            var generating = stage == SandboxStage.Generation;
            var inputDirectory = Path.Combine(job.Root, generating ? "input" : "candidate");
            var outputDirectory = Path.Combine(job.Root, generating ? "generation-output" : "validation-output");
            job.Update(s => s with { State = generating ? SandboxJobState.Generating : SandboxJobState.Validating, Error = null });
            try
            {
                ct.ThrowIfCancellationRequested();
                RequireDigest(preview.Input, SandboxFiles.Scan(inputDirectory, allowEmpty: generating));
                SandboxFiles.CheckNoLinks(outputDirectory);
                if (Directory.EnumerateFileSystemEntries(outputDirectory).Any()) throw new IOException("실행 결과 폴더가 비어 있지 않습니다.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(preview.Spec.Limits.TimeoutSeconds + 60));
                var result = await _runner.RunAsync(new SandboxContainerRequest(job.Id, stage, preview.Spec,
                    inputDirectory, outputDirectory), timeout.Token).ConfigureAwait(false);
                var log = BoundLog(result.Log);
                job.Update(s => generating ? s with { GenerationLog = log } : s with { ValidationLog = log });
                ct.ThrowIfCancellationRequested(); timeout.Token.ThrowIfCancellationRequested();
                if (!result.StoppedVerified || result.ExitCode != 0 || !string.IsNullOrEmpty(result.Error))
                    throw new InvalidOperationException(result.Error ?? "격리 컨테이너 정상 종료 미확인. 승격이 금지됩니다.");
                RequireDigest(preview.Input, SandboxFiles.Scan(inputDirectory, allowEmpty: generating));
                if (generating)
                {
                    var candidateDirectory = Path.Combine(job.Root, "candidate");
                    if (Directory.EnumerateFileSystemEntries(candidateDirectory).Any()) throw new IOException("후보 폴더가 비어 있지 않습니다.");
                    var manifest = SandboxFiles.Scan(outputDirectory, copyTo: candidateDirectory);
                    RequireDigest(manifest, SandboxFiles.Scan(candidateDirectory));
                    job.Update(s => s with { State = SandboxJobState.Generated, Candidate = manifest });
                }
                else
                {
                    // Validator's artifacts are never promoted.
                    SandboxFiles.Scan(outputDirectory, allowEmpty: true);
                    job.Update(s => s with { State = SandboxJobState.Validated });
                }
            }
            catch (OperationCanceledException) { job.Update(s => s with { State = SandboxJobState.Cancelled, Error = "작업 취소/시간 제한 초과. 승격 금지." }); }
            catch (Exception ex) { job.Update(s => s with { State = SandboxJobState.Failed, Error = BoundLog(ex.Message) }); }
            return job.Snapshot();
        }
        finally { job.OperationGate.Release(); }
    }

    public SandboxPromotionPreview PreviewPromotion(SandboxJob job, string destinationRoot, IReadOnlyList<string> selectedRelativePaths)
    {
        CheckOwner(job);
        var snapshot = job.Snapshot();
        if (snapshot.State != SandboxJobState.Validated || snapshot.Candidate is not { } candidate)
            throw new InvalidOperationException("검증이 끝난 후보 파일만 승격할 수 있습니다.");
        RequireDigest(candidate, SandboxFiles.Scan(Path.Combine(job.Root, "candidate")));
        var root = CheckDestination(destinationRoot);
        ArgumentNullException.ThrowIfNull(selectedRelativePaths);
        if (selectedRelativePaths.Count == 0 || selectedRelativePaths.Count > SandboxFiles.MaxFiles)
            throw new ArgumentException("승격할 파일을 선택해야 합니다.");
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = ImmutableArray.CreateBuilder<SandboxFile>();
        foreach (var relative in selectedRelativePaths)
        {
            var path = SandboxFiles.Relative(relative);
            if (!selected.Add(path)) throw new IOException("중복 승격 경로입니다.");
            var file = candidate.Files.FirstOrDefault(f => f.RelativePath.Equals(path, StringComparison.Ordinal))
                ?? throw new IOException($"검증된 후보 파일이 아닙니다: {path}");
            PreflightTarget(root, file.RelativePath);
            files.Add(file);
        }
        var sorted = files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToImmutableArray();
        var fingerprint = SandboxFiles.Fingerprint(new { snapshot.JobId, DestinationRoot = root,
            Files = sorted, ManifestDigest = candidate.Digest });
        return new SandboxPromotionPreview(snapshot.JobId, root, sorted, candidate.Digest, fingerprint);
    }

    public string ReadCandidatePreview(SandboxJob job, string relativePath)
    {
        CheckOwner(job);
        var snapshot = job.Snapshot();
        if (snapshot.State is not (SandboxJobState.Generated or SandboxJobState.Validated) || snapshot.Candidate is not { } candidate)
            throw new InvalidOperationException("검토 가능한 후보 파일이 없습니다.");
        var relative = SandboxFiles.Relative(relativePath);
        var record = candidate.Files.FirstOrDefault(f => f.RelativePath == relative)
            ?? throw new IOException("검증된 후보 파일이 아닙니다.");
        var bytes = SandboxFiles.ReadText(SandboxFiles.Join(Path.Combine(job.Root, "candidate"), relative));
        if (bytes.LongLength != record.Size || SandboxFiles.Hash(bytes) != record.Sha256)
            throw new IOException("후보 파일이 변경되었습니다.");
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    public async Task<SandboxSnapshot> PromoteAsync(SandboxJob job, SandboxPromotionConsent consent, CancellationToken ct = default)
    {
        CheckOwner(job); ArgumentNullException.ThrowIfNull(consent);
        await job.OperationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!consent.Approved || consent.Preview is null) throw new InvalidOperationException("사용자 승인이 없습니다.");
            var preview = PreviewPromotion(job, consent.Preview.DestinationRoot,
                consent.Preview.Files.Select(f => f.RelativePath).ToArray());
            if (preview.JobId != consent.Preview.JobId || preview.Fingerprint != consent.Preview.Fingerprint
                || preview.ManifestDigest != consent.Preview.ManifestDigest || !preview.Files.SequenceEqual(consent.Preview.Files))
                throw new InvalidOperationException("승격 대상 또는 저장 위치가 승인 내용과 다릅니다.");

            var candidate = job.Snapshot().Candidate!;
            var candidateRoot = Path.Combine(job.Root, "candidate");
            RequireDigest(candidate, SandboxFiles.Scan(candidateRoot));
            ct.ThrowIfCancellationRequested();
            var bytesByFile = preview.Files.Select(file =>
            {
                var bytes = SandboxFiles.ReadText(SandboxFiles.Join(candidateRoot, file.RelativePath));
                if (bytes.LongLength != file.Size || SandboxFiles.Hash(bytes) != file.Sha256)
                    throw new IOException("검증 후 후보 파일이 변경되었습니다.");
                return (file, bytes);
            }).ToArray();

            job.Update(s => s with { State = SandboxJobState.Promoting, Error = null });
            try
            {
                foreach (var (file, bytes) in bytesByFile)
                {
                    ct.ThrowIfCancellationRequested();
                    PublishNew(PreflightTarget(preview.DestinationRoot, file.RelativePath), bytes);
                    job.Update(s => s with { PromotedPaths = s.PromotedPaths.Add(file.RelativePath) });
                }
                job.Update(s => s with { State = SandboxJobState.Promoted });
            }
            catch (Exception ex)
            {
                job.Update(s => s with { State = ex is OperationCanceledException ? SandboxJobState.Cancelled : SandboxJobState.Failed,
                    Error = BoundLog("승격 중단. 이미 승인되어 복사된 파일은 삭제하지 않았습니다. " + ex.Message) });
            }
            return job.Snapshot();
        }
        finally { job.OperationGate.Release(); }
    }

    private static void PublishNew(string target, byte[] bytes)
    {
        var parent = Path.GetDirectoryName(target)!;
        SandboxFiles.CheckNoLinks(parent, allowMissingLeaf: true);
        Directory.CreateDirectory(parent); SandboxFiles.CheckNoLinks(parent);
        var temp = Path.Combine(parent, $".flux-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { created = true; stream.Write(bytes); stream.Flush(true); }
            SandboxFiles.CheckNoLinks(target, allowMissingLeaf: true);
            File.Move(temp, target, overwrite: false); created = false;
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }

    private string CheckDestination(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !SandboxFiles.IsLocalAbsolutePath(root)) throw new IOException("프로젝트 절대 폴더 경로가 필요합니다.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(root) || root == Path.GetPathRoot(root) ||
            SandboxFiles.Within(root, _root) || SandboxFiles.Within(_root, root))
            throw new IOException("기존 프로젝트 폴더를 선택하세요. 격리 저장 위치와 겹칠 수 없습니다.");
        SandboxFiles.CheckNoLinks(root);
        return root;
    }

    private static string PreflightTarget(string root, string relative)
    {
        SandboxFiles.CheckNoLinks(root);
        var path = SandboxFiles.Join(root, relative);
        SandboxFiles.CheckNoLinks(path, allowMissingLeaf: true);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException($"기존 파일/폴더는 덮어쓸 수 없습니다: {relative}");
        return path;
    }

    private static void RequireDigest(SandboxManifest expected, SandboxManifest actual)
    {
        if (expected.Digest != actual.Digest || expected.TotalBytes != actual.TotalBytes || !expected.Files.SequenceEqual(actual.Files))
            throw new IOException("승인/검증 이후 파일 내용이 변경되었습니다.");
    }

    private void CheckOwner(SandboxJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Owner != _owner) throw new InvalidOperationException("다른 작업 환경의 승인/작업을 사용할 수 없습니다.");
    }

    internal static void ValidateSpec(SandboxRunSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!Enum.IsDefined(spec.Runtime) || spec.Image is null || spec.Image.Length > 300 ||
            !Regex.IsMatch(spec.Image, @"^(?:[a-zA-Z0-9._:/-]+@)?sha256:[a-fA-F0-9]{64}\z"))
            throw new ArgumentException("로컬에 설치된 정확한 SHA-256 digest/ID로 이미지를 지정하세요.");
        if (string.IsNullOrWhiteSpace(spec.Executable) || spec.Executable.Length > 240 ||
            !spec.Executable.StartsWith('/') || spec.Executable.Contains('\\') ||
            spec.Executable.Split('/').Any(p => p is "." or "..") ||
            spec.Executable.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("실행 파일은 컨테이너 내부 절대 경로여야 합니다.");
        if (spec.Arguments.IsDefault || spec.Arguments.Length > 64 ||
            spec.Arguments.Any(a => a is null || a.Length > 4096 || a.Any(c => c == '\0' ||
                (char.IsControl(c) && c is not ('\t' or '\r' or '\n')))) || spec.Arguments.Sum(a => a.Length) > 16_384)
            throw new ArgumentException("컨테이너 실행 인수 제한 초과.");
        var limit = spec.Limits ?? throw new ArgumentException("실행 제한이 필요합니다.");
        if (limit.MemoryMiB is < 128 or > 2048 || !double.IsFinite(limit.Cpu) || limit.Cpu is < 0.25 or > 2 ||
            limit.Pids is < 16 or > 128 || limit.TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("허용 범위: 메모리 128~2048 MiB, CPU 0.25~2, 프로세스 16~128, 시간 1~600초.");
    }

    internal static string BoundLog(string? log) => string.IsNullOrEmpty(log) ? "" :
        log.Length <= 65_536 ? log : log[..65_536] + "\n[출력 일부 생략]";
}
