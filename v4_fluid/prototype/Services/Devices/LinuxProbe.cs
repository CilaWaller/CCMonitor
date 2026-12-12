using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Services.Devices;

/// <summary>上一次的累计计数器，用来把 /proc 的绝对量差分成速率。</summary>
public sealed class RemoteCounters
{
    public (long Rx, long Tx, long At)? Network { get; set; }
    public (long Read, long Write, long At)? Disk { get; set; }
}

/// <summary>
/// Linux / OpenWrt / fnOS 通用探测：一条 sh 脚本读 /proc、/sys 与 nvidia-smi，
/// 输出带 ==SECTION== 标记的纯文本，解析在本地做。
/// 所有命令都是只读的；没有 nvidia-smi 的设备 GPU 一栏留空，不报错。
/// </summary>
public static class LinuxProbe
{
    /// <summary>
    /// 一条命令拿全：系统信息、两次 CPU 快照（间隔 0.35 s 算占用率）、内存、
    /// 负载、网络/磁盘累计量、温度、GPU、CUDA 版本、Top 进程。
    /// 兼容 BusyBox（OpenWrt）：不用 bash 数组、不用 GNU 专属参数。
    /// </summary>
    public static readonly string RouterScript = Script.Replace("echo '==SYS=='", """
        echo '==SYS=='
        lan=$(ubus call network.interface.lan status 2>/dev/null | jsonfilter -e '@.l3_device' 2>/dev/null)
        lan=${lan:-br-lan}
        if peers=$(ip -4 neigh show dev "$lan" 2>/dev/null); then
          printf '%s\n' "$peers" | awk '$NF~/^(REACHABLE|DELAY|PROBE)$/ {for(i=1;i<NF;i++) if($i=="lladdr" && !seen[tolower($(i+1))]++) n++} END {print "CLIENTS=" (n+0)}'
        fi
        """);

