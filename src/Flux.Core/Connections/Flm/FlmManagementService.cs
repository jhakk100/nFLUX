using static Flux.Core.Connections.Flm.FlmCatalog;
using System.Text;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flux.Core.Connections;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Flux.FlmManagement.Tests")]
namespace Flux.Core.Connections.Flm;

public enum FlmHardwareState { UnsupportedPlatform, Unknown, Detected, NotDetected, DriverNotReady, Ready, Busy }
public enum FlmInstallationState { UnsupportedPlatform, NotSelected, Selected, ChangedOrMissing, Failed, Verified }
public enum FlmReleaseState { Unknown, Current, UpdateAvailable, InstalledNewer }
public enum FlmSelectionIssue
{
    None, InvalidPath, WrongFileName, NonFixedDrive, MissingFile, Link,
    InvalidExecutable, AccessDenied, ReadFailed, Manifest, Unknown
}

/// <summary>Per-attempt result. Does not expose a path, exception, hash or reusable approval.</summary>
public sealed record FlmSelectionReport(FlmResult Result, FlmSelectionIssue Issue = FlmSelectionIssue.None);

public enum FlmResult { Success, ApprovalRequired, InvalidSelection, Unsupported, Busy, NotReady, CatalogMismatch, AlreadyInstalled, Failed, TimedOut, Cancelled, OutputLimit, CleanupFailed }
public sealed record FlmSnapshot(FlmInstallationState Installation, FlmHardwareState Hardware, string? Version,
    IReadOnlyList<FlmModel> Models, FlmResult Result)
{
    // Bound to this manager's exact approval instance. Never serialized or reconstructed from a path.
    internal Func<string, CancellationToken, FlmLaunchGuard>? Acquire { get; init; }

    /// <summary>Bind a launch to this inspection. A missing or expired approval fails before any command.</summary>
    public ManagedEngineConfig BindLaunch(ManagedEngineConfig config)
    {
        if (config.Kind != ManagedEngineKind.Flm) throw new ArgumentException(nameof(config));
        bool eligible = Installation == FlmInstallationState.Verified && Result == FlmResult.Success &&
            Hardware == FlmHardwareState.Ready && Models.Any(m => m.Tag == config.Model &&
                m.NpuTag && m.State == FlmModelState.Downloaded);
        return config with { AcquireFlm = eligible ? Acquire ?? Deny : Deny };
    }

    private static FlmLaunchGuard Deny(string path, CancellationToken ct) =>
        throw new FlmStartupException(FlmStartupStage.ApprovalRequired);
}

public sealed record FlmReleaseInfo(FlmReleaseState State, string? LatestVersion, string OfficialPage, bool AutomaticUpdateSupported = false);
internal enum FlmCommand { Version, Validate, List, Pull }
internal sealed record FlmExecution(FlmResult Result, byte[] Output, int? ExitCode = null);
internal sealed record FlmSelection(string Path, string ExecutableSha256, string? ManifestSha256)
{
    public override string ToString() => "Approved FLM selection";
}
internal interface IFlmRuntime
{
    bool Windows { get; }
    FlmHardwareState ProbeHardware();
    FlmSelection Select(string path);
    // Fileless test runtimes use Select for each check. Windows pins both files until startup ends.
    FlmRuntime.PinnedFiles? Pin(FlmSelection selection) => null;
    IReadOnlySet<string> VerifiedSources(FlmSelection selection, IEnumerable<string> tags);
    Task<FlmExecution> RunAsync(FlmSelection selection, FlmCommand command, string? tag, CancellationToken ct);
}

/// <summary>One owner-scoped instance per app. Nothing executes or contacts the internet until requested.
/// Selection is never persisted or exposed to model/chat tools. UI must own approvals and serialize against managed engine starts.</summary>
public sealed class FlmManagementService : IAsyncDisposable
{
    private const string Releases = "https://github.com/ROCm/FastFlowLM/releases";
    private static readonly Uri LatestApi = new("https://api.github.com/repos/ROCm/FastFlowLM/releases/latest");
    private readonly IFlmRuntime _runtime;
    private readonly HttpClient _http;
    private readonly Func<bool> _engineBusy;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private FlmSelection? _selection;
    private bool _cleanupFailed;
    private readonly CancellationTokenSource _shutdown = new();
    public bool OperationInProgress => _gate.CurrentCount == 0;
    public FlmManagementService(IManagedEngineCommands engine)
        : this(new FlmRuntime(), NetworkGuard.PublicClient, () => engine.Status() != null)
    { ArgumentNullException.ThrowIfNull(engine); }
    internal FlmManagementService(IFlmRuntime runtime, HttpClient http, Func<bool> engineBusy)
        => (_runtime, _http, _engineBusy) = (runtime, http, engineBusy);

