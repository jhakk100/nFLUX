using System.Security.Cryptography;
using System.Text;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using ReadPdf = UglyToad.PdfPig.PdfDocument;
using WritePdf = PdfSharp.Pdf.PdfDocument;

namespace Flux.Core.Skills;

internal sealed class ReadPdfSkill : IFluxSkill
{
    public SkillInfo Info { get; } = new("pdf.read", "PDF 텍스트 읽기", "선택한 PDF의 지정 페이지 텍스트를 로컬에서 추출합니다. OCR은 포함되지 않습니다.", SkillRisk.LocalRead, true);
    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct)
    {
        SkillArgs.Check(request, Info.Id, "path", "startPage", "endPage");
        var path = SkillArgs.Required(request, "path", 2048);
        var bytes = await LocalSkillFiles.ReadSelectedAsync(path, [".pdf"], ct).ConfigureAwait(false);
        return await Task.Run(() => Extract(bytes, request, ct), ct).ConfigureAwait(false);
    }

    internal static bool HasPdfMagic(byte[] bytes) => bytes.AsSpan().StartsWith("%PDF-"u8);

    private static SkillResult Extract(byte[] bytes, SkillRequest request, CancellationToken ct)
    {
        if (!HasPdfMagic(bytes)) throw new SkillInputException("PDF 파일 헤더가 올바르지 않습니다.");
        using var pdf = ReadPdf.Open(bytes, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = false });
        if (pdf.NumberOfPages is < 1 or > 500)
            throw new SkillInputException("500페이지를 초과하는 PDF는 한 번에 읽을 수 없습니다.");
        var start = SkillArgs.Integer(request, "startPage", 1, 1, pdf.NumberOfPages);
        var end = SkillArgs.Integer(request, "endPage", Math.Min(start + 29, pdf.NumberOfPages), start, pdf.NumberOfPages);
        if (end - start + 1 > 30)
            throw new SkillInputException("한 번에 최대 30페이지까지 추출할 수 있습니다.");
        const int maxText = 60_000;
        var text = new StringBuilder();
        text.AppendLine($"PDF 텍스트 추출 | {start}–{end} / 전체 {pdf.NumberOfPages}페이지");
        bool truncated = false, any = false;
        for (var number = start; number <= end && text.Length < maxText; number++)
        {
            ct.ThrowIfCancellationRequested();
            var page = ContentOrderTextExtractor.GetText(pdf.GetPage(number));
            // Preserve document text, but strip non-display control characters.
            page = new string(page.Where(c => !char.IsControl(c) || c is '\t' or '\r' or '\n').ToArray());
            text.AppendLine().AppendLine($"[페이지 {number}]");
            if (string.IsNullOrWhiteSpace(page))
                text.AppendLine("(추출할 텍스트 없음. 스캔 이미지라면 OCR이 필요합니다.)");
            else
            {
                any = true;
                var count = Math.Min(page.Length, Math.Min(12_000, Math.Max(0, maxText - text.Length)));
                if (count < page.Length)
                {
                    if (count > 0 && char.IsHighSurrogate(page[count - 1])) count--;
                    truncated = true;
                }
                text.AppendLine(page[..count]);
            }
            if (text.Length >= maxText && number < end) truncated = true;
        }
        if (truncated) text.AppendLine("[일부 텍스트가 길이 제한으로 생략되었습니다.]");
        if (!any) text.AppendLine("텍스트 추출 결과가 없습니다. 이 기능은 OCR이나 이미지 해석을 수행하지 않습니다.");
        return new(true, text.ToString());
    }
}

