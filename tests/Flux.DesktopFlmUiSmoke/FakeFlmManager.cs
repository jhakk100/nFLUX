using Flux.Core.Connections.Flm;
using Flux.Desktop;

internal sealed class FakeFlmManager(FlmHardwareState platform) : IFlmManager
{
    internal const string Installed = "gemma4-it:e4b";
    internal const string Available = "gemma4-it:12b";
    internal const string Unverified = "unverified:2b";
    internal const string Gpu = "gemma4-it-oga-hipep:9b";
    internal const string Version = "1.0.16";
    internal const string Latest = "1.0.17";
    internal const string Page = "https://github.com/ROCm/FastFlowLM/releases/tag/v" + Latest;
    internal int Selections, Inspections, Releases, Pulls, Clears;
    internal string? SelectedPath, RequestedTag, CheckedVersion;
    internal bool SelectionApproved, NetworkApproved, PullApproved, Canceled, Completed;
    internal bool BlockPull = true, FailPull;
    internal FlmReleaseState ReleaseState = FlmReleaseState.UpdateAvailable;
    internal int Operations => Selections + Inspections + Releases + Pulls + Clears;
    public bool OperationInProgress { get; private set; }

    public FlmSnapshot UnselectedState()
    {
        bool unsupported = platform == FlmHardwareState.UnsupportedPlatform;
        return new(unsupported ? FlmInstallationState.UnsupportedPlatform : FlmInstallationState.NotSelected,
            platform, null, Array.Empty<FlmModel>(), unsupported ? FlmResult.Unsupported : FlmResult.Success);
    }

    public Task<FlmResult> SelectAsync(string path, bool userApproved = false, CancellationToken ct = default)
    {
        Selections++;
        SelectedPath = path;
        SelectionApproved = userApproved;
        return Task.FromResult(userApproved ? FlmResult.Success : FlmResult.ApprovalRequired);
    }

    public Task<FlmSnapshot> InspectAsync(CancellationToken ct = default)
    {
        Inspections++;
        var hardware = platform == FlmHardwareState.Detected ? FlmHardwareState.Ready : platform;
        return Task.FromResult(new FlmSnapshot(FlmInstallationState.Verified, hardware, Version,
            new[]
            {
                new FlmModel(Installed, FlmModelState.Downloaded, true, true),
                new FlmModel(Available, Completed ? FlmModelState.Downloaded : FlmModelState.NotDownloaded, true, true),
                new FlmModel(Gpu, FlmModelState.NotDownloaded, false, false),
                new FlmModel(Unverified, FlmModelState.NotDownloaded, true, false)
            }, FlmResult.Success));
    }

    public Task<FlmReleaseInfo> CheckReleaseAsync(string? installedVersion, bool networkApproved = false,
        CancellationToken ct = default)
    {
        Releases++;
        CheckedVersion = installedVersion;
        NetworkApproved = networkApproved;
        bool unknown = !networkApproved || ReleaseState == FlmReleaseState.Unknown;
        return Task.FromResult(unknown
            ? new FlmReleaseInfo(FlmReleaseState.Unknown, null, "https://github.com/ROCm/FastFlowLM/releases")
            : new FlmReleaseInfo(ReleaseState, Latest, Page));
    }

    public async Task<FlmResult> PullAsync(string tag, bool userApproved = false, CancellationToken ct = default)
    {
        Pulls++;
        RequestedTag = tag;
        PullApproved = userApproved;
        if (!userApproved) return FlmResult.ApprovalRequired;
        if (OperationInProgress) return FlmResult.Busy;
        OperationInProgress = true;
        try
        {
            if (BlockPull) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            ct.ThrowIfCancellationRequested();
            if (FailPull) return FlmResult.CatalogMismatch;
            Completed = true;
            return FlmResult.Success;
        }
        catch (OperationCanceledException) { Canceled = true; return FlmResult.Cancelled; }
        finally { OperationInProgress = false; }
    }

    public Task<FlmResult> ClearAsync(CancellationToken ct = default)
    {
        Clears++;
        SelectedPath = null;
        return Task.FromResult(FlmResult.Success);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
