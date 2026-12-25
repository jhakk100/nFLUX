using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Flux.Core.Connections.Flm;
using Flux.Core.Models;

namespace Flux.Core.Connections;

public enum RuntimeSetupState
{
    Unsupported, HardwareUnknown, Missing, Found, PrivateReady, Approved, ReviewRequired, Invalid, Cancelled, Failed
}

/// <summary>Display state only. Even Approved does not authorize launching, installing or downloading.</summary>
public sealed record RuntimeSetupInfo(ManagedEngineKind Kind, RuntimeSetupState State,
    [property: JsonIgnore] string? Path = null, bool CanInstall = false, bool MatchesSaved = false,
    FlmHardwareState Hardware = FlmHardwareState.Unknown)
{
    public bool PublisherVerified => false;
    internal RuntimeChoice? Candidate { get; init; }
    internal object? Revision { get; init; }
    public override string ToString() => $"{Kind}: {State}";
}

public interface IRuntimeSetupService
{
    Task<RuntimeSetupInfo> ProbeAsync(ManagedEngineKind kind, string? configuredPath = null, CancellationToken ct = default);
    Task<RuntimeSetupInfo> RememberAsync(RuntimeSetupInfo info, bool userApproved = false, CancellationToken ct = default);
    bool Forget(ManagedEngineKind kind, bool userApproved = false);
    string[] SavedMlxFolders();
    bool RememberMlxFolder(string directory, bool userApproved = false);
    bool ForgetMlxFolder(string directory, bool userApproved = false);
}

/// <summary>One instance per desktop profile. Startup reads selected files only. It never invokes a runtime,
/// contacts the network, imports a model, or grants the FLM manager permission to execute.</summary>
public sealed class RuntimeSetupService : IRuntimeSetupService
{
    public const string FlmReleases = "https://github.com/ROCm/FastFlowLM/releases";
    private readonly object _sync = new();
    private readonly RuntimeChoiceStore _store;
    private readonly MlxRuntimeInstaller _mlx;
    private readonly IFlmRuntime _flm;
    private readonly string? _flmStandard;
    private readonly bool _mac;
    private readonly Dictionary<ManagedEngineKind, RuntimeChoice> _approved = new();
    private readonly Dictionary<ManagedEngineKind, object> _revisions = new()
        { [ManagedEngineKind.MlxLm] = new(), [ManagedEngineKind.Flm] = new() };

    public RuntimeSetupService(string mlxRoot, string settingsFile)
        : this(mlxRoot, settingsFile, MlxRuntimeInstaller.PlatformSupported, new FlmRuntime(), StandardFlm()) { }

