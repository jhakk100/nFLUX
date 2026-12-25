using System.Diagnostics;
using static SmokeUi;

internal sealed class LogGuard : IDisposable
{
    private readonly TextWriter _stdout = Console.Out, _stderr = Console.Error;
    private readonly StringWriter _capture = new();
    private readonly TextWriterTraceListener _trace;

    internal LogGuard()
    {
        var writer = TextWriter.Synchronized(_capture);
        _trace = new TextWriterTraceListener(writer);
        Trace.Listeners.Add(_trace);
        Console.SetOut(writer);
        Console.SetError(writer);
    }

    internal void Verify(string data)
    {
        _trace.Flush();
        VerifyText(_capture.ToString());
        foreach (var file in Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories))
            VerifyText(File.ReadAllText(file));
    }

    internal static void VerifyText(string text)
    {
        foreach (var secret in new[] { FakeDevices.Client, RegistrationBoundary.Pin, FakeDevices.SecondPin,
            FakeDevices.Marker, "BEGIN CERTIFICATE", "BEGIN PRIVATE KEY" })
            Check(!text.Contains(secret, StringComparison.OrdinalIgnoreCase), "sensitive marker exposed");
    }

    public void Dispose()
    {
        Console.SetOut(_stdout);
        Console.SetError(_stderr);
        Trace.Listeners.Remove(_trace);
        _trace.Dispose();
    }
}
