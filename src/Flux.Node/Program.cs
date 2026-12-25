using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Flux.Core.Connections;
using Flux.Core.RemoteNodes;

[assembly: InternalsVisibleTo("Flux.Node.Tests")]

namespace Flux.Node;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var shutdown = new CancellationTokenSource();
        void Interrupt(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            shutdown.Cancel();
        }

        Console.CancelKeyPress += Interrupt;
        try
        {
            using var term = OperatingSystem.IsWindows() ? null :
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    shutdown.Cancel();
                });
            if (args.Length>0 && args[0]=="share-session")
                return await SessionShareCommand.RunAsync(args,shutdown.Token);
            await using var owner = new ManagedLocalEngine();
            return await RunAsync(args, Console.In, Console.Out, new ManagedEngineCommands(owner),
                new NodePlatform(), shutdown.Token);
        }
        catch (Exception)
        {
            Console.Error.WriteLine("node process or cleanup failed");
            return 5;
        }
        finally { Console.CancelKeyPress -= Interrupt; }
    }

    private const string Help = """
        nflux-node is off by default. No saved grants. Start in the foreground:
        nflux-node start --node-id <GUID-D> --bind <private-IP> --port <1-65535> --alias <public-name>
          --kind <llama-cpp|flm|mlx-lm> --exe <absolute-path>
          --model <absolute-GGUF-path|installed-FLM-tag|absolute-MLX-directory>
        MLX-LM: native Apple Silicon only; explicitly selected trusted Python and local text model.
          --server-sha256 <64hex> --client-der <absolute-public.cer|.der> --client-sha256 <64hex>
          --approve-model --approve-client --approve-listen [--approve-discovery]
        Optional discovery advertises a public node ID, port and fingerprint on the local IPv4 subnet only.
        Discovery is not proof of identity; verify the fingerprint separately.
        Verify both certificate fingerprints independently out of band. Server key: CurrentUser/My.
        An approved client may request the public model alias, aggregate memory and active/queued counts.
        No paths, process list, or session IDs are included in usage replies.
        Never pass passwords or private key files. Commands while running: status, stop. EOF/Ctrl+C stops.

        Session-only handoff (no model or discovery; 10-minute offer, Ctrl+C stops):
        nflux-node share-session --node-id <GUID-D> --bind <private-IP> --port <1-65535>
          --snapshot <absolute-.nflux-session.json> --server-sha256 <64hex>
          --client-der <absolute-public.cer|.der> --client-sha256 <64hex>
          --approve-session --approve-client --approve-listen
        Review the exported chat and verify fingerprints. Only the exact selected session/revision is offered.
        """;

    internal static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output,
        IManagedEngineCommands engine, INodePlatform platform, CancellationToken ct = default, bool? macArm64ForTest = null)
    {
        if (args is [] or ["help"] or ["--help"])
        {
            output.WriteLine(Help);
            return 0;
        }

        NodeOptions options;
        try { options = NodeOptions.Parse(args, macArm64ForTest); }
        catch (Exception)
        {
            output.WriteLine("invalid arguments or missing approval. See nflux-node help");
            return 2;
        }

        var phase = "identity or local interface";
        try
        {
            ct.ThrowIfCancellationRequested();
            using var server = platform.OpenServer(options);
            using var client = NodeIdentity.ReadClient(options, platform);
            NodeIdentity.Validate(options, platform, server, client);
            ct.ThrowIfCancellationRequested();

            phase = "managed model";
            if (engine.Status() != null || !engine.List().Any(x => x.Kind == options.Model.Kind && x.PlatformSupported))
                throw new InvalidOperationException();
            output.WriteLine("starting");
            var owned = await engine.StartAsync(options.Model, approved: true, ct: ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                // MLX uses an owned stdio worker, never a model listener. Fail closed if an
                // adapter ever returns a socket-bearing or wrong-kind engine for this request.
                if (owned.Kind != options.Model.Kind ||
                    (options.Model.Kind == ManagedEngineKind.MlxLm && owned.Port != 0))
                    throw new InvalidOperationException();
                await using var host = new RemoteInferenceHost(options.Id, engine);
                host.Enable(options.Alias, owned.RoomModel, options.Model, userApproved: true);
                host.ApproveDevice(client, userApproved: true);
                ct.ThrowIfCancellationRequested();
                phase = "listener";
                var stop = await platform.ListenAsync(host, options, server, ct);
                try
                {
                    phase = "session";
                    var endpoint = new UriBuilder("https", options.Address.ToString(), options.Port).Uri.AbsoluteUri;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (engine.Status() != owned || server.NotAfter <= DateTime.Now || client.NotAfter <= DateTime.Now)
                            throw new InvalidOperationException();
                        output.WriteLine($"sharing {options.Id:D} {endpoint} {options.Alias}");
                        var command = await ReadCommandAsync(input, ct);
                        if (command is null or "stop") break;
                        if (command != "status") throw new InvalidDataException();
                    }
                }
                finally
                {
                    // Never let a closed output pipe or a canceled CLI token bypass the drain.
                    try { output.WriteLine("draining"); }
                    finally
                    {
                        try { await stop(); }
                        catch (Exception ex)
                        {
                            phase = "listener cleanup";
                            throw new InvalidOperationException(phase, ex);
                        }
                    }
                }
            }
            finally
            {
                // Host.DisposeAsync also revokes grants and drains after a failed bind.
                if (engine.Status() == owned)
                {
                    try { await engine.StopAsync(owned.RoomModel); }
                    catch (Exception ex)
                    {
                        phase = "model cleanup";
                        throw new InvalidOperationException(phase, ex);
                    }
                }
            }

            output.WriteLine("stopped");
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            output.WriteLine("canceled");
            return 130;
        }
        catch (Exception)
        {
            output.WriteLine($"{phase} failed. Verify shutdown before restarting");
            return phase == "identity or local interface" ? 3 : 4;
        }
    }

    // Console.In.Read can block synchronously. Only this background read may outlive Ctrl+C.
    private static Task<string?> ReadCommandAsync(TextReader input, CancellationToken ct) =>
        Task.Run<string?>(() =>
        {
            var line = new StringBuilder();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int c = input.Read();
                if (c == -1 && line.Length == 0) return null;
                if (c == '\n' || c == -1) return line.ToString().TrimEnd('\r');
                if (line.Length >= 16) throw new InvalidDataException();
                line.Append((char)c);
            }
        }, ct).WaitAsync(ct);
}
