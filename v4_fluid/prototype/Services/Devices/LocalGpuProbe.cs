using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Services.Devices;

/// <summary>
/// 本机多显卡探测：nvidia-smi 拿 N 卡（一卡一行），PDH 的
/// \GPU Engine 与 \GPU Adapter Memory 按 LUID 归组拿每张卡的 3D 占用与显存，
/// 注册表补非 N 卡（Intel/AMD 核显）的名字。
/// </summary>
internal static class LocalGpuProbe
{
    private static readonly Regex LuidPattern = new(@"luid_0x([0-9A-Fa-f]+)_0x([0-9A-Fa-f]+)", RegexOptions.Compiled);

    /// <summary>调用前必须已经执行过一次 HostMetricsService.Sample(includeGpu: true)。</summary>
    public static List<GpuMetric> Sample(ulong totalRamBytes)
    {
        var result = new List<GpuMetric>();

        Dictionary<string, double> engine;
        Dictionary<string, double> dedicated;
        Dictionary<string, double> shared;
        try
        {
            engine = HostMetricsService.ReadInstanceValues(@"\GPU Engine(*)\Utilization Percentage");
            dedicated = HostMetricsService.ReadInstanceValues(@"\GPU Adapter Memory(*)\Dedicated Usage");
            shared = HostMetricsService.ReadInstanceValues(@"\GPU Adapter Memory(*)\Shared Usage");
        }
        catch (Exception ex)
        {
            Program.Log("LocalGpuProbe.Pdh", ex);
            engine = new Dictionary<string, double>();
            dedicated = new Dictionary<string, double>();
            shared = new Dictionary<string, double>();
        }

        var threeD = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var anyEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in engine)
        {
            var luid = Luid(name);
            if (luid is null) continue;
            anyEngine[luid] = anyEngine.GetValueOrDefault(luid) + value;
            if (name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
            {
                threeD[luid] = threeD.GetValueOrDefault(luid) + value;
            }
        }

        var ded = ByLuid(dedicated);
        var shr = ByLuid(shared);

        // 汇总成「每个适配器一组」：3D、专用显存、共享显存
        var adapters = new List<(string Luid, double ThreeD, double DedicatedBytes, double SharedBytes)>();
        foreach (var luid in anyEngine.Keys.Union(ded.Keys).Union(shr.Keys))
        {
            var d = ded.GetValueOrDefault(luid);
            var s = shr.GetValueOrDefault(luid);
            var t = threeD.TryGetValue(luid, out var v) ? Math.Clamp(v, 0, 100) : double.NaN;

            // 虚拟显示适配器（GameViewer / Oray IDD / USB 便携屏 / Basic Render）
            // 也会上报 LUID：专用显存 0、共享显存只有几 KB、没有 3D 引擎，
            // 不能当成一张真显卡；真核显至少有几百 MB 共享显存。
            if (d < 1024 * 1024 && s < 32d * 1024 * 1024) continue;
            if (double.IsNaN(t) && d <= 0 && s <= 0) continue;

            adapters.Add((luid, t, d, s));
        }

        // 专用显存大的排在前面：独显在前，核显在后
        adapters.Sort((a, b) => b.DedicatedBytes.CompareTo(a.DedicatedBytes));

        var nvidia = NvidiaQuery.Query();
        var (driver, cuda) = NvidiaQuery.Versions;
        var names = DisplayAdapterNames();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var take = Math.Min(nvidia.Count, adapters.Count);
        for (var i = 0; i < take; i++)
        {
            var n = nvidia[i];
            var a = adapters[i];
            result.Add(new GpuMetric
            {
                HasGpu = true,
                Name = n.Name,
                Kind = GpuKind.Discrete,
                Index = result.Count,
                GpuPercent = a.ThreeD,
                CudaPercent = n.UtilPercent,
                MemUsedMb = n.MemUsedMb,
                MemTotalMb = n.MemTotalMb,
                TempC = n.TempC,
                PowerW = n.PowerW,
                Driver = string.IsNullOrWhiteSpace(n.Driver) ? driver : n.Driver,
                CudaVersion = cuda,
            });
        }

        // N 卡没配上 LUID（PDH 恰好没实例）时，仍按 nvidia-smi 出卡，3D 留空
        for (var i = take; i < nvidia.Count; i++)
        {
            var n = nvidia[i];
            result.Add(new GpuMetric
            {
                HasGpu = true,
                Name = n.Name,
                Kind = GpuKind.Discrete,
                Index = result.Count,
                CudaPercent = n.UtilPercent,
                MemUsedMb = n.MemUsedMb,
                MemTotalMb = n.MemTotalMb,
                TempC = n.TempC,
                PowerW = n.PowerW,
                Driver = string.IsNullOrWhiteSpace(n.Driver) ? driver : n.Driver,
                CudaVersion = cuda,
            });
        }

        // 剩下的适配器 = 核显/其它卡；名字从注册表按序取非 N 卡条目
        var remaining = adapters.Skip(take).ToList();
        var sharedTotalMb = totalRamBytes > 0 ? totalRamBytes / 1024d / 1024d / 2d : double.NaN;
        foreach (var a in remaining)
        {
            var name = NextAdapterName(names, usedNames);
            var integrated = a.DedicatedBytes < 512d * 1024 * 1024
                             || name.Contains("Intel", StringComparison.OrdinalIgnoreCase);
            result.Add(new GpuMetric
            {
                HasGpu = true,
                Name = string.IsNullOrWhiteSpace(name) ? (integrated ? "核显" : "显卡") : name,
                Kind = integrated ? GpuKind.Integrated : GpuKind.Other,
                Index = result.Count,
                GpuPercent = a.ThreeD,
                SharedUsedMb = a.SharedBytes > 0 ? a.SharedBytes / 1024d / 1024d : double.NaN,
                SharedTotalMb = integrated ? sharedTotalMb : double.NaN,
                Driver = DisplayAdapterDriver(name),
            });
        }

        // 完全没有 PDH 数据但注册表有显卡：至少把「有几张卡」显示出来
        if (result.Count == 0)
        {
            foreach (var (adapterName, adapterDriver) in names)
            {
                var integrated = adapterName.Contains("Intel", StringComparison.OrdinalIgnoreCase)
                                 || adapterName.Contains("Vega", StringComparison.OrdinalIgnoreCase)
                                 || adapterName.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase);
                result.Add(new GpuMetric
                {
                    HasGpu = true,
                    Name = adapterName,
                    Kind = integrated ? GpuKind.Integrated : GpuKind.Other,
                    Index = result.Count,
                    SharedTotalMb = integrated ? sharedTotalMb : double.NaN,
                    Driver = adapterDriver,
                });
            }
        }

