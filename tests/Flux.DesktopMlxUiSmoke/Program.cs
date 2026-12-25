using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Flux.Core.Connections;
using Flux.Core.Models;
using Flux.Desktop;
using static SmokeUi;

var scenario = args.Single();
var home = Environment.GetEnvironmentVariable("HOME") ?? "";
var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
Check(OperatingSystem.IsLinux() && scenario is "apple-silicon" or "unavailable" &&
    Path.IsPathFullyQualified(home) && Path.GetFileName(home) == scenario &&
    Path.GetFileName(Path.GetDirectoryName(home))?.StartsWith("nflux-mlx-ui.", StringComparison.Ordinal) == true &&
    data == Path.Combine(home, "data") && !Directory.Exists(Path.Combine(data, "FLUX2")), "Use bash run.sh");

AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
    .SetupWithoutStarting();
var supported = scenario == "apple-silicon";
var catalog = new CatalogDouble(Path.Combine(home, "Documents", "nflux", "models"));
var commands = new EngineDouble(supported);
Func<HardwareCapacity> capacity = () => new HardwareCapacity(32L << 30, 16L << 30, supported, MemoryPressure.Normal);
var ctor = typeof(MainWindow).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
    new[] { typeof(IModelCatalog), typeof(Func<HardwareCapacity>), typeof(IManagedEngineCommands) }, null)
    ?? throw new MissingMethodException("Missing MLX test injection");
var main = (MainWindow)ctor.Invoke(new object[] { catalog, capacity, commands });
try
{
    main.Show();
    Pump();
    Click(Find<Button>(main, "ModelButton"));
    var center = Modal(main);
    BundleSmoke.Run(center, catalog, commands, supported);
    EngineSmoke.Run(center, catalog, commands, supported, home);
    center.Close();
    Pump();
}
finally { main.Close(); Pump(); }
Check(catalog.Unexpected == 0 && commands.Runs == 0 && commands.Starts.Count == (supported ? 2 : 0),
    "unexpected download, inference or automatic startup");
using var blocked = new NoFallback();
blocked.Verify(home, commands.Instance.RoomModel);
Console.WriteLine($"PASS MLX headless {scenario}");
