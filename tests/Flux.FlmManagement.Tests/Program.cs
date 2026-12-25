using System.Net;
using System.Text;
using Flux.Core.Connections;
using Flux.Core.Connections.Flm;

static void Check(bool yes, string text) { if (!yes) throw new Exception(text); }
static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
var mock = new FakeRuntime();
using var http = new HttpClient(new FakeHttp());
var service = new FlmManagementService(mock, http, () => mock.Busy);
await using (var detail = new FlmManagementService(mock, http, () => false))
{
    Check((await detail.SelectDetailedAsync("private-path")).Result == FlmResult.ApprovalRequired &&
        mock.SelectionCount == 0, "detailed selection never bypasses approval");
    foreach (var (failure, issue) in new (Exception, FlmSelectionIssue)[]
    {
        (new UnauthorizedAccessException("private-path"), FlmSelectionIssue.AccessDenied),
        (new FileNotFoundException("private-path"), FlmSelectionIssue.MissingFile),
        (new IOException("private-path"), FlmSelectionIssue.ReadFailed),
        (new InvalidDataException("private-path"), FlmSelectionIssue.InvalidExecutable),
        (new ArgumentException("private-path"), FlmSelectionIssue.InvalidPath),
        (new FlmFileException(FlmSelectionIssue.NonFixedDrive), FlmSelectionIssue.NonFixedDrive),
        (new FlmFileException(FlmSelectionIssue.Link), FlmSelectionIssue.Link),
        (new FlmFileException(FlmSelectionIssue.WrongFileName), FlmSelectionIssue.WrongFileName),
        (new FlmFileException(FlmSelectionIssue.Manifest), FlmSelectionIssue.Manifest),
        (new Exception("private-path"), FlmSelectionIssue.Unknown)
    })
    {
        mock.SelectionFailure = failure;
        var report = await detail.SelectDetailedAsync("private-path", true);
        Check(report.Result == FlmResult.InvalidSelection && report.Issue == issue &&
            !report.ToString().Contains("private-path") &&
            (await detail.InspectAsync()).Installation == FlmInstallationState.NotSelected &&
            mock.Calls.Count == 0, "sanitized selection failure " + issue);
    }
    mock.SelectionFailure = null;
    Check(await detail.SelectDetailedAsync("fixture", true) == new FlmSelectionReport(FlmResult.Success),
        "approved selection does not execute or inspect automatically");
    mock.SelectionCount = 0;
}
Console.WriteLine("PASS: explicit selection approval, 10 sanitized failure categories, no launch");
var files = new FakeRuntime();
await using (var manager = new FlmManagementService(files, http, () => false))
{
    var path = Path.GetFullPath("flm.exe");
    var config = new ManagedEngineConfig(ManagedEngineKind.Flm, path, "gemma4-it:e4b");
    async Task<ManagedEngineConfig> Approve()
    {
        Check(await manager.SelectAsync(path, true) == FlmResult.Success, "selection");
        var inspection = await manager.InspectAsync();
        Check(inspection.Hardware == FlmHardwareState.Ready && inspection.Result == FlmResult.Success, "inspection");
        return inspection.BindLaunch(config);
    }
    static void Denied(ManagedEngineConfig launch)
    {
        try { using var guard = launch.AcquireFlm!(launch.ExecutablePath, default); }
        catch (FlmStartupException e) when (e.Stage == FlmStartupStage.ApprovalRequired) { return; }
        throw new Exception("invalid approval survived");
    }
    var approved = await Approve();
    Check(System.Text.Json.JsonSerializer.Serialize(approved) == System.Text.Json.JsonSerializer.Serialize(config),
        "launch guard must not persist");
    try { using var guard = approved.AcquireFlm!(path, new(true)); throw new Exception("ignored cancellation"); }
    catch (OperationCanceledException) { }
    using (var guard = approved.AcquireFlm!(path, default))
    {
        guard.Verify();
        Check(await manager.ClearAsync() == FlmResult.Busy, "launch must protect the selection");
    }
    using (var again = approved.AcquireFlm!(path, default)) again.Verify();
    Check(await manager.ClearAsync() == FlmResult.Success, "clear approval");
    Denied(approved);
    var fresh = await Approve();
    Denied(approved);
    using (var guard = fresh.AcquireFlm!(path, default)) guard.Verify();
    Denied(manager.UnselectedState().BindLaunch(config));
    foreach (var fault in new[] { "exe", "catalog", "deleted", "catalog-missing" })
    {
        var launch = await Approve();
        int commands = files.Calls.Count;
        if (fault == "deleted") files.SelectionFailure = new FileNotFoundException();
        if (fault == "exe") files.ExecutableHash = "changed";
        if (fault == "catalog") files.ManifestHash = "changed";
        if (fault == "catalog-missing") files.ManifestHash = null;
        Denied(launch);
        files.SelectionFailure = null;
        files.ExecutableHash = "hash";
        files.ManifestHash = "manifest";
        Denied(launch);
        Check((await manager.InspectAsync()).Installation == FlmInstallationState.NotSelected &&
            files.Calls.Count == commands && !manager.OperationInProgress, "restoration must require new approval");
    }
}
Console.WriteLine("PASS launch approval, cancellation, unchanged reuse, clear, reapproval, replacement, deletion and rollback");
Check(service.UnselectedState().Installation == FlmInstallationState.NotSelected && mock.Calls.Count == 0, "no selection");
Check(await service.SelectAsync("fixture", false) == FlmResult.ApprovalRequired && mock.SelectionCount == 0, "selection approval");
Check(await service.SelectAsync("fixture", true) == FlmResult.Success && mock.SelectionCount == 1, "approval");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    var interrupted = await service.InspectAsync(cancelled.Token);
    Check(interrupted.Result == FlmResult.Cancelled && interrupted.Installation == FlmInstallationState.Selected &&
        interrupted.Models.Count == 0 && mock.Calls.Count == 0, "cancelled inspect lost approved selection");
}
var snap = await service.InspectAsync();
Check(snap.Version == "1.0.17" && snap.Hardware == FlmHardwareState.Ready && snap.Models.Count == 4 &&
    snap.Models.Single(m => m.Tag == "gemma4-it:12b").State == FlmModelState.NotDownloaded &&
    snap.Models.Single(m => m.Tag == "gemma4-it:e4b").State == FlmModelState.Downloaded &&
    !snap.Models.Single(m => m.Tag == "gemma4-it-oga-hipep:9b").NpuTag, "typed catalog and hardware");