    public const string Script = """
        echo '==SYS=='
        echo "HOST=$(hostname 2>/dev/null)"
        echo "KERNEL=$(uname -r 2>/dev/null)"
        echo "OS=$(. /etc/os-release 2>/dev/null; echo "$PRETTY_NAME")"
        echo "UP=$(cut -d. -f1 /proc/uptime 2>/dev/null)"
        echo "CORES=$(grep -c '^processor' /proc/cpuinfo 2>/dev/null)"
        echo '==CPU1=='
        grep '^cpu' /proc/stat 2>/dev/null
        echo '==IGPU1=='
        cut -d' ' -f1 /proc/uptime 2>/dev/null
        for d in /sys/class/drm/card[0-9]*; do
          [ -r "$d/device/vendor" ] || continue
          v=$(cat $d/device/vendor 2>/dev/null)
          [ "$v" = "0x8086" ] || [ "$v" = "0x1002" ] || continue
          r6=$(cat $d/gt/gt0/rc6_residency_ms 2>/dev/null)
          echo "IG $(basename $d) ${r6:--}"
        done
        sleep 0.4
        echo '==IGPU2=='
        cut -d' ' -f1 /proc/uptime 2>/dev/null
        for d in /sys/class/drm/card[0-9]*; do
          [ -r "$d/device/vendor" ] || continue
          v=$(cat $d/device/vendor 2>/dev/null)
          [ "$v" = "0x8086" ] || [ "$v" = "0x1002" ] || continue
          r6=$(cat $d/gt/gt0/rc6_residency_ms 2>/dev/null)
          echo "IG $(basename $d) ${r6:--}"
        done
        echo '==CPU2=='
        grep '^cpu' /proc/stat 2>/dev/null
        echo '==MEM=='
        grep -E '^(MemTotal|MemAvailable|MemFree|Buffers|Cached|SReclaimable|Shmem):' /proc/meminfo 2>/dev/null
        echo '==LOAD=='
        cat /proc/loadavg 2>/dev/null
        echo '==NET=='
        cat /proc/net/dev 2>/dev/null
        echo '==DISK=='
        while read -r major minor name stats; do
          [ -d "/sys/block/$name" ] || continue
          set -- "/sys/block/$name"/slaves/*
          [ -e "$1" ] && continue
          echo "$major $minor $name $stats"
        done < /proc/diskstats 2>/dev/null
        echo '==TEMP=='
        for z in /sys/class/thermal/thermal_zone*; do
          [ -r "$z/temp" ] && echo "T $(cat $z/type 2>/dev/null) $(cat $z/temp 2>/dev/null)"
        done
        for h in /sys/class/hwmon/hwmon*; do
          n=$(cat $h/name 2>/dev/null)
          for t in $h/temp*_input; do
            [ -r "$t" ] && echo "H $n $(basename $t) $(cat $t 2>/dev/null)"
          done
        done
        echo '==GPU=='
        if command -v nvidia-smi >/dev/null 2>&1; then
          nvidia-smi --query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,driver_version --format=csv,noheader,nounits 2>/dev/null
        fi
        echo '==GPUS=='
        for d in /sys/class/drm/card[0-9]*; do
          [ -r "$d/device/vendor" ] || continue
          v=$(cat $d/device/vendor 2>/dev/null)
          gttu=$(cat $d/device/mem_info_gtt_used 2>/dev/null)
          gttt=$(cat $d/device/mem_info_gtt_total 2>/dev/null)
          gt=$(cat $d/device/hwmon/hwmon*/temp1_input 2>/dev/null | head -n 1)
          [ -z "$gttu" ] && gttu=-
          [ -z "$gttt" ] && gttt=-
          [ -z "$gt" ] && gt=-
          echo "V $(basename $d) $v $gttu $gttt $gt"
        done
        echo '==GNAMES=='
        lspci -nn 2>/dev/null | grep -Ei 'vga compatible|3d controller|display controller' | sed 's/^[0-9a-f:.]* //'
        echo '==CUDA=='
        if command -v nvidia-smi >/dev/null 2>&1; then
          nvidia-smi 2>/dev/null | sed -n 's/.*CUDA Version: *\([0-9.]*\).*/\1/p' | head -n 1
        fi
        echo '==GEM=='
        for f in /sys/kernel/debug/dri/*/i915_gem_objects; do
          [ -r "$f" ] && echo "GEM $(basename $(dirname "$f")) $(grep -h "objects," "$f" | head -n 1)"
        done
        echo '==PROC=='
        ps -eo pcpu,comm --sort=-pcpu 2>/dev/null | sed -n '2,4p'
        echo '==END=='
        """;

    public static DeviceSnapshot Parse(string output, RemoteCounters? previous, out RemoteCounters counters)
    {
        var sections = Split(output);
        var snapshot = new DeviceSnapshot { Online = true, SampledAt = DateTime.Now };
        counters = new RemoteCounters
        {
            Network = previous?.Network,
            Disk = previous?.Disk,
        };

        ParseSys(sections, snapshot);
        ParseCpu(sections, snapshot);
        ParseMem(sections, snapshot);
        if (!sections.ContainsKey("SYS") || (double.IsNaN(snapshot.CpuPercent) && double.IsNaN(snapshot.MemPercent)))
            return DeviceSnapshot.Offline("采样未返回有效的系统指标");

        ParseLoad(sections, snapshot);
        ParseTemps(sections, snapshot);
        ParseGpu(sections, snapshot);
        // 显卡段整段缺失 = 这一轮没读到（脚本被截断 / 设备正忙），不是「没有显卡」
        if (!sections.ContainsKey("GPUS")) snapshot.GpuUnknown = true;
        ParseProcesses(sections, snapshot);

        var at = Environment.TickCount64;
        var net = ParseNet(sections);
        var disk = ParseDisk(sections);
        if (net is { } nowNet)
        {
            if (previous?.Network is { } prevNet)
            {
                snapshot.NetDownBps = Rate(nowNet.Rx, prevNet.Rx, at - prevNet.At);
                snapshot.NetUpBps = Rate(nowNet.Tx, prevNet.Tx, at - prevNet.At);
            }
            snapshot.NetInterface = nowNet.Interface;
            counters.Network = (nowNet.Rx, nowNet.Tx, at);
        }
        if (disk is { } nowDisk)
        {
            if (previous?.Disk is { } prevDisk)
            {
                snapshot.DiskReadBps = Rate(nowDisk.Read, prevDisk.Read, at - prevDisk.At);
                snapshot.DiskWriteBps = Rate(nowDisk.Write, prevDisk.Write, at - prevDisk.At);
            }
            counters.Disk = (nowDisk.Read, nowDisk.Write, at);
        }

        return snapshot;
    }

