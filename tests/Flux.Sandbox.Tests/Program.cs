using Flux.Core.Sandbox;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

var temp = Path.GetTempPath();
if (OperatingSystem.IsMacOS() && temp.StartsWith("/var/")) temp = "/private" + temp;
if (OperatingSystem.IsMacOS() && temp.StartsWith("/tmp/")) temp = "/private" + temp;
var root = Path.Combine(temp, "flux-sandbox-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    await Happy();
    await BadOutput();
    await Tamper();
    await FailedValidation();
    await RejectUnsafeInput();
    await NoOverwrite();
    await DeclinedAndWrongApproval();
    await StopNotVerified();
    await Cancellation();
    Console.WriteLine("PASS all Sandbox fake-runner tests (no container CLI invoked).");
}
finally { Directory.Delete(root, true); }

SandboxRunSpec Spec() => new(SandboxRuntimeKind.Docker, "sha256:" + new string('a', 64),
    "/bin/sh", ["-c", "printf example"], new SandboxLimits(128, .5, 16, 5));
SandboxWorkflow Workflow(string name, FakeRunner runner) => new(Path.Combine(root, name + "-staging"), runner);
string NewDestination(string name)
{
    var path = Path.Combine(root, name + "-dest"); Directory.CreateDirectory(path); return path;
}
static SandboxRunConsent Approve(SandboxRunPreview p) => new(p.JobId, p.Stage, p.Fingerprint, true);
static void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); }
static async Task Reject(Func<Task> call, string name)
{
    try { await call(); }
    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException) { return; }
    throw new Exception("FAIL: expected rejection: " + name);
}

async Task Happy()
{
    var input = Path.Combine(root, "seed.txt"); File.WriteAllText(input, "input");
    var runner = new FakeRunner(req =>
    {
        if (req.Stage == SandboxStage.Generation)
        {
            Check(File.ReadAllText(Path.Combine(req.InputDirectory, "seed.txt")) == "input", "explicit input copy");
            File.WriteAllText(Path.Combine(req.OutputDirectory, "result.txt"), "generated");
            File.WriteAllText(Path.Combine(req.OutputDirectory, "other.md"), "other");
        }
        else
        {
            Check(File.ReadAllText(Path.Combine(req.InputDirectory, "result.txt")) == "generated", "candidate provided to validation");
            Check(!File.Exists(Path.Combine(req.InputDirectory, "seed.txt")), "no original project mount in validation");
            File.WriteAllText(Path.Combine(req.OutputDirectory, "check.txt"), "validation log");
        }
        return new(0, true, "test-only");
    });
    var wf = Workflow("happy", runner);
    var job = wf.CreateJob(Spec(), Spec(), [new SandboxInputFile(input, "seed.txt")]);
    var dest = NewDestination("happy");
    Check(runner.Calls == 0, "create/preview don't execute");
    await Reject(() => Task.FromResult(wf.PreviewPromotion(job, dest, ["result.txt"])), "no promotion before generation");
    var preview = wf.PreviewRun(job, SandboxStage.Generation);
    Check((await wf.GenerateAsync(job, Approve(preview))).State == SandboxJobState.Generated, "generation complete");
    await Reject(() => Task.FromResult(wf.PreviewPromotion(job, dest, ["result.txt"])), "no promotion before validation");
    Check(wf.ReadCandidatePreview(job, "result.txt") == "generated", "content preview");
    var validated = await wf.ValidateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Validation)));
    Check(validated.State == SandboxJobState.Validated && runner.Calls == 2, "validation distinct");
    Check(!Directory.EnumerateFileSystemEntries(dest).Any(), "dest untouched before approval");
    var promotion = wf.PreviewPromotion(job, dest, ["result.txt"]);
    var promoted = await wf.PromoteAsync(job, new(promotion, true));
    Check(promoted.State == SandboxJobState.Promoted && promoted.PromotedPaths.SequenceEqual(new[] {"result.txt"}), "approved subset");
    Check(File.ReadAllText(Path.Combine(dest, "result.txt")) == "generated" &&
          !File.Exists(Path.Combine(dest, "other.md")) && !File.Exists(Path.Combine(dest, "check.txt")), "validation output not promoted");
    Console.WriteLine("PASS staged → generated → validated → selected approval → promotion");
}

