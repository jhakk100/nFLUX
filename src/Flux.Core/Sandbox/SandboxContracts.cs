using System.Collections.Immutable;

namespace Flux.Core.Sandbox;
public enum SandboxRuntimeKind { Docker, Podman }
public enum SandboxStage { Generation, Validation }
public enum SandboxJobState { Staged, Generating, Generated, Validating, Validated, Promoting, Promoted, Failed, Cancelled }
public sealed record SandboxLimits(int MemoryMiB = 512, double Cpu = 1, int Pids = 64, int TimeoutSeconds = 120);
public sealed record SandboxRunSpec(SandboxRuntimeKind Runtime, string Image, string Executable,
    ImmutableArray<string> Arguments, SandboxLimits Limits);
public sealed record SandboxInputFile(string SourcePath, string RelativePath);
public sealed record SandboxFile(string RelativePath, long Size, string Sha256, string Type = "utf-8-text");
public sealed record SandboxManifest(ImmutableArray<SandboxFile> Files, string Digest, long TotalBytes);
public sealed record SandboxRuntimeAvailability(SandboxRuntimeKind Runtime, string? ExecutablePath, string Description)
{
    public bool Installed => ExecutablePath is not null;
}
public sealed record SandboxRunPreview(Guid JobId, SandboxStage Stage, SandboxRunSpec Spec,
    SandboxManifest Input, string Fingerprint);
/// <summary>Mint only in the trusted desktop UI after the owner confirms the exact preview.</summary>
public sealed record SandboxRunConsent(Guid JobId, SandboxStage Stage, string Fingerprint, bool Approved);
public sealed record SandboxPromotionPreview(Guid JobId, string DestinationRoot, ImmutableArray<SandboxFile> Files,
    string ManifestDigest, string Fingerprint);
/// <summary>Mint only after the owner confirms this destination and exact file list.</summary>
public sealed record SandboxPromotionConsent(SandboxPromotionPreview Preview, bool Approved);
public sealed record SandboxSnapshot(Guid JobId, SandboxJobState State, SandboxManifest Input,
    SandboxManifest? Candidate, string? ValidationLog, string? Error,
    ImmutableArray<string> PromotedPaths, string? GenerationLog);
public sealed record SandboxContainerRequest(Guid JobId, SandboxStage Stage, SandboxRunSpec Spec,
    string InputDirectory, string OutputDirectory);
public sealed record SandboxContainerResult(int? ExitCode, bool StoppedVerified, string Log, string? Error = null);
/// <summary>Trusted app code and deterministic test fakes only; never expose to models.</summary>
public interface ISandboxContainerRunner
{
    Task<SandboxContainerResult> RunAsync(SandboxContainerRequest request, CancellationToken ct);
}
