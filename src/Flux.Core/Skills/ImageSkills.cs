using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Flux.Core.Skills;

internal sealed class InspectImageSkill : IFluxSkill
{
    public SkillInfo Info { get; } = new("image.inspect", "이미지 정보 읽기", "선택한 PNG/JPEG/GIF/BMP/SVG의 파일 형식과 크기 헤더를 확인합니다. 이미지 내용 추론은 수행하지 않습니다.", SkillRisk.LocalRead, true);
    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct)
    {
        SkillArgs.Check(request, Info.Id, "path");
        var path = SkillArgs.Required(request, "path", 2048);
        var bytes = await LocalSkillFiles.ReadSelectedAsync(path, [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".svg"], ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var meta = ImageHeaders.Read(bytes, Path.GetExtension(path));
        return new(true, $"형식: {meta.Format}\n크기: {meta.Width} × {meta.Height}{(meta.Format == "SVG" ? " (문서 단위)" : " px")}\n파일 크기: {bytes.Length:N0} B\n{meta.Note}\n헤더/구조 정보만 확인했으며 이미지 내용 인식이나 전체 픽셀 무결성 검증은 하지 않았습니다.");
    }
}

internal sealed class CreateImageSkill : IFluxSkill
{
    public SkillInfo Info { get; } = new("image.create", "간단한 그래픽 만들기", "색상과 지정 크기로 SVG 또는 PNG 장식 그래픽을 만듭니다. 사진/생성형 이미지 모델이 아닙니다.", SkillRisk.LocalCreate, true);
    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken ct)
    {
        SkillArgs.Check(request, Info.Id, "title", "format", "width", "height", "background", "accent");
        var title = SkillArgs.Required(request, "title", 120);
        var format = request.Arguments.GetValueOrDefault("format", "svg").ToLowerInvariant();
        if (format is not ("png" or "svg")) throw new SkillInputException("format은 svg 또는 png만 가능합니다.");
        var width = SkillArgs.Integer(request, "width", 800, 64, 2048);
        var height = SkillArgs.Integer(request, "height", 450, 64, 2048);
        var background = Color(request.Arguments.GetValueOrDefault("background", "#182235"));
        var accent = Color(request.Arguments.GetValueOrDefault("accent", "#67D8B1"));
        var bytes = await Task.Run(() => format == "svg"
            ? MakeSvg(title, width, height, background, accent, ct)
            : PngGraphic.Make(title, width, height, background, accent, ct), ct).ConfigureAwait(false);
        var meta = ImageHeaders.Read(bytes, "." + format);
        if (meta.Width != width || meta.Height != height)
            throw new SkillInputException("생성 이미지의 크기 검증에 실패했습니다.");
        if (format == "png") PngGraphic.Verify(bytes, width, height, ct);
        var path = await LocalSkillFiles.SaveArtifactAsync("." + format, bytes, ct).ConfigureAwait(false);
        return new(true, $"{format.ToUpperInvariant()} 그래픽 생성·저장 검증 완료 ({width} × {height}). " +
            (format == "png" ? "제목은 PNG 메타데이터에 저장됩니다." : "제목은 SVG 텍스트와 메타데이터로 기록됩니다(작은 캔버스에서는 축약 표시).") +
            " 생성형 이미지 모델의 사진 출력이 아닙니다.", path);
    }

    private static byte[] Color(string value)
    {
        if (value is null || !Regex.IsMatch(value, @"\A#[0-9A-Fa-f]{6}\z"))
            throw new SkillInputException("색상은 #RRGGBB 형식으로 입력하세요.");
        return Convert.FromHexString(value[1..]);
    }

    private static byte[] MakeSvg(string title, int width, int height, byte[] background, byte[] accent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var result = new MemoryStream();
        using (var xml = XmlWriter.Create(result, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, CheckCharacters = true }))
        {
            const string ns = "http://www.w3.org/2000/svg";
            string N(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);
            string Hex(byte[] c) => "#" + Convert.ToHexString(c);
            void Attr(string key, string value) => xml.WriteAttributeString(key, value);
            void Rect(double x, double y, double w, double h, string fill, double opacity = 1, double radius = 0)
            {
                xml.WriteStartElement("rect", ns); Attr("x", N(x)); Attr("y", N(y)); Attr("width", N(w)); Attr("height", N(h));
                Attr("fill", fill); Attr("opacity", N(opacity)); if (radius > 0) Attr("rx", N(radius)); xml.WriteEndElement();
            }
            xml.WriteStartDocument();
            xml.WriteStartElement("svg", ns); Attr("width", N(width)); Attr("height", N(height)); Attr("viewBox", $"0 0 {width} {height}");
            xml.WriteElementString("title", ns, title);
            Rect(0, 0, width, height, Hex(background));
            Rect(width * .06, height * .08, width * .88, height * .84, "#FFFFFF", .075, Math.Min(width, height) * .04);
            Rect(width * .10, height * .18, width * .055, height * .61, Hex(accent), 1, Math.Min(width, height) * .012);
            for (int i = 0; i < 5; i++)
                Rect(width * (.66 + i * .044), height * (.73 - i * .085), width * .028, height * (.12 + i * .085), Hex(accent), .17 + .12 * i);
            var fontSize = Math.Max(7, Math.Min(width * .052, height * .11));
            var availableChars = Math.Max(1, (int)(width * .62 / fontSize));
            var displayed = title.Length <= availableChars ? title : title[..Math.Max(1, availableChars - 1)] + "…";
            if (displayed.Any(char.IsSurrogate))
                displayed = new string(displayed.Where(c => !char.IsSurrogate(c)).ToArray());
            xml.WriteStartElement("text", ns); Attr("x", N(width * .20)); Attr("y", N(height * .42));
            Attr("font-size", N(fontSize)); Attr("font-family", "Nanum Gothic, Noto Sans KR, sans-serif"); Attr("fill", "#FFFFFF");
            xml.WriteString(displayed); xml.WriteEndElement();
            Rect(width * .20, height * .52, width * .27, Math.Max(1, height * .015), Hex(accent), .85);
            Rect(width * .20, height * .58, width * .18, Math.Max(1, height * .012), "#FFFFFF", .32);
            xml.WriteEndElement(); xml.WriteEndDocument();
        }
        return result.ToArray();
    }
}