int count = mock.Calls.Count;
Check(await service.PullAsync("gemma4-it:12b") == FlmResult.ApprovalRequired && mock.Calls.Count == count, "pull approval");
Check(await service.PullAsync("gemma4-it:12b --force", true) == FlmResult.InvalidSelection && mock.Calls.Count == count, "arg injection");
Check(await service.PullAsync("gemma4-it-oga-hipep:9b", true) == FlmResult.InvalidSelection && mock.Calls.Count == count, "GPU not NPU");
Check(await service.PullAsync("fake:12b", true) == FlmResult.CatalogMismatch &&
    !mock.Calls.Any(c => c == FlmCommand.Pull), "unknown model refused");
Check(await service.PullAsync("gemma4-it:e4b", true) == FlmResult.AlreadyInstalled, "no unnecessary download");
mock.Busy = true;
Check(await service.PullAsync("gemma4-it:12b", true) == FlmResult.Busy, "engine busy");
mock.Busy = false;
mock.Ready = false;
Check(await service.PullAsync("gemma4-it:12b", true) == FlmResult.NotReady, "driver not ready");
mock.Ready = true;
mock.Verified = false;
Check(await service.PullAsync("gemma4-it:12b", true) == FlmResult.CatalogMismatch, "unverified manifest");
mock.Verified = true;
Check(await service.PullAsync("gemma4-it:12b", true) == FlmResult.Success &&
    mock.Calls.Count(c => c == FlmCommand.Pull) == 1, "approved verified pull and installed proof");
