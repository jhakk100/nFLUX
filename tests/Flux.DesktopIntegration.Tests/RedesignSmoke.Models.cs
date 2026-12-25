using Avalonia.Controls;
using Flux.Core.Connections;
using Flux.Desktop;

internal static partial class RedesignSmoke
{
    private static ApiRegistryWindow OpenRegistry(MainWindow main)
    {
        Click(main, "ApiRegistryButton");
        return Modal(main) as ApiRegistryWindow
            ?? throw new InvalidOperationException("API registration was not opened from the sidebar.");
    }

    // Read back from a second registry; never set options through Core in this UI test.
    private static ModelCompletionOptions? ReadSaved(string file, string model)
    {
        using var disk = new ApiConnectionRegistry(file, new DenyNetwork());
        var id = disk.List().Single(c => c.Name == Connection).Id;
        return disk.GetModelOptions(id, model);
    }

    private static void ChooseModel(ApiRegistryWindow window, string model)
    {
        Named<TextBox>(window, "ApiModelId").Text = model;
        Pump();
    }

    private static void SaveModelOptions(MainWindow main, string file)
    {
        var api = OpenRegistry(main);
        var save = Named<Button>(api, "ApiSaveOptions");
        var effort = Named<ComboBox>(api, "ApiReasoningEffort");
        var budget = Named<TextBox>(api, "ApiMaxTokens");
        var status = Named<TextBlock>(api, "ApiOptionsStatus");
        Check(!save.IsEnabled, "unregistered model cannot save overrides");
        Named<TextBox>(api, "ApiName").Text = Connection;
        Named<TextBox>(api, "ApiUrl").Text = "http://127.0.0.1:1234/v1";
        Pump();
        Click(api, "ApiSave");
        Check(!save.IsEnabled && !effort.IsEnabled, "registration needs an explicit model ID");
        ChooseModel(api, ModelA);
        Check(save.IsEnabled && effort.SelectedIndex == 0 && string.IsNullOrEmpty(budget.Text),
            "fresh model leaves provider defaults unset");
        Check(effort.Items.Cast<string>().SequenceEqual(new[]
            { "Default", "none", "minimal", "low", "medium", "high", "xhigh", "max" }),
            "reasoning menu exposes the supported values in order");
        effort.SelectedItem = "none";
        budget.Text = "128";
        Pump();
        Check(ReadSaved(file, ModelA) is null, "an unsaved draft does not persist");
        Click(save);
        Check(ReadSaved(file, ModelA) is { ReasoningEffort: "none", MaxTokens: 128 },
            "explicit none is distinct from default; lower bound saved");

        foreach (var bad in new[] { "127", "4097", "1.5" })
        {
            budget.Text = bad;
            Click(save);
            Check(status.Text?.Contains("128") == true && status.Text.Contains("4096") &&
                ReadSaved(file, ModelA) is { ReasoningEffort: "none", MaxTokens: 128 },
                "invalid budget rejected without replacing the saved value: " + bad);
        }

        ChooseModel(api, ModelB);
        Check(effort.SelectedIndex == 0 && string.IsNullOrEmpty(budget.Text),
            "switching IDs clears previous inputs");
        budget.Text = "768";
        Click(save);
        Check(ReadSaved(file, ModelB) is { ReasoningEffort: null, MaxTokens: 768 },
            "output-only override does not force an effort");
        effort.SelectedItem = "high";
        budget.Text = "";
        Click(save);
        Check(ReadSaved(file, ModelB) is { ReasoningEffort: "high", MaxTokens: null },
            "blank budget restores the model budget independently");
        budget.Text = "4096";
        Click(save);
        Check(ReadSaved(file, ModelB) is { ReasoningEffort: "high", MaxTokens: 4096 },
            "second model saves upper bound");
        ChooseModel(api, ModelA);
        Check(Equals(effort.SelectedItem, "none") && budget.Text == "128",
            "first model reloads its own settings");
        Named<TextBox>(api, "ApiUrl").Text = "http://127.0.0.1:5678/v1";
        Pump();
        Check(!save.IsEnabled && !Named<Button>(api, "ApiResetOptions").IsEnabled,
            "unsaved destination cannot change model overrides");
        api.Close();
        Pump();
    }

    private static void VerifyModelOptions(MainWindow main, string file)
    {
        var api = OpenRegistry(main);
        var effort = Named<ComboBox>(api, "ApiReasoningEffort");
        var budget = Named<TextBox>(api, "ApiMaxTokens");
        Check(Named<TextBox>(api, "ApiName").Text == Connection &&
            Named<TextBox>(api, "ApiUrl").Text?.TrimEnd('/') == "http://127.0.0.1:1234/v1",
            "saved connection survives restart; discarded address does not");
        ChooseModel(api, ModelB);
        Check(Equals(effort.SelectedItem, "high") && budget.Text == "4096", "second model after restart");
        ChooseModel(api, ModelA);
        Check(Equals(effort.SelectedItem, "none") && budget.Text == "128", "first model after restart");
        Click(api, "ApiResetOptions");
        Check(effort.SelectedIndex == 0 && string.IsNullOrEmpty(budget.Text) &&
            ReadSaved(file, ModelA) is null &&
            ReadSaved(file, ModelB) is { ReasoningEffort: "high", MaxTokens: 4096 },
            "restore defaults deletes exactly one model override");
        api.Close();
        Pump();
    }
}
