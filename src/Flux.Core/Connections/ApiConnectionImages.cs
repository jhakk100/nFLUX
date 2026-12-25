using System.Text;
using System.Text.Json;

namespace Flux.Core.Connections;

public sealed partial class ApiConnectionRegistry
{
    internal const int MaxSelectedImageBytes = 4 * 1024 * 1024;
    private const int MaxImageResponseBytes = 6 * 1024 * 1024;
    private const int MaxImagePromptChars = 4000;
    private const int MaxImageBase64Chars = ((MaxSelectedImageBytes + 2) / 3) * 4;

    internal async Task<string> DescribeImageAsync(Guid id, string modelId, string prompt, byte[] bytes,
        string mime, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (entry, token) = GetReady(id);
        var model = ImageModel(entry, modelId, prompt, token);
        if (bytes.Length is < 1 or > MaxSelectedImageBytes ||
            ImageBytes.Extension(bytes) is not (".png" or ".jpg") ||
            (mime == "image/png") != (ImageBytes.Extension(bytes) == ".png") ||
            mime is not ("image/png" or "image/jpeg"))
            throw new InvalidOperationException("PNG/JPEG 파일의 실제 형식 또는 용량이 올바르지 않습니다.");
        var dataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        // Single explicit user-selected file, embedded directly: no implicit local-file scanning or remote URL fetch.
        var (payload, maxTokens) = ChatPayload(id, model, new[]
        {
            new { role = "user", content = new object[]
                {
                    new { type = "text", text = prompt },
                    new { type = "image_url", image_url = new { url = dataUrl } }
                }
            }
        }, 1024);
        if (payload.Length > MaxImageResponseBytes) throw new InvalidOperationException("이미지 요청 크기 제한을 초과했습니다.");
        return await SendChatAsync(entry, token, model, ModelOperation.ImageDescription, payload, maxTokens,
            8000, TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
    }

    internal async Task<byte[]> GenerateImageAsync(Guid id, string modelId, string prompt, string size,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (entry, token) = GetReady(id);
        var model = ImageModel(entry, modelId, prompt, token);
        if (size is not ("512x512" or "1024x1024" or "1024x1536" or "1536x1024"))
            throw new ArgumentException("지원 크기는 512x512, 1024x1024, 1024x1536, 1536x1024입니다.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { model, prompt, size, n = 1, response_format = "b64_json" }, Json);
        using var reply = await PostAsync(entry, token, "images/generations", payload, TimeSpan.FromMinutes(3),
            ct, MaxImageResponseBytes).ConfigureAwait(false);
        var root = reply.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1 || data[0].ValueKind != JsonValueKind.Object ||
            !data[0].TryGetProperty("b64_json", out var b64) || b64.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("이 이미지 API는 b64_json 이미지 1개의 반환이 필요합니다. 반환 URL은 다운로드하지 않습니다.");
        var encoded = b64.GetString();
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > MaxImageBase64Chars || ContainsToken(encoded, token) || ContainsKnownToken(encoded))
            throw new InvalidOperationException("이미지 응답이 비어 있거나 크기 제한을 초과했거나 인증정보가 포함되었습니다.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new InvalidOperationException("유효한 base64 이미지 응답이 아닙니다."); }
        if (bytes.Length > MaxSelectedImageBytes || ImageBytes.Extension(bytes) is null)
            throw new InvalidOperationException("반환된 데이터는 허용 용량 내 PNG/JPEG 이미지가 아닙니다.");
        if (!string.IsNullOrEmpty(token) && bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(token)) >= 0)
            throw new InvalidOperationException("인증값을 포함한 이미지 데이터는 저장하지 않습니다.");
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    private string ImageModel(ApiConnection entry, string modelId, string prompt, string? token)
    {
        var model = ModelReference.ValidateRawModel(modelId);
        if (NetworkGuard.IsLoopback(new Uri(entry.BaseUrl)) && IsCloudAlias(model))
            throw new InvalidOperationException("로컬 연결에서 클라우드 위임 모델은 지원되지 않습니다.");
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaxImagePromptChars)
            throw new ArgumentException("이미지 프롬프트를 1~4,000자로 입력하세요.");
        if (ContainsToken(model, token) || ContainsToken(prompt, token) || ContainsKnownToken(model) || ContainsKnownToken(prompt))
            throw new InvalidOperationException("인증값을 모델 이름이나 프롬프트에 넣지 마세요.");
        return model;
    }
}

/// <summary>Basic bounded format checks without decoding or executing the image.</summary>
internal static class ImageBytes
{
    internal static string? Extension(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        ReadOnlySpan<byte> ihdr = new byte[] { 0, 0, 0, 13, 73, 72, 68, 82 };
        ReadOnlySpan<byte> iend = new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 };
        if (data.Length >= 45 && data.StartsWith(png) && data[8..].StartsWith(ihdr) && data.EndsWith(iend))
            return ".png";
        if (data.Length >= 8 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff &&
            data[^2] == 0xff && data[^1] == 0xd9)
            return ".jpg";
        return null;
    }
}