Check(await service.PullAsync("gemma4-it:12b", true) == FlmResult.AlreadyInstalled, "download idempotency");
Check(await service.PullAsync("old:4b", true) == FlmResult.Success, "approved outdated NPU refresh");
mock.Invalid = true;
Check((await service.InspectAsync()).Installation == FlmInstallationState.ChangedOrMissing, "changed executable");
mock.Invalid = false;
Check((await service.InspectAsync()).Installation == FlmInstallationState.NotSelected &&
    await service.SelectAsync("fixture", true) == FlmResult.Success, "changed executable requires fresh approval");
mock.CleanupFailed = true;
Check((await service.InspectAsync()).Result == FlmResult.CleanupFailed &&
    await service.SelectAsync("fixture", true) == FlmResult.CleanupFailed, "cleanup failure locks new operations");
Check((await service.CheckReleaseAsync("1.0.16")).State == FlmReleaseState.Unknown, "network approval");
var release = await service.CheckReleaseAsync("1.0.16", true);
Check(release.State == FlmReleaseState.UpdateAvailable && release.LatestVersion == "1.0.17" &&
    release.OfficialPage == "https://github.com/ROCm/FastFlowLM/releases/tag/v1.0.17" && !release.AutomaticUpdateSupported, "release safe official page");
Check((await service.CheckReleaseAsync("1.0.17", true)).State == FlmReleaseState.Current, "current version");
Check((await service.CheckReleaseAsync("2.0.0", true)).State == FlmReleaseState.InstalledNewer, "don't downgrade");
using var redirectHttp = new HttpClient(new FakeHttp { Redirect = true });
var redirectService = new FlmManagementService(mock, redirectHttp, () => false);
Check((await redirectService.CheckReleaseAsync("1.0.1", true)).State == FlmReleaseState.Unknown, "no redirect");
Check(FlmManagementService.TryVersion(Bytes("[FLM] Fetching models from: private path\n{\"version\":\"0.9.45\"}"), out var v) && v == "0.9.45", "upstream known prefix");
Check(!FlmManagementService.TryVersion(Bytes("arbitrary log\n{\"version\":\"0.9.45\"}"), out _), "no arbitrary JSON extraction");
Check(!FlmManagementService.TryModels(Bytes("{\"models\":[{\"tag\":\"same:4b\"},{\"tag\":\"same:4b\"}]}"), out _), "duplicate tag");
Check(FlmManagementService.ParseHardware(Bytes("{\"object\":\"npu_stack_validation\",\"platform\":\"windows\",\"amd_device_found\":false}"), FlmHardwareState.Unknown) == FlmHardwareState.NotDetected, "not detected distinct");
Check(FlmManagementService.ParseHardware(Bytes("{}"), FlmHardwareState.Detected) == FlmHardwareState.Detected, "unknown driver does not invent ready");
using var valid = new MemoryStream(Bytes(Manifest("https://huggingface.co/FastFlowLM/model/resolve/v1")));
using var baseUrl = new MemoryStream(Bytes(Manifest("https://huggingface.co/FastFlowLM/model").Replace("/tree/v1", "/tree/main")));
using var mismatch = new MemoryStream(Bytes(Manifest("https://huggingface.co/FastFlowLM/another/resolve/v1")));
using var invalid = new MemoryStream(Bytes(Manifest("https://evil.invalid/FastFlowLM/model/resolve/v1")));
using var badFile = new MemoryStream(Bytes(Manifest("https://huggingface.co/FastFlowLM/model/resolve/v1").Replace("config.json", "../config.json")));
Check(FlmRuntime.SafeSource(baseUrl, "gemma4-it:12b") && !FlmRuntime.SafeSource(mismatch, "gemma4-it:12b") && FlmRuntime.SafeSource(valid, "gemma4-it:12b") && !FlmRuntime.SafeSource(invalid, "gemma4-it:12b") &&
    !FlmRuntime.SafeSource(badFile, "gemma4-it:12b"), "manifest URL and file names");