    public FlmSnapshot UnselectedState() => new(_runtime.Windows ? FlmInstallationState.NotSelected : FlmInstallationState.UnsupportedPlatform,
        _runtime.ProbeHardware(), null, [], _runtime.Windows ? FlmResult.Success : FlmResult.Unsupported);

    /// <summary>The user has verified the official local installation, including its adjacent binaries and model catalog.
    /// Selection is a session-scoped authorization to run the fixed read-only commands; downloads need another approval.</summary>
    public async Task<FlmResult> SelectAsync(string path, bool userApproved = false, CancellationToken ct = default) =>
        (await SelectDetailedAsync(path, userApproved, ct).ConfigureAwait(false)).Result;

    public async Task<FlmSelectionReport> SelectDetailedAsync(string path, bool userApproved = false, CancellationToken ct = default)
    {
        if (!userApproved) return new(FlmResult.ApprovalRequired);
        if (_shutdown.IsCancellationRequested || ct.IsCancellationRequested) return new(FlmResult.Cancelled);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        ct = linked.Token;
        if (!_runtime.Windows) return new(FlmResult.Unsupported);
        if (!_gate.Wait(0)) return new(FlmResult.Busy);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_cleanupFailed) return new(FlmResult.CleanupFailed);
            _selection = null;
            var selection = await Task.Run(() => _runtime.Select(path), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _selection = selection;
            return new(FlmResult.Success);
        }
        catch (OperationCanceledException) { _selection = null; return new(FlmResult.Cancelled); }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return new(FlmResult.Cancelled);
            var issue = ex switch
            {
                FlmFileException file => file.Issue,
                UnauthorizedAccessException or System.Security.SecurityException => FlmSelectionIssue.AccessDenied,
                FileNotFoundException or DirectoryNotFoundException => FlmSelectionIssue.MissingFile,
                InvalidDataException => FlmSelectionIssue.InvalidExecutable,
                ArgumentException or NotSupportedException or PathTooLongException => FlmSelectionIssue.InvalidPath,
                IOException => FlmSelectionIssue.ReadFailed,
                _ => FlmSelectionIssue.Unknown
            };
            return new(FlmResult.InvalidSelection, issue);
        }
        finally { _gate.Release(); }
    }

    public Task<FlmResult> ClearAsync(CancellationToken ct = default)
    {
        if (_shutdown.IsCancellationRequested || ct.IsCancellationRequested) return Task.FromResult(FlmResult.Cancelled);
        if (!_gate.Wait(0)) return Task.FromResult(FlmResult.Busy);
        try { _selection = null; return Task.FromResult(_cleanupFailed ? FlmResult.CleanupFailed : FlmResult.Success); }
        finally { _gate.Release(); }
    }

    // A cancelled status read must neither revoke an approved selection nor advertise old readiness.
    private FlmSnapshot InspectionInterrupted(FlmResult result)
    {
        var empty = UnselectedState() with { Result = result };
        return !_shutdown.IsCancellationRequested && Volatile.Read(ref _selection) != null
            ? empty with { Installation = FlmInstallationState.Selected } : empty;
    }

    public async Task<FlmSnapshot> InspectAsync(CancellationToken ct = default)
    {
        if (_shutdown.IsCancellationRequested || ct.IsCancellationRequested) return InspectionInterrupted(FlmResult.Cancelled);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        ct = linked.Token;
        if (!_runtime.Windows) return UnselectedState();
        if (!_gate.Wait(0))
            return InspectionInterrupted(FlmResult.Busy);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_cleanupFailed) return UnselectedState() with { Result = FlmResult.CleanupFailed };
            if (_selection == null) return UnselectedState();
            if (_engineBusy()) return InspectionInterrupted(FlmResult.Busy);
            var approved = _selection;
            var snapshot = await InspectSelectedAsync(approved, ct).ConfigureAwait(false);
            if (snapshot.Result == FlmResult.InvalidSelection)
            {
                _selection = null;
                return UnselectedState() with { Installation = FlmInstallationState.ChangedOrMissing, Result = snapshot.Result };
            }
            if (snapshot.Result == FlmResult.Cancelled || (ct.IsCancellationRequested && snapshot.Result != FlmResult.CleanupFailed))
                return InspectionInterrupted(FlmResult.Cancelled);
            return snapshot is { Result: FlmResult.Success, Hardware: FlmHardwareState.Ready }
                ? snapshot with { Acquire = (path, token) => AcquireLaunch(approved, path, token) } : snapshot;
        }
        catch (OperationCanceledException) { return InspectionInterrupted(FlmResult.Cancelled); }
        catch (Exception) { return InspectionInterrupted(FlmResult.Failed); }
        finally { _gate.Release(); }
    }

    // Called on the engine startup worker, after confirmation. No process may be used for this check.
    private FlmLaunchGuard AcquireLaunch(FlmSelection approved, string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_gate.Wait(0)) throw new FlmStartupException(FlmStartupStage.ApprovalRequired);
        FlmRuntime.PinnedFiles? files = null;
        void Release()
        {
            try { files?.Dispose(); }
            finally { _gate.Release(); }
        }
        void Revoke()
        {
            // A stale dialog must never revoke a later, separately approved selection.
            if (ReferenceEquals(_selection, approved)) _selection = null;
            throw new FlmStartupException(FlmStartupStage.ApprovalRequired);
        }
        void Verify()
        {
            ct.ThrowIfCancellationRequested();
            bool matches;
            try
            {
                matches = !_shutdown.IsCancellationRequested && !_cleanupFailed &&
                    ReferenceEquals(_selection, approved) &&
                    (files?.Current() ?? (_runtime.Select(path) == approved));
            }
            catch (Exception) { matches = false; }
            if (!matches) Revoke();
            ct.ThrowIfCancellationRequested();
        }
        try
        {
            if (_shutdown.IsCancellationRequested || _cleanupFailed || !ReferenceEquals(_selection, approved) ||
                !string.Equals(Path.GetFullPath(path), approved.Path, StringComparison.Ordinal))
                throw new FlmStartupException(FlmStartupStage.ApprovalRequired);
            try { files = _runtime.Pin(approved); }
            catch (Exception) { Revoke(); }
            Verify();
            return new(Verify, Release);
        }
        catch { Release(); throw; }
    }

    private async Task<FlmSnapshot> InspectSelectedAsync(FlmSelection selection, CancellationToken ct)
    {
        var npu = _runtime.ProbeHardware();
        var version = await Execute(selection, FlmCommand.Version, null, ct).ConfigureAwait(false);
        if (version.Result != FlmResult.Success || version.ExitCode != 0)
            return new(version.Result == FlmResult.InvalidSelection ? FlmInstallationState.ChangedOrMissing : FlmInstallationState.Failed,
                npu, null, [], version.Result == FlmResult.Success ? FlmResult.Failed : version.Result);
        if (!TryVersion(version.Output, out var installed))
            return new(FlmInstallationState.Failed, npu, null, [], FlmResult.Failed);
        var validate = await Execute(selection, FlmCommand.Validate, null, ct).ConfigureAwait(false);
        if (validate.Result != FlmResult.Success)
            return new(FlmInstallationState.Verified, npu, installed, [], validate.Result);
        npu = ParseHardware(validate.Output, npu);
        if (validate.ExitCode != 0 && npu == FlmHardwareState.Ready) npu = FlmHardwareState.Unknown;
        var list = await Execute(selection, FlmCommand.List, null, ct).ConfigureAwait(false);
        if (list.Result != FlmResult.Success || list.ExitCode != 0)
            return new(FlmInstallationState.Verified, npu, installed, [], list.Result == FlmResult.Success ? FlmResult.Failed : list.Result);
        if (!TryModels(list.Output, out var models))
            return new(FlmInstallationState.Verified, npu, installed, [], FlmResult.CatalogMismatch);
        var sources = _runtime.VerifiedSources(selection, models.Where(m => m.NpuTag).Select(m => m.Tag));
        models = models.Select(m => m with { DownloadSourceVerified = sources.Contains(m.Tag) }).ToArray();
        return new(FlmInstallationState.Verified, npu, installed, Array.AsReadOnly(models), FlmResult.Success);
    }

    /// <summary>Explicit approved download, or refresh of an outdated NPU package using upstream ordinary pull.
    /// No force, remote/model extension, custom source, GPU backend, remove, start, installer or shell.</summary>
    public async Task<FlmResult> PullAsync(string tag, bool userApproved = false, CancellationToken ct = default)
    {
        if (!userApproved) return FlmResult.ApprovalRequired;
        if (_shutdown.IsCancellationRequested || ct.IsCancellationRequested) return FlmResult.Cancelled;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        ct = linked.Token;
        if (!_runtime.Windows) return FlmResult.Unsupported;
        if (!ValidTag(tag) || !IsNpuTag(tag)) return FlmResult.InvalidSelection;
        if (!_gate.Wait(0)) return FlmResult.Busy;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_cleanupFailed) return FlmResult.CleanupFailed;
            if (_selection == null) return FlmResult.InvalidSelection;
            if (_engineBusy()) return FlmResult.Busy;
            var state = await InspectSelectedAsync(_selection, ct).ConfigureAwait(false);
            if (state.Result != FlmResult.Success) return state.Result;
            if (state.Hardware != FlmHardwareState.Ready) return FlmResult.NotReady;
            var model = state.Models.SingleOrDefault(m => m.Tag == tag);
            if (model == null || !model.DownloadSourceVerified || model.State == FlmModelState.Unknown)
                return FlmResult.CatalogMismatch;
            if (model.State == FlmModelState.Downloaded) return FlmResult.AlreadyInstalled;
            if (_engineBusy()) return FlmResult.Busy;
            var result = await Execute(_selection, FlmCommand.Pull, tag, ct).ConfigureAwait(false);
            if (result.Result != FlmResult.Success) return result.Result;
            if (result.ExitCode != 0) return FlmResult.Failed;
            var verify = await Execute(_selection, FlmCommand.List, null, ct).ConfigureAwait(false);
            return verify.Result != FlmResult.Success ? verify.Result :
                verify.ExitCode == 0 && TryModels(verify.Output, out var listed) &&
                listed.Any(m => m.Tag == tag && m.State == FlmModelState.Downloaded) ? FlmResult.Success : FlmResult.Failed;
        }
        catch (OperationCanceledException) { return FlmResult.Cancelled; }
        catch (Exception) { return FlmResult.Failed; }
        finally { _gate.Release(); }
    }

    private async Task<FlmExecution> Execute(FlmSelection selection, FlmCommand command, string? tag, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_cleanupFailed) return new(FlmResult.CleanupFailed, []);
        var result = await Task.Run(() => _runtime.RunAsync(selection, command, tag, ct), ct).ConfigureAwait(false);
        if (result.Result == FlmResult.CleanupFailed) _cleanupFailed = true;
        return result;
    }

    public async Task<FlmReleaseInfo> CheckReleaseAsync(string? installedVersion, bool networkApproved = false, CancellationToken ct = default)
    {
        if (!networkApproved || _shutdown.IsCancellationRequested) return new(FlmReleaseState.Unknown, null, Releases);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi);
            req.Headers.UserAgent.ParseAdd("nflux/0.9");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK ||
                response.RequestMessage?.RequestUri != LatestApi ||
                response.Content.Headers.ContentEncoding.Count != 0 ||
                response.Content.Headers.ContentType?.MediaType is not ("application/json" or "application/vnd.github+json"))
                return new(FlmReleaseState.Unknown, null, Releases);
            var bytes = await NetworkGuard.ReadBoundedAsync(response.Content, 256 * 1024, timeout.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (Bool(root, "draft") != false || Bool(root, "prerelease") != false ||
                !TryStableVersion(Str(root, "tag_name"), out var version))
                return new(FlmReleaseState.Unknown, null, Releases);
            var state = !TryStableVersion(installedVersion, out var current) ? FlmReleaseState.Unknown :
                current < version ? FlmReleaseState.UpdateAvailable : current == version ? FlmReleaseState.Current : FlmReleaseState.InstalledNewer;
            return new(state, version.ToString(), Releases + "/tag/v" + version);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(FlmReleaseState.Unknown, null, Releases); }
    }

    /// <summary>Cancels owner-issued commands, waits for runner cleanup, and forgets the approved path.
    /// A cleanup failure requires user inspection; do not silently create another service instance.</summary>
    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _selection = null; }
        finally { _gate.Release(); }
    }

    private static bool TryStableVersion(string? text, out Version version)
    {
        version = new(0,0,0);
        return text is { Length: <= 32 } && Regex.IsMatch(text, @"\Av?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z") &&
            Version.TryParse(text.TrimStart('v'), out var parsed) && (version = parsed) != null;
    }
    internal static bool TryVersion(byte[] bytes, out string? version)
    {
        version = null;
        try
        {
            using var json = ParseOutput(bytes);
            if (!TryStableVersion(Str(json.RootElement, "version"), out var parsed)) return false;
            version = parsed.ToString();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException) { return false; }
    }
    internal static FlmHardwareState ParseHardware(byte[] bytes, FlmHardwareState fallback)
    {
        try
        {
            using var json = ParseOutput(bytes);
            var root = json.RootElement;
            if (Str(root, "object") != "npu_stack_validation" || Str(root, "platform") != "windows") return fallback;
            if (Bool(root, "busy") == true) return FlmHardwareState.Busy;
            if (Bool(root, "amd_device_found") == false) return FlmHardwareState.NotDetected;
            if (Bool(root, "amd_device_found") == true)
                return Bool(root, "ready") == true && Bool(root, "npu_driver_ok") == true ? FlmHardwareState.Ready :
                    Bool(root, "npu_driver_ok") == false || Bool(root, "ready") == false ? FlmHardwareState.DriverNotReady : FlmHardwareState.Detected;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException) { }
        return fallback;
    }
    internal static bool TryModels(byte[] bytes, out FlmModel[] models) => FlmCatalog.TryModels(bytes, out models);
}