internal sealed class CreatePdfSkill : IFluxSkill
{
    public SkillInfo Info => new("pdf.create", "PDF 만들기", "한글·영문 제목과 본문으로 새 A4 PDF를 만듭니다.", SkillRisk.LocalCreate,
        NanumResolver.FontAvailable, NanumResolver.FontAvailable ? null : "번들된 나눔고딕 폰트를 찾을 수 없습니다.");

    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct)
    {
        SkillArgs.Check(request, Info.Id, "title", "text");
        var title = Normalize(SkillArgs.Required(request, "title", 160));
        var body = Normalize(SkillArgs.Required(request, "text", 32_000, multiline: true));
        var (bytes, pages) = await Task.Run(() => Make(title, body, ct), ct).ConfigureAwait(false);
        var path = await LocalSkillFiles.SaveArtifactAsync(".pdf", bytes, ct).ConfigureAwait(false);
        return new(true, $"새 PDF 생성 및 텍스트 재검증 완료 ({pages}페이지). 앱 전용 저장 위치에만 저장했습니다.", path);
    }

    private static string Normalize(string input)
    {
        if (input.Any(char.IsSurrogate))
            throw new SkillInputException("이 PDF 글꼴은 이모지 등 일부 특수 문자에 대응하지 않습니다. 해당 문자를 빼고 다시 시도하세요.");
        return input.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Normalize(NormalizationForm.FormC);
    }

    private static (byte[] Bytes, int Pages) Make(string title, string body, CancellationToken ct)
    {
        // PDFsharp font resolver is global. Serialize our own document creation;
        // do not replace an unrelated resolver already installed by the host app.
        lock (NanumResolver.Gate)
        {
            ct.ThrowIfCancellationRequested();
            NanumResolver.Ensure();
            using var pdf = new WritePdf();
            pdf.Info.Title = title;
            pdf.Info.Author = "FLUX";
            var titleFont = new XFont(NanumResolver.Family, 19, XFontStyleEx.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode));
            var bodyFont = new XFont(NanumResolver.Family, 12, XFontStyleEx.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode));
            var black = XBrushes.Black;
            var heading = new XSolidBrush(XColor.FromArgb(32, 45, 61));
            PdfPage page = pdf.AddPage(); page.Size = PageSize.A4;
            XGraphics? graphics = XGraphics.FromPdfPage(page);
            const double margin = 48;
            double y = margin + 20;
            var width = page.Width.Point - 2 * margin;
            var bottom = page.Height.Point - margin;

            void NewPage()
            {
                graphics!.Dispose();
                graphics = null;
                if (pdf.PageCount >= 30)
                    throw new SkillInputException("생성 PDF는 최대 30페이지입니다. 본문을 줄여 주세요.");
                page = pdf.AddPage(); page.Size = PageSize.A4;
                graphics = XGraphics.FromPdfPage(page);
                y = margin + 13;
            }

            try
            {
                foreach (var line in Wrap(title, titleFont, graphics!, width))
                {
                    ct.ThrowIfCancellationRequested();
                    graphics!.DrawString(line, titleFont, heading, new XPoint(margin, y));
                    y += 27;
                }
                y += 12;
                // Materialize wrapped lines for each paragraph before graphics is disposed.
                foreach (var paragraph in body.Split('\n'))
                {
                    ct.ThrowIfCancellationRequested();
                    var lines = Wrap(paragraph, bodyFont, graphics!, width).ToArray();
                    foreach (var line in lines)
                    {
                        if (y > bottom) NewPage();
                        if (!string.IsNullOrEmpty(line))
                            graphics!.DrawString(line, bodyFont, black, new XPoint(margin, y));
                        y += 18;
                    }
                }
            }
            finally { graphics?.Dispose(); }

            using var output = new MemoryStream();
            var pages = pdf.PageCount;
            pdf.Save(output, closeStream: false);
            var bytes = output.ToArray();
            if (!ReadPdfSkill.HasPdfMagic(bytes))
                throw new SkillInputException("PDF 파일 생성 검증에 실패했습니다.");
            using var readback = ReadPdf.Open(bytes, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = false });
            if (readback.NumberOfPages != pages)
                throw new SkillInputException("PDF 페이지 수 검증에 실패했습니다.");
            // Verify that the rendered glyph-to-Unicode mapping preserved the title/body, instead
            // of silently emitting missing-glyph boxes. Ignore whitespace changed by line wrapping.
            var reconstructed = new StringBuilder();
            for (var i = 1; i <= pages; i++)
            {
                ct.ThrowIfCancellationRequested();
                reconstructed.Append(ContentOrderTextExtractor.GetText(readback.GetPage(i)));
            }
            static string Compact(string value) => new(value.Normalize(NormalizationForm.FormC).Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (Compact(reconstructed.ToString()) != Compact(title + body))
                throw new SkillInputException("일부 문자의 한글/영문 글꼴 매핑을 검증하지 못했습니다. 지원되지 않는 문자가 있는지 확인하세요.");
            return (bytes, pages);
        }
    }

    private static IEnumerable<string> Wrap(string line, XFont font, XGraphics graphics, double maxWidth)
    {
        if (line.Length == 0) { yield return ""; yield break; }
        var buffer = new StringBuilder();
        foreach (var ch in line)
        {
            buffer.Append(ch);
            if (graphics.MeasureString(buffer.ToString(), font).Width > maxWidth && buffer.Length > 1)
            {
                buffer.Length--;
                yield return buffer.ToString();
                buffer.Clear();
                buffer.Append(ch);
            }
        }
        if (buffer.Length > 0) yield return buffer.ToString();
    }
}

internal sealed class NanumResolver : IFontResolver
{
    internal const string Family = "Flux Nanum Gothic";
    internal static readonly object Gate = new();
    private const string Face = "Flux.NanumGothic.Regular";
    private const string Resource = "Flux.Core.Skills.Assets.NanumGothic-Regular.ttf";
    private const string ExpectedHash = "76f45ef4a6bcff344c837c95a7dcc26e017e38b5846d5ae0cdcb5b86be2e2d31";
    private static readonly Lazy<byte[]> Font = new(() =>
    {
        using var stream = typeof(NanumResolver).Assembly.GetManifestResourceStream(Resource)
            ?? throw new SkillInputException("번들된 나눔고딕 폰트가 없습니다.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), ExpectedHash, StringComparison.OrdinalIgnoreCase))
            throw new SkillInputException("번들 폰트 무결성 검증에 실패했습니다.");
        return bytes;
    }, true);
    public static bool FontAvailable => typeof(NanumResolver).Assembly.GetManifestResourceInfo(Resource) is not null;

    public static void Ensure()
    {
        _ = Font.Value;
        if (GlobalFontSettings.FontResolver is null)
            GlobalFontSettings.FontResolver = new NanumResolver();
        else if (GlobalFontSettings.FontResolver is not NanumResolver)
            throw new SkillInputException("다른 PDF 글꼴 설정이 사용 중입니다. 기존 설정을 덮어쓰지 않습니다.");
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        => familyName.Equals(Family, StringComparison.OrdinalIgnoreCase) && !isBold && !isItalic
            ? new FontResolverInfo(Face) : null;

    public byte[]? GetFont(string faceName) => faceName == Face ? Font.Value : null;
}
