using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Flux.Core.Connections;
using Flux.Core.Skills;
using Flux.Desktop;
using System.Net;
using System.Text;

static void Check(bool condition, string title)
{
    if (!condition) throw new Exception("Failed: " + title);
    Console.WriteLine("PASS: " + title);
}
static void Pump(int ms = 100)
{
    using var cancellation = new CancellationTokenSource(ms);
    Dispatcher.UIThread.MainLoop(cancellation.Token);
}
static T Named<T>(Window window, string id) where T : Control =>
    window.GetLogicalDescendants().OfType<T>().Single(x => x.Name == id);
static Button Action(Window window, string caption) =>
    window.GetLogicalDescendants().OfType<Button>().Single(x => Equals(x.Content, caption));
static void Click(Button button)
{
    if (!button.IsEnabled) throw new Exception("Button disabled: " + button.Content);
    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Pump();
}
static Window ConfirmDialog(Window owner) => owner.OwnedWindows.OfType<Window>().Single(x => x.IsVisible);
static void Consent(Window owner, string action) => Click(Action(ConfirmDialog(owner), action));

AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions
{
    UseHeadlessDrawing = true
}).SetupWithoutStarting();
string temp = Path.Combine(Path.GetTempPath(), "nflux-feature-ui-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    var handler = new RegistryMock();
    string settings = Path.Combine(temp, "connections.json");
    using var registry = new ApiConnectionRegistry(settings, handler);
    var api = new ApiRegistryWindow(registry);
    api.Show(); Pump();
    Check(handler.Count == 0 && registry.List().Count == 0, "opening registry makes no network requests");
    Named<TextBox>(api,"ApiName").Text = "Local test";
    Named<TextBox>(api,"ApiUrl").Text = "http://127.0.0.1:1234/v1";
    Pump(); Click(Named<Button>(api,"ApiSave"));
    var connection = registry.List().Single();
    Check(handler.Count == 0 && connection.Name == "Local test" && !connection.AllowExternalHttps,
        "registration saves local metadata only");

    var token = Named<TextBox>(api,"ApiKey");
    token.Text = "synthetic-test-key";
    Pump();
    Check(token.PasswordChar != '\0', "API key input is masked");
    Click(Action(api,"키 적용"));
    Check(registry.HasToken(connection.Id) && token.Text == "" &&
        !File.ReadAllText(settings).Contains("synthetic-test-key"), "key kept in RAM and never persisted or re-shown");

    Check(handler.Count == 0 &&
        Named<TextBlock>(api,"ApiListDisclosure").Text!.Contains("http://127.0.0.1:1234/v1"),
        "model list discloses the exact destination with no implicit network request");
    Click(Action(api,"모델 목록 요청"));
    Pump(250);
    Check(!api.OwnedWindows.OfType<Window>().Any(w => w.IsVisible), "model list must be one click");
    Check(handler.Count == 1 && handler.LastAuth == "synthetic-test-key" &&
        Named<TextBox>(api,"ApiModelId").Text == "mock-model", "approved model list uses registered endpoint and populates selection");
    Click(Action(api,"모델 참조 복사"));
    Check(ModelReference.TryDecode(api.SelectedModelReference, out var id, out var raw) &&
        id == connection.Id && raw == "mock-model", "reference encodes selected connection and model");

    Click(Named<Button>(api,"ApiTest"));
    Check(handler.Count == 1, "model test pauses for destination confirmation");
    Consent(api,"요청 보내기"); Pump(250);
    Check(handler.Count == 2 && Named<TextBox>(api,"ApiResult").Text!.Contains("OK"), "approved synthetic model test returns actual mocked result");
    Named<TextBox>(api,"ApiUrl").Text = "http://127.0.0.1:1235/v1";
    Pump(); Click(Named<Button>(api,"ApiSave"));
    Check(!registry.HasToken(connection.Id), "endpoint change clears old credential");
    api.Close(); Pump();
    var english = new ApiRegistryWindow(registry, true);
    english.Show(); Pump();
    Check(english.Title!.StartsWith("API registry") && Named<TextBox>(english,"ApiKey").Text == "",
        "English UI and blank credential field on reopening");
    english.Close();

    var skill = new SkillMock();
    var skills = new SkillWindow(new SkillService([skill, new UnavailableSkill()]));
    skills.Show(); Pump();
    var selector = Named<ComboBox>(skills,"SkillSelector");
    var web = selector.ItemsSource!.Cast<ComboBoxItem>().Single(x => (x.Tag as SkillInfo)?.Id == "web.read");
    selector.SelectedItem = web; Pump();
    Check(skill.Count == 0, "skill selection does not invoke network or model");
    var url = skills.GetLogicalDescendants().OfType<TextBox>().Single(x => x.Watermark == "https://example.org/");
    url.Text = "https://example.org/"; Pump();
    Click(Named<Button>(skills,"SkillRun"));
    Check(skill.Count == 0, "skill approval precedes execution");
    Consent(skills,"취소");
    Check(skill.Count == 0, "declining skill approval executes nothing");
    Click(Named<Button>(skills,"SkillRun"));
    Consent(skills,"이 작업 실행"); Pump(250);
    Check(skill.Count == 1 && skill.Last?.UserApproved == true && skill.Last.Arguments["url"] == "https://example.org/" &&
        Named<TextBox>(skills,"SkillResult").Text!.Contains("mock public content"), "approved exact arguments are sent to the injected skill and result shown");
    Check(!Named<Button>(skills,"SkillCopyResult").IsEnabled && !Named<Button>(skills,"SkillDraftResult").IsVisible,
        "no automatic result selection and no draft action without a recipient");
    Click(Named<Button>(skills,"SkillSelectResult"));
    Click(Named<Button>(skills,"SkillCopyResult"));
    var clipboardRead = skills.Clipboard?.GetTextAsync();
    Pump(100);
    Check(clipboardRead is not null && clipboardRead.GetAwaiter().GetResult() == "mock public content",
        "explicit copy transfers only selected successful result text to headless clipboard");

    skill.Slow = true;
    Click(Named<Button>(skills,"SkillRun")); Consent(skills,"이 작업 실행"); Pump();
    Click(Action(skills,"실행 중지")); Pump(300);
    Check(skill.Count == 2 && skill.Cancelled, "cancelling an active skill cancels the request");
    selector.SelectedItem = selector.ItemsSource!.Cast<ComboBoxItem>().Single(x => (x.Tag as SkillInfo)?.Id == "test.unavailable");
    Pump();
    Check(!Named<Button>(skills,"SkillRun").IsEnabled, "unsupported unavailable capability cannot be run");
    skills.Close();

    var proposalService = new SkillService([skill]);
    var proposal = new SkillWindow(proposalService, true, registry, "web.read",
        new Dictionary<string,string> { ["url"] = "https://untrusted.example/" },
        new Dictionary<string,string> { ["url"] = "https://example.org/" });
    proposal.Show(); Pump();
    Check((Named<ComboBox>(proposal,"SkillSelector").SelectedItem as ComboBoxItem)?.Tag is SkillInfo { Id: "web.read" }
        && proposal.GetLogicalDescendants().OfType<TextBox>().Single(x => x.Watermark == "https://example.org/").Text == "",
        "proposed public URL is display-only and never fills the approved target");
    proposal.Close();

    var doc = new SkillWindow(proposalService, false, registry, "pdf.create",
        new Dictionary<string,string> { ["title"] = "Sample document", ["text"] = "Sample content", ["path"] = "/private/path" });
    doc.Show(); Pump();
    Check(doc.GetLogicalDescendants().OfType<TextBox>().Any(x => x.Text == "Sample document")
        && doc.GetLogicalDescendants().OfType<TextBox>().Any(x => x.Text == "Sample content")
        && doc.GetLogicalDescendants().OfType<TextBox>().All(x => x.Text != "/private/path"),
        "safe local document prefill is shown without unsupported path");
    doc.Close();

    var image = new ImageMock("image.generate.ai");
    var vision = new ImageMock("image.describe.ai");
    var imageService = new SkillService([image, vision]);
    var imageWindow = new SkillWindow(imageService, false, registry, "image.generate.ai",
        new Dictionary<string,string> { ["connectionId"] = connection.Id.ToString(), ["modelId"] = "untrusted", ["prompt"] = "untrusted" });
    imageWindow.Show(); Pump();
    var picker = imageWindow.GetLogicalDescendants().OfType<ComboBox>().Single(box =>
        box.ItemsSource?.Cast<object>().OfType<ComboBoxItem>().Any(x => x.Tag is ApiConnection) == true);
    Check(picker.SelectedIndex == -1 && imageWindow.GetLogicalDescendants().OfType<TextBox>().All(x => x.Text != "untrusted"),
        "AI image actions require manually selected provider and inputs");
    picker.SelectedIndex = 0;
    var model = imageWindow.GetLogicalDescendants().OfType<TextBox>().Single(x => x.Watermark == "예: 비전/이미지 전용 모델 ID");
    model.Text = "mock-image";
    var prompt = imageWindow.GetLogicalDescendants().OfType<TextBox>().Single(x => !x.IsReadOnly && x.AcceptsReturn);
    prompt.Text = "Geometric landscape";
    Pump(); Click(Named<Button>(imageWindow,"SkillRun"));
    var confirm = ConfirmDialog(imageWindow);
    Check(image.Count == 0 && confirm.GetLogicalDescendants().OfType<TextBlock>().Any(x =>
        (x.Text ?? "").Contains("http://127.0.0.1:1235/v1") && x.Text!.Contains("과금될 수 있습니다")),
        "AI image generation approval names exact destination and potential charge");
    Consent(imageWindow,"이 작업 실행"); Pump(250);
    Check(image.Count == 1 && image.Last?.Arguments["connectionId"] == connection.Id.ToString() &&
        image.Last.Arguments["modelId"] == "mock-image" && image.Last.Arguments["prompt"] == "Geometric landscape" &&
        image.Last.Arguments["size"] == "1024x1024", "approved AI image arguments bind selected provider, model and prompt");
    var imageSelector = Named<ComboBox>(imageWindow,"SkillSelector");
    imageSelector.SelectedItem = imageSelector.ItemsSource!.Cast<ComboBoxItem>().Single(x => (x.Tag as SkillInfo)?.Id == "image.describe.ai");
    Pump(); Click(Named<Button>(imageWindow,"SkillRun"));
    Check(vision.Count == 0 && !imageWindow.OwnedWindows.Any(),
        "AI image description cannot execute without an explicitly selected file");
    imageWindow.Close();

    var handoffSkill = new SkillMock
    {
        ResultText = "SELECT ME /private/example/output.pdf " + new string('x', 13_000),
        OutputPath = "/private/example/output.pdf"
    };
    var handoffs = new List<SkillDraftHandoff>();
    bool acceptDraft = false;
    var handoffWindow = new SkillWindow(new SkillService([handoffSkill]), false, registry, "web.read",
        onDraft: draft => { handoffs.Add(draft); return acceptDraft; });
    handoffWindow.Show(); Pump();
    Check(!Named<Button>(handoffWindow,"SkillCopyResult").IsEnabled &&
        !Named<Button>(handoffWindow,"SkillDraftResult").IsEnabled && handoffs.Count == 0,
        "unsuccessful or absent result cannot be copied or handed to a draft");
    var handoffUrl = handoffWindow.GetLogicalDescendants().OfType<TextBox>().Single(x => x.Watermark == "https://example.org/");
    handoffUrl.Text = "https://example.org/"; Pump();
    Click(Named<Button>(handoffWindow,"SkillRun")); Consent(handoffWindow,"이 작업 실행"); Pump(250);
    Check(handoffs.Count == 0 && !Named<Button>(handoffWindow,"SkillDraftResult").IsEnabled,
        "successful skill completion never invokes a draft callback automatically");
    Click(Named<Button>(handoffWindow,"SkillSelectResult"));
    Check(!Named<Button>(handoffWindow,"SkillCopyResult").IsEnabled && !Named<Button>(handoffWindow,"SkillDraftResult").IsEnabled,
        "too-large explicit selection is rejected instead of silently truncating");
    var handoffText = Named<TextBox>(handoffWindow,"SkillResult");
    handoffText.SelectionStart = 0; handoffText.SelectionEnd = "SELECT ME /private/example/output.pdf".Length; Pump();
    Click(Named<Button>(handoffWindow,"SkillDraftResult"));
    Check(handoffs.Count == 1 && handoffWindow.IsVisible && handoffs[0].SkillId == "web.read" &&
        handoffs[0].Text == "SELECT ME [local path omitted]" &&
        !handoffs[0].Text.Contains("/private/example/output.pdf"),
        "stale recipient rejection preserves window; selected draft excludes exact output path and unselected text");
    acceptDraft = true;
    Click(Named<Button>(handoffWindow,"SkillDraftResult"));
    Check(handoffs.Count == 2 && !handoffWindow.IsVisible && handoffs[1].Text.Length <= 12_000,
        "accepted draft callback is explicit bounded text and closes review window");

    Console.WriteLine("Feature UI headless smoke passed. No real network calls.");
}
finally
{
    if (Directory.Exists(temp)) Directory.Delete(temp, true);
}