async Task BadOutput()
{
    var cases = new List<(string name, Action<string> write)>
    {
        ("binary", d => File.WriteAllBytes(Path.Combine(d, "unsafe.txt"), [0, 1, 0, 2])),
        ("hidden", d => File.WriteAllText(Path.Combine(d, ".env"), "unsafe")),
        ("exe", d => File.WriteAllText(Path.Combine(d, "foo.exe"), "unsafe")),
        ("size", d => File.WriteAllBytes(Path.Combine(d, "big.txt"), new byte[2 * 1024 * 1024 + 1]))
    };
    if (!OperatingSystem.IsWindows())
    {
        cases.Add(("symlink", d => File.CreateSymbolicLink(Path.Combine(d, "link.txt"), Path.Combine(root, "seed.txt"))));
        if (OperatingSystem.IsLinux())
        {
            cases.Add(("fifo", d => { if (Native.MkFifo(Path.Combine(d, "fifo.txt"), 0x180) != 0) throw new IOException("mkfifo test setup failed"); }));
            cases.Add(("hardlink", d => { if (Native.Link(Path.Combine(root, "seed.txt"), Path.Combine(d, "link.txt")) != 0) throw new IOException("hardlink test setup failed"); }));
        }
    }
    foreach (var (name, write) in cases)
    {
        var runner = new FakeRunner(req => { write(req.OutputDirectory); return new(0, true, "not a real container"); });
        var wf = Workflow("bad-" + name, runner); var job = wf.CreateJob(Spec(), Spec(), []);
        var generated = await wf.GenerateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Generation)));
        Check(generated.State == SandboxJobState.Failed && generated.Candidate is null, "reject " + name);
    }
    Console.WriteLine("PASS binary/hidden/executable/oversize, Unix symlink, Linux FIFO/hardlink rejected (platform applicable)");
}

async Task Tamper()
{
    var runner = TextRunner(); var wf = Workflow("tamper", runner); var job = wf.CreateJob(Spec(), Spec(), []);
    await wf.GenerateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Generation)));
    await wf.ValidateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Validation)));
    var dest = NewDestination("tamper"); var p = wf.PreviewPromotion(job, dest, ["result.txt"]);
    File.WriteAllText(Path.Combine(runner.LastValidationInput!, "result.txt"), "tampered");
    await Reject(() => wf.PromoteAsync(job, new(p, true)), "changed candidate digest");
    Check(!Directory.EnumerateFileSystemEntries(dest).Any(), "tamper no writes");
    Console.WriteLine("PASS tamper after validation rejected");
}

async Task FailedValidation()
{
    var runner = new FakeRunner(req =>
    {
        if (req.Stage == SandboxStage.Generation) { File.WriteAllText(Path.Combine(req.OutputDirectory, "result.txt"), "example"); return new(0, true, "test"); }
        return new(1, true, "validator failed");
    });
    var wf = Workflow("validate-fail", runner); var job = wf.CreateJob(Spec(), Spec(), []);
    await wf.GenerateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Generation)));
    Check((await wf.ValidateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Validation)))).State == SandboxJobState.Failed, "validation fails");
    await Reject(() => Task.FromResult(wf.PreviewPromotion(job, NewDestination("fail"), ["result.txt"])), "failed validation cannot promote");
    Console.WriteLine("PASS failed validation blocks promotion");
}

async Task RejectUnsafeInput()
{
    var wf = Workflow("bad-input", TextRunner());
    foreach (var relative in new[] {"../outside.txt", "/root.txt", "a/../../escape.txt", ".git/config.txt", "CON.txt", "a:stream.txt", "dir\\evil.txt", "a//b.txt"})
        await Reject(() => Task.FromResult(wf.CreateJob(Spec(), Spec(), [new(Path.Combine(root, "seed.txt"), relative)])), relative);
    await Reject(() => Task.FromResult(wf.CreateJob(Spec() with { Image = "alpine:latest" }, Spec(), [])), "unpinned image");
    await Reject(() => Task.FromResult(wf.CreateJob(Spec() with { Limits = new SandboxLimits(99999, 10, 300, 9999) }, Spec(), [])), "unbounded limits");
    Console.WriteLine("PASS traversal/reserved names/tag/resource constraints rejected");
}

