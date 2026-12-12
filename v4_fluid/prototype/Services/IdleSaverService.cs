using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.UI.Xaml;

using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Idle watcher. Windows' own idle screen-saver trigger (HKCU\Control Panel\Desktop) does
/// not fire on several Windows 11 builds when the .scr lives outside System32, so the app
/// also triggers CCMonitor.scr itself once the desktop has been idle for the configured
/// minutes. This keeps "auto start" working even when the OS never launches the .scr.
/// </summary>
public static class IdleSaverService
{
    private static DispatcherTimer? _timer;
    private static bool _launched;
    /// <summary>上次拉起屏保的时刻；用于限制重复拉起的最小间隔。</summary>
    private static DateTime _lastLaunchUtc = DateTime.MinValue;

    /// <summary>
    /// 两次拉起之间的最小间隔（秒）。屏保退出后系统空闲计时不会立刻归零，
    /// 没有冷却就会连续弹屏保 —— 观感上就是"狂闪"。
    /// </summary>
    private const int RelauchCooldownSeconds = 60;

    public static void Start()
    {
        if (_timer is not null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (_, _) => Check();
        _timer.Start();
        Program.Log("IdleSaverService: started");
    }

    public static void Stop()
    {
        _timer?.Stop();
        _timer = null;
        _launched = false;
    }

    public static uint IdleSeconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return 0;
        var elapsed = unchecked((uint)(Environment.TickCount - (int)info.dwTime));
        return elapsed / 1000;
    }

    private static void Check()
    {
        uint idle = IdleSeconds();

        // User is active again: re-arm for the next idle cycle.
        var settings = Services.Core.UiSettings.Current;
        int threshold = Math.Clamp(settings.SaverIdleMinutes, 2, 20) * 60;
        if (idle < threshold)
        {
            _launched = false;
            return;
        }

        if (!settings.SaverEnabled) return;
        if (_launched) return;

        // Cooldown: don't pop the saver again right after the previous one closed.
        if ((DateTime.UtcNow - _lastLaunchUtc).TotalSeconds < RelauchCooldownSeconds) return;

        // Don't stack multiple saver instances.
        if (IsSaverRunning()) { _launched = true; return; }

        var path = Services.SystemSaverService.SaverPath;
        if (!File.Exists(path)) return;

        try
        {
            var psi = new ProcessStartInfo(path, "/s")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using (Process.Start(psi)) { /* 句柄立即回收，退出状态不需要等待 */ }
            _launched = true;
            _lastLaunchUtc = DateTime.UtcNow;
            Program.Log($"IdleSaverService: launched saver after {idle}s idle -> {path}");
        }
        catch (Exception ex)
        {
            Program.Log("IdleSaverService: launch failed", ex);
        }
    }

    /// <summary>
    /// 屏保进程是否存在。进程名就是文件名本身（含扩展名）："CCMonitor.scr"。
    /// （.scr 的进程名保留扩展名，实测 GetProcessesByName("CCMonitor") 返回 0，
    /// 早期写成 "CCMonitor" 导致重复实例检测完全失效。）
    /// </summary>
    private static bool IsSaverRunning()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("CCMonitor.scr");
        }
        catch
        {
            return false;
        }
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    if (!string.IsNullOrEmpty(p.MainModule?.FileName) &&
                        p.MainModule.FileName.EndsWith("CCMonitor.scr", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch { /* ignore access denied */ }
            }
            return false;
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
}
