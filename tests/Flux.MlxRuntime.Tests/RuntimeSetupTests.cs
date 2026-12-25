using Flux.Core.Connections;
using Flux.Core.Connections.Flm;
using System.Security.Cryptography;
using System.Text.Json;
using static Flux.Core.Connections.ManagedEngineKind;
using static Flux.Core.Connections.RuntimeSetupState;

internal static class RuntimeSetupTests
{
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
    }

    private static void Python(string path, byte version = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Synthetic Mach-O header, not a runnable program.
        File.WriteAllBytes(path, [0xcf, 0xfa, 0xed, 0xfe, 12, 0, 0, 1, version]);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static async Task Run(string root)
    {
        string settings = Path.Combine(root, "runtime-choices.json");
        string app = Path.Combine(root, "private-setup");
        string custom = Path.Combine(root, "custom", "python3");
        string second = Path.Combine(root, "other", "python3");
        string standard = Path.Combine(root, "Programs", "flm", "flm.exe");
        var windows = new FixtureFlm();
        RuntimeSetupService New(bool mac = true) => new(app, settings, mac, windows, standard);
        var service = New();
        Check((await New(false).ProbeAsync(MlxLm)).State == Unsupported &&
            (await service.ProbeAsync(LlamaCpp)).State == Unsupported, "unsupported platforms");
        Check(await service.ProbeAsync(MlxLm) is { State: Missing, CanInstall: true } &&
            await service.ProbeAsync(Flm) is { State: HardwareUnknown, CanInstall: false }, "missing and unknown");
        windows.Hardware = FlmHardwareState.NotDetected;
        Check((await service.ProbeAsync(Flm)).State == Unsupported, "not every NPU qualifies");
        windows.Hardware = FlmHardwareState.Detected;
        Check(await service.ProbeAsync(Flm) is { State: Missing, CanInstall: true } &&
            !File.Exists(settings) && !Directory.Exists(app) && windows.Selections == 0, "no side effects when missing");
        Console.WriteLine("PASS setup unsupported, missing, unknown, AMD hint and no startup mutation");

        Directory.CreateDirectory(Path.GetDirectoryName(standard)!);
        Check(await service.ProbeAsync(Flm) is { State: Invalid, CanInstall: false }, "partial install protected");
        File.WriteAllBytes(standard, [1,2,3]);
        var candidate = await service.ProbeAsync(Flm);
        Check(candidate is { State: Found, PublisherVerified: false, CanInstall: false } &&
            candidate.Path == standard && !File.Exists(settings), "standard candidate not trusted");
        try { await service.RememberAsync(candidate); throw new Exception("approval missing"); }
        catch (UnauthorizedAccessException) { }
        Check(!File.Exists(settings) && (await service.RememberAsync(candidate, true)).State == Approved, "consent");
        Check(await service.ProbeAsync(Flm) is { State: Approved, MatchesSaved: true, PublisherVerified: false },
            "approved unchanged");
        var restart = New();
        Check(await restart.ProbeAsync(Flm) is { State: Found, MatchesSaved: true, CanInstall: false },
            "restart restores hint only");
        byte[] prior = File.ReadAllBytes(settings);
        var before = await service.ProbeAsync(Flm);
        windows.Catalog = new string('D',64);
        Check((await service.RememberAsync(before, true)).State == ReviewRequired &&
            (await service.ProbeAsync(Flm)).State == ReviewRequired && prior.SequenceEqual(File.ReadAllBytes(settings)),
            "catalog changed while awaiting approval");
        windows.Catalog = null;
        Check((await service.ProbeAsync(Flm)).State == Found &&
            (await service.RememberAsync(before, true)).State == ReviewRequired,
            "rolled back bytes do not reinstate consent");
        File.WriteAllBytes(standard, [3,2,1]);
        Check(await restart.ProbeAsync(Flm) is { State: ReviewRequired, MatchesSaved: false, CanInstall: false },
            "changed FLM executable after restart");
        Console.WriteLine("PASS FLM standard location, partial install, approval, restart, catalog and executable changes");

        Python(custom);
        Python(second);
        var selected = await service.ProbeAsync(MlxLm, custom);
        Check(selected.State == Found && !selected.ToString().Contains(custom) &&
            !JsonSerializer.Serialize(selected).Contains(custom), "external executable, no path diagnostics");
        var approved = await service.RememberAsync(selected, true);
        Check(approved.State == Approved && (await service.ProbeAsync(MlxLm)).State == Approved &&
            (await service.ProbeAsync(Flm)).State == ReviewRequired, "separate preference per engine");
        if (!OperatingSystem.IsWindows())
            Check((File.GetUnixFileMode(settings) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                "private settings");
        Check(await New().ProbeAsync(MlxLm) is { State: Found, MatchesSaved: true } restored &&
            restored.Path == custom, "remember path without auto-approval");
        File.Delete(custom);
        Check((await service.ProbeAsync(MlxLm)).State == Invalid, "lost file invalidates session approval");
        Python(custom);
        Check((await service.ProbeAsync(MlxLm)).State == Found &&
            (await service.RememberAsync(approved, true)).State == ReviewRequired, "missing then restored");
        approved = await service.RememberAsync(await service.ProbeAsync(MlxLm), true);
        prior = File.ReadAllBytes(settings);
        var changed = await service.ProbeAsync(MlxLm, second);
        Check(changed.State == ReviewRequired && !changed.MatchesSaved, "same bytes at new path");
        Check((await service.RememberAsync(changed, true, new(true))).State == Cancelled &&
            (await service.ProbeAsync(MlxLm, ct:new(true))).State == Cancelled &&
            (await service.ProbeAsync(MlxLm)).Path == custom, "cancel retains existing selection");
        Python(custom, 2);
        Check((await service.RememberAsync(approved, true)).State == ReviewRequired &&
            (await New().ProbeAsync(MlxLm)).State == ReviewRequired, "same size replacement");
        File.Delete(custom);
        Check(await service.ProbeAsync(MlxLm) is { State: Invalid, CanInstall: false } &&
            prior.SequenceEqual(File.ReadAllBytes(settings)), "saved path missing never silently substituted");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(custom, second);
            Check((await service.ProbeAsync(MlxLm)).State == Invalid, "linked executable");
            File.Delete(custom);
        }
        Check(service.Forget(MlxLm, true) && (await service.RememberAsync(changed, true)).State == ReviewRequired &&
            (await service.ProbeAsync(MlxLm)).State == Missing, "forgotten selection cannot be resurrected");
        Console.WriteLine("PASS MLX path, hash, restart, link rejection, cancellation, stale consent, previous choices");

        var installer = new MlxRuntimeInstaller(app);
        Directory.CreateDirectory(installer.Destination);
        Check(await service.ProbeAsync(MlxLm) is { State: Invalid, CanInstall: false }, "incomplete runtime preserved");
        prior = File.ReadAllBytes(settings);
        if (MlxRuntimeInstaller.PlatformSupported)
        {
            // Existing directory prevents any download even if cancellation were mishandled.
            try { await installer.InstallAsync(true, null, new(true)); throw new Exception("install ignored cancel"); }
            catch (OperationCanceledException) { }
            Check(Directory.Exists(installer.Destination) && !Directory.EnumerateFileSystemEntries(installer.Destination).Any(),
                "cancelled setup left files");
            string python = Path.Combine(installer.Destination, "python", "bin", "python3.11");
            Python(python);
            var marker = Path.Combine(installer.Destination, "nflux-runtime-ready");
            File.WriteAllText(marker, MlxRuntimePlan.Python.Sha256 + "\n" +
                string.Join("\n", MlxRuntimePlan.Wheels.Select(w => w.Sha256)));
            var ready = await new RuntimeSetupService(app, settings).ProbeAsync(MlxLm);
            Check(ready is { State: PrivateReady, CanInstall: false } && ready.Path == python, "private ready marker");
            File.WriteAllText(marker, "damaged");
            Check((await service.ProbeAsync(MlxLm, python)).State == Invalid, "invalid private marker");
            Console.WriteLine("PASS Apple Silicon public entry point, cancelled install, private ready and damaged marker");
        }
        Check(prior.SequenceEqual(File.ReadAllBytes(settings)), "prior config preserved");
        File.WriteAllText(settings, "{");
        Check(await service.ProbeAsync(MlxLm) is { State: Failed, CanInstall: false } &&
            File.ReadAllText(settings) == "{", "damaged settings fail closed");
        Console.WriteLine("PASS protected incomplete runtime and damaged configuration");
    }

    private sealed class FixtureFlm : IFlmRuntime
    {
        internal FlmHardwareState Hardware = FlmHardwareState.Unknown;
        internal int Selections;
        internal string? Catalog;
        public bool Windows => true;
        public FlmHardwareState ProbeHardware() => Hardware;
        public FlmSelection Select(string path)
        {
            Selections++;
            return new(path, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), Catalog);
        }
        public IReadOnlySet<string> VerifiedSources(FlmSelection selection, IEnumerable<string> tags) =>
            throw new Exception("unexpected catalog access");
        public Task<FlmExecution> RunAsync(FlmSelection selection, FlmCommand command, string? tag, CancellationToken ct) =>
            throw new Exception("unexpected FLM invocation");
    }
}
