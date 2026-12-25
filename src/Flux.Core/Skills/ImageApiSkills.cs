using Flux.Core.Connections;

namespace Flux.Core.Skills;

/// <summary>Explicit user-approved PNG/JPEG file to a selected registered vision provider.</summary>
public sealed class ImageDescribeAiSkill(ApiConnectionRegistry registry) : IFluxSkill
{
    public SkillInfo Info { get; } = new("image.describe.ai", "AI 사진 설명",
        "사용자가 선택한 PNG/JPEG 사진 1장을 지정된 모델 API에 보내 실제 설명을 받습니다.",
        SkillRisk.ExternalService, true, "호환되는 등록 비전 API, 선택 사진 및 목적지 확인, 명시적 전송 승인");

    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken cancellationToken)
    {
        if (request.SkillId != Info.Id || !request.UserApproved)
            return new(false, "사진과 등록 API 목적지를 확인하고 직접 사진 전송을 승인해야 합니다.");
        if (!ImageSkillArguments.Connection(request, out var id, out var model) ||
            !request.Arguments.TryGetValue("path", out var path) || !Path.IsPathFullyQualified(path))
            return new(false, "등록 API, 모델 ID, 직접 선택한 절대 사진 경로를 지정하세요.");
        var prompt = request.Arguments.TryGetValue("prompt", out var p) && !string.IsNullOrWhiteSpace(p)
            ? p.Trim() : "이 사진의 실제 모습과 특징을 한국어로 설명하세요. 추측은 구분하세요.";
        if (prompt.Length > 4000) return new(false, "이미지 프롬프트는 최대 4,000자입니다.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg")) return new(false, "PNG/JPEG 사진만 지원합니다.");
            var attr = File.GetAttributes(path);
            if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return new(false, "일반 PNG/JPEG 파일을 직접 선택하세요. 심볼릭 링크와 폴더는 지원하지 않습니다.");
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length is < 1 or > ApiConnectionRegistry.MaxSelectedImageBytes)
                return new(false, "사진 1장의 최대 크기는 4 MiB입니다.");
            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (input.Length != bytes.Length) return new(false, "사진이 읽는 중 변경되었습니다. 다시 선택하세요.");
            var kind = ImageBytes.Extension(bytes);
            if (kind == null || (kind == ".png") != (ext == ".png"))
                return new(false, "선택한 파일의 실제 PNG/JPEG 서명과 확장자가 일치하지 않습니다.");
            var text = await registry.DescribeImageAsync(id, model, prompt, bytes,
                kind == ".png" ? "image/png" : "image/jpeg", cancellationToken).ConfigureAwait(false);
            return new(true, "등록 비전 API의 실제 이미지 설명 (외부 응답이며 검증된 사실이 아님)\n\n" + text);
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { return new(false, "선택한 사진을 읽을 권한이 없습니다."); }
        catch (IOException) { return new(false, "선택한 사진을 읽을 수 없습니다."); }
        catch (TimeoutException) { return new(false, "등록 비전 API의 응답 시간이 초과되었습니다."); }
        catch (ArgumentException ex) { return new(false, ex.Message); }
        catch (InvalidOperationException ex) { return new(false, ex.Message); }
    }
}

/// <summary>Explicit user-approved generation with a registered API; accepts only a bounded embedded image.</summary>
public sealed class ImageGenerateAiSkill : IFluxSkill
{
    private readonly ApiConnectionRegistry _registry;
    private readonly string _stage;
    public SkillInfo Info { get; } = new("image.generate.ai", "AI 이미지 생성",
        "등록 이미지 API에서 실제 PNG/JPEG 1개를 받아 앱의 개인 준비 폴더에 저장합니다. URL 다운로드와 프로젝트 덮어쓰기는 하지 않습니다.",
        SkillRisk.ExternalService, true, "호환되는 등록 이미지 생성 API, 프롬프트 및 목적지 확인, 명시적 전송 승인");

    public ImageGenerateAiSkill(ApiConnectionRegistry registry, string? stagingDirectory = null)
    {
        _registry = registry;
        _stage = Path.GetFullPath(stagingDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "skill-staging"));
    }

    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken cancellationToken)
    {
        if (request.SkillId != Info.Id || !request.UserApproved)
            return new(false, "등록 이미지 API 목적지와 프롬프트를 직접 확인하고 전송을 승인해야 합니다.");
        if (!ImageSkillArguments.Connection(request, out var id, out var model) ||
            !request.Arguments.TryGetValue("prompt", out var prompt) || string.IsNullOrWhiteSpace(prompt) || prompt.Length > 4000)
            return new(false, "등록 API, 모델 ID와 1~4,000자의 이미지 프롬프트를 지정하세요.");
        var size = request.Arguments.TryGetValue("size", out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : "1024x1024";
        string? created = null;
        try
        {
            var bytes = await _registry.GenerateImageAsync(id, model, prompt.Trim(), size, cancellationToken).ConfigureAwait(false);
            var extension = ImageBytes.Extension(bytes);
            if (extension is null) return new(false, "등록 이미지 API의 결과가 지원되는 이미지 형식이 아닙니다.");
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_stage);
            if ((File.GetAttributes(_stage) & FileAttributes.ReparsePoint) != 0)
                return new(false, "개인 준비 폴더 경로가 연결 폴더입니다.");
            var candidate = Path.Combine(_stage, "generated-" + Guid.NewGuid().ToString("N") + extension);
            await using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 8192, FileOptions.Asynchronous))
            {
                created = candidate;
                await output.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = new SkillResult(true, "등록 이미지 API에서 실제 이미지 1개를 받았습니다. 앱의 개인 준비 폴더에 저장했으며 프로젝트 파일은 수정하지 않았습니다.", candidate);
            created = null; // Completed staging result; preserve it for user's later explicit export.
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { return new(false, "이미지를 개인 준비 폴더에 저장할 권한이 없습니다."); }
        catch (IOException) { return new(false, "이미지를 개인 준비 폴더에 저장하는 중 오류가 발생했습니다."); }
        catch (TimeoutException) { return new(false, "등록 이미지 API의 응답 시간이 초과되었습니다."); }
        catch (ArgumentException ex) { return new(false, ex.Message); }
        catch (InvalidOperationException ex) { return new(false, ex.Message); }
        finally
        {
            // Only remove the unique incomplete file created by this invocation.
            if (created != null)
            {
                try { File.Delete(created); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

internal static class ImageSkillArguments
{
    internal static bool Connection(SkillRequest request, out Guid id, out string model)
    {
        id = Guid.Empty; model = "";
        if (!request.Arguments.TryGetValue("connectionId", out var connection) || !Guid.TryParse(connection, out id)
            || id == Guid.Empty || !request.Arguments.TryGetValue("modelId", out var raw) || string.IsNullOrWhiteSpace(raw))
            return false;
        model = raw.Trim();
        return true;
    }
}
