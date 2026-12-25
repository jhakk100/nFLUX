using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Flux.Core.Connections;
using Flux.Core.RemoteNodes;

namespace Flux.Node;

internal sealed record NodeOptions(Guid Id, IPAddress Address, int Port, string Alias,
    ManagedEngineConfig Model, string ServerPin, string ClientDer, string ClientPin, bool Discover = false)
{
    public override string ToString() => $"NodeOptions({Id:D})";

    internal static bool NativeMacArm64 => OperatingSystem.IsMacOS() &&
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    internal static NodeOptions Parse(string[] args, bool? macArm64ForTest = null)
    {
        if (args.Length == 0 || args[0] != "start") throw new ArgumentException();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var approvals = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            string key = args[i];
            if (key is "--approve-model" or "--approve-client" or "--approve-listen" or "--approve-discovery")
            {
                if (!approvals.Add(key)) throw new ArgumentException();
                continue;
            }
            if (key is not ("--node-id" or "--bind" or "--port" or "--alias" or "--kind" or
                "--exe" or "--model" or "--server-sha256" or "--client-der" or "--client-sha256") ||
                ++i >= args.Length || args[i].Length is 0 or > 4096 || args[i].Any(char.IsControl) ||
                args[i].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(key, args[i]))
                throw new ArgumentException();
        }

        if (values.Count != 10 || !approvals.Contains("--approve-model") || !approvals.Contains("--approve-client") || !approvals.Contains("--approve-listen") ||
            !Guid.TryParseExact(values["--node-id"], "D", out var id) ||
            values["--bind"].Contains('%') || !IPAddress.TryParse(values["--bind"], out var address) ||
            address.ToString() != values["--bind"] ||
            !int.TryParse(values["--port"], NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535) throw new ArgumentException();

        var alias = values["--alias"];
        var server = values["--server-sha256"].ToUpperInvariant();
        var client = values["--client-sha256"].ToUpperInvariant();
        if (alias.Length > 80 || !char.IsAsciiLetterOrDigit(alias[0]) || alias.Contains("..") ||
            !alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            server == client || client.Length != 64 || !client.All(char.IsAsciiHexDigit))
            throw new ArgumentException();

        // Reuse the production client's exact numeric private address and fingerprint policy.
        // Register alone does not enable a node, create a transport or send any request.
        using var validation = new RemoteNodeRegistry();
        validation.Register(id, alias, new UriBuilder("https", address.ToString(), port).Uri.AbsoluteUri, server);

        var kind = values["--kind"] switch
        {
            "llama-cpp" => ManagedEngineKind.LlamaCpp,
            "flm" => ManagedEngineKind.Flm,
            "mlx-lm" when macArm64ForTest ?? NativeMacArm64 => ManagedEngineKind.MlxLm,
            _ => throw new ArgumentException()
        };
        var model = values["--model"];
        if (kind == ManagedEngineKind.LlamaCpp)
            model = LocalPath(model, ".gguf");
        else if (kind == ManagedEngineKind.MlxLm)
        {
            // The managed adapter performs full native executable, local folder and safetensors
            // validation before any process is created. This CLI accepts only an absolute path.
            model = LocalPath(model);
            if (model.Length > 2048 ||
                !Regex.IsMatch(Path.GetFileName(values["--exe"]), @"\Apython(3(\.[0-9]{1,2})?)?\z", RegexOptions.CultureInvariant))
                throw new ArgumentException();
        }
        else if (model.Length > 128 || !Regex.IsMatch(model, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]*:[a-zA-Z0-9][a-zA-Z0-9._-]*\z") ||
                 model.Contains("oga-hipep", StringComparison.OrdinalIgnoreCase) ||
                 model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) ||
                 model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException();

        return new(id, address, port, alias, new(kind, LocalPath(values["--exe"]), model), server,
            LocalPath(values["--client-der"], ".der", ".cer"), client, approvals.Contains("--approve-discovery"));
    }

    private static string LocalPath(string path, params string[] extensions)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//") ||
            (OperatingSystem.IsWindows() && path.AsSpan(2).Contains(':')) ||
            (extensions.Length != 0 && !extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException();
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\") || full.StartsWith("//") ||
            (OperatingSystem.IsMacOS() && (full.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase) ||
                                          full.StartsWith("/Network/", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException();
        return full;
    }
}
