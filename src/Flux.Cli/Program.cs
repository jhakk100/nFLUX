using System.Text;

namespace Flux.Cli;

public static class CliEntryPoint
{
    public static async Task<int> Main(string[] args)
    {
        // Protocol text is UTF-8 on both redirected streams and the console.
        // Do not depend on the Windows OEM/ANSI codepage (notably Korean hosts).
        // Avoid replacing an existing reader/writer when it is already UTF-8.
        if (Console.InputEncoding.CodePage != Encoding.UTF8.CodePage)
            Console.InputEncoding = new UTF8Encoding(false);
        if (Console.OutputEncoding.CodePage != Encoding.UTF8.CodePage)
            Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try { return await CliApplication.RunAsync(args, Console.In, Console.Out, Console.Error, stop.Token); }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
