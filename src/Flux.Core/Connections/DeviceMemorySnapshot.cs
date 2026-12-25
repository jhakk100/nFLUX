using System.Runtime.InteropServices;

namespace Flux.Core.Connections;

/// <summary>Read-only aggregate OS memory sample. Shared GPU memory is never added to RAM.</summary>
public sealed record DeviceMemorySnapshot(long? TotalBytes, long? AvailableBytes,
    bool UnifiedMemory = false, long? DedicatedGpuBytes = null,
    bool AvailableIsEstimate = false, long? AvailableDedicatedGpuBytes = null)
{
    public static DeviceMemorySnapshot Read()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref memory))
                {
                    var (total,free) = DedicatedCapacity();
                    return new(memory.Total,memory.Available, DedicatedGpuBytes:total, AvailableDedicatedGpuBytes:free);
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                nuint bytes = 8;
                var host = Host.Value;
                if (sysctlbyname("hw.memsize",out var total,ref bytes,IntPtr.Zero,0) == 0)
                {
                    var stats = new uint[64];
                    uint count = (uint)stats.Length;
                    // HOST_VM_INFO64 reports free, active, inactive and wired page counts first.
                    long? available = host_statistics64(host,4,stats,ref count) == 0 && count >= 4
                        ? Math.Min(total,((long)stats[0]+stats[2])*Environment.SystemPageSize) : null;
                    return new(total,available,RuntimeInformation.ProcessArchitecture == Architecture.Arm64,AvailableIsEstimate:true);
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                var rows = File.ReadLines("/proc/meminfo").Take(16).ToArray();
                long? Value(string key) => long.TryParse(rows.FirstOrDefault(x => x.StartsWith(key,StringComparison.Ordinal))?
                    .Split(' ',StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1),out var kib) ? kib*1024 : null;
                return new(Value("MemTotal:"),Value("MemAvailable:"),AvailableIsEstimate:true);
            }
        }
        catch { /* OS counters can be unavailable in sandboxed sessions. */ }
        return new(null,null);
    }

    // Match counters for the same adapter. Never sum adapters, shared GPU memory or NPU limits.
    private static (long? Total,long? Free) DedicatedCapacity()
    {
        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null,UIntPtr.Zero,out query) != 0 ||
                PdhAddEnglishCounterW(query,@"\GPU Adapter Memory(*)\Dedicated Limit",UIntPtr.Zero,out var limits) != 0 ||
                PdhAddEnglishCounterW(query,@"\GPU Adapter Memory(*)\Dedicated Usage",UIntPtr.Zero,out var usage) != 0 ||
                PdhCollectQueryData(query) != 0) return (null,null);
            var used = Values(usage);
            long? capacity = null, free = null;
            foreach (var (adapter,total) in Values(limits))
            {
                if (total <= 0 || !used.TryGetValue(adapter,out var value) || value < 0 || value > total) continue;
                if (free == null || total-value > free) (capacity,free) = (total,total-value);
            }
            return (capacity,free);
        }
        catch { return (null,null); }
        finally { if (query != IntPtr.Zero) PdhCloseQuery(query); }
    }

    private static Dictionary<string,long> Values(IntPtr counter)
    {
        var values = new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        const uint format = 0x400 | 0x1000; // PDH_FMT_LARGE | PDH_FMT_NOSCALE
        uint bytes = 0;
        PdhGetFormattedCounterArrayW(counter,format,ref bytes,out _,IntPtr.Zero);
        if (bytes is 0 or > 1048576) return values;
        var buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter,format,ref bytes,out var count,buffer) != 0) return values;
            int stride = Marshal.SizeOf<CounterItem>();
            if (count > bytes / stride) return values;
            for (int i=0; i<count; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(buffer + stride*i);
                if (item.Status is 0 or 1 && Marshal.PtrToStringUni(item.Name) is string name &&
                    name.StartsWith("luid_",StringComparison.OrdinalIgnoreCase)) values[name] = item.Value;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return values;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length,Load;
        internal long Total,Available,TotalPage,FreePage,TotalVirtual,FreeVirtual,Extended;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { internal IntPtr Name; internal int Status; internal long Value; }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("pdh.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern uint PdhOpenQueryW(string? source,UIntPtr user,out IntPtr query);
    [DllImport("pdh.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern uint PdhAddEnglishCounterW(IntPtr query,string path,UIntPtr user,out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll",ExactSpelling=true)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter,uint format,ref uint bytes,out uint count,IntPtr data);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    [DllImport(LibSystem)] private static extern int sysctlbyname(string name,out long value,ref nuint length,IntPtr input,nuint size);
    [DllImport(LibSystem)] private static extern uint mach_host_self();
    private static readonly Lazy<uint> Host = new(mach_host_self);
    [DllImport(LibSystem)] private static extern int host_statistics64(uint host,int flavor,[Out] uint[] stats,ref uint count);
}