    private static string? StandardFlm()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64) return null;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return string.IsNullOrEmpty(root) ? null : Path.Combine(root, "flm", "flm.exe");
    }

    internal RuntimeSetupService(string mlxRoot, string settingsFile, bool mac, IFlmRuntime flm, string? standard)
    {
        _store = new(settingsFile);
        _mlx = new(mlxRoot);
        _mac = mac;
        _flm = flm;
        _flmStandard = standard;
    }

    public Task<RuntimeSetupInfo> ProbeAsync(ManagedEngineKind kind, string? configuredPath = null,
        CancellationToken ct = default) => Task.Run(() => Probe(kind, configuredPath, ct));

    private RuntimeSetupInfo Probe(ManagedEngineKind kind, string? configuredPath, CancellationToken ct)
    {
        bool mlx = kind == ManagedEngineKind.MlxLm;
        var hardware = FlmHardwareState.Unknown;
        RuntimeSetupInfo Result(RuntimeSetupState state, string? path = null, bool install = false) =>
            new(kind, state, path, install, Hardware: hardware);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (mlx ? !_mac : kind != ManagedEngineKind.Flm || !_flm.Windows || _flmStandard == null)
                return Result(RuntimeSetupState.Unsupported);
            if (!mlx) hardware = _flm.ProbeHardware();
            if (hardware is FlmHardwareState.NotDetected or FlmHardwareState.UnsupportedPlatform)
                return Result(RuntimeSetupState.Unsupported);

            RuntimeChoice? saved;
            object revision;
            lock (_sync)
            {
                saved = _store.Read().For(kind);
                revision = _revisions[kind];
            }
            var path = string.IsNullOrWhiteSpace(configuredPath) ? saved?.Path : configuredPath;
            bool standard = path == null;
            bool isPrivate = false;
            RuntimeSetupInfo Invalid()
            {
                lock (_sync)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_revisions[kind] != revision) return Result(RuntimeSetupState.Cancelled);
                    if (_approved.TryGetValue(kind, out var prior) && prior.Path == path)
                    {
                        _approved.Remove(kind);
                        _revisions[kind] = new();
                    }
                }
                return Result(RuntimeSetupState.Invalid, saved?.Path == path ? path : null);
            }
            RuntimeChoice choice;
            try
            {
                if (mlx && (standard || InsidePrivateRuntime(path!)))
                {
                    if (!RuntimeChoiceStore.Exists(_mlx.Destination, true))
                        return standard ? Result(RuntimeSetupState.Missing, install: MlxRuntimePlan.Available)
                            : Invalid();
                    var ready = _mlx.ReadyPython();
                    if (ready == null || !standard && ready != path) return Invalid();
                    path = ready;
                    isPrivate = true;
                }
                path ??= _flmStandard!;
                if (!RuntimeChoiceStore.LocalSyntax(path)) return Invalid();
                path = Path.GetFullPath(path);
                if (!RuntimeChoiceStore.Exists(path))
                {
                    if (!standard) return Invalid();
                    if (hardware is not (FlmHardwareState.Detected or FlmHardwareState.Ready))
                        return Result(RuntimeSetupState.HardwareUnknown);
                    if (RuntimeChoiceStore.Exists(Path.GetDirectoryName(path)!, true))
                        return Invalid();
                    return Result(RuntimeSetupState.Missing, install: true);
                }
                ct.ThrowIfCancellationRequested();
                if (mlx) choice = PythonChoice(path, ct);
                else
                {
                    var flm = _flm.Select(path); // Read-only executable and adjacent catalog digests.
                    choice = new(flm.Path, flm.ExecutableSha256, flm.ManifestSha256);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                return Invalid();
            }

            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (_revisions[kind] != revision) return Result(RuntimeSetupState.Cancelled);
                var previous = _approved.GetValueOrDefault(kind);
                if (previous?.Path == choice.Path && previous != choice)
                {
                    _approved.Remove(kind);
                    revision = _revisions[kind] = new();
                }
                var state = saved != null && saved != choice ? RuntimeSetupState.ReviewRequired :
                    previous == choice ? RuntimeSetupState.Approved :
                    isPrivate ? RuntimeSetupState.PrivateReady : RuntimeSetupState.Found;
                return new(kind, state, choice.Path, MatchesSaved: saved == choice, Hardware: hardware)
                    { Candidate = choice, Revision = revision };
            }
        }
        catch (OperationCanceledException) { return Result(RuntimeSetupState.Cancelled); }
        catch (Exception) { return Result(RuntimeSetupState.Failed); }
    }

    private bool InsidePrivateRuntime(string path) => RuntimeChoiceStore.LocalSyntax(path) &&
        Path.GetFullPath(path).StartsWith(_mlx.Destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static RuntimeChoice PythonChoice(string path, CancellationToken ct)
    {
        if (!Regex.IsMatch(Path.GetFileName(path), @"\Apython(3(\.[0-9]{1,2})?)?\z", RegexOptions.CultureInvariant) ||
            new FileInfo(path).Length is < 8 or > (512L << 20) ||
            (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) == 0) ||
            !MlxLmAdapter.NativeArm64(path)) throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long remaining = stream.Length;
        if (remaining is < 8 or > (512L << 20)) throw new InvalidDataException();
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
            if (read == 0) throw new EndOfStreamException();
            digest.AppendData(buffer, 0, read);
            remaining -= read;
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException();
        return new(path, Convert.ToHexString(digest.GetHashAndReset()), null);
    }

    // Caller supplies the original pre-confirmation probe. Re-read it before committing any consent.
    public async Task<RuntimeSetupInfo> RememberAsync(RuntimeSetupInfo info, bool userApproved = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!userApproved) throw new UnauthorizedAccessException();
        var kind = info.Kind;
        if (info.Candidate == null || info.Candidate.Path != info.Path ||
            info.State is not (RuntimeSetupState.Found or RuntimeSetupState.PrivateReady or
                RuntimeSetupState.Approved or RuntimeSetupState.ReviewRequired))
            return new(kind, RuntimeSetupState.Invalid);
        var now = await ProbeAsync(kind, info.Path, ct).ConfigureAwait(false);
        if (now.Candidate == null) return now;
        if (now.Candidate != info.Candidate || now.Revision != info.Revision)
            return new(kind, RuntimeSetupState.ReviewRequired, now.Path, Hardware: now.Hardware);
        lock (_sync)
        {
            if (ct.IsCancellationRequested) return new(kind, RuntimeSetupState.Cancelled);
            if (_revisions[kind] != info.Revision) return new(kind, RuntimeSetupState.ReviewRequired);
            var data = _store.Read();
            try
            {
                if (data.For(kind) != now.Candidate) _store.Write(data.Set(kind, now.Candidate), ct);
            }
            catch (OperationCanceledException) { return new(kind, RuntimeSetupState.Cancelled); }
            _approved[kind] = now.Candidate;
            _revisions[kind] = new();
            return now with { MatchesSaved = true, State = RuntimeSetupState.Approved, Revision = _revisions[kind] };
        }
    }

    public bool Forget(ManagedEngineKind kind, bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        lock (_sync)
        {
            if (!_revisions.ContainsKey(kind)) return false;
            _approved.Remove(kind);
            _revisions[kind] = new();
            var data = _store.Read();
            if (data.For(kind) == null) return false;
            _store.Write(data.Set(kind, null));
            return true;
        }
    }

    public string[] SavedMlxFolders()
    {
        lock (_sync) return _store.Read().Folders;
    }

    public bool RememberMlxFolder(string directory, bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        var path = MlxReferenceFiles.LocalPath(directory);
        lock (_sync)
        {
            var data = _store.Read();
            if (data.Folders.Contains(path, StringComparer.Ordinal)) return false;
            _store.Write(data with { Folders = [.. data.Folders, path] });
            return true;
        }
    }

    public bool ForgetMlxFolder(string directory, bool userApproved = false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        lock (_sync)
        {
            var data = _store.Read();
            if (!data.Folders.Contains(directory, StringComparer.Ordinal)) return false;
            _store.Write(data with { Folders = data.Folders.Where(x => x != directory).ToArray() });
            return true;
        }
    }
}
