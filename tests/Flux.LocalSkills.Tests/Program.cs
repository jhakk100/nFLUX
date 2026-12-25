using Flux.Core.Skills;
using System.Text;
using System.Xml.Linq;

var temp = Path.GetTempPath();
if (OperatingSystem.IsMacOS() && (temp.StartsWith("/var/") || temp.StartsWith("/tmp/"))) temp = "/private" + temp;
var root = Path.Combine(temp, "nflux-local-skills-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var outputs = new List<string>();
try
{
    var service = new SkillService([new FakeSkill("test.disabled", false), new FakeSkill("test.approved", true)]);
    Check(service.List().Length == 6, "registry includes four built-ins + additional");
    Check(service.List().Single(x => x.Id == "pdf.create").Available, "embedded font available");
    await Rejected(service, "PDF.READ", [], true);
    await Rejected(service, "test.disabled", [], true);
    await Rejected(service, "test.approved", [], false);
    Check((await service.ExecuteAsync(new("test.approved", new Dictionary<string,string>(), true))).Success, "explicitly approved additional");
    Console.WriteLine("PASS registry, exact ID, availability, owner approval");

    var pdf = await Ok(service, "pdf.create", [("title", "한글 PDF 테스트"),
        ("text", "안녕하세요. FLUX의 한국어 문서 생성입니다.\n두 번째 줄과 English text.")]);
    outputs.Add(pdf.OutputPath!);
    Check(File.ReadAllBytes(pdf.OutputPath!).AsSpan().StartsWith("%PDF-"u8), "real PDF magic");
    var read = await Ok(service, "pdf.read", [("path", pdf.OutputPath!)]);
    Check(read.Message.Contains("한글 PDF 테스트") && read.Message.Contains("안녕하세요") && read.Message.Contains("English text"), "readback Korean + English");
    await Rejected(service, "pdf.read", [("path", pdf.OutputPath!), ("startPage", "99")], true);
    await Rejected(service, "pdf.create", [("title", "test"), ("text", "example"), ("outputPath", Path.Combine(root, "do-not-write.pdf"))], true);
    Check(!File.Exists(Path.Combine(root, "do-not-write.pdf")), "no supplied overwrite destination");
    Console.WriteLine("PASS actual Korean PDF creation/readback, invalid range and custom output rejected");

    var longPdf = await Ok(service, "pdf.create", [("title", "페이지 분할"), ("text",
        string.Join("\n", Enumerable.Range(1, 95).Select(i => $"문장 {i}: 페이지가 길어지면 자동으로 다음 페이지를 만듭니다.")))]);
    outputs.Add(longPdf.OutputPath!);
    var longRead = await Ok(service, "pdf.read", [("path", longPdf.OutputPath!), ("startPage", "2"), ("endPage", "2")]);
    Check(longRead.Message.Contains("[페이지 2]") && !longRead.Message.Contains("[페이지 1]"), "page range");
    Console.WriteLine("PASS multipage PDF rendering/range read");

    var svg = await Ok(service, "image.create", [("title", "한글 & <safe>"), ("format", "svg"), ("width", "640"), ("height", "320")]);
    outputs.Add(svg.OutputPath!);
    var xml = XDocument.Load(svg.OutputPath!);
    XNamespace ns = "http://www.w3.org/2000/svg";
    Check(xml.Root?.Element(ns + "title")?.Value == "한글 & <safe>" && !xml.Descendants(ns + "script").Any(), "escaped SVG title");
    var svgMeta = await Ok(service, "image.inspect", [("path", svg.OutputPath!)]);
    Check(svgMeta.Message.Contains("SVG") && svgMeta.Message.Contains("640 × 320"), "svg metadata");
    var png = await Ok(service, "image.create", [("title", "검증용 PNG"), ("format", "png"), ("width", "128"), ("height", "96")]);
    outputs.Add(png.OutputPath!);
    var meta = await Ok(service, "image.inspect", [("path", png.OutputPath!)]);
    Check(meta.Message.Contains("PNG") && meta.Message.Contains("128 × 96"), "png metadata");
    Check(File.ReadAllBytes(png.OutputPath!).AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10}), "PNG magic");
    await Rejected(service, "image.create", [("title", "bad"), ("format", "png"), ("width", "90000")], true);
    await Rejected(service, "image.create", [("title", "bad"), ("background", "url(https://example.invalid)")], true);
    Console.WriteLine("PASS SVG/PNG actual graphic, dimensions, title escaping, size and color constraints");

    var wrong = Path.Combine(root, "wrong.pdf"); File.WriteAllText(wrong, "not a PDF");
    await Rejected(service, "pdf.read", [("path", wrong)], true);
    await Rejected(service, "pdf.read", [("path", "relative.pdf")], true);
    await Rejected(service, "pdf.read", [("path", Path.Combine(root, "..", "other.pdf"))], true);
    var huge = Path.Combine(root, "oversize.pdf"); using (var stream = File.Create(huge)) stream.SetLength(20 * 1024 * 1024 + 1);
    await Rejected(service, "pdf.read", [("path", huge)], true);
    var dtd = Path.Combine(root, "bad.svg");
    File.WriteAllText(dtd, "<!DOCTYPE svg [<!ENTITY danger SYSTEM 'file:///does-not-exist-synthetic-test'>]><svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><title>&danger;</title></svg>");
    await Rejected(service, "image.inspect", [("path", dtd)], true);
    if (!OperatingSystem.IsWindows())
    {
        var link = Path.Combine(root, "link.pdf");
        File.CreateSymbolicLink(link, pdf.OutputPath!);
        await Rejected(service, "pdf.read", [("path", link)], true);
    }
    await Rejected(service, "pdf.read", [("path", pdf.OutputPath!)], false);
    Console.WriteLine("PASS wrong format/path/traversal/over-limit/symlink/DTD/unapproved file checks");

    using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
    var cancelled = await service.ExecuteAsync(new("image.create", Args([("title", "cancel")]), true), cancellation.Token);
    Check(!cancelled.Success, "cancelled before effect");
    Console.WriteLine("PASS cancellation, all synthetic local skill suites (no external runtime calls)");
}
finally
{
    // Delete only generated test artifacts, not the staging directory or user files.
    foreach (var path in outputs) if (File.Exists(path)) File.Delete(path);
    Directory.Delete(root, true);
}

static Dictionary<string,string> Args((string Key,string Value)[] args) => args.ToDictionary(x => x.Key,x => x.Value,StringComparer.Ordinal);
static async Task<SkillResult> Ok(SkillService s, string id, (string,string)[] args)
{
    var result = await s.ExecuteAsync(new(id, Args(args), true));
    if (!result.Success) throw new Exception($"FAIL {id}: {result.Message}");
    return result;
}
static async Task Rejected(SkillService s,string id,(string,string)[] args,bool approved)
{
    var result = await s.ExecuteAsync(new(id,Args(args),approved));
    if (result.Success) throw new Exception($"FAIL: rejected {id} unexpectedly succeeded.");
}
static void Check(bool condition,string label) { if (!condition) throw new Exception("FAIL: " + label); }
sealed class FakeSkill(string id,bool available) : IFluxSkill
{
    public SkillInfo Info => new(id,id,"Test only",SkillRisk.LocalRead,available);
    public Task<SkillResult> ExecuteAsync(SkillRequest request,CancellationToken cancellationToken)
        => Task.FromResult(new SkillResult(true,"test result"));
}
