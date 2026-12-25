using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flux.Core.Connections;

/// <summary>Explicit trusted local Python and complete model folder; no network server or vendored runtime.</summary>
internal sealed class MlxLmAdapter : EngineAdapter
{
    private readonly string _folder;
    internal int ContextLimit { get; }
    internal int OutputLimit { get; }
    internal override string ModelId { get; } = "nflux-mlx-" + Guid.NewGuid().ToString("N");
    internal override string ReadyPath => "/v1/models";
    internal MlxLmAdapter(ManagedEngineConfig config) : base(config, Path.GetFileName(config.ExecutablePath))
    {
        if (!Regex.IsMatch(Path.GetFileName(Executable), @"\Apython(3(\.[0-9]{1,2})?)?\z", RegexOptions.CultureInvariant) ||
            !NativeArm64(Executable))
            throw new ArgumentException("공식 Python ARM64 실행 파일 원본을 선택하세요.");
        if (config.ReasoningEffort is not (null or "none") ||
            config.MaxTokens is int max && (max < 128 || max > 4096 || max >= config.ContextSize))
            throw new ArgumentException("MLX-LM 초기 어댑터는 텍스트 전용, 추론 설정 없음 및 제한된 출력만 지원합니다.");
        _folder = ModelDirectory(config.Model);
        ContextLimit = config.ContextSize;
        OutputLimit = config.MaxTokens ?? 1280;
    }

    internal override ProcessStartInfo Server(int port)
    {
        if (port != 0) throw new ArgumentException("MLX-LM stdio does not listen on a port.");
        var start = Command("-I", "-u", "-c", MlxWorkerScript.Source, _folder, Context, OutputLimit.ToString(CultureInfo.InvariantCulture), ModelId);
        // Keep the selected environment's installed packages; never inherit user-supplied Python path,
        // model registry endpoint, API keys, proxy, or download settings.
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["HF_HUB_OFFLINE"] = "1";
        start.Environment["TRANSFORMERS_OFFLINE"] = "1";
        start.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"] = "1";
        start.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        start.Environment["HF_HUB_DISABLE_PROGRESS_BARS"] = "1";
        start.Environment["MLXLM_USE_MODELSCOPE"] = "False";
        start.Environment["TOKENIZERS_PARALLELISM"] = "false";
        return start;
    }

    internal override bool IsReady(JsonElement root) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array &&
        rows.GetArrayLength() == 1 && Matches(rows[0], "id", ModelId);

    // Thin or fat Mach-O containing an ARM64 image. The selected interpreter/dependencies still
    // require explicit owner trust; magic/CPU fields are not a publisher signature.
    internal static bool NativeArm64(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> first = stackalloc byte[8];
        stream.ReadExactly(first);
        const uint arm64 = 0x0100000c;
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(first);
        if (magic == 0xcffaedfe) return BinaryPrimitives.ReadUInt32LittleEndian(first[4..]) == arm64;
        if (magic is not (0xcafebabe or 0xcafebabf)) return false;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(first[4..]);
        if (count is < 1 or > 32) return false;
        int entrySize = magic == 0xcafebabe ? 20 : 32;
        Span<byte> row = stackalloc byte[32];
        for (int i = 0; i < count; ++i)
        {
            stream.ReadExactly(row[..entrySize]);
            if (BinaryPrimitives.ReadUInt32BigEndian(row) == arm64) return true;
        }
        return false;
    }