    private static double Rate(long current, long previous, long elapsedMs)
    {
        if (elapsedMs < 200 || current < previous) return double.NaN;
        return (current - previous) * 1000d / elapsedMs;
    }

    private static Dictionary<string, List<string>> Split(string output)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        foreach (var raw in output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length > 4 && line.StartsWith("==", StringComparison.Ordinal) && line.EndsWith("==", StringComparison.Ordinal))
            {
                var key = line.Trim('=').Trim();
                current = new List<string>();
                map[key] = current;
            }
            else if (current is not null && line.Length > 0)
            {
                current.Add(line);
            }
        }
        return map;
    }

    private static IEnumerable<string> Lines(Dictionary<string, List<string>> sections, string key)
        => sections.TryGetValue(key, out var lines) ? lines : Enumerable.Empty<string>();

    private static void ParseSys(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        foreach (var line in Lines(sections, "SYS"))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "CLIENTS":
                    if (int.TryParse(value, out var count) && count >= 0) snapshot.LanDeviceCount = count;
                    break;
                case "HOST": snapshot.HostName = value; break;
                case "KERNEL": snapshot.Kernel = value; break;
                case "OS": snapshot.OsName = value; break;
                case "UP":
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                        snapshot.Uptime = FormatUptime(seconds);
                    break;
                case "CORES":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cores))
                        snapshot.Cores = cores;
                    break;
            }
        }
    }

    public static string FormatUptime(long seconds)
    {
        if (seconds <= 0) return string.Empty;
        var days = seconds / 86400;
        var hours = seconds % 86400 / 3600;
        var minutes = seconds % 3600 / 60;
        if (days > 0) return $"{days} 天 {hours} 小时";
        if (hours > 0) return $"{hours} 小时 {minutes} 分";
        return $"{Math.Max(1, minutes)} 分";
    }

    private static void ParseCpu(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        var first = ParseCpuLines(Lines(sections, "CPU1"));
        var second = ParseCpuLines(Lines(sections, "CPU2"));
        if (first.TryGetValue(0, out var beforeTotal) && second.TryGetValue(0, out var afterTotal))
            snapshot.CpuPercent = Percent(beforeTotal, afterTotal);

        var cores = new List<double>();
        foreach (var pair in second.Where(pair => pair.Key > 0).OrderBy(pair => pair.Key))
        {
            cores.Add(first.TryGetValue(pair.Key, out var before)
                ? Percent(before, pair.Value)
                : double.NaN);
        }
        snapshot.CorePercents = cores.ToArray();
        if (snapshot.Cores <= 0) snapshot.Cores = cores.Count;
    }

    private static Dictionary<int, (double Total, double Idle)> ParseCpuLines(IEnumerable<string> lines)
    {
        var map = new Dictionary<int, (double, double)>();
        foreach (var line in lines)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5 || !parts[0].StartsWith("cpu", StringComparison.Ordinal)) continue;
            var index = parts[0].Length == 3 ? 0
                : int.TryParse(parts[0][3..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n + 1 : -1;
            if (index < 0) continue;

            double total = 0;
            for (var i = 1; i < parts.Length && i <= 8; i++)
            {
                if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    total += value;
            }
            var idle = 0d;
            if (parts.Length > 4 && double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var idle0)) idle += idle0;
            if (parts.Length > 5 && double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var iowait)) idle += iowait;
            map[index] = (total, idle);
        }
        return map;
    }

    private static double Percent((double Total, double Idle) before, (double Total, double Idle) after)
    {
        var total = after.Total - before.Total;
        var idle = after.Idle - before.Idle;
        if (total <= 0) return double.NaN;
        return Math.Clamp((1 - idle / total) * 100, 0, 100);
    }

    private static void ParseMem(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        ulong totalKb = 0, buffersKb = 0, cacheKb = 0, reclaimableKb = 0, shmemKb = 0;
        ulong? availableKb = null, freeKb = null;
        foreach (var line in Lines(sections, "MEM"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var number = new string(line[(colon + 1)..].Trim().TakeWhile(char.IsDigit).ToArray());
            if (!ulong.TryParse(number, out var kb)) continue;
            switch (key)
            {
                case "MemTotal": totalKb = kb; break;
                case "MemAvailable": availableKb = kb; break;
                case "MemFree": freeKb = kb; break;
                case "Buffers": buffersKb = kb; break;
                case "Cached": cacheKb = kb; break;
                case "SReclaimable": reclaimableKb = kb; break;
                case "Shmem": shmemKb = kb; break;
            }
        }
        if (totalKb == 0 || (availableKb is null && freeKb is null)) return;

        var reclaimable = cacheKb + reclaimableKb;
        var available = availableKb ?? (freeKb.GetValueOrDefault() + buffersKb + reclaimable - Math.Min(shmemKb, reclaimable));
        var usedKb = totalKb - Math.Min(available, totalKb);
        snapshot.MemTotalBytes = totalKb * 1024;
        snapshot.MemUsedBytes = usedKb * 1024;
        snapshot.MemPercent = usedKb * 100d / totalKb;
    }

    private static void ParseLoad(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        var line = Lines(sections, "LOAD").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(line)) return;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return;
        snapshot.Load1 = ParseDouble(parts[0]);
        snapshot.Load5 = ParseDouble(parts[1]);
        snapshot.Load15 = ParseDouble(parts[2]);
    }

    private static void ParseTemps(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        var candidates = new List<(string Label, double Celsius)>();
        foreach (var line in Lines(sections, "TEMP"))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            var raw = ParseDouble(parts[^1]);
            if (double.IsNaN(raw) || raw <= 0) continue;
            var celsius = raw > 1000 ? raw / 1000 : raw;
            var label = parts.Length >= 3 ? $"{parts[0]} {parts[1]}" : parts[0];
            if (celsius is > -20 and < 150) candidates.Add((label, celsius));
        }
        if (candidates.Count == 0) return;

        var cpu = candidates.FirstOrDefault(c =>
            c.Label.Contains("x86_pkg_temp", StringComparison.OrdinalIgnoreCase) ||
            c.Label.Contains("coretemp", StringComparison.OrdinalIgnoreCase) ||
            c.Label.Contains("k10temp", StringComparison.OrdinalIgnoreCase) ||
            c.Label.Contains("cpu", StringComparison.OrdinalIgnoreCase) ||
            c.Label.Contains("soc_thermal", StringComparison.OrdinalIgnoreCase));
        snapshot.CpuTempC = cpu.Celsius > 0 ? cpu.Celsius : candidates.Max(c => c.Celsius);
    }

    private static void ParseGpu(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        var cuda = Lines(sections, "CUDA").FirstOrDefault()?.Trim() ?? string.Empty;
        var igpuBusy = IgpuBusy(sections);
        var gemMb = GemUsedMb(sections);

        // 一条 nvidia-smi 输出行 = 一张 N 卡，多卡机器有多少解析多少。
        foreach (var line in Lines(sections, "GPU"))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 7) continue;

            var name = string.Join(", ", parts.Take(parts.Length - 6));
            snapshot.Gpus.Add(new GpuMetric
            {
                HasGpu = true,
                Name = string.IsNullOrWhiteSpace(name) ? "NVIDIA GPU" : name,
                Kind = GpuKind.Discrete,
                Index = snapshot.Gpus.Count,
                // 远端拿不到 Windows 的 3D 引擎计数：显卡整体利用率同时作为 3D 与 CUDA 口径。
                GpuPercent = ParseDouble(parts[^6]),
                CudaPercent = ParseDouble(parts[^6]),
                MemUsedMb = ParseDouble(parts[^5]),
                MemTotalMb = ParseDouble(parts[^4]),
                TempC = ParseDouble(parts[^3]),
                PowerW = ParseDouble(parts[^2]),
                Driver = parts[^1],
                CudaVersion = cuda,
            });
        }

        // 非 N 卡（Intel / AMD 核显）：只有 3D 与共享显存能拿到，拿不到就留空。
        var names = Lines(sections, "GNAMES")
            .Select(n => n.Trim())
            .Where(n => n.Length > 0)
            .ToList();
        foreach (var line in Lines(sections, "GPUS"))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            var vendor = parts[2].Trim().ToLowerInvariant();
            if (vendor is not ("0x8086" or "0x1002")) continue;

            // 名字优先用 lspci 的真实型号（Intel UHD 630 之类），取不到再退回厂商名
            var hint = vendor == "0x8086" ? "Intel" : "AMD";
            var real = names.FirstOrDefault(n => n.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (real is null && vendor == "0x1002")
            {
                real = names.FirstOrDefault(n => n.Contains("ATI", StringComparison.OrdinalIgnoreCase)
                                                 || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(real)) names.Remove(real!);

            // 核显的 3D 占用用 RC6 空闲回读差值反推（i915 不再暴露 engine busy），
            // 虚拟显存用 i915 GEM 对象总字节（需 root，读不到就留空）。
            var card = parts[1];
            var sharedTotal = gemMb > 0 && snapshot.MemTotalBytes > 0
                ? Math.Max(gemMb + 512, snapshot.MemTotalBytes / 2d / 1024d / 1024d)
                : double.NaN;

            // iGPU 温度来自 i915 hwmon（毫摄氏度），老平台没有传感器就留空
            var gpuTemp = parts.Length > 5
                          && double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var milli)
                          && milli > 0
                ? milli / 1000d
                : double.NaN;

            snapshot.Gpus.Add(new GpuMetric
            {
                HasGpu = true,
                Name = string.IsNullOrWhiteSpace(real) ? hint + " 核显" : ShortPciName(real!),
                Kind = GpuKind.Integrated,
                Index = snapshot.Gpus.Count,
                GpuPercent = igpuBusy.TryGetValue(card, out var busy) ? busy : double.NaN,
                TempC = gpuTemp,
                SharedUsedMb = gemMb,
                SharedTotalMb = sharedTotal,
            });
        }
    }

    /// <summary>RC6 空闲回读差值 → 3D 占用：两次采样之间非 RC6 时间的占比。</summary>
    private static Dictionary<string, double> IgpuBusy(Dictionary<string, List<string>> sections)
    {
        var first = IgpuSample(sections, "IGPU1");
        var second = IgpuSample(sections, "IGPU2");
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (first.At <= 0 || second.At <= first.At) return result;

        var elapsedMs = (second.At - first.At) * 1000d;
        foreach (var (card, rc6End) in second.Rc6)
        {
            if (!first.Rc6.TryGetValue(card, out var rc6Start) || rc6Start < 0 || rc6End < rc6Start) continue;
            var idle = Math.Clamp((rc6End - rc6Start) / elapsedMs, 0d, 1d);
            result[card] = Math.Clamp((1 - idle) * 100d, 0d, 100d);
        }
        return result;
    }

    private static (double At, Dictionary<string, double> Rc6) IgpuSample(
        Dictionary<string, List<string>> sections, string key)
    {
        var rc6 = new Dictionary<string, double>(StringComparer.Ordinal);
        double at = 0;
        var first = true;
        foreach (var line in Lines(sections, key))
        {
            var text = line.Trim();
            if (first)
            {
                // 该段第一行是 /proc/uptime 秒数
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var up)) at = up;
                first = false;
                continue;
            }

            if (!text.StartsWith("IG ", StringComparison.Ordinal)) continue;
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            if (double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)) rc6[parts[1]] = ms;
        }
        return (at, rc6);
    }

    /// <summary>i915 GEM 对象总字节（虚拟显存占用代理），同一显卡会在多个 debugfs 入口重复出现，取最大值。</summary>
    private static double GemUsedMb(Dictionary<string, List<string>> sections)
    {
        var max = 0d;
        foreach (var line in Lines(sections, "GEM"))
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"objects,\s*(\d+)\s*bytes");
            if (!match.Success) continue;
            if (double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bytes))
                max = Math.Max(max, bytes);
        }
        return max > 0 ? max / 1024d / 1024d : double.NaN;
    }

    /// <summary>
    /// lspci 原名形如「VGA compatible controller [0300]: Intel Corporation UHD Graphics 630 (Desktop) [8086:3e92]」，
    /// 只保留型号部分：「UHD Graphics 630 (Desktop)」。
    /// </summary>
    private static string ShortPciName(string raw)
    {
        var text = raw.Trim();
        var colon = text.IndexOf("]: ", StringComparison.Ordinal);
        if (colon > 0) text = text[(colon + 3)..].Trim();

        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\[[0-9a-fA-F]{4}:[0-9a-fA-F]{4}\]", string.Empty).Trim();
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\(rev [0-9a-fA-F]+\)\s*$", string.Empty).Trim();
        foreach (var prefix in new[] { "Intel Corporation ", "Advanced Micro Devices, Inc. [AMD/ATI] ", "AMD/ATI ", "NVIDIA Corporation " })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..];
                break;
            }
        }
        return text.Length > 48 ? text[..48] : text;
    }

    private static void ParseProcesses(Dictionary<string, List<string>> sections, DeviceSnapshot snapshot)
    {
        var list = new List<string>();
        foreach (var line in Lines(sections, "PROC"))
        {
            var trimmed = line.Trim();
            var space = trimmed.IndexOf(' ');
            if (space <= 0) continue;
            var percent = ParseDouble(trimmed[..space]);
            var name = trimmed[(space + 1)..].Trim();
            if (double.IsNaN(percent) || name.Length == 0) continue;
            list.Add($"{name} {percent:0.#}%");
        }
        snapshot.TopProcesses = list.Take(3).ToArray();
    }

    private static (long Rx, long Tx, string Interface)? ParseNet(Dictionary<string, List<string>> sections)
    {
        long rx = 0, tx = 0;
        string busiest = string.Empty;
        long busiestBytes = -1;

        foreach (var line in Lines(sections, "NET"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            if (name is "lo" or "Inter-|" or "face") continue;
            var numbers = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (numbers.Length < 9) continue;
            if (!long.TryParse(numbers[0], out var ifRx) || !long.TryParse(numbers[8], out var ifTx)) continue;

            rx += ifRx;
            tx += ifTx;
            if (ifRx + ifTx > busiestBytes)
            {
                busiestBytes = ifRx + ifTx;
                busiest = name;
            }
        }
        return busiest.Length == 0 ? null : (rx, tx, busiest);
    }

    private static (long Read, long Write)? ParseDisk(Dictionary<string, List<string>> sections)
    {
        long read = 0, write = 0;
        var found = false;
        foreach (var line in Lines(sections, "DISK"))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 10) continue;
            var name = parts[2];
            if (name.StartsWith("loop", StringComparison.Ordinal) ||
                name.StartsWith("ram", StringComparison.Ordinal) ||
                name.StartsWith("zram", StringComparison.Ordinal) ||
                name.StartsWith("sr", StringComparison.Ordinal) ||
                name.StartsWith("fd", StringComparison.Ordinal))
                continue;

            if (!long.TryParse(parts[5], out var sectorsRead) || !long.TryParse(parts[9], out var sectorsWrite)) continue;
            read += sectorsRead * 512;
            write += sectorsWrite * 512;
            found = true;
        }
        return found ? (read, write) : null;
    }

    private static double ParseDouble(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return double.NaN;
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : double.NaN;
    }
}
