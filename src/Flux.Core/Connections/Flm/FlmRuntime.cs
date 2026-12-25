using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace Flux.Core.Connections.Flm;
internal sealed class FlmFileException(FlmSelectionIssue issue) : IOException
{
    internal FlmSelectionIssue Issue { get; } = issue;
}

internal sealed class FlmRuntime : IFlmRuntime
{
    private const int ManifestLimit = 8 * 1024 * 1024;
    public bool Windows => OperatingSystem.IsWindows();

    public FlmHardwareState ProbeHardware()
    {
        if (!OperatingSystem.IsWindows()) return FlmHardwareState.UnsupportedPlatform;
        // Registry only, no subprocess or driver access. Known AMD XDNA2 PCI ID is a hint,
        // not readiness. Absence does not rule out a different NPU generation.
        try
        {
            using var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
            return pci?.GetSubKeyNames().Any(n => n.StartsWith("VEN_1022&DEV_17F0&", StringComparison.OrdinalIgnoreCase)) == true
                ? FlmHardwareState.Detected : FlmHardwareState.Unknown;
        }
        catch (Exception) { return FlmHardwareState.Unknown; }
    }

    private static string ValidateFile(string path, string name)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.Length > 1024 || path.Any(char.IsControl) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) || path.AsSpan(2).Contains(':'))
            throw new FlmFileException(FlmSelectionIssue.InvalidPath);
        var full = Path.GetFullPath(path);
        if (!Path.GetFileName(full).Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new FlmFileException(FlmSelectionIssue.WrongFileName);
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new FlmFileException(FlmSelectionIssue.NonFixedDrive);
        var f = new FileInfo(full);
        for (FileSystemInfo? item = f; item != null; item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new FlmFileException(FlmSelectionIssue.Link);
        if (f.Length <= 0) throw new InvalidDataException();
        return full;
    }

    private static FileStream OpenExe(string path)
    {
        var f = File.Open(ValidateFile(path, "flm.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (f.Length is < 64 or > 1024L * 1024 * 1024 || f.ReadByte() != 'M' || f.ReadByte() != 'Z')
                throw new InvalidDataException();
            f.Position = 0;
            return f;
        }
        catch { f.Dispose(); throw; }
    }
    private static FileStream? OpenManifest(string exe)
    {
        var path = Path.Combine(Path.GetDirectoryName(exe)!, "model_list.json");
        if (!File.Exists(path)) return null;
        var stream = File.Open(ValidateFile(path, "model_list.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > ManifestLimit) { stream.Dispose(); throw new InvalidDataException(); }
        return stream;
    }
    private static string Digest(Stream s)
    {
        s.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(s));
        s.Position = 0;
        return hash;
    }
    internal sealed class PinnedFiles(FileStream exe, FileStream? manifest) : IDisposable
    {
        // FileShare.Read prevents Windows writes, deletes and replacements while held.
        // A previously absent catalog has no handle, so check for its appearance at each spawn.
        internal bool Current()
        {
            if (manifest != null) return true;
            try { _ = File.GetAttributes(Path.Combine(Path.GetDirectoryName(exe.Name)!, "model_list.json")); }
            catch (FileNotFoundException) { return true; }
            return false;
        }
        public void Dispose()
        {
            try { manifest?.Dispose(); }
            finally { exe.Dispose(); }
        }
    }

    public PinnedFiles Pin(FlmSelection selection)
    {
        var exe = OpenExe(selection.Path);
        FileStream? manifest = null;
        try
        {
            manifest = OpenManifest(exe.Name);
            if (Digest(exe) != selection.ExecutableSha256 ||
                (manifest == null ? null : Digest(manifest)) != selection.ManifestSha256)
                throw new InvalidDataException();
            return new(exe, manifest);
        }
        catch
        {
            manifest?.Dispose();
            exe.Dispose();
            throw;
        }
    }

    public FlmSelection Select(string path)
    {
        using var exe = OpenExe(path);
        var hash = Digest(exe);
        try
        {
            using var manifest = OpenManifest(exe.Name);
            return new(exe.Name, hash, manifest == null ? null : Digest(manifest));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            throw new FlmFileException(FlmSelectionIssue.Manifest);
        }
    }
    public IReadOnlySet<string> VerifiedSources(FlmSelection selection, IEnumerable<string> tags)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var manifest = OpenManifest(selection.Path);
            if (manifest == null || Digest(manifest) != selection.ManifestSha256) return result;
            using var json = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 32 });
            foreach (var tag in tags) if (SafeSource(json.RootElement, tag)) result.Add(tag);
        }
        catch (Exception) { return new HashSet<string>(StringComparer.Ordinal); }
        return result;
    }

    // Restrict approved downloads to simple entries using the upstream Hugging Face organization.
    // The selected local manifest remains part of the user's trust boundary; this does not authenticate its publisher.
    internal static bool SafeSource(Stream manifest, string tag)
    {
        try
        {
            using var json = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 32 });
            return SafeSource(json.RootElement, tag);
        }
        catch (Exception) { return false; }
    }

    private static bool SafeSource(JsonElement root, string tag)
    {
        try
        {
            if (!FlmCatalog.ValidTag(tag) || !FlmCatalog.IsNpuTag(tag)) return false;
            if (root.GetProperty("model_path").GetString() != "models") return false;
            var parts = tag.Split(':');
            var models = root.GetProperty("models");
            var family = models.GetProperty(parts[0]);
            var entry = family.GetProperty(parts[1]);
            if (!Unique(root) || !Unique(models) || !Unique(family) || !Unique(entry)) return false;
            var repo = OfficialUrl(entry.GetProperty("url").GetString(), false);
            var tree = OfficialUrl(entry.GetProperty("file_url").GetString(), true);
            if (repo == null || tree == null || repo != tree) return false;
            var details = entry.GetProperty("details");
            if (!Unique(details) || details.GetProperty("format").GetString() != "NPU2") return false;
            var files = entry.GetProperty("files");
            if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() is < 1 or > 256) return false;
            // The downstream store is on Windows: differently cased names still refer to the same file.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.EnumerateArray())
                if (file.ValueKind != JsonValueKind.String || !SafeName(file.GetString()) || !names.Add(file.GetString()!)) return false;
            if (!SafeName(entry.GetProperty("name").GetString())) return false;
            // Some official aliases specify the sibling model's xclbin folder. Preserve simple names only.
            if (entry.TryGetProperty("xclbin_folder", out var xclbin) &&
                (xclbin.ValueKind != JsonValueKind.String || !SafeName(xclbin.GetString()))) return false;
            // Reject dependent or extended packages until their complete download provenance can be verified.
            if (entry.EnumerateObject().Any(p => p.Name.Contains("depend", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("require", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("base_model", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("extension", StringComparison.OrdinalIgnoreCase) ||
                p.NameEquals("use_hf_token") || p.Name.Contains("source", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("download", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("url", StringComparison.OrdinalIgnoreCase) && p.Name is not ("url" or "file_url" or "ms_url"))) return false;
            return true;
        }
        catch (Exception) { return false; }
    }
    private static bool Unique(JsonElement obj) => obj.ValueKind == JsonValueKind.Object &&
        obj.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == obj.EnumerateObject().Count();

    private static bool SafeName(string? text) => text is { Length: >= 1 and <= 180 } &&
        !text.Contains("..", StringComparison.Ordinal) && !text.EndsWith('.') && char.IsAsciiLetterOrDigit(text[0]) &&
        !System.Text.RegularExpressions.Regex.IsMatch(text, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|\z)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    private static string? OfficialUrl(string? value, bool api)
    {
        if (value is not { Length: <= 2048 } || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Host != "huggingface.co" || uri.Port != 443 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsoluteUri != value || value.Contains("..", StringComparison.Ordinal) ||
            uri.AbsolutePath.Contains('%') || !uri.AbsolutePath.StartsWith(api ? "/api/models/FastFlowLM/" : "/FastFlowLM/", StringComparison.OrdinalIgnoreCase)) return null;
        var pieces = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (api) return pieces.Length == 6 && pieces[4] == "tree" && SafeName(pieces[3]) && SafeName(pieces[5])
            ? pieces[3] + "/" + pieces[5] : null;
        if (pieces.Length == 2 && SafeName(pieces[1])) return pieces[1] + "/main";
        return pieces.Length == 4 && pieces[2] == "resolve" && SafeName(pieces[1]) && SafeName(pieces[3])
            ? pieces[1] + "/" + pieces[3] : null;
    }

    internal static ProcessStartInfo Command(string path, FlmCommand command, string? tag)
    {
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "SystemDrive", "HOME", "USERPROFILE", "APPDATA",
            "LOCALAPPDATA", "PROGRAMDATA", "TEMP", "TMP", "ProgramFiles" })
            if (Environment.GetEnvironmentVariable(name) is { } val) start.Environment[name] = val;
        start.Environment["PATH"] = Path.GetDirectoryName(path)! + Path.PathSeparator + Environment.SystemDirectory;
        start.Environment["FLM_DISABLE_UPDATE_CHECK"] = "1";
        string[] argv = command switch
        {
            FlmCommand.Version => ["version", "--json"],
            FlmCommand.Validate => ["validate", "--json"],
            FlmCommand.List => ["list", "--json"],
            FlmCommand.Pull when FlmCatalog.ValidTag(tag) && FlmCatalog.IsNpuTag(tag!) => ["pull", tag!],
            _ => throw new ArgumentException("Unsupported FLM command.")
        };
        foreach (string arg in argv) start.ArgumentList.Add(arg);
        return start;
    }

    public async Task<FlmExecution> RunAsync(FlmSelection selection, FlmCommand command, string? tag, CancellationToken ct)
    {
        if (!Windows) return new(FlmResult.Unsupported, []);
        FileStream? exe = null, manifest = null;
        try
        {
            exe = OpenExe(selection.Path);
            manifest = OpenManifest(selection.Path);
            if (Digest(exe) != selection.ExecutableSha256 ||
                (manifest == null ? null : Digest(manifest)) != selection.ManifestSha256 ||
                command == FlmCommand.Pull && (manifest == null || !SafeSource(manifest, tag!)))
                return new(FlmResult.InvalidSelection, []);
            ct.ThrowIfCancellationRequested();
            return await RunOwnedAsync(Command(exe.Name, command, tag), command, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(FlmResult.Cancelled, []); }
        catch (Exception) { return new(FlmResult.InvalidSelection, []); }
        finally { manifest?.Dispose(); exe?.Dispose(); }
    }

    private static async Task<FlmExecution> RunOwnedAsync(ProcessStartInfo info, FlmCommand command, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(command == FlmCommand.Pull ? TimeSpan.FromHours(2) : TimeSpan.FromSeconds(25));
        using var process = new Process { StartInfo = info };
        Task<byte[]>? stdout = null, stderr = null;
        bool launched = false, overflow = false;
        FlmExecution result;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (!(launched = process.Start())) return new(FlmResult.Failed, []);
            process.StandardInput.Close();
            int limit = command == FlmCommand.Pull ? 4 * 1024 * 1024 : 512 * 1024;
            async Task<byte[]> Drain(Stream stream, bool keep)
            {
                byte[] buffer = new byte[8192];
                using var data = new MemoryStream();
                int total = 0, n;
                while ((n = await stream.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
                {
                    if ((total += n) > limit) { overflow = true; timeout.Cancel(); throw new InvalidDataException(); }
                    if (keep) data.Write(buffer, 0, n);
                }
                return data.ToArray();
            }
            stdout = Drain(process.StandardOutput.BaseStream, command != FlmCommand.Pull);
            stderr = Drain(process.StandardError.BaseStream, false);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token).ConfigureAwait(false);
            result = new(FlmResult.Success, await stdout.ConfigureAwait(false), process.ExitCode);
        }
        catch (Exception)
        {
            result = new(overflow ? FlmResult.OutputLimit : ct.IsCancellationRequested ? FlmResult.Cancelled :
                timeout.IsCancellationRequested ? FlmResult.TimedOut : FlmResult.Failed, []);
        }
        if (launched)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                else if (result.Result != FlmResult.Success && (stdout?.IsCompletedSuccessfully != true || stderr?.IsCompletedSuccessfully != true))
                {
                    // A parent that exited before its pipes were drained may have left a child behind.
                    // Do not search by process name or assume cleanup succeeded.
                    return new(FlmResult.CleanupFailed, []);
                }
                if (stdout != null && stderr != null)
                    try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch (TimeoutException) { return new(FlmResult.CleanupFailed, []); }
                    catch (Exception) { }
            }
            catch (Exception) { return new(FlmResult.CleanupFailed, []); }
        }
        return result;
    }
}
