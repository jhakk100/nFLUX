using Avalonia.Controls;
using Flux.Core.Connections;
using Flux.Core.Models;
using static SmokeUi;
using static BundleSmoke;

internal static class EngineSmoke
{
    private static bool PrivateTransport(string value) =>
        value.Contains("Private stdio", StringComparison.OrdinalIgnoreCase) || value.Contains("비공개 표준 입출력");

    private static void PrivateStatus(Window owner, string name)
    {
        var value = Find<TextBlock>(owner, name).Text ?? "";
        Check(PrivateTransport(value) &&
            !value.Contains(":0") && !value.Contains("127.0.0.1") && !value.Contains("://") &&
            !value.Contains("localhost"), name + " exposed a TCP endpoint");
    }

    internal static void Run(Window center, CatalogDouble catalog, EngineDouble engine, bool supported, string home)
    {
        Click(Find<Button>(center, "ModelRuntimes"));
        var load = Find<Button>(center, "RuntimeLoadMlx");
        var python = Find<TextBox>(center, "RuntimePathMlx");
        Check(!MlxRuntimeInstaller.PlatformSupported ? !Find<Button>(center,"RuntimePrepareMlx").IsEnabled : true,"private installer must be platform gated");
        Check(string.IsNullOrWhiteSpace(python.Text) && !load.IsEnabled, "Python auto-selection or implicit launch");
        if (!supported)
        {
            Check(!python.IsEnabled && !Find<Button>(center, "RuntimeCheckMlx").IsEnabled &&
                Find<TextBlock>(center, "RuntimeStatusMlx").Text?.Contains("Apple Silicon") == true,
                "unsupported runtime must be explained and disabled");
            Click(Find<Button>(center, "ModelDefaults"));
            Click(Find<Button>(center, "DefaultsEngine"));
            var unsupported = Modal(center);
            Find<ComboBox>(unsupported, "EngineKind").SelectedIndex = 2;
            Pump();
            Check(!Find<Button>(unsupported, "EngineStart").IsEnabled && engine.Starts.Count == 0,
                "alternate entry point bypassed platform check");
            unsupported.Close();
            Pump();
            return;
        }

        var path = Path.Combine(home, "python3.13");
        // Only an inert native header. No executable bit, installed Python, model data or launch.
        File.WriteAllBytes(path, new byte[] { 0xcf, 0xfa, 0xed, 0xfe, 0x0c, 0, 0, 1, 0, 0, 0, 0 });
        var link = Path.Combine(home, "python3");
        File.CreateSymbolicLink(link, path);
        python.Text = link;
        Pump();
        Click(Find<Button>(center, "RuntimeCheckMlx"));
        Check(!load.IsEnabled, "symlink accepted as Python");
        python.Text = path;
        Pump();
        Click(Find<Button>(center, "RuntimeCheckMlx"));
        Check(load.IsEnabled && engine.Starts.Count == 0, "runtime check must not start Python");
        Click(load);
        var dialog = Modal(center);
        Check(Find<ComboBox>(dialog, "EngineKind").SelectedIndex == 2 &&
            Find<TextBox>(dialog, "EngineExecutable").Text == path, "runtime choice was lost");
        var model = Find<TextBox>(dialog, "EngineModel");
        var start = Find<Button>(dialog, "EngineStart");
        var stop = Find<Button>(dialog, "EngineStop");
        model.Text = CatalogDouble.Repo;
        Pump();
        if (start.IsEnabled) Click(start);
        Check(engine.Starts.Count == 0 && !dialog.OwnedWindows.Any(w => w.IsVisible), "remote repository accepted as a local folder");
        model.Text = catalog.BundlePath;
        Pump();

        void Validate(bool approve)
        {
            int before = catalog.Validations;
            int launches = engine.Starts.Count;
            Click(start);
            Check(ReviewText(dialog).Contains(catalog.BundlePath) && catalog.Validations == before, "validation target or approval");
            Answer(dialog, approve);
            Until(() => catalog.Validations == before + (approve ? 1 : 0));
            Check(engine.Starts.Count == launches, "validation started an engine");
        }
        void Launch(bool approve)
        {
            Validate(true);
            var review = ReviewText(dialog);
            Check(PrivateTransport(review) && review.Contains(path) && review.Contains(catalog.BundlePath) &&
                !review.Contains(":0"), "launch consent must name the exact Python and local directory");
            Answer(dialog, approve);
        }

        Validate(false);
        foreach (var state in new[] { MlxBundleState.Partial, MlxBundleState.Invalid })
        {
            catalog.ValidationState = state;
            Validate(true);
            Check(start.IsEnabled && !dialog.OwnedWindows.Any(w => w.IsVisible) && engine.Starts.Count == 0,
                "unsafe bundle reached launch confirmation");
        }
        catalog.ValidationState = MlxBundleState.Complete;
        Launch(false);
        Check(engine.Starts.Count == 0 && start.IsEnabled, "declined launch started a worker");
        engine.FailStart = true;
        Launch(true);
        Until(() => start.IsEnabled);
        var error = Find<TextBlock>(dialog, "EngineError").Text ?? "";
        Check(engine.Starts.Count == 1 && engine.Status() == null && !stop.IsEnabled &&
            error.Length > 0 && !error.Contains("internal-fixture-error"), "failed start retried or leaked details");
        var diagnostic = Find<TextBlock>(dialog,"EngineMlxDiagnostic");
        Check(diagnostic.IsVisible && diagnostic.Text?.Contains("71") == true &&
            (diagnostic.Text.Contains("준비") || diagnostic.Text.Contains("Readiness")) &&
            !diagnostic.Text.Contains("internal-fixture-error") && !diagnostic.Text.Contains(catalog.BundlePath),
            "bounded ready exit diagnostic shown, private details excluded");
        using (var blocked = new NoFallback()) blocked.Verify(home, engine.Instance.RoomModel);

        engine.FailStart = false;
        Launch(true);
        Until(() => stop.IsEnabled);
        Check(engine.Starts.Count == 2 && engine.Starts.All(call => call.Approved &&
            call.Config == new ManagedEngineConfig(ManagedEngineKind.MlxLm, path, catalog.BundlePath)),
            "approval or MLX configuration mismatch");
        PrivateStatus(dialog, "EngineStatus");
        Check(!diagnostic.IsVisible,"new worker must clear stale failure diagnostic");
        dialog.Close();
        Pump();
        Click(Find<Button>(center, "ModelInstances"));
        PrivateStatus(center, "InstanceStatus");
        Click(Find<Button>(center, "ModelLocalApi"));
        PrivateStatus(center, "LocalApiEndpoint");
        Click(Find<Button>(center, "ModelInstances"));
        Click(Find<Button>(center, "InstanceManage"));
        var manager = Modal(center);
        Click(Find<Button>(manager, "EngineStop"));
        Answer(manager, true);
        Until(() => engine.Status() == null);
        Check(engine.Stops.SequenceEqual(new[] { engine.Instance.RoomModel }), "wrong MLX worker stopped");
        var stopReport=Find<TextBlock>(manager,"EngineMlxDiagnostic");
        Check(stopReport.IsVisible && stopReport.Text?.Contains("0") == true &&
            (stopReport.Text.Contains("요청 후") || stopReport.Text.Contains("after app termination request")),
            "stop diagnostic distinguishes post-request exit code");
        manager.Close();
        Pump();
    }
}
