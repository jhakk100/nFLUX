using Flux.Core.Connections;
using Flux.Core.Connections.Flm;

namespace Flux.Desktop;

// Keep test doubles independent of process, filesystem and network access.
public interface IFlmManager : IAsyncDisposable
{
    bool OperationInProgress { get; }
    FlmSnapshot UnselectedState();
    Task<FlmResult> SelectAsync(string path, bool userApproved = false, CancellationToken ct = default);
    Task<FlmResult> ClearAsync(CancellationToken ct = default);
    Task<FlmSnapshot> InspectAsync(CancellationToken ct = default);
    Task<FlmResult> PullAsync(string tag, bool userApproved = false, CancellationToken ct = default);
    Task<FlmReleaseInfo> CheckReleaseAsync(string? installedVersion, bool networkApproved = false, CancellationToken ct = default);
}

internal sealed class FlmManager(IManagedEngineCommands engine) : IFlmManager
{
    private readonly FlmManagementService _service = new(engine);
    public bool OperationInProgress => _service.OperationInProgress;
    public FlmSnapshot UnselectedState() => _service.UnselectedState();
    public Task<FlmResult> SelectAsync(string path, bool userApproved, CancellationToken ct) =>
        _service.SelectAsync(path,userApproved,ct);
    public Task<FlmResult> ClearAsync(CancellationToken ct) => _service.ClearAsync(ct);
    public Task<FlmSnapshot> InspectAsync(CancellationToken ct) => _service.InspectAsync(ct);
    public Task<FlmResult> PullAsync(string tag, bool userApproved, CancellationToken ct) =>
        _service.PullAsync(tag,userApproved,ct);
    public Task<FlmReleaseInfo> CheckReleaseAsync(string? installedVersion, bool networkApproved, CancellationToken ct) =>
        _service.CheckReleaseAsync(installedVersion,networkApproved,ct);
    public ValueTask DisposeAsync() => _service.DisposeAsync();
}
