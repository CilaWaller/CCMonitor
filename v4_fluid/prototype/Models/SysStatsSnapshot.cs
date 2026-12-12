namespace CCMonitor.V4.Prototype.Models;

public sealed class SysStatsSnapshot
{
    public double Cpu { get; init; } = -1;
    public double Mem { get; init; }
    public double Cuda { get; init; } = -1;
    public double Vram { get; init; } = -1;
    public bool HasGpu { get; init; }
    public bool HasCuda { get; init; }
    public DateTime SampledAt { get; init; } = DateTime.Now;

    public static SysStatsSnapshot Unavailable(string? reason = null) => new()
    {
        Cpu = -1,
        Mem = -1,
        Cuda = -1,
        Vram = -1,
        HasGpu = false,
        HasCuda = false,
        Error = reason,
        SampledAt = DateTime.Now,
    };

    public string? Error { get; init; }

    public string CpuText => Cpu < 0 ? "--" : $"{Cpu:0}%";
    public string MemText => Mem < 0 ? "--" : $"{Mem:0}%";
    public string CudaText => (!HasGpu && !HasCuda) || Cuda < 0 ? "不可用" : $"{Cuda:0}%";
    public string VramText => (!HasGpu && !HasCuda) || Vram < 0 ? "不可用" : $"{Vram:0}%";
}
