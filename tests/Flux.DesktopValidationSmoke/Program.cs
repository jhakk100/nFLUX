using Avalonia;
using Avalonia.Headless;
using Flux.Desktop;
using static SmokeUi;

var home = Environment.GetEnvironmentVariable("HOME") ?? "";
var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
Check(OperatingSystem.IsLinux() && args is ["ko" or "en"] && Path.IsPathFullyQualified(home) &&
    Path.GetFileName(home).StartsWith("nflux-validation.", StringComparison.Ordinal) &&
    data == Path.Combine(home, "data") && !Directory.Exists(Path.Combine(data, "FLUX2")), "Use bash run.sh");
AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
    .SetupWithoutStarting();
var main = new MainWindow();
try
{
    main.Show();
    Pump();
    ValidationSmoke.Run(main, Click, w => w, Pump, args[0] == "en");
}
finally { main.Close(); Pump(); }