        return result;
    }

    private static Dictionary<string, double> ByLuid(Dictionary<string, double> source)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in source)
        {
            var luid = Luid(name);
            if (luid is null) continue;
            map[luid] = map.GetValueOrDefault(luid) + value;
        }
        return map;
    }

    private static string? Luid(string instanceName)
    {
        var match = LuidPattern.Match(instanceName);
        return match.Success ? $"{match.Groups[1].Value}:{match.Groups[2].Value}" : null;
    }

    /// <summary>虚拟显示器/远程桌面适配器的名字关键字：这些不是真显卡，不能配给核显。</summary>
    private static readonly string[] VirtualHints =
    {
        "Virtual", "IDD", "Oray", "GameViewer", "Mobile Monitor", "Parsec",
        "Sunshine", "ToDesk", "AnyDesk", "Remote Display", "Basic Render",
    };

    private static bool IsVirtualAdapter(string name)
        => VirtualHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));

    private static string NextAdapterName(List<(string Name, string Driver)> names, HashSet<string> used)
    {
        foreach (var (name, _) in names)
        {
            if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsVirtualAdapter(name)) continue;
            if (!used.Add(name)) continue;
            return name;
        }
        return string.Empty;
    }

    private static string DisplayAdapterDriver(string name)
    {
        foreach (var (n, d) in DisplayAdapterNames())
        {
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return d;
        }
        return string.Empty;
    }

    /// <summary>从显示适配器类键读名字与驱动版本（不外接 WMI，避免额外依赖）。</summary>
    private static List<(string Name, string Driver)> DisplayAdapterNames()
    {
        var list = new List<(string, string)>();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key is null) return list;

            foreach (var sub in key.GetSubKeyNames())
            {
                if (sub.Length != 4 || !int.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) continue;
                using var adapter = key.OpenSubKey(sub);
                var desc = adapter?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc)) continue;
                if (desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsVirtualAdapter(desc)) continue;
                if (list.Any(x => string.Equals(x.Item1, desc, StringComparison.OrdinalIgnoreCase))) continue;
                var driver = adapter?.GetValue("DriverVersion") as string ?? string.Empty;
                list.Add((desc!, driver));
            }
        }
        catch (Exception ex)
        {
            Program.Log("LocalGpuProbe.Registry", ex);
        }
        return list;
    }
}
