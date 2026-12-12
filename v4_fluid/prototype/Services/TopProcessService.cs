using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>Top CPU consumers, sampled from per-process TotalProcessorTime deltas.</summary>
public static class TopProcessService
{
    private static Dictionary<int, (string Name, TimeSpan Cpu)> _previous = new();
    private static DateTime _previousAt = DateTime.MinValue;

    public static IReadOnlyList<(string Name, double Percent)> Sample(int top = 2)
    {
        var now = DateTime.Now;
        var current = new Dictionary<int, (string Name, TimeSpan Cpu)>();

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                current[process.Id] = (process.ProcessName, process.TotalProcessorTime);
            }
            catch
            {
                // protected or exited processes are skipped
            }
            finally
            {
                process.Dispose();
            }
        }

        if (_previousAt == DateTime.MinValue || _previous.Count == 0)
        {
            _previous = current;
            _previousAt = now;
            return Array.Empty<(string, double)>();
        }

        var elapsed = (now - _previousAt).TotalMilliseconds;
        var cores = Math.Max(1, Environment.ProcessorCount);
        _previousAt = now;

        var results = new List<(string Name, double Percent)>();
        foreach (var (pid, info) in current)
        {
            var before = _previous.TryGetValue(pid, out var prev) ? prev.Cpu : TimeSpan.Zero;
            var delta = info.Cpu - before;
            if (delta <= TimeSpan.Zero || elapsed <= 0) continue;
            var percent = delta.TotalMilliseconds / (elapsed * cores) * 100.0;
            if (percent <= 0.5) continue;
            results.Add((info.Name, Math.Min(100.0, percent)));
        }

        _previous = current;
        return results.OrderByDescending(r => r.Percent).Take(top).ToList();
    }
}
