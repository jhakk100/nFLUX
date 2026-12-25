using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Flux.Core.Connections;

internal interface IEngineProcess : IDisposable
{
    bool HasExited { get; }
    bool OwnsListener(int port);
    Task<byte[]> ReadCatalogAsync(CancellationToken ct);
    Task<int> WaitAsync(CancellationToken ct);
    void Kill();
}

internal interface IEngineRuntime
{
    bool Windows { get; }
    bool Mac { get; }
    bool MacArm64 => false;
    IMlxEngineProcess StartMlx(ProcessStartInfo start) => throw new PlatformNotSupportedException();
    int ChoosePort();
    IEngineProcess Start(ProcessStartInfo start, bool captureCatalog);
    HttpMessageHandler Transport();
}

internal sealed class EngineRuntime : IEngineRuntime
{
    public bool Windows => OperatingSystem.IsWindows();
    public bool Mac => OperatingSystem.IsMacOS();
    public bool MacArm64 => Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    public IMlxEngineProcess StartMlx(ProcessStartInfo start) => MacArm64 ? new MlxPipeProcess(start) : throw new PlatformNotSupportedException();
    public int ChoosePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public HttpMessageHandler Transport() => new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(2), MaxConnectionsPerServer = 1
    };

    public IEngineProcess Start(ProcessStartInfo start, bool captureCatalog) => new OwnedProcess(start, captureCatalog);

    private sealed class OwnedProcess : IEngineProcess
    {
        private readonly Process _process;
        internal OwnedProcess(ProcessStartInfo start, bool captureCatalog)
        {
            _process = Process.Start(start) ?? throw new InvalidOperationException();
            _ = Drain(_process, true);
            if (!captureCatalog) _ = Drain(_process, false);
            try { _process.StandardInput.Close(); } catch (IOException) { }
        }

        private static async Task Drain(Process process, bool error)
        {
            try
            {
                var pipe = error ? process.StandardError : process.StandardOutput;
                await pipe.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }

        public bool HasExited => _process.HasExited;
        public void Kill()
        {
            // Never discover or terminate another process by name, socket, PID or model tag.
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: false); }
            catch (InvalidOperationException) when (_process.HasExited) { }
        }

        public async Task<int> WaitAsync(CancellationToken ct)
        {
            await _process.WaitForExitAsync(ct).ConfigureAwait(false);
            return _process.ExitCode;
        }

        public async Task<byte[]> ReadCatalogAsync(CancellationToken ct)
        {
            var pipe = _process.StandardOutput.BaseStream;
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await pipe.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                if (output.Length + count > NetworkGuard.MaxApiBytes) throw new InvalidDataException();
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }

        public void Dispose() => _process.Dispose();

        // On Windows require the child PID, not just an open port. macOS llama-server
        // additionally proves its identity through a fresh unguessable model alias.
        public bool OwnsListener(int port)
        {
            if (HasExited) return false;
            if (!OperatingSystem.IsWindows()) return true;
            const int ipv4 = 2, listeners = 3, rowSize = 24;
            int bytes = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref bytes, false, ipv4, listeners, 0);
            if (bytes < 4 || bytes > 4 * 1024 * 1024) return false;
            var table = Marshal.AllocHGlobal(bytes);
            try
            {
                if (GetExtendedTcpTable(table, ref bytes, false, ipv4, listeners, 0) != 0) return false;
                int count = Marshal.ReadInt32(table);
                if (count < 0 || count > (bytes - 4) / rowSize) return false;
                for (int i = 0; i < count; i++)
                {
                    int row = 4 + i * rowSize;
                    int boundPort = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(table, row + 8));
                    if (boundPort == port && Marshal.ReadInt32(table, row + 4) == 0x0100007f &&
                        Marshal.ReadInt32(table, row + 20) == _process.Id) return !HasExited;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(table); }
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int kind, int reserved);
    }
}