internal sealed record ImageMeta(string Format, int Width, int Height, string Note);

internal static class ImageHeaders
{
    internal static readonly byte[] PngMagic = [137, 80, 78, 71, 13, 10, 26, 10];
    public static ImageMeta Read(byte[] bytes, string extension)
    {
        var data = bytes.AsSpan();
        ImageMeta meta;
        extension = extension.ToLowerInvariant();
        if (extension == ".png" && data.StartsWith(PngMagic) && data.Length >= 33 &&
            BinaryPrimitives.ReadUInt32BigEndian(data[8..12]) == 13 && data[12..16].SequenceEqual("IHDR"u8))
        {
            var crc = BinaryPrimitives.ReadUInt32BigEndian(data[29..33]);
            if (PngGraphic.Crc(data[12..16], data[16..29]) != crc) throw new SkillInputException("PNG 헤더 CRC가 일치하지 않습니다.");
            meta = new("PNG", BinaryPrimitives.ReadInt32BigEndian(data[16..20]),
                BinaryPrimitives.ReadInt32BigEndian(data[20..24]), $"비트 깊이: {data[24]}, 색상 형식 번호: {data[25]}");
        }
        else if (extension is ".jpg" or ".jpeg" && data.Length >= 4 && data[0] == 0xff && data[1] == 0xd8)
            meta = Jpeg(data);
        else if (extension == ".gif" && data.Length >= 13 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)))
            meta = new("GIF", BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]),
                BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]), "논리 화면 크기 (프레임 수는 확인하지 않음)");
        else if (extension == ".bmp" && data.Length >= 26 && data.StartsWith("BM"u8))
        {
            var dib = BinaryPrimitives.ReadUInt32LittleEndian(data[14..18]);
            if (dib == 12)
                meta = new("BMP", BinaryPrimitives.ReadUInt16LittleEndian(data[18..20]), BinaryPrimitives.ReadUInt16LittleEndian(data[20..22]), "OS/2 헤더");
            else if (dib >= 40 && dib <= data.Length - 14)
            {
                var h = BinaryPrimitives.ReadInt32LittleEndian(data[22..26]);
                if (h == int.MinValue) throw new SkillInputException("BMP 높이가 올바르지 않습니다.");
                meta = new("BMP", BinaryPrimitives.ReadInt32LittleEndian(data[18..22]), Math.Abs(h), "DIB 헤더");
            }
            else throw new SkillInputException("지원하지 않는 BMP 헤더입니다.");
        }
        else if (extension == ".svg") meta = Svg(bytes);
        else throw new SkillInputException("파일 확장자와 지원되는 이미지 헤더가 일치하지 않습니다.");
        if (meta.Width is < 1 or > 32_768 || meta.Height is < 1 or > 32_768 || (long)meta.Width * meta.Height > 200_000_000)
            throw new SkillInputException("이미지 크기 정보가 제한을 초과했거나 올바르지 않습니다.");
        return meta;
    }

    private static ImageMeta Jpeg(ReadOnlySpan<byte> data)
    {
        var p = 2;
        while (p < data.Length)
        {
            if (data[p++] != 0xff) break;
            while (p < data.Length && data[p] == 0xff) p++;
            if (p == data.Length) break;
            var marker = data[p++];
            if (marker is 0xd9 or 0xda) break;
            if (marker is 0x01 or >= 0xd0 and <= 0xd7) continue;
            if (p + 2 > data.Length) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[p..(p + 2)]);
            if (length < 2 || p + length > data.Length) break;
            if (marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xc8 or 0xcc) && length >= 8)
                return new("JPEG", BinaryPrimitives.ReadUInt16BigEndian(data[(p + 5)..(p + 7)]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[(p + 3)..(p + 5)]), $"샘플 정밀도: {data[p + 2]} bit");
            p += length;
        }
        throw new SkillInputException("JPEG 프레임 헤더를 찾을 수 없습니다.");
    }

    private static ImageMeta Svg(byte[] data)
    {
        if (data.Length > 1024 * 1024) throw new SkillInputException("SVG는 1 MiB 이하만 읽을 수 있습니다.");
        using var stream = new MemoryStream(data);
        using var r = XmlReader.Create(stream, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
        r.MoveToContent();
        if (r.LocalName != "svg" || r.NamespaceURI != "http://www.w3.org/2000/svg")
            throw new SkillInputException("유효한 SVG 루트 요소가 없습니다.");
        double Parse(string? s)
        {
            if (s is null) return double.NaN;
            if (s.EndsWith("px", StringComparison.Ordinal)) s = s[..^2];
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;
        }
        var w = Parse(r.GetAttribute("width")); var h = Parse(r.GetAttribute("height"));
        var note = "SVG width/height 속성; 스크립트 또는 외부 참조는 실행하지 않습니다.";
        if (!double.IsFinite(w) || !double.IsFinite(h))
        {
            var view = (r.GetAttribute("viewBox") ?? "").Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
            if (view.Length != 4) throw new SkillInputException("SVG의 크기 또는 viewBox 정보를 확인할 수 없습니다.");
            w = Parse(view[2]); h = Parse(view[3]);
            note = "SVG viewBox 크기 (실제 표시 픽셀과 다를 수 있음); 스크립트/외부 참조 미실행.";
        }
        if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0 || w > 32768 || h > 32768)
            throw new SkillInputException("SVG 크기가 올바르지 않습니다.");
        while (r.Read()) { } // check XML well-formedness, never render external references
        return new("SVG", (int)Math.Ceiling(w), (int)Math.Ceiling(h), note);
    }
}

