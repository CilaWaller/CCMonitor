using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace CCMonitor.V4.Prototype.Services.Devices;

/// <summary>nvidia-smi 查到的一张 N 卡。</summary>
internal sealed record NvidiaGpu(
    int Index,
    string Name,
    double UtilPercent,
    double MemUsedMb,
    double MemTotalMb,
    double TempC,
    double PowerW,
    string Driver);

/// <summary>
/// 统一封装 nvidia-smi：一次查询返回全部 N 卡（多卡机器有多少返回多少），
/// 驱动版本与 CUDA 版本只查一次并缓存。
///
/// 采样频率可能到 1 s，而 nvidia-smi 进程启动本身要上百毫秒，
/// 所以这里做 2 s 缓存：命中缓存直接返回，过期后在后台线程刷新，
/// 下一个采样周期自然用上新值 —— 不阻塞 UI 线程。
/// </summary>
internal static class NvidiaQuery
{
    private static readonly Lazy<string?> Exe = new(FindExe);
    private static readonly Lazy<(string Driver, string Cuda)> Static = new(QueryStatic);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);
    private static List<NvidiaGpu> _cache = new();
    private static DateTime _cacheAt = DateTime.MinValue;
    private static int _refreshing;

    public static bool Available => Exe.Value is not null;

    public static (string Driver, string Cuda) Versions => Static.Value;

    /// <summary>逐行解析，多张卡就是多行。查不到时返回空列表。</summary>
    public static List<NvidiaGpu> Query()
    {
        if (!Available) return new List<NvidiaGpu>();

        var cached = Volatile.Read(ref _cache);
        if (cached.Count > 0 && DateTime.UtcNow - _cacheAt < CacheTtl) return cached;

        if (cached.Count == 0) return Refresh();   // 首次同步，保证卡片立刻有内容

        KickRefresh();
        return cached;
    }

    private static void KickRefresh()
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { Refresh(); }
            catch { /* 后台刷新失败就继续用旧值 */ }
            finally { Interlocked.Exchange(ref _refreshing, 0); }
        });
    }

    private static List<NvidiaGpu> Refresh()
    {
        var list = new List<NvidiaGpu>();
        var text = Run("--query-gpu=index,name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,driver_version --format=csv,noheader,nounits");
        if (!string.IsNullOrWhiteSpace(text))
        {
            var fallbackDriver = Static.Value.Driver;
            foreach (var raw in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var parts = line.Split(',').Select(p => p.Trim()).ToArray();
                if (parts.Length < 8) continue;

                var index = int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : list.Count;
                var name = string.Join(", ", parts.Skip(1).Take(parts.Length - 7)).Trim();
                list.Add(new NvidiaGpu(
                    index,
                    string.IsNullOrWhiteSpace(name) ? $"NVIDIA GPU {index}" : name,
                    Parse(parts[^6]),
                    Parse(parts[^5]),
                    Parse(parts[^4]),
                    Parse(parts[^3]),
                    Parse(parts[^2]),
                    string.IsNullOrWhiteSpace(parts[^1]) ? fallbackDriver : parts[^1]));
            }
        }

        Volatile.Write(ref _cache, list);
        _cacheAt = DateTime.UtcNow;
        return list;
    }

    private static (string Driver, string Cuda) QueryStatic()
    {
        if (!Available) return (string.Empty, string.Empty);

        var driver = string.Empty;
        var line = Run("--query-gpu=driver_version --format=csv,noheader");
        if (!string.IsNullOrWhiteSpace(line))
        {
            driver = line.Replace("\r", string.Empty, StringComparison.Ordinal)
                         .Split('\n')[0]
                         .Trim();
        }

        var cuda = string.Empty;
        var header = Run(string.Empty);
        if (!string.IsNullOrWhiteSpace(header))
        {
            var match = Regex.Match(header, @"CUDA Version:\s*([\d.]+)");
            if (match.Success) cuda = match.Groups[1].Value;
        }

        return (driver, cuda);
    }

    private static string Run(string arguments)
    {
        var exe = Exe.Value;
        if (exe is null) return string.Empty;
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null) return string.Empty;
            var text = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(2500))
            {
                try { process.Kill(true); } catch { /* already gone */ }
                return string.Empty;
            }
            return text.Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? FindExe()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVIDIA app\nvidia-smi.exe"),
            Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static double Parse(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : double.NaN;
}
