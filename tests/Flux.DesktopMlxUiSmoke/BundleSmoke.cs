using Avalonia.Controls;
using Avalonia.LogicalTree;
using static SmokeUi;

internal static class BundleSmoke
{
    internal static string ReviewText(Window owner) =>
        string.Join("\n", Modal(owner).GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));

    internal static void Run(Window center, CatalogDouble catalog, EngineDouble engine, bool supported)
    {
        Button Action(string name) => Find<Button>(center, name);
        Click(Action("ModelExplore"));
        var format = Find<ComboBox>(center, "ModelFormatFilter");
        Check(format.SelectedIndex == 0, "GGUF should remain the initial format");
        format.SelectedIndex = 1;
        Find<TextBox>(center, "ModelQuery").Text = "fixture";
        Pump();
        Check(catalog.Requests == 0, "implicit MLX request");
        var download = Action("ModelDownload");
        var cancel = Action("ModelCancel");
        var progress = Find<ProgressBar>(center, "ModelProgress");

        void Review(string name, bool approve)
        {
            var before = catalog.Requests;
            Click(Action(name));
            Check(catalog.Requests == before, name + " started before approval");
            if (name == "ModelDownload")
            {
                var text = ReviewText(center);
                Check(text.Contains(CatalogDouble.Repo) && text.Contains(CatalogDouble.Revision) &&
                    text.Contains(catalog.BundlePath) && catalog.Manifest.Files.All(f => text.Contains(f.Path)) &&
                    text.Contains(catalog.Manifest.Files.Last().Sha256!) &&
                    (text.Contains("해시 없음") || text.Contains("No hash")),
                    "MLX download review missing source, revision, destination or files");
            }
            Answer(center, approve);
            if (!approve) Check(catalog.Requests == before, name + " ignored decline");
        }

        Click(Action("ModelSearch"));
        var results = Find<ListBox>(center, "ModelResults");
        Until(() => results.ItemCount == 1);
        results.SelectedIndex = 0;
        Pump();
        Until(() => download.IsEnabled);
        Check(catalog.Searches == 1 && catalog.Details == 1 && catalog.Manifests == 1 &&
            catalog.Downloads == 0 && !center.OwnedWindows.OfType<Window>().Any(x => x.IsVisible),
            "single approved search should load the selected public file manifest, not download it");
        var manifest = Find<TextBlock>(center, "MlxManifest").Text ?? "";
        Check(catalog.Details == 1 && catalog.Manifests == 1 && catalog.Downloads == 0 &&
            catalog.Manifest.Files.All(f => manifest.Contains(f.Path)), "selected bundle inventory");
        // A rejected refresh must not leave the last reviewed plan available for download.
        foreach (var invalid in new[] {
            catalog.Manifest with { Revision = new string('d', 40) },
            catalog.Manifest with { TotalBytes = catalog.Manifest.TotalBytes + 1 }
        })
        {
            catalog.InvalidManifest = invalid;
            Click(Action("ModelDetails"));
            Until(() => !cancel.IsEnabled);
            Check(!download.IsEnabled && catalog.Downloads == 0 &&
                string.IsNullOrWhiteSpace(Find<TextBlock>(center, "MlxManifest").Text),
                "invalid metadata left a stale download plan");
        }
        catalog.InvalidManifest = null;
        Click(Action("ModelDetails"));
        Until(() => download.IsEnabled);
        Review("ModelDownload", false);
        Review("ModelDownload", true);
        Until(() => cancel.IsEnabled && progress.IsVisible && Math.Abs(progress.Value / progress.Maximum - .5) < .001);
        Check(!download.IsEnabled && catalog.Downloads == 1 && !catalog.Completed, "duplicate download allowed");
        Click(cancel);
        Until(() => catalog.Cancelled && !progress.IsVisible && !cancel.IsEnabled);
        Check(!catalog.Completed && catalog.Downloads == 1 && engine.Starts.Count == 0, "cancellation triggered retry or load");
        catalog.Block = false;
        catalog.DownloadFailure = new HttpRequestException("synthetic-signed-url-secret", null, System.Net.HttpStatusCode.TooManyRequests);
        Review("ModelDownload", true);
        Until(() => !cancel.IsEnabled);
        var failureStatus = Find<TextBlock>(center,"ModelStatus").Text ?? "";
        Check(catalog.Downloads == 2 && !catalog.Completed && download.IsEnabled &&
            failureStatus.Contains("429") && !failureStatus.Contains("synthetic-signed-url-secret"),
            "typed HTTP rate limit has safe status, not disk error or raw exception");
        catalog.DownloadFailure = null;
        catalog.PauseAfterCommit = true;
        Review("ModelDownload", true);
        Until(() => catalog.Completed && cancel.IsEnabled);
        Click(cancel); // Late cancellation after the successful atomic directory move.
        catalog.Published.TrySetResult();
        Until(() => !cancel.IsEnabled);
        Check(catalog.Downloads == 3 && !download.IsEnabled && engine.Starts.Count == 0,
            "late cancellation after commit must show download completion, not allow duplicate download");

        Check(Find<TextBlock>(center, "ModelStatus").Text?.Contains("1/4") == true,
            "checksum coverage overstated or missing");
        Click(Action("ModelLibrary"));
        Until(() => Action("LibraryRefresh").IsEnabled);
        var items = Find<ListBox>(center, "LibraryItems");
        var libraryFormat = Find<ComboBox>(center, "LibraryFormat");
        string Row(int index) => items.Items[index]?.ToString() ?? "";
        Check(items.ItemCount == 1 && Row(0).Contains("original.gguf"), "GGUF library changed");
        libraryFormat.SelectedIndex = 1;
        Pump();
        Check(items.ItemCount == 3, "expected complete, partial and invalid MLX bundles");
        void Choose(string part, string ko, string en)
        {
            items.SelectedIndex = Enumerable.Range(0, items.ItemCount).Single(i => Row(i).Contains(part));
            Pump();
            var row = Row(items.SelectedIndex);
            Check(row.Contains("· " + ko + " ·") || row.Contains("· " + en + " ·"), "wrong bundle label for " + part);
        }
        var load = Action("LibraryLoad");
        Choose("mlx-incomplete", "미완료", "Partial");
        Check(!load.IsEnabled, "partial bundle offered for loading");
        Choose("mlx-broken", "유효하지 않음", "Invalid");
        Check(!load.IsEnabled, "invalid bundle offered for loading");
        Choose("fixture-4bit", "구성 완료", "Complete");
        Check(load.IsEnabled == supported, "platform gating for complete MLX bundle");
        var validate = Action("LibraryMlxValidate");
        Click(validate);
        Check(catalog.Validations == 0, "validation without explicit consent");
        Answer(center, false);
        Check(catalog.Validations == 0, "validation decline ignored");
        Click(validate);
        Answer(center, true);
        Until(() => catalog.Validations == 1 && validate.IsEnabled);
        Check(engine.Starts.Count == 0 && catalog.Unexpected == 0, "validation auto-started a worker");
        if (supported)
        {
            Click(load);
            var engineDialog = Modal(center);
            Check(Find<ComboBox>(engineDialog, "EngineKind").SelectedIndex == 2 &&
                Find<TextBox>(engineDialog, "EngineModel").Text == catalog.BundlePath &&
                string.IsNullOrEmpty(Find<TextBox>(engineDialog, "EngineExecutable").Text) &&
                engine.Starts.Count == 0, "library load should prefill only the selected model");
            engineDialog.Close();
            Pump();
        }
        libraryFormat.SelectedIndex = 0;
        Pump();
        Check(items.ItemCount == 1 && Row(0).Contains("original.gguf"), "MLX selection replaced GGUF inventory");
    }
}