internal static class PngGraphic
{
    public static byte[] Make(string title, int width, int height, byte[] background, byte[] accent, CancellationToken ct)
    {
        using var output = new MemoryStream();
        output.Write(ImageHeaders.PngMagic);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; ihdr[9] = 2; // RGB, 8 bit/channel
        Chunk(output, "IHDR"u8, ihdr);
        using (var meta = new MemoryStream())
        {
            meta.Write("Title"u8);
            meta.Write([0, 0, 0, 0, 0]); // keyword terminator, no compression, method, language, translated keyword
            meta.Write(Encoding.UTF8.GetBytes(title));
            Chunk(output, "iTXt"u8, meta.ToArray());
        }
        using var pixels = new MemoryStream();
        using (var zip = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[checked(1 + width * 3)]; // row[0] is unfiltered
            for (var y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                var ny = (double)y / height;
                for (var x = 0; x < width; x++)
                {
                    var nx = (double)x / width;
                    var amount = .06 * (nx + ny);
                    if (nx > .06 && nx < .94 && ny > .08 && ny < .92) amount += .06;
                    if (nx > .10 && nx < .155 && ny > .18 && ny < .79) amount = 1;
                    for (var n = 0; n < 5; n++)
                        if (nx > .66 + n * .044 && nx < .688 + n * .044 && ny > .73 - n * .085 && ny < .85)
                            amount = .24 + n * .13;
                    if (nx > .20 && nx < .47 && ny > .52 && ny < .535) amount = .85;
                    var p = 1 + x * 3;
                    for (var channel = 0; channel < 3; channel++)
                        row[p + channel] = (byte)Math.Clamp(Math.Round(background[channel] * (1 - amount) + accent[channel] * amount), 0, 255);
                }
                zip.Write(row);
            }
        }
        Chunk(output, "IDAT"u8, pixels.ToArray());
        Chunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(value, data.Length); output.Write(value);
        output.Write(type); output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(value, Crc(type, data)); output.Write(value);
    }

