using Flux.Core.Connections;
using Flux.Core.Connections.Flm;

// No platform probe or executable. Only the inert fixture can pass a path recheck.
internal sealed class SupportedSetup(string executable) : IRuntimeSetupService
{
    public int Checks { get; private set; }

    public Task<RuntimeSetupInfo> ProbeAsync(ManagedEngineKind kind, string? configuredPath = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (kind != ManagedEngineKind.Flm)
            return Task.FromResult(new RuntimeSetupInfo(kind, RuntimeSetupState.Unsupported));
        if (configuredPath == null)
            return Task.FromResult(new RuntimeSetupInfo(kind, RuntimeSetupState.Missing));
        Checks++;
        bool valid = configuredPath == executable && File.Exists(executable) &&
            File.ReadAllText(executable) == "inert fixture";
        return Task.FromResult(new RuntimeSetupInfo(kind,
            valid ? RuntimeSetupState.Found : RuntimeSetupState.Invalid, valid ? executable : null,
            Hardware: FlmHardwareState.Detected));
    }

    public Task<RuntimeSetupInfo> RememberAsync(RuntimeSetupInfo info, bool userApproved = false,
        CancellationToken ct = default) => throw new InvalidOperationException();
    public bool Forget(ManagedEngineKind kind, bool userApproved = false) => throw new InvalidOperationException();
    public string[] SavedMlxFolders() => [];
    public bool RememberMlxFolder(string directory, bool userApproved = false) => throw new InvalidOperationException();
    public bool ForgetMlxFolder(string directory, bool userApproved = false) => throw new InvalidOperationException();
}