// Manifest path metadata and file collisions must fail closed, while legitimate simple aliases stay available.
var manifestText = Manifest("https://huggingface.co/FastFlowLM/model/resolve/v1");
foreach (var malformedManifest in new[] {
    manifestText.Replace("\"config.json\"", "\"config.json\",\"CONFIG.JSON\""),
    manifestText.Replace("\"format\":\"NPU2\"", "\"format\":\"unsupported\",\"format\":\"NPU2\""),
    manifestText.Replace("\"files\":", "\"xclbin_folder\":\"../other-model\",\"files\":"),
})
{
    using var malformed = new MemoryStream(Bytes(malformedManifest));
    Check(!FlmRuntime.SafeSource(malformed, "gemma4-it:12b"), "ambiguous Windows filenames or unsafe manifest metadata accepted");
}
using (var aliasManifest = new MemoryStream(Bytes(manifestText.Replace("\"files\":", "\"xclbin_folder\":\"Gemma4-12B-NPU2\",\"files\":"))))
    Check(FlmRuntime.SafeSource(aliasManifest, "gemma4-it:12b"), "valid xclbin alias rejected");
Check(FlmManagementService.TryModels(Bytes("{\"models\":[{\"tag\":\"fixture:4b\",\"outdated\":true}]}"), out var unknown) &&
    unknown.Single().State == FlmModelState.Unknown, "missing installation state promoted to outdated eligibility");
Check(!FlmManagementService.TryModels(Bytes("{\"models\":[{\"tag\":\"fixture:4b\",\"installed\":false,\"outdated\":true}]}"), out _) &&
    !FlmManagementService.TryModels(Bytes("{\"models\":[{\"tag\":\"fixture:4b\",\"installed\":true,\"outdated\":\"yes\"}]}"), out _), "contradictory or malformed outdated state accepted");
var start = FlmRuntime.Command("/synthetic/flm.exe", FlmCommand.Pull, "gemma4-it:12b");
Check(!start.UseShellExecute && start.ArgumentList.SequenceEqual(new[] {"pull","gemma4-it:12b"}) &&
    start.Environment["FLM_DISABLE_UPDATE_CHECK"] == "1" && !start.Environment.ContainsKey("FLM_INSECURE_DOWNLOAD") &&
    !start.Environment.ContainsKey("FLM_CONFIG_PATH"), "fixed argv and cleared env");
var interruptedRuntime = new FakeRuntime { Block = true };
await using (var interruptedService = new FlmManagementService(interruptedRuntime, http, () => false))
using (var cancel = new CancellationTokenSource())
{
    Check(await interruptedService.SelectAsync("fixture", true) == FlmResult.Success, "select before cancellation");
    var active = interruptedService.InspectAsync(cancel.Token);
    await interruptedRuntime.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check((await interruptedService.SelectDetailedAsync("different", true)).Result == FlmResult.Busy,
        "concurrent re-selection denied");
    cancel.Cancel();
    var interrupted = await active;
    Check(interrupted is { Installation: FlmInstallationState.Selected, Result: FlmResult.Cancelled, Version: null }
        && interrupted.Models.Count == 0 && interrupted.Hardware != FlmHardwareState.Ready, "keep approval without stale readiness");
    interruptedRuntime.Block = false;
    Check((await interruptedService.InspectAsync()).Installation == FlmInstallationState.Verified &&
        interruptedRuntime.SelectionCount == 1, "manual re-inspect only, no second approval of unchanged file");
}
Console.WriteLine("PASS: cancelled inspection retains approval, no readiness or implicit retry, changed file revoked");
var pendingRuntime = new FakeRuntime { Block = true };
var pendingService = new FlmManagementService(pendingRuntime, http, () => false);
Check(await pendingService.SelectAsync("fixture", true) == FlmResult.Success, "select for cancellation");
var pending = pendingService.InspectAsync();
await pendingRuntime.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
Check(pendingService.OperationInProgress && await pendingService.PullAsync("gemma4-it:12b", true) == FlmResult.Busy, "single command operation");
await pendingService.DisposeAsync();
Check((await pending).Result == FlmResult.Cancelled && !pendingService.OperationInProgress, "dispose cancels owner command");
var unsupported = new FlmManagementService(new FakeRuntime { Windows = false }, http, () => false);
Check((await unsupported.InspectAsync()).Hardware == FlmHardwareState.UnsupportedPlatform &&
    await unsupported.SelectAsync("fixture", true) == FlmResult.Unsupported, "unsupported platform");
