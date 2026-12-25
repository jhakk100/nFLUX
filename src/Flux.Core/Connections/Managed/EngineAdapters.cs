using Flux.Core.Connections.Flm;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flux.Core.Connections;

public enum ManagedEngineKind { LlamaCpp, Flm, MlxLm }

public sealed record ManagedEngineConfig(ManagedEngineKind Kind, string ExecutablePath, string Model,
    int ContextSize = 4096, string? ReasoningEffort = null, int? MaxTokens = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal Func<string, CancellationToken, FlmLaunchGuard>? AcquireFlm { get; init; }

    public override string ToString() => $"ManagedEngineConfig({Kind}, context={ContextSize})";
}

public sealed record ManagedEngineInfo(ManagedEngineKind Kind, string ModelId, string RoomModel, int Port)
{
    /// <summary>Known owned-engine request seed capability; not a reproducibility guarantee.</summary>
    public bool SupportsRequestSeed { get; init; }
}

internal abstract class EngineAdapter
{
    internal abstract string ModelId { get; }
    internal abstract string ReadyPath { get; }
    internal abstract bool IsReady(JsonElement root);
    internal abstract ProcessStartInfo Server(int port);
    protected readonly string Executable;
    protected readonly string Context;

    protected EngineAdapter(ManagedEngineConfig config, string executableName)
    {
        if (config.ContextSize is not (4096 or 8192 or 16384))
            throw new ArgumentException("컨텍스트는 4096, 8192, 16384 중에서 선택하세요.");
        Context = config.ContextSize.ToString(CultureInfo.InvariantCulture);
        Executable = LocalFile(config.ExecutablePath);
        if (!Path.GetFileName(Executable).Equals(executableName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("선택한 엔진의 공식 실행 파일을 지정하세요.");
        using var file = File.OpenRead(Executable);
        Span<byte> header = stackalloc byte[4];
        file.ReadExactly(header);
        var native = executableName.EndsWith(".exe", StringComparison.Ordinal)
            ? header[..2].SequenceEqual("MZ"u8)
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header) is
                0xcffaedfe or 0xcafebabe or 0xcafebabf;
        if (!native) throw new ArgumentException("엔진 실행 파일 형식을 확인하세요.");
    }

    internal static EngineAdapter Create(ManagedEngineConfig config, bool windows, bool mac, bool macArm64 = false) => config.Kind switch
    {
        ManagedEngineKind.LlamaCpp when windows || mac => new LlamaCppAdapter(config, windows),
        ManagedEngineKind.Flm when windows => new FlmAdapter(config),
        ManagedEngineKind.MlxLm when mac && macArm64 => new MlxLmAdapter(config),
        _ => throw new PlatformNotSupportedException("llama.cpp는 Windows와 macOS, FLM은 Windows NPU에서 지원합니다.")
    };

    protected static string LocalFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && path.AsSpan(2).Contains(':')))
            throw new ArgumentException("로컬 파일의 절대 경로를 선택하세요.");
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsMacOS() && (full.StartsWith("/Volumes/", StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith("/Network/", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Mac의 기본 로컬 드라이브에서 선택하세요.");
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new ArgumentException("내장 로컬 드라이브의 파일을 선택하세요.");
        var file = new FileInfo(full);
        if (!file.Exists || file.Length == 0)
            throw new ArgumentException("선택한 로컬 파일을 찾을 수 없습니다.");
        for (FileSystemInfo? item = file; item != null; item = item is FileInfo f ? f.Directory : ((DirectoryInfo)item).Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("바로가기나 링크 대신 원본 파일을 선택하세요.");
        return full;
    }

    protected ProcessStartInfo Command(params string[] args)
    {
        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(Executable)!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Do not inherit server presets, proxy, logging, model download credentials or app secrets.
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "SystemDrive", "PATH", "HOME", "USERPROFILE",
            "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "TEMP", "TMP", "TMPDIR", "ProgramFiles", "XILINX_XRT" })
            if (Environment.GetEnvironmentVariable(name) is string value) start.Environment[name] = value;
        if (this is FlmAdapter) start.Environment["FLM_DISABLE_UPDATE_CHECK"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    protected static bool Matches(JsonElement row, string key, string id) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String && field.ValueEquals(id);
}

internal sealed class LlamaCppAdapter : EngineAdapter
{
    private readonly string _gguf;
    internal override string ModelId { get; } = "nflux-" + Guid.NewGuid().ToString("N");
    internal override string ReadyPath => "/v1/models";

    internal LlamaCppAdapter(ManagedEngineConfig config, bool windows)
        : base(config, windows ? "llama-server.exe" : "llama-server")
    {
        _gguf = LocalFile(config.Model);
        if (!Path.GetExtension(_gguf).Equals(".gguf", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(Path.GetFileName(_gguf), @"-\d{5}-of-\d{5}\.gguf$", RegexOptions.IgnoreCase))
            throw new ArgumentException("단일 GGUF 파일을 선택하세요.");
        using var stream = File.OpenRead(_gguf);
        Span<byte> magic = stackalloc byte[4];
        stream.ReadExactly(magic);
        if (stream.Length < 24 || !magic.SequenceEqual("GGUF"u8))
            throw new ArgumentException("GGUF 헤더가 올바르지 않습니다.");
    }

    internal override ProcessStartInfo Server(int port) =>
        Command("--model", _gguf, "--alias", ModelId, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
            "--ctx-size", Context, "--parallel", "1", "--offline", "--no-webui", "--no-mmproj", "--log-disable");

    internal override bool IsReady(JsonElement root) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array &&
        rows.EnumerateArray().Any(row => Matches(row, "id", ModelId));
}

internal sealed class FlmAdapter : EngineAdapter
{
    internal override string ModelId { get; }
    internal override string ReadyPath => "/api/ps";

    internal FlmAdapter(ManagedEngineConfig config) : base(config, "flm.exe")
    {
        if (!FlmCatalog.ValidTag(config.Model) || !FlmCatalog.IsNpuTag(config.Model))
            throw new ArgumentException("설치된 FLM NPU 모델의 정확한 로컬 태그를 지정하세요.");
        ModelId = config.Model;
    }

    internal ProcessStartInfo VersionQuery() => Command("version", "--json");
    internal static bool SupportsSeed(byte[] bytes)
    {
        if (bytes.Length is < 2 or > 4096) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count(p => p.NameEquals("version")) != 1 ||
                !root.TryGetProperty("version", out var value) || value.ValueKind != JsonValueKind.String) return false;
            var text = value.GetString();
            return text is { Length: <= 32 } && Regex.IsMatch(text, @"\Av?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z") &&
                System.Version.TryParse(text.TrimStart('v'), out var version) && version >= new Version(1, 0, 11) && version.Major == 1;
        }
        catch (JsonException) { return false; }
    }
    internal ProcessStartInfo Installed() => Command("list", "--json");
    internal ProcessStartInfo Check() => Command("check", ModelId);
    internal override ProcessStartInfo Server(int port) =>
        Command("serve", ModelId, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
            "--ctx-len", Context, "--q-len", "1", "--quiet");

    internal override bool IsReady(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var rows) ||
            rows.ValueKind != JsonValueKind.Array) return false;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !Matches(row, row.TryGetProperty("model", out _) ? "model" : "name", ModelId)) continue;
            static bool OtherDevice(JsonElement obj) => obj.TryGetProperty("device", out var device) &&
                (device.ValueKind != JsonValueKind.String || !string.Equals(device.GetString(), "npu", StringComparison.OrdinalIgnoreCase));
            if (OtherDevice(row) || row.TryGetProperty("details", out var details) &&
                details.ValueKind == JsonValueKind.Object && OtherDevice(details))
                throw new FlmStartupException(FlmStartupStage.Device);
            return true;
        }
        return false;
    }
}