sealed class RegistryMock : HttpMessageHandler
{
    public int Count { get; private set; }
    public string? LastAuth { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Count++; LastAuth = request.Headers.Authorization?.Parameter;
        if (request.RequestUri!.Host != "127.0.0.1") throw new Exception("Unexpected mock destination");
        string json = request.Method == HttpMethod.Get
            ? "{\"data\":[{\"id\":\"mock-model\"}]}"
            : "{\"choices\":[{\"message\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
    }
}
sealed class SkillMock : IFluxSkill
{
    public SkillInfo Info { get; } = new("web.read","Mock web","Mock",SkillRisk.InternetRead,true);
    public SkillRequest? Last { get; private set; }
    public int Count { get; private set; }
    public bool Slow { get; set; }
    public string ResultText { get; set; } = "mock public content";
    public string? OutputPath { get; set; }
    public bool Cancelled { get; private set; }
    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct)
    {
        Count++; Last = request;
        if (Slow)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(1), ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        }
        return new(true, ResultText, OutputPath);
    }
}
sealed class UnavailableSkill : IFluxSkill
{
    public SkillInfo Info { get; } = new("test.unavailable","Unavailable","Unsupported",SkillRisk.EngineCall,false,"No runtime");
    public Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct) => throw new Exception("Must not execute");
}

sealed class ImageMock(string id) : IFluxSkill
{
    public SkillInfo Info { get; } = new(id, "Mock image", "Mock", SkillRisk.ExternalService, true);
    public int Count { get; private set; }
    public SkillRequest? Last { get; private set; }
    public Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct)
    {
        Count++; Last = request;
        return Task.FromResult(new SkillResult(true, "Mock result"));
    }
}