await service.DisposeAsync();
Check(await service.SelectAsync("fixture", true) == FlmResult.Cancelled, "disposed cannot reselect");
Console.WriteLine("PASS FLM selected executable, typed NPU/catalog, approval, fixed argv, source allowlist, model verification, stale selection, cleanup failure, official release and redirect rejection (all synthetic)");

static string Manifest(string url) => System.Text.Json.JsonSerializer.Serialize(new {
    model_path = "models", models = new Dictionary<string, object> {
        ["gemma4-it"] = new Dictionary<string, object> { ["12b"] = new {
            name = "Gemma4-12B-IT-NPU2", url, file_url = "https://huggingface.co/api/models/FastFlowLM/model/tree/v1",
            files = new[] {"config.json"}, details = new {format = "NPU2"}
        }}
    }
});
sealed class FakeRuntime : IFlmRuntime
{
    internal string ExecutableHash = "hash";
    internal string? ManifestHash = "manifest";
    public bool Windows { get; init; } = true;
    internal bool Busy, Ready = true, Verified = true, Invalid, CleanupFailed, Downloaded, OldUpdated;
    internal bool Block;
    internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int SelectionCount;
    internal List<FlmCommand> Calls { get; } = [];
    public FlmHardwareState ProbeHardware() => Windows ? FlmHardwareState.Detected : FlmHardwareState.UnsupportedPlatform;
    internal Exception? SelectionFailure;
    public FlmSelection Select(string path)
    {
        SelectionCount++;
        if (SelectionFailure != null) throw SelectionFailure;
        return new(path, ExecutableHash, ManifestHash);
    }
    public IReadOnlySet<string> VerifiedSources(FlmSelection selection, IEnumerable<string> tags) => Verified ? tags.ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
    public async Task<FlmExecution> RunAsync(FlmSelection selection, FlmCommand command, string? tag, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Calls.Add(command);
        if (Block) { Started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        if (Invalid || CleanupFailed) return new FlmExecution(Invalid ? FlmResult.InvalidSelection : FlmResult.CleanupFailed, []);
        object json = command switch
        {
            FlmCommand.Version => new { version = "1.0.17" },
            FlmCommand.Validate => new { @object = "npu_stack_validation", platform = "windows", amd_device_found = true, npu_driver_ok = Ready, ready = Ready },
            FlmCommand.List => new {models = new[] {
                new {name = "gemma4-it:12b", installed = Downloaded, outdated = false},
                new {name = "gemma4-it:e4b", installed = true, outdated = false},
                new {name = "gemma4-it-oga-hipep:9b", installed = false, outdated = false},
                new {name = "old:4b", installed = true, outdated = !OldUpdated}
            }},
            _ => new {}
        };
        if (command == FlmCommand.Pull)
        {
            if (tag == "gemma4-it:12b") Downloaded = true;
            else if (tag == "old:4b") OldUpdated = true;
            else throw new Exception("unexpected tag");
        }
        return new FlmExecution(FlmResult.Success, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json), 0);
    }
}
sealed class FakeHttp : HttpMessageHandler
{
    public bool Redirect { get; init; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/ROCm/FastFlowLM/releases/latest" ||
            request.Headers.Authorization != null || request.Method != HttpMethod.Get) throw new Exception("unsafe request");
        var json = System.Text.Json.JsonSerializer.Serialize(new {tag_name = "v1.0.17", draft = false, prerelease = false, html_url = "https://evil.invalid"});
        var response = new HttpResponseMessage(Redirect ? HttpStatusCode.Redirect : HttpStatusCode.OK) { RequestMessage = request,
            Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (Redirect) response.Headers.Location = new Uri("https://evil.invalid");
        return Task.FromResult(response);
    }
}