    internal static string ModelDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Length > 2048 || path.Any(char.IsControl) ||
            path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("로컬 MLX 모델 폴더를 선택하세요.");
        var full = Path.GetFullPath(path);
        if (full.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase) || full.StartsWith("/Network/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("로컬 내부 드라이브 모델만 지원합니다.");
        var dir = new DirectoryInfo(full);
        for (var current = dir; current != null; current = current.Parent)
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("심볼릭 링크 대신 완전한 로컬 모델 폴더를 선택하세요.");
        var files = dir.EnumerateFileSystemInfos().Take(513).ToArray();
        if (files.Length > 512 || files.Any(f => f is not FileInfo || (f.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new ArgumentException("평면 모델 파일 폴더만 지원합니다.");
        foreach (var file in files.Cast<FileInfo>())
        {
            var name = file.Name;
            if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_.-]{1,180}\z") || name.Contains("..", StringComparison.Ordinal) ||
                !SafeFileName(name))
                throw new ArgumentException("사용자 정의 코드나 비표준 모델 파일은 지원하지 않습니다.");
        }
        using var cfg = ReadJson(Path.Combine(full, "config.json"), 1024 * 1024);
        if (!cfg.RootElement.TryGetProperty("model_type", out var modelType) || modelType.ValueKind != JsonValueKind.String ||
            !Regex.IsMatch(modelType.GetString()!, @"\A[a-z0-9_]{1,80}\z") || HasCustomCode(cfg.RootElement))
            throw new ArgumentException("지원되는 MLX 모델 구성을 선택하세요.");
        using var tokenizer = ReadJson(Path.Combine(full, "tokenizer_config.json"), 8 * 1024 * 1024);
        if (HasCustomCode(tokenizer.RootElement) || !files.Any(f => f.Name is "tokenizer.json" or "tokenizer.model" or "tiktoken.model"))
            throw new ArgumentException("커스텀 코드가 없는 완전한 토크나이저를 선택하세요.");
        var weights = files.Cast<FileInfo>().Where(f => f.Extension == ".safetensors").ToArray();
        if (!weights.Any(w => w.Name.StartsWith("model", StringComparison.Ordinal)) || weights.Any(w => !SafeTensor(w.FullName)))
            throw new ArgumentException("유효한 safetensors 모델을 선택하세요.");
        var index = Path.Combine(full, "model.safetensors.index.json");
        if (File.Exists(index))
        {
            using var map = ReadJson(index, 16 * 1024 * 1024);
            if (!map.RootElement.TryGetProperty("weight_map", out var rows) || rows.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("모델 인덱스를 확인하세요.");
            var names = weights.Select(w => w.Name).ToHashSet(StringComparer.Ordinal);
            if (!rows.EnumerateObject().Any() || rows.EnumerateObject().Any(r => r.Value.ValueKind != JsonValueKind.String ||
                !names.Contains(r.Value.GetString()!)))
                throw new ArgumentException("로컬 모델 조각이 모두 필요합니다.");
        }
        return full;
    }

    private static bool SafeFileName(string name) => name is "LICENSE" or ".gitattributes" ||
        Path.GetExtension(name) is ".json" or ".safetensors" or ".model" or ".tiktoken" or ".txt" or ".jinja" or ".md";

    private static JsonDocument ReadJson(string path, long limit)
    {
        using var stream = File.OpenRead(LocalFile(path));
        if (stream.Length > limit) throw new InvalidDataException();
        return JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static bool HasCustomCode(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
            return root.EnumerateObject().Any(p => p.Name is "auto_map" or "model_file" or "custom_pipelines" or "custom_code" or
                "chat_template_type" or "tool_parser_type" || (p.NameEquals("trust_remote_code") && p.Value.ValueKind != JsonValueKind.False) ||
                HasCustomCode(p.Value));
        return root.ValueKind == JsonValueKind.Array && root.EnumerateArray().Any(HasCustomCode);
    }

    private static bool SafeTensor(string path)
    {
        using var stream = File.OpenRead(LocalFile(path));
        Span<byte> length = stackalloc byte[8];
        stream.ReadExactly(length);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(length);
        if (size < 2 || size > 16 * 1024 * 1024 || size >= (ulong)(stream.Length - 8)) return false;
        byte[] json = new byte[(int)size];
        stream.ReadExactly(json);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.EnumerateObject().Any();
    }
}