async Task NoOverwrite()
{
    var wf = Workflow("overwrite", TextRunner()); var job = wf.CreateJob(Spec(), Spec(), []);
    await wf.GenerateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Generation)));
    await wf.ValidateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Validation)));
    var dest = NewDestination("overwrite");
    var p = wf.PreviewPromotion(job, dest, ["result.txt"]);
    File.WriteAllText(Path.Combine(dest, "result.txt"), "existing");
    await Reject(() => wf.PromoteAsync(job, new(p, true)), "existing target");
    Check(File.ReadAllText(Path.Combine(dest, "result.txt")) == "existing", "existing retained");
    if (!OperatingSystem.IsWindows())
    {
        var linked = Path.Combine(root, "linked-target"); Directory.CreateSymbolicLink(linked, dest);
        await Reject(() => Task.FromResult(wf.PreviewPromotion(job, linked, ["result.txt"])), "destination symlink");
    }
    Console.WriteLine("PASS no overwrite / symlink target blocked");
}

async Task DeclinedAndWrongApproval()
{
    var runner = TextRunner(); var wf = Workflow("consent", runner); var job = wf.CreateJob(Spec(), Spec(), []);
    var p = wf.PreviewRun(job, SandboxStage.Generation);
    await Reject(() => wf.GenerateAsync(job, Approve(p) with { Approved = false }), "declined");
    await Reject(() => wf.GenerateAsync(job, Approve(p) with { Fingerprint = "wrong" }), "mismatch");
    Check(runner.Calls == 0 && job.Snapshot().State == SandboxJobState.Staged, "no execution without exact approval");
    await wf.GenerateAsync(job, Approve(p));
    await wf.ValidateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Validation)));
    var dest = NewDestination("consent"); var pp = wf.PreviewPromotion(job, dest, ["result.txt"]);
    await Reject(() => wf.PromoteAsync(job, new(pp, false)), "no promotion if declined");
    var other = NewDestination("consent-other");
    await Reject(() => wf.PromoteAsync(job, new(pp with { DestinationRoot = other }, true)), "changed destination");
    Check(!Directory.EnumerateFileSystemEntries(dest).Any() && !Directory.EnumerateFileSystemEntries(other).Any(), "no unauthorized writes");
    Console.WriteLine("PASS explicit approval and fingerprint binding");
}

async Task StopNotVerified()
{
    var wf = Workflow("unverified", new FakeRunner(req => { File.WriteAllText(Path.Combine(req.OutputDirectory, "result.txt"), "unsafe"); return new(0, false, "not stopped"); }));
    var job = wf.CreateJob(Spec(), Spec(), []);
    Check((await wf.GenerateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Generation)))).State == SandboxJobState.Failed, "no commit unless stopped");
    Console.WriteLine("PASS container termination must be verified");
}

async Task Cancellation()
{
    using var cts = new CancellationTokenSource();
    var wf = Workflow("cancel", new FakeRunner(req => { cts.Cancel(); return new(0, true, "cancelled"); }));
    var job = wf.CreateJob(Spec(), Spec(), []);
    var result = await wf.GenerateAsync(job, Approve(wf.PreviewRun(job, SandboxStage.Generation)), cts.Token);
    Check(result.State == SandboxJobState.Cancelled && result.Candidate is null, "cancel no candidate");
    Console.WriteLine("PASS cancellation no candidate");
}

FakeRunner TextRunner() => new(req =>
{
    if (req.Stage == SandboxStage.Generation) File.WriteAllText(Path.Combine(req.OutputDirectory, "result.txt"), "example");
    return new SandboxContainerResult(0, true, "no real container");
});
sealed class FakeRunner(Func<SandboxContainerRequest, SandboxContainerResult> run) : ISandboxContainerRunner
{
    public int Calls { get; private set; }
    public string? LastValidationInput { get; private set; }
    public Task<SandboxContainerResult> RunAsync(SandboxContainerRequest request, CancellationToken ct)
    {
        Calls++;
        if (request.Stage == SandboxStage.Validation) LastValidationInput = request.InputDirectory;
        return Task.FromResult(run(request));
    }
}
static class Native
{
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    internal static extern int MkFifo(string path, uint mode);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    internal static extern int Link(string oldPath, string newPath);
}
