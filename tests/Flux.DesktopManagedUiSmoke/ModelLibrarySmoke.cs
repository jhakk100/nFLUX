using System.Reflection;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Flux.Core.Models;
using Flux.Desktop;
using static SmokeUi;

internal static class ModelLibrarySmoke
{
    internal static string ItemLabel(object? item) => item switch
    {
        TextBlock text => text.Text ?? "",
        ContentControl control => ItemLabel(control.Content),
        Control control => string.Join(" ", control.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text)),
        _ => item?.ToString() ?? ""
    };

    internal static void Run(string home)
    {
        var root = Path.Combine(home, "Documents", "nflux", "models");
        Directory.CreateDirectory(root);
        using var fixture = new CatalogFixture(root);
        var ctor = typeof(MainWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(IModelCatalog) }, null) ?? throw new MissingMethodException("Missing catalog injection");
        var main = (MainWindow)ctor.Invoke(new object[] { fixture.Catalog });
        try
        {
            main.Show();
            Pump();
            var draft = Find<TextBox>(main, "PromptBox");
            draft.Text = "local draft · 보존";
            Click(Find<Button>(main, "SettingsButton"));
            var window = Modal(main);
            Button Action(string name) => Find<Button>(window, name);
            var query = Find<TextBox>(window, "ModelQuery");
            var results = Find<ListBox>(window, "ModelResults");
            var files = Find<ComboBox>(window, "ModelFiles");
            var download = Action("ModelDownload");
            var cancel = Action("ModelCancel");
            var status = Find<TextBlock>(window, "ModelStatus");
            Check(fixture.Requests == 0 && !download.IsEnabled, "unexpected network or download at open");
            var fitOnly = Find<CheckBox>(window, "ModelFitOnly");
            Check(fitOnly.IsChecked == true, "fit filter is not the default");
            fitOnly.IsChecked = false;
            query.Text = CatalogFixture.Query;
            Pump();

            void Decline(Button button)
            {
                var count = fixture.Requests;
                Click(button);
                Check(fixture.Requests == count, $"request before approval for {button.Name}");
                Answer(window, false);
                Check(fixture.Requests == count, $"request after declining {button.Name}");
            }

            Check(Find<TextBlock>(window, "ModelSearchDisclosure").Text?.Contains("Hugging Face") == true &&
                fixture.Requests == 0, "missing pre-click disclosure or implicit network request");
            query.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Enter });
            Pump();
            Until(() => results.ItemCount == 4);
            var expected = new[] { CatalogFixture.Repo, CatalogFixture.LessPopular, CatalogFixture.Zero, CatalogFixture.Unknown };
            for (var i = 0; i < expected.Length; i++)
                Check(ItemLabel(results.Items[i]).Contains(expected[i]), $"download ordering at row {i}");
            Until(() => files.ItemCount == 1 && download.IsEnabled);
            Check(fixture.Searches == 1 && fixture.Details == 1 && fixture.Transfers == 0 &&
                !window.OwnedWindows.OfType<Window>().Any(x => x.IsVisible),
                "one Enter should search and retrieve first selected file with no modal or transfer");
            Click(Action("ModelDetails"));
            Until(() => files.ItemCount == 1 && download.IsEnabled);
            Check(fixture.Details == 2 && fixture.Transfers == 0 &&
                !window.OwnedWindows.OfType<Window>().Any(x => x.IsVisible),
                "one click refreshes metadata only");
            results.SelectedIndex = 1;
            Until(() => fixture.Details == 3 && !cancel.IsEnabled);
            Check(files.ItemCount == 0 && !download.IsEnabled && fixture.Transfers == 0,
                "explicit secondary result selection fetches metadata without transferring");
            results.SelectedIndex = 0;
            Until(() => download.IsEnabled);
            Check(fixture.Details == 3, "previously verified selection was fetched again");
            // A new canceled search must not leave any old download plan available.
            fixture.BlockSearch = true;
            Click(Action("ModelSearch"));
            Until(() => fixture.Searches == 2 && cancel.IsEnabled);
            Check(results.ItemCount == 0 && !download.IsEnabled, "new pending search retained stale download plan");
            Click(cancel);
            Until(() => !cancel.IsEnabled);
            Check(results.ItemCount == 0 && !download.IsEnabled, "canceled search republished stale data");
            fixture.BlockSearch = false;
            Click(Action("ModelSearch"));
            Until(() => download.IsEnabled);
            Check(fixture.Searches == 3 && fixture.Details == 4 && fixture.Transfers == 0,
                "retry requires exactly one new explicit search");
            Decline(download);
            Check(!File.Exists(fixture.Destination), "declined file created");

            void ApproveDownload()
            {
                Click(download);
                var review = string.Join("\n", Modal(window).GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
                Check(review.Contains(CatalogFixture.FileName) && review.Contains(root) &&
                    review.Contains(CatalogFixture.Repo) && review.Contains("Commit · "), "missing download source, commit or destination");
                Answer(window, true);
            }

            var sentinel = "existing data must survive"u8.ToArray();
            File.WriteAllBytes(fixture.Destination, sentinel);
            var priorTransfers = fixture.Transfers;
            var previousStatus = status.Text;
            ApproveDownload();
            Until(() => !cancel.IsEnabled && status.Text != previousStatus);
            Check(File.ReadAllBytes(fixture.Destination).SequenceEqual(sentinel) &&
                fixture.Transfers == priorTransfers && fixture.Unexpected == 0, "duplicate overwrite or unexpected request");
            File.Move(fixture.Destination, Path.Combine(home, "preserved-sentinel"));
            fixture.FreeBytes = 0;
            ApproveDownload();
            Until(() => !cancel.IsEnabled);
            Check(!File.Exists(fixture.Destination) && fixture.Transfers == 0 && !string.IsNullOrWhiteSpace(status.Text),
                "insufficient disk space should stop transfer");
            fixture.FreeBytes = 8L << 30;
            fixture.Block = true;
            ApproveDownload();
            Until(() => fixture.Transfers == 1 && cancel.IsEnabled &&
                Directory.EnumerateFiles(root, "*.part").Any(path => new FileInfo(path).Length > 0));
            var progress = Find<ProgressBar>(window, "ModelProgress");
            Check(progress.IsVisible && !download.IsEnabled, "transfer progress or duplicate controls");
            Click(cancel);
            Until(() => fixture.Canceled && download.IsEnabled);
            var partialPath = Directory.EnumerateFiles(root).Single();
            Check(partialPath.EndsWith(".part", StringComparison.Ordinal) && !File.Exists(fixture.Destination) &&
                !progress.IsVisible && !string.IsNullOrWhiteSpace(status.Text), "cancel published a model or lost status");
            var partialBytes = File.ReadAllBytes(partialPath);
            Check(partialBytes.SequenceEqual(CatalogFixture.Payload.Take(8)), "partial contents");
            var offlineFile = Path.Combine(root,"offline-Q4_K_M.gguf");
            File.WriteAllBytes(offlineFile,CatalogFixture.Payload);
            var beforeLibrary = fixture.Requests;
            Click(Action("ModelLibrary"));
            Until(() => Action("LibraryRefresh").IsEnabled);
            var firstLibrary = Find<ListBox>(window, "LibraryItems");
            Check(firstLibrary.ItemCount == 1 && ItemLabel(firstLibrary.Items[0]).Contains("offline-Q4_K_M.gguf") &&
                fixture.Requests == beforeLibrary, "local library must automatically scan existing files but not partials or network");
            File.Delete(offlineFile);
            Click(Action("ModelExplore"));
            fixture.Block = false;
            ApproveDownload();
            Until(() => File.Exists(fixture.Destination) && !cancel.IsEnabled);
            Check(File.ReadAllBytes(fixture.Destination).SequenceEqual(CatalogFixture.Payload) &&
                File.ReadAllBytes(partialPath).SequenceEqual(partialBytes), "retry changed partial or final bytes");
            Click(Action("ModelLibrary"));
            var library = Find<ListBox>(window, "LibraryItems");
            Until(() => library.ItemCount == 1);
            Check(library.IsEffectivelyVisible && Find<TextBlock>(window, "LibraryPath").Text == root,
                "library not visible or incorrect destination");
            Click(Action("LibraryRefresh"));
            Until(() => Action("LibraryRefresh").IsEnabled && library.ItemCount == 1);
            var filter = Find<TextBox>(window, "LibraryFilter");
            filter.Text = "no-such-model";
            Until(() => library.ItemCount == 0);
            filter.Text = "fixture";
            Until(() => library.ItemCount == 1);
            Check(ItemLabel(library.Items[0]).Contains(CatalogFixture.FileName), "download missing from library");
            Click(Action("ModelExplore"));
            Check(!download.IsEnabled, "duplicate action enabled after success");
            Find<ComboBox>(window, "ModelFormatFilter").SelectedIndex = 1;
            Pump();
            var support = Find<TextBlock>(window, "ModelSupport").Text ?? "";
            Check(!download.IsEnabled && support.Contains("MLX") &&
                (support.Contains("지원하지") || support.Contains("unsupported")), "MLX availability");
            Click(Action("ModelRuntimes"));
            var mlx = Find<TextBlock>(window, "RuntimeStatusMlx");
            Check(mlx.IsEffectivelyVisible && (mlx.Text?.Contains("지원하지") == true ||
                mlx.Text?.Contains("unsupported") == true) && !Action("RuntimeLoadMlx").IsEnabled,
                "MLX runtime must be marked unavailable and disabled");
            var flm = Find<TextBlock>(window, "RuntimeStatusFlm");
            Check((flm.Text?.Contains("미지원") == true || flm.Text?.Contains("Unsupported") == true) &&
                !Action("RuntimeLoadFlm").IsEnabled, "Windows NPU runtime unavailable on Linux");
            window.Close();
            Pump();
            Check(fixture.Unexpected == 0 && fixture.Transfers == 2, "unexpected catalog traffic");
            var alternative = Directory.CreateDirectory(Path.Combine(home, "Documents", "alternative")).FullName;
            try
            {
                fixture.Catalog.SetModelsDirectory(alternative);
                throw new Exception("directory changed without approval");
            }
            catch (UnauthorizedAccessException) { }
            Check(fixture.Catalog.ModelsDirectory == root, "unapproved destination persisted");
            fixture.Catalog.SetModelsDirectory(alternative, userApproved: true);
            Check(fixture.Catalog.ModelsDirectory == alternative && !Directory.EnumerateFiles(alternative).Any() &&
                File.ReadAllBytes(Path.Combine(root, CatalogFixture.FileName)).SequenceEqual(CatalogFixture.Payload),
                "path change moved or modified the model");
            Check(draft.Text == "local draft · 보존", "draft changed");
        }
        finally { main.Close(); Pump(); }
        Console.WriteLine("PASS catalog consent, cancellation, library refresh and duplicate protection");
    }
}
