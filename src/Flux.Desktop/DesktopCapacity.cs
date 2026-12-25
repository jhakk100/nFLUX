namespace Flux.Desktop;

// Desktop fit estimator shares the read-only OS sample with remote hosts.
// No background sampling, command execution or driver installation.
public enum MemoryPressure { Unknown, Normal, Warning, Critical }
public sealed record HardwareCapacity(long? TotalBytes, long? AvailableBytes,
    bool UnifiedMemory = false, MemoryPressure Pressure = MemoryPressure.Unknown,
    long? DedicatedGpuBytes = null, long? SharedGpuBytes = null, long? NpuBytes = null,
    bool AvailableIsEstimate = false, long? AvailableDedicatedGpuBytes = null)
{
    public long? Combined => AvailableBytes is long ram
        ? ram + (UnifiedMemory ? 0 : AvailableDedicatedGpuBytes.GetValueOrDefault()) : null;

    public static HardwareCapacity Read()
    {
        var sample = Flux.Core.Connections.DeviceMemorySnapshot.Read();
        return new(sample.TotalBytes, sample.AvailableBytes, sample.UnifiedMemory,
            DedicatedGpuBytes: sample.DedicatedGpuBytes, AvailableIsEstimate: sample.AvailableIsEstimate,
            AvailableDedicatedGpuBytes: sample.AvailableDedicatedGpuBytes);
    }
}

internal enum ModelFit { Likely, Caution, TooLarge, Unknown }
internal enum Placement { Unknown, Gpu, Split, Cpu, Unified }
internal sealed record ModelFitEstimate(ModelFit Fit,long? RequiredBytes,Placement Placement);
internal static class FitEstimator
{
    internal static ModelFitEstimate Estimate(HardwareCapacity hardware,long? weights,int contextSize = 4096)
    {
        if (weights is not > 0 || hardware.Combined is not long budget)
            return new(ModelFit.Unknown,null,Placement.Unknown);
        // Conservative working allowance, not a claim about an unknown architecture's KV cache.
        long working = checked(weights.Value + weights.Value / 8 + (long)contextSize * 256 * 1024);
        long reserve = Math.Max(1L << 30,hardware.TotalBytes.GetValueOrDefault() / 20);
        if (working > budget - reserve || hardware.Pressure == MemoryPressure.Critical)
            return new(ModelFit.TooLarge,working,Placement.Unknown);
        var placement = hardware.UnifiedMemory ? Placement.Unified :
            hardware.AvailableDedicatedGpuBytes is not > 0 ? Placement.Cpu :
            working <= hardware.AvailableDedicatedGpuBytes ? Placement.Gpu : Placement.Split;
        return new(ModelFit.Caution,working,placement);
    }
}
