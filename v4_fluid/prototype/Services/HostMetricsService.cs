using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>Host-side metrics that ccm_sysmon does not expose (GPU / network / disk / thermal).
/// Everything here is a real Windows counter or Win32 query — no synthetic values.</summary>
public sealed record HostMetrics
{
    public double GpuPercent { get; init; } = double.NaN;
    /// <summary>Which PDH engine produced GpuPercent (3D normally; Compute/Video when the GPU has no 3D counter).</summary>
    public string GpuEngine { get; init; } = string.Empty;
    public double VramBytes { get; init; } = double.NaN;

    /// <summary>NVIDIA runtime present (nvml.dll) — v2 only shows CUDA / VRAM columns then.</summary>
    public static bool HasNvidia { get; } = ProbeNvidia();

    private static bool ProbeNvidia()
    {
        try
        {
            if (System.IO.File.Exists(System.IO.Path.Combine(Environment.SystemDirectory, "nvml.dll"))) return true;
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return System.IO.File.Exists(System.IO.Path.Combine(programFiles, @"NVIDIA Corporation\NVSMI\nvml.dll"))
                || System.IO.File.Exists(System.IO.Path.Combine(programFiles, @"NVIDIA Corporation\NVIDIA app\nvml.dll"));
        }
        catch
        {
            return false;
        }
    }
    public double NetUpBytesPerSec { get; init; } = double.NaN;
    public double NetDownBytesPerSec { get; init; } = double.NaN;
    public string NetAdapter { get; init; } = string.Empty;
    public double DiskReadBytesPerSec { get; init; } = double.NaN;
    public double DiskWriteBytesPerSec { get; init; } = double.NaN;
    public double ThermalCelsius { get; init; } = double.NaN;
    public int Threads { get; init; } = -1;
    public uint CpuCurrentMhz { get; init; }
    public uint CpuMaxMhz { get; init; }
    public ulong MemTotalBytes { get; init; }
    public ulong MemAvailBytes { get; init; }
}

