using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Flux.Core.Sandbox;

namespace Flux.Desktop;

public enum SandboxSetupState { Ready, AlreadyInstalled, ManagerUnavailable, Unsupported }
public enum SandboxSetupPlatform { Windows, MacOS, Other }

/// <summary>Read-only, local installation review. No arbitrary package or command can be supplied.</summary>
public sealed record SandboxSetupOffer(SandboxSetupPlatform Platform, SandboxSetupState State,
    string? ManagerPath, string GuideUrl)
{
    public string Package => Platform switch
    {
        SandboxSetupPlatform.Windows => "Docker.DockerDesktop",
        SandboxSetupPlatform.MacOS => "homebrew/cask/docker-desktop",
        _ => "Docker Desktop"
    };
    public string Manager => Platform switch
    {
        SandboxSetupPlatform.Windows => "WinGet",
        SandboxSetupPlatform.MacOS => "Homebrew",
        _ => ""
    };
    public string Command => Platform switch
    {
        SandboxSetupPlatform.Windows => "install --id Docker.DockerDesktop --source winget --exact --interactive --no-upgrade",
        SandboxSetupPlatform.MacOS => "install --cask --require-sha --appdir=/Applications homebrew/cask/docker-desktop",
        _ => ""
    };
}

public sealed record SandboxSetupResult(int ExitCode, bool CliDetected);

/// <summary>Trusted desktop UI/test injection only. Not a model, CLI, or remote API.</summary>
public interface ISandboxRuntimeSetup
{
    SandboxSetupOffer Inspect();
    Task<SandboxSetupResult> InstallAsync(SandboxSetupOffer reviewed, bool approved);
}

/// <summary>Only Docker Desktop on Windows/macOS. Package manager checksums remain enforced.</summary>
public sealed class SandboxRuntimeSetup : ISandboxRuntimeSetup
{
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    public const string TermsUrl = "https://www.docker.com/legal/docker-subscription-service-agreement/";
    public const string WindowsGuide = "https://docs.docker.com/desktop/setup/install/windows-install/";
    public const string MacGuide = "https://docs.docker.com/desktop/setup/install/mac-install/";
    public const string OtherGuide = "https://docs.docker.com/engine/install/";