    internal static uint Crc(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        uint Update(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
            }
            return crc;
        }
        return ~Update(Update(uint.MaxValue, first), second);
    }

    public static void Verify(byte[] bytes, int width, int height, CancellationToken ct)
    {
        // Called only on our own newly generated bytes, never on user-provided PNGs.
        var p = 8; var sawEnd = false; var sawData = false;
        using var packed = new MemoryStream();
        while (p + 12 <= bytes.Length)
        {
            ct.ThrowIfCancellationRequested();
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(p, 4));
            if (length < 0 || length > bytes.Length - p - 12) throw new SkillInputException("PNG 생성 구조 검증 실패.");
            var type = bytes.AsSpan(p + 4, 4); var data = bytes.AsSpan(p + 8, length);
            if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p + 8 + length, 4)) != Crc(type, data))
                throw new SkillInputException("PNG 생성 CRC 검증 실패.");
            if (type.SequenceEqual("IDAT"u8)) { packed.Write(data); sawData = true; }
            p += length + 12;
            if (type.SequenceEqual("IEND"u8) && length == 0) { sawEnd = true; break; }
        }
        if (!sawEnd || !sawData || p != bytes.Length) throw new SkillInputException("PNG 종료 구조 검증 실패.");
        packed.Position = 0;
        using var zip = new ZLibStream(packed, CompressionMode.Decompress);
        var row = new byte[1 + 3 * width];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            zip.ReadExactly(row);
            if (row[0] != 0) throw new SkillInputException("PNG 픽셀 행 검증 실패.");
        }
        if (zip.ReadByte() != -1) throw new SkillInputException("PNG 픽셀 크기 검증 실패.");
    }
}
