using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Flux.Core.Connections;
using Flux.Core.Models;
using Flux.Desktop;
using static SmokeUi;
using static ModelLibrarySmoke;

internal static class FitSmoke
{
    internal static void Run(string home, bool expectLarge)
    {
        var root = Directory.CreateDirectory(Path.Combine(home, "Documents", "nflux", "models")).FullName;
        var fixture = new FitCatalog(root);
        var ctor = typeof(MainWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(IModelCatalog), typeof(Func<HardwareCapacity>) }, null)
            ?? throw new MissingMethodException("Missing memory injection");
        long initial = (expectLarge ? 48 : 8) * FitCatalog.GiB;
        long available = initial;
        // The public capacity contract describes named fields, independent of constructor order.
        Func<HardwareCapacity> read = () =>
        {
            var sample = JsonSerializer.SerializeToUtf8Bytes(new
            {
                TotalBytes = 64 * FitCatalog.GiB, AvailableBytes = available,
                UnifiedMemory = false, Pressure = MemoryPressure.Normal, AvailableIsEstimate = false
            });
            var capacity = JsonSerializer.Deserialize<HardwareCapacity>(sample)!;
            Check(capacity.AvailableBytes == available && capacity.TotalBytes == 64 * FitCatalog.GiB,
                "capacity fixture did not bind");
            return capacity;
        };
        var main = (MainWindow)ctor.Invoke(new object[] { fixture, read });
        try
        {
            main.Show();
            Pump();
            Click(Find<Button>(main, "SettingsButton"));
            var window = Modal(main);
            var fit = Find<CheckBox>(window, "ModelFitOnly");
            Check(fit.IsChecked == true, "memory filter not enabled by default");
            Find<TextBox>(window, "ModelQuery").Text = "fit";
            Pump();
            Check(fixture.Searches == 0 && fixture.Details == 0, "editing input must not start network search");
            Click(Find<Button>(window, "ModelSearch"));
            var results = Find<ListBox>(window, "ModelResults");
            Until(() => results.ItemCount == (expectLarge ? 2 : 1));
            Check(fixture.Sort == ModelSort.Downloads && fixture.Searches == 1, "default popularity sort");
            results.SelectedIndex = expectLarge ? 1 : 0;
            Check(ItemLabel(results.SelectedItem).Contains(FitCatalog.Repo), "whole repository filtering");
            Pump();
            var files = Find<ComboBox>(window, "ModelFiles");
            Until(() => files.ItemCount > 0);
            int Index(string text) => Array.FindIndex(files.Items.Cast<object>().Select(ItemLabel).ToArray(),
                value => value.Contains(text, StringComparison.OrdinalIgnoreCase));
            Check(Index("Q4_K_M") >= 0 && (Index("Q8_0") >= 0) == expectLarge, "wrong per-quantization fit");
            var unknown = Index("F16");
            Check(unknown >= 0, "size unknown hidden as oversize");
            files.SelectedIndex = unknown;
            Pump();
            var info = Find<TextBlock>(window, "ModelFit").Text ?? "";
            Check(!Find<Button>(window, "ModelDownload").IsEnabled && (info.Contains("미확인") || info.Contains("unknown")),
                "unknown size must be identified and disabled");
            var memory = Find<TextBlock>(window, "ModelMemory");
            var oldReading = memory.Text;
            available = (expectLarge ? 8 : 48) * FitCatalog.GiB;
            Click(Find<Button>(window, "ModelRefreshMemory"));
            Check(memory.Text != oldReading && results.ItemCount == (expectLarge ? 1 : 2) &&
                (Index("Q8_0") >= 0) != expectLarge, "refresh should re-evaluate cached metadata");
            fit.IsChecked = false;
            Pump();
            Check(Index("Q8_0") >= 0 && Index("Q4_K_M") >= 0 && Index("F16") >= 0, "show all quantizations");
            Check(results.ItemCount == 2 && ItemLabel(results.Items[0]).Contains(FitCatalog.BigRepo), "restore hidden repository in popularity order");
            Check(fixture.Details == 2 && fixture.Searches == 1 && fixture.Unexpected == 0, "unexpected action on filter change");
            window.Close();
            Pump();
        }
        finally { main.Close(); Pump(); }
        Console.WriteLine($"PASS UI fit filtering at {initial / FitCatalog.GiB} GiB available");
    }

    internal static void RunBroad(string home)
    {
        var fixture = new FitCatalog(Path.Combine(home,"Documents","nflux","models"), diverse:true);
        var ctor = typeof(MainWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(IModelCatalog), typeof(Func<HardwareCapacity>) }, null)
            ?? throw new MissingMethodException("Missing memory injection");
        Func<HardwareCapacity> capacity = () => new HardwareCapacity(32*FitCatalog.GiB,16*FitCatalog.GiB,false,MemoryPressure.Normal);
        var main = (MainWindow)ctor.Invoke(new object[] { fixture, capacity });
        try
        {
            main.Show(); Pump();
            Click(Find<Button>(main,"SettingsButton"));
            var window = Modal(main);
            var results = Find<ListBox>(window,"ModelResults");
            var more = Find<Button>(window,"ModelSearchMore");
            Check(fixture.Searches == 0 && !more.IsVisible, "initial view must not fetch without explicit search");
            Click(Find<Button>(window,"ModelSearch"));
            Until(() => results.ItemCount == 30 && more.IsEnabled);
            Check(fixture.Searches == 1 && fixture.Limit == 30 && fixture.Details == 12 &&
                results.Items.Cast<object>().Any(x => ItemLabel(x).Contains("Llama")) &&
                results.Items.Cast<object>().Any(x => ItemLabel(x).Contains("Phi")) &&
                results.Items.Cast<object>().Any(x => ItemLabel(x).Contains("미확인") || ItemLabel(x).Contains("unchecked")),
                "default fit view truncated to 12 or treated unknown models as verified");
            Click(more);
            Until(() => results.ItemCount == 35 && !more.IsVisible);
            Check(fixture.Searches == 2 && fixture.Limit == 60 && fixture.Details == 24,
                "explicit More request must expand bounded result count and reuse inspected metadata");
            window.Close(); Pump();
        }
        finally { main.Close(); Pump(); }
        Console.WriteLine("PASS broad recommendations · 30 then 35 results, fit metadata bounded and cached");
    }
}