    public SandboxSetupOffer Inspect()
    {
        var platform = OperatingSystem.IsWindows() ? SandboxSetupPlatform.Windows :
            OperatingSystem.IsMacOS() ? SandboxSetupPlatform.MacOS : SandboxSetupPlatform.Other;
        // File existence only; no package manager or daemon invoked merely by opening the window.
        bool installed = DockerCliFound();
        var locations = platform switch
        {
            SandboxSetupPlatform.Windows => new[] { Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "winget.exe") },
            SandboxSetupPlatform.MacOS => new[] { "/opt/homebrew/bin/brew", "/usr/local/bin/brew" },
            _ => Array.Empty<string>()
        };
        var managerPath = locations.FirstOrDefault(x => Path.IsPathFullyQualified(x) && File.Exists(x));
        return Describe(platform, installed, managerPath);
    }

    public static SandboxSetupOffer Describe(SandboxSetupPlatform platform, bool dockerCliFound, string? managerPath)
    {
        var guide = platform switch
        {
            SandboxSetupPlatform.Windows => WindowsGuide,
            SandboxSetupPlatform.MacOS => MacGuide,
            _ => OtherGuide
        };
        var state = dockerCliFound ? SandboxSetupState.AlreadyInstalled :
            platform == SandboxSetupPlatform.Other ? SandboxSetupState.Unsupported :
            string.IsNullOrEmpty(managerPath) ? SandboxSetupState.ManagerUnavailable : SandboxSetupState.Ready;
        return new(platform, state, managerPath, guide);
    }

    public async Task<SandboxSetupResult> InstallAsync(SandboxSetupOffer reviewed, bool approved)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        if (!approved || reviewed.State != SandboxSetupState.Ready)
            throw new InvalidOperationException("Explicit installation approval is required.");
        if (!await InstallGate.WaitAsync(0).ConfigureAwait(false))
            throw new InvalidOperationException("Another runtime installation is already in progress.");
        try
        {
            // Reconstruct the trusted plan at the point of use: stale or forged plans cannot launch.
            var current = Inspect();
            if (current != reviewed || current.State != SandboxSetupState.Ready || current.ManagerPath is null)
                throw new InvalidOperationException("Runtime or package manager status changed; review again.");

            if (current.Platform == SandboxSetupPlatform.Windows)
                await RequireOfficialWinGetSourceAsync(current.ManagerPath).ConfigureAwait(false);

            // The WinGet source check may have taken time. No install/reinstall if CLI now exists.
            if (Inspect() != current)
                throw new InvalidOperationException("Runtime or package manager status changed; review again.");

            var start = new ProcessStartInfo(current.ManagerPath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(current.ManagerPath)!,
                CreateNoWindow = false
            };
            // No command shell, package/path text from models, overrides, silent/admin
            // switches, hash bypass, reboot flag or supplied credentials.
            string[] args = current.Platform == SandboxSetupPlatform.Windows
                ? ["install", "--id", "Docker.DockerDesktop", "--source", "winget", "--exact", "--interactive", "--no-upgrade"]
                : ["install", "--cask", "--require-sha", "--appdir=/Applications", "homebrew/cask/docker-desktop"];
            foreach (var arg in args) start.ArgumentList.Add(arg);
            if (current.Platform == SandboxSetupPlatform.MacOS)
            {
                // The GUI has no terminal on macOS. If the cask needs a password,
                // let it fail normally and direct the user to the vendor's installer.
                // Do not capture passwords, supply prompts or spawn sudo.
                start.RedirectStandardInput = true;
                // Don't inherit overrides to package identity, taps, checksum,
                // Gatekeeper or upstream mirrors from application launch environment.
                foreach (var key in start.Environment.Keys.Where(x => x.StartsWith("HOMEBREW_", StringComparison.Ordinal)).ToArray())
                    start.Environment.Remove(key);
                start.Environment["HOMEBREW_NO_AUTO_UPDATE"] = "1";
                start.Environment["HOMEBREW_NO_INSTALL_UPGRADE"] = "1";
                start.Environment["HOMEBREW_NO_INSTALL_CLEANUP"] = "1";
            }
            using var process = Process.Start(start) ?? throw new IOException("Package manager did not start.");
            if (start.RedirectStandardInput) process.StandardInput.Close();
            // Do not kill an installer mid-write. Its own interactive UI can cancel.
            // No stdout/stderr collected or persisted by nflux.
            await process.WaitForExitAsync().ConfigureAwait(false);
            return new(process.ExitCode, DockerCliFound());
        }
        finally { InstallGate.Release(); }
    }

    private static bool DockerCliFound() => SandboxWorkflow.DetectRuntimes()
        .Any(x => x.Runtime == SandboxRuntimeKind.Docker && x.Installed);

    private static async Task RequireOfficialWinGetSourceAsync(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var arg in new[] { "source", "export", "--name", "winget" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("WinGet source check could not start.");
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = ReadBoundedAsync(process.StandardOutput, timeout.Token);
        var error = ReadBoundedAsync(process.StandardError, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            if (process.ExitCode != 0 || !IsOfficialWinGetSource(await output.ConfigureAwait(false)))
                throw new InvalidOperationException("The default Microsoft WinGet source could not be verified.");
        }
        catch (OperationCanceledException)
        {
            // Read-only source inspection only, never kill a package installation.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new TimeoutException("WinGet source verification timed out.");
        }
        catch (IOException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[1024];
        var result = new StringBuilder();
        bool overflow = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            if (result.Length + count > 16384) overflow = true;
            if (!overflow) result.Append(buffer, 0, count);
        }
        if (overflow) throw new IOException("Unexpected WinGet source output.");
        return result.ToString();
    }

    public static bool IsOfficialWinGetSource(string json)
    {
        if (json.Length > 16384) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            // Fail closed on duplicate keys and altered source identities.
            if (root.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(x => x.Count() != 1)) return false;
            bool Value(string key, string expected) => root.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() == expected;
            return Value("Name", "winget") && Value("Arg", "https://cdn.winget.microsoft.com/cache") &&
                Value("Identifier", "Microsoft.Winget.Source_8wekyb3d8bbwe") &&
                Value("Type", "Microsoft.PreIndexed.Package") &&
                root.TryGetProperty("TrustLevel", out var levels) && levels.ValueKind == JsonValueKind.Array &&
                levels.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "Trusted") &&
                levels.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "StoreOrigin");
        }
        catch (JsonException) { return false; }
    }
}