/// <summary>
/// PDH (Performance Data Helper) based sampler. Same counters Task Manager and
/// LibreHardwareMonitor-style tools fall back to; no vendor SDK, no driver install.
/// </summary>
public static class HostMetricsService
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;
    private const uint PDH_NO_DATA = 0x800007D5;

    private static IntPtr _query;
    private static readonly object SampleLock = new();
    private static readonly Dictionary<string, IntPtr> Counters = new();
    private static bool _initialised;
    private static bool _failed;

    // Three independent 1–2 s callers (taskbar bar, performance page, saver
    // overlay) share one PDH query. Without a TTL every caller forced a full
    // PdhCollectQueryData — and the GPU Engine path enumerates every engine
    // instance each time. 500 ms collapses the overlap and still keeps the
    // numbers visually live.
    private const int CacheTtlMs = 500;
    private static HostMetrics? _cached;
    private static DateTime _cachedAtUtc;
    private static bool _cachedIncludesGpu;

    private static readonly string[] BaseCounterPaths =
    {
        @"\Network Interface(*)\Bytes Received/sec",
        @"\Network Interface(*)\Bytes Sent/sec",
        @"\PhysicalDisk(_Total)\Disk Read Bytes/sec",
        @"\PhysicalDisk(_Total)\Disk Write Bytes/sec",
        @"\Thermal Zone Information(*)\Temperature",
    };

    private static readonly string[] GpuCounterPaths =
    {
        @"\GPU Engine(*)\Utilization Percentage",
        @"\GPU Adapter Memory(*)\Dedicated Usage",
        @"\GPU Adapter Memory(*)\Shared Usage",
    };

    /// <summary>
    /// includeGpu=false 时不注册 GPU Engine 计数器：GPU Engine 的实例数量
    /// 会随进程/引擎增长，PdhCollectQueryData 每次都要枚举全部实例，是这条
    /// 采样链里最贵的一段。core 已经提供 CUDA 百分比时（本机即如此），
    /// 性能页和悬浮条都不需要再走 PDH 的 GPU 路径。
    /// </summary>
    public static HostMetrics Sample(bool includeGpu = true)
    {
        // PDH query 和 Counters 字典都是进程级共享状态；悬浮条 2 s 定时器
        // 与性能页 1 s 采样会并发调用，必须串行化。
        lock (SampleLock)
        {
            var now = DateTime.UtcNow;
            // A caller that does not need GPU may reuse a GPU-inclusive sample
            // (the expensive part is already paid); the reverse is not true.
            if (_cached is not null
                && (now - _cachedAtUtc).TotalMilliseconds < CacheTtlMs
                && (_cachedIncludesGpu || !includeGpu))
            {
                return _cached;
            }

            var sample = SampleLocked(includeGpu);
            _cached = sample;
            _cachedAtUtc = now;
            _cachedIncludesGpu = includeGpu;
            return sample;
        }
    }

    private static HostMetrics SampleLocked(bool includeGpu)
    {
        var metrics = new HostMetrics
        {
            Threads = ReadThreadCount(),
            CpuCurrentMhz = ReadCurrentMhz(),
            CpuMaxMhz = ReadMaxMhz(),
        };

        var mem = ReadMemory();

        // PDH 的 PdhCollectQueryData 会刷新这个 query 下的**所有**计数器。
        // 以前每个 Single()/SumArray() 内部都调用一次 Collect()，一次 Sample
        // 要收 8 次（GPU 引擎枚举尤其贵）。这里先把所有计数器注册好，
        // 只 Collect 一次，再逐个格式化读取。
        PrepareCounters(includeGpu);
        Collect();

        var gpu = includeGpu ? GpuEngineNoCollect() : (Percent: double.NaN, Engine: string.Empty);

        metrics = new HostMetrics
        {
            GpuPercent = gpu.Percent,
            GpuEngine = gpu.Engine,
            VramBytes = includeGpu ? SumArrayNoCollect(@"\GPU Adapter Memory(*)\Dedicated Usage", null) : double.NaN,
            NetDownBytesPerSec = SumArrayNoCollect(@"\Network Interface(*)\Bytes Received/sec", IsRealAdapter),
            NetUpBytesPerSec = SumArrayNoCollect(@"\Network Interface(*)\Bytes Sent/sec", IsRealAdapter),
            NetAdapter = FirstInstanceNameNoCollect(@"\Network Interface(*)\Bytes Received/sec", IsRealAdapter),
            DiskReadBytesPerSec = SingleNoCollect(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec"),
            DiskWriteBytesPerSec = SingleNoCollect(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec"),
            ThermalCelsius = ThermalNoCollect(),
            Threads = metrics.Threads,
            CpuCurrentMhz = metrics.CpuCurrentMhz,
            CpuMaxMhz = metrics.CpuMaxMhz,
            MemTotalBytes = mem.total,
            MemAvailBytes = mem.avail,
        };

        return metrics;
    }

    private static void PrepareCounters(bool includeGpu)
    {
        foreach (var path in BaseCounterPaths)
        {
            // GetCounter 会缓存失败的路径（IntPtr.Zero），不会每次重试。
            GetCounter(path);
        }

        if (!includeGpu) return;
        foreach (var path in GpuCounterPaths)
        {
            GetCounter(path);
        }
    }

    // ------------------------------- PDH -------------------------------

    private static bool EnsureQuery()
    {
        if (_failed) return false;
        if (_initialised) return true;

        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
            {
                _failed = true;
                return false;
            }

            _initialised = true;
            // first collection has no rate baseline; the UI samples again shortly after
            PdhCollectQueryData(_query);
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("HostMetricsService.EnsureQuery", ex);
            _failed = true;
            return false;
        }
    }

    private static IntPtr GetCounter(string path)
    {
        if (Counters.TryGetValue(path, out var existing)) return existing;
        if (!EnsureQuery()) return IntPtr.Zero;
        if (PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out var handle) != 0 || handle == IntPtr.Zero)
        {
            Counters[path] = IntPtr.Zero;
            return IntPtr.Zero;
        }

        Counters[path] = handle;
        return handle;
    }

    private static void Collect()
    {
        if (EnsureQuery()) PdhCollectQueryData(_query);
    }

    private static double SingleNoCollect(string path)
    {
        var handle = GetCounter(path);
        if (handle == IntPtr.Zero) return double.NaN;

        PDH_FMT_COUNTERVALUE value;
        if (PdhGetFormattedCounterValue(handle, PDH_FMT_DOUBLE, out _, out value) != 0)
        {
            return double.NaN;
        }

        return value.doubleValue;
    }

    private static double SumArrayNoCollect(string path, Func<string, bool>? filter)
    {
        var handle = GetCounter(path);
        if (handle == IntPtr.Zero) return double.NaN;

        uint size = 0;
        uint count = 0;
        var rc = PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, IntPtr.Zero);
        if (rc != PDH_MORE_DATA || size == 0)
        {
            return double.NaN;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, buffer);
            if (rc != 0) return double.NaN;

            double sum = 0;
            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(IntPtr.Add(buffer, (int)(i * itemSize)));
                var name = item.szName == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(item.szName) ?? string.Empty;
                if (filter is not null && !filter(name)) continue;
                if (item.FmtValue.CStatus != 0) continue;
                if (double.IsNaN(item.FmtValue.doubleValue)) continue;
                sum += item.FmtValue.doubleValue;
            }

            return sum;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// 读一条「带实例名」的数组计数器，返回 实例名 → 数值。
    /// 供多显卡探测按 LUID 归组使用；必须在 <see cref="Sample"/> 之后调用
    /// （这里不再触发 PdhCollectQueryData，避免打断速率型计数器）。
    /// </summary>
    internal static Dictionary<string, double> ReadInstanceValues(string path)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var handle = GetCounter(path);
        if (handle == IntPtr.Zero) return result;

        uint size = 0;
        uint count = 0;
        if (PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, IntPtr.Zero) != PDH_MORE_DATA || size == 0)
        {
            return result;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, buffer) != 0) return result;

            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(IntPtr.Add(buffer, (int)(i * itemSize)));
                var name = item.szName == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(item.szName) ?? string.Empty;
                if (name.Length == 0 || item.FmtValue.CStatus != 0 || double.IsNaN(item.FmtValue.doubleValue)) continue;
                result[name] = item.FmtValue.doubleValue;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private static string FirstInstanceNameNoCollect(string path, Func<string, bool>? filter)
    {
        var handle = GetCounter(path);
        if (handle == IntPtr.Zero) return string.Empty;

        uint size = 0, count = 0;
        if (PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, IntPtr.Zero) != PDH_MORE_DATA)
        {
            return string.Empty;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, buffer) != 0) return string.Empty;

            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(IntPtr.Add(buffer, (int)(i * itemSize)));
                var name = item.szName == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(item.szName) ?? string.Empty;
                if (filter is not null && !filter(name)) continue;
                return name;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return string.Empty;
    }

    /// <summary>
    /// Reads GPU Engine once and groups instances by engine type. The old code
    /// summed only engtype_3D; laptops/VM GPUs that expose Compute or Copy but
    /// no 3D engine therefore showed "无 3D 引擎计数" forever. We still prefer
    /// 3D when it exists, otherwise fall back to the busiest engine so the card
    /// stays meaningful on every device.
    /// </summary>
    private static (double Percent, string Engine) GpuEngineNoCollect()
    {
        const string path = @"\GPU Engine(*)\Utilization Percentage";
        var handle = GetCounter(path);
        if (handle == IntPtr.Zero) return (double.NaN, string.Empty);

        uint size = 0;
        uint count = 0;
        var rc = PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, IntPtr.Zero);
        if (rc != PDH_MORE_DATA || size == 0) return (double.NaN, string.Empty);

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = PdhGetFormattedCounterArrayW(handle, PDH_FMT_DOUBLE, out size, out count, buffer);
            if (rc != 0) return (double.NaN, string.Empty);

            var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(
                    IntPtr.Add(buffer, (int)(i * itemSize)));
                if (item.FmtValue.CStatus != 0 || double.IsNaN(item.FmtValue.doubleValue)) continue;

                string name = item.szName == IntPtr.Zero
                    ? string.Empty
                    : Marshal.PtrToStringUni(item.szName) ?? string.Empty;
                string engine = EngineType(name);
                if (engine.Length == 0) continue;
                byEngine[engine] = byEngine.GetValueOrDefault(engine) + item.FmtValue.doubleValue;
            }

            if (byEngine.Count == 0) return (double.NaN, string.Empty);

            if (byEngine.TryGetValue("3D", out var threeD))
                return (Math.Clamp(threeD, 0, 100), "engtype_3D");

            var busiest = byEngine.OrderByDescending(kv => kv.Value).First();
            return (Math.Clamp(busiest.Value, 0, 100), "engtype_" + busiest.Key);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string EngineType(string instanceName)
    {
        const string marker = "engtype_";
        int start = instanceName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return string.Empty;
        start += marker.Length;
        int end = instanceName.IndexOf('_', start);
        string value = end < 0 ? instanceName[start..] : instanceName[start..end];
        return value.Trim();
    }

    private static bool Is3DEngine(string name) =>
        name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase);

    private static bool IsRealAdapter(string name)
    {
        var lower = name.ToLowerInvariant();
        return !lower.Contains("loopback")
               && !lower.Contains("isatap")
               && !lower.Contains("teredo")
               && !lower.Contains("6to4")
               && !lower.Contains("pseudo");
    }

    private static double ThermalNoCollect()
    {
        // Thermal Zone Information exposes temperature in Kelvin on most ACPI boards.
        var value = SumArrayNoCollect(@"\Thermal Zone Information(*)\Temperature", null);
        if (double.IsNaN(value) || value <= 0) return double.NaN;
        var celsius = value > 200 ? value - 273.15 : value;
        return celsius is > 0 and < 150 ? celsius : double.NaN;
    }

    // ----------------------------- Win32 -----------------------------

    private static int ReadThreadCount()
    {
        try
        {
            if (GetPerformanceInfo(out var info, Marshal.SizeOf<PERFORMANCE_INFORMATION>()) == 0) return -1;
            return (int)Math.Min(int.MaxValue, info.ThreadCount);
        }
        catch
        {
            return -1;
        }
    }

    private static PROCESSOR_POWER_INFORMATION? ReadPower(int index)
    {
        try
        {
            var size = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>() * Math.Max(1, Environment.ProcessorCount);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (CallNtPowerInformation(11, IntPtr.Zero, 0, buffer, (uint)size) != 0) return null;
                var items = new PROCESSOR_POWER_INFORMATION[Environment.ProcessorCount];
                for (var i = 0; i < items.Length; i++)
                {
                    items[i] = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(IntPtr.Add(buffer, i * Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>()));
                }

                return items[Math.Min(index, items.Length - 1)];
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
    }

    private static uint ReadCurrentMhz() => ReadPower(0)?.CurrentMhz ?? 0;

    private static uint ReadMaxMhz() => ReadPower(0)?.MaxMhz ?? 0;

    private static (ulong total, ulong avail) ReadMemory()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status) == 0) return (0, 0);
            return (status.ullTotalPhys, status.ullAvailPhys);
        }
        catch
        {
            return (0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public IntPtr CommitTotal;
        public IntPtr CommitLimit;
        public IntPtr CommitPeak;
        public IntPtr PhysicalTotal;
        public IntPtr PhysicalAvailable;
        public IntPtr SystemCache;
        public IntPtr KernelTotal;
        public IntPtr KernelPaged;
        public IntPtr KernelNonpaged;
        public IntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_POWER_INFORMATION
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, out uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("psapi.dll")]
    private static extern int GetPerformanceInfo(out PERFORMANCE_INFORMATION info, int size);

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level, IntPtr input, uint inputSize, IntPtr output, uint outputSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    // ---------------- 每核 CPU 占用 ----------------
    //
    // core 的 sysmon 只给总体 CPU，没有每核数据；这里用 GetSystemTimes 的
    // 差值自己算。每次采样保存上一次的 idle/kernel/user，两次之间求增量。

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME_STRUCT
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64 => ((ulong)High << 32) | Low;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FILETIME_STRUCT idle, out FILETIME_STRUCT kernel, out FILETIME_STRUCT user);

    private static ulong _prevIdle, _prevKernel, _prevUser;
    private static bool _hasPrevSample;

    /// <summary>
    /// 系统整体 CPU 占用（0..100）。首次调用返回 -1（没有基准）。
    /// kernel 时间已包含 idle，所以 busy = (kernel+user) - idle。
    /// </summary>
    public static double SampleSystemCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return -1;
        var i = idle.ToUInt64;
        var k = kernel.ToUInt64;
        var u = user.ToUInt64;

        if (!_hasPrevSample)
        {
            _prevIdle = i; _prevKernel = k; _prevUser = u;
            _hasPrevSample = true;
            return -1;
        }

        var di = i - _prevIdle;
        var dk = k - _prevKernel;
        var du = u - _prevUser;
        _prevIdle = i; _prevKernel = k; _prevUser = u;

        var total = dk + du;           // kernel 已含 idle
        if (total == 0) return -1;
        var busy = total > di ? total - di : 0;
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    // 每个逻辑核的累计时间，用于逐核求差
    private static ulong[]? _corePrevIdle;
    private static ulong[]? _corePrevTotal;

    /// <summary>每核占用（0..100）。需要驱动支持 NtQuerySystemInformation。</summary>
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int infoClass, IntPtr info, int size, out int returned);

    public static double[] SamplePerCoreCpu()
    {
        const int SystemProcessorPerformanceInformation = 8;
        var count = Environment.ProcessorCount;
        var stride = Marshal.SizeOf<PROCESSOR_PERF>();
        var size = stride * count;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQuerySystemInformation(SystemProcessorPerformanceInformation, buf, size, out _) != 0)
                return Array.Empty<double>();

            var idle = new ulong[count];
            var total = new ulong[count];
            for (var n = 0; n < count; n++)
            {
                var p = Marshal.PtrToStructure<PROCESSOR_PERF>(buf + n * stride);
                idle[n] = (ulong)p.IdleTime;
                total[n] = (ulong)(p.KernelTime + p.UserTime);   // kernel 含 idle
            }

            var result = new double[count];
            if (_corePrevIdle is null || _corePrevIdle.Length != count)
            {
                _corePrevIdle = idle;
                _corePrevTotal = total;
                for (var n = 0; n < count; n++) result[n] = -1;
                return result;
            }

            for (var n = 0; n < count; n++)
            {
                var dTotal = total[n] - _corePrevTotal![n];
                var dIdle = idle[n] - _corePrevIdle[n];
                if (dTotal == 0) { result[n] = -1; continue; }
                var busy = dTotal > dIdle ? dTotal - dIdle : 0;
                result[n] = Math.Clamp(busy * 100.0 / dTotal, 0, 100);
            }

            _corePrevIdle = idle;
            _corePrevTotal = total;
            return result;
        }
        catch
        {
            return Array.Empty<double>();
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_PERF
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
    }
}
