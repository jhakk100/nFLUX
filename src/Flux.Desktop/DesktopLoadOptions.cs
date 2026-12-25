using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flux.Core.Connections;

namespace Flux.Desktop;

internal sealed record ManagedModelOptions(int ContextSize = 4096,string? ReasoningEffort = null,
    int? MaxTokens = null,long? MaxModelBytes = null)
{
    public ManagedEngineConfig ToConfig(ManagedEngineKind kind,string executablePath,string model)
    {
        if (ContextSize is not (4096 or 8192 or 16384) || MaxTokens is < 128 or > 4096 ||
            MaxTokens >= ContextSize || MaxModelBytes is <= 0 ||
            (kind != ManagedEngineKind.LlamaCpp && MaxModelBytes.HasValue) ||
            ReasoningEffort is not (null or "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
            throw new ArgumentException();
        return new(kind,executablePath,model,ContextSize,ReasoningEffort,MaxTokens);
    }
}

// Store per-model settings only; never persist the executable, absolute path or session ID.
internal sealed class ManagedModelDefaults(string path)
{
    private static string Key(ManagedEngineKind kind,string model)
    {
        var id = kind == ManagedEngineKind.LlamaCpp && OperatingSystem.IsWindows() ? model.ToUpperInvariant() : model;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}/{id}")));
    }

    private Dictionary<string,ManagedModelOptions> Read()
    {
        if (!File.Exists(path)) return new();
        if (new FileInfo(path).Length > 1024*1024) throw new InvalidDataException();
        return JsonSerializer.Deserialize<Dictionary<string,ManagedModelOptions>>(File.ReadAllText(path)) ??
            throw new InvalidDataException();
    }

    public ManagedModelOptions? Get(ManagedEngineKind kind,string model) => Read().GetValueOrDefault(Key(kind,model));
    public void Set(ManagedEngineKind kind,string model,ManagedModelOptions? value)
    {
        var settings = Read();
        var key = Key(kind,model);
        if (value == null) settings.Remove(key);
        else
        {
            value.ToConfig(kind,"",model);
            settings[key] = value;
        }
        if (settings.Count > 2048) throw new InvalidDataException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(settings));
        File.Move(temp,path,true);
    }
}
