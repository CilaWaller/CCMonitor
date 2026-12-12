using System;
using System.IO;
using System.Runtime.InteropServices;

using Microsoft.Win32;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Bridges the settings UI to the real Windows screen saver (HKCU\Control Panel\Desktop),
/// so "空闲后屏保" drives CCMonitor.scr instead of an in-app overlay window.
/// Values are REG_SZ on purpose: REG_DWORD made Windows ignore the entry in the
/// earlier .scr attempt.
/// </summary>
public static class SystemSaverService
{
    private const string DesktopKey = @"Control Panel\Desktop";
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    // SystemParametersInfo：让「当前登录会话」立刻应用屏保设置。
    // 只改注册表的话，Windows 可能要等下一轮设置传播才认新值 ——
    // 表现为「开关显示已开，但空闲后屏保不自动拉起」。
    private const uint SPI_SETSCREENSAVETIMEOUT = 15;
    private const uint SPI_SETSCREENSAVEACTIVE = 17;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    // 2026-12-09: 屏保与主程序共用同一个目录（而不是复制到 LocalAppData\CCMonitor\Saver）。
    // 屏保进程会加载同目录的 ccm_core.dll / CCMonitor.V4.Prototype.dll；如果只把 .scr
    // 复制到旧 Saver 目录，旧核心会在屏保启动时把明文配置重新 DPAPI 加密，且缺少
    // 新版程序集时屏保本身也可能起不来。
    public static string SaverPath => Path.Combine(AppContext.BaseDirectory, "CCMonitor.scr");

    public static string CurrentScr => ReadString("SCRNSAVE.EXE") ?? string.Empty;

    public static bool IsOurSaverRegistered =>
        string.Equals(CurrentScr, SaverPath, StringComparison.OrdinalIgnoreCase) && File.Exists(SaverPath);

    public static bool IsActive => string.Equals(ReadString("ScreenSaveActive"), "1", StringComparison.Ordinal);

    public static int TimeoutSeconds
    {
        get
        {
            var raw = ReadString("ScreenSaveTimeOut");
            return int.TryParse(raw, out var seconds) && seconds > 0 ? seconds : 600;
        }
    }

    private static readonly object RegistrationGate = new();

    /// <summary>Serialize the post-launch worker with settings changes. Read the
    /// current profile after taking the gate so a late worker cannot restore old values.</summary>
    public static bool ApplyCurrentSettings()
    {
        if (App.UiSmokeProfile is not null || App.IsExiting) return false;
        lock (RegistrationGate)
        {
            var settings = Core.UiSettings.Current;
            if (Core.UiSettings.LoadFailed || App.IsExiting) return false;
            bool active = settings.SaverEnabled;
            // Turning this product off must not disable a different screen saver.
            if (!active && !IsOurSaverRegistered) return true;
            if (active && !EnsureSaverDeployed()) return false;
            int seconds = Math.Clamp(settings.SaverIdleMinutes, 2, 20) * 60;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: true);
                if (key is null) return false;
                if (active) key.SetValue("SCRNSAVE.EXE", SaverPath, RegistryValueKind.String);
                key.SetValue("ScreenSaveActive", active ? "1" : "0", RegistryValueKind.String);
                key.SetValue("ScreenSaveTimeOut", seconds.ToString(), RegistryValueKind.String);
                bool applied = ApplyToSession(active, seconds);
                bool verified = applied && IsOurSaverRegistered && IsActive == active && TimeoutSeconds == seconds;
                Program.Log($"SystemSaverService.Apply active={active} seconds={seconds} verified={verified}");
                return verified;
            }
            catch (Exception ex)
            {
                Program.Log("SystemSaverService.Apply", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// 用 SystemParametersInfo 把屏保开关/超时推给当前登录会话。
    ///
    /// 根因（2026-12-04 用户反馈「自动拉起好像有问题」）：
    /// 只改 HKCU\Control Panel\Desktop 时，Windows 的当前会话可能继续沿用
    /// 启动时缓存的 ScreenSaveActive=0，直到下一次设置传播才认新值 ——
    /// 于是「设置里显示已开启」，空闲后屏保却始终不自动拉起。
    /// SPI_SETSCREENSAVEACTIVE / SPI_SETSCREENSAVETIMEOUT 正是官方给这个场景的接口。
    /// </summary>
    private static bool ApplyToSession(bool active, int seconds)
    {
        try
        {
            var flags = SPIF_UPDATEINIFILE | SPIF_SENDCHANGE;
            // 超时单位是秒，范围 1..86400
            bool timeOk = SystemParametersInfo(SPI_SETSCREENSAVETIMEOUT, (uint)Math.Clamp(seconds, 1, 86400),
                IntPtr.Zero, flags);
            bool stateOk = SystemParametersInfo(SPI_SETSCREENSAVEACTIVE, active ? 1u : 0u, IntPtr.Zero, flags);
            return timeOk && stateOk;
        }
        catch (Exception ex)
        {
            Program.Log("SystemSaverService.ApplyToSession", ex);
            return false;
        }
    }

    // Since 4.6 the registered .scr lives beside its core. Never copy a file over
    // itself or register a partial installation when either binary is absent.
    public static bool EnsureSaverDeployed() =>
        File.Exists(SaverPath) && File.Exists(Path.Combine(AppContext.BaseDirectory, "ccm_core.dll"));

    private static string? ReadString(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: false);
            var value = key?.GetValue(name);
            return value?.ToString();
        }
        catch (Exception ex)
        {
            Program.Log("SystemSaverService.Read", ex);
            return null;
        }
    }

    /// <summary>
    /// 通知正在运行的 CCMonitor.scr 重新读取 ui-settings.json（2026-12-04）。
    ///
    /// 屏保进程平时只在启动时读一次配置，用户改了「显示屏幕」选择后
    /// 正在运行的屏保不会变 —— 看起来就像「改了没反应」。
    /// 广播 WM_SETTINGCHANGE 让它热更新（scr 端只处理第一个窗口，避免重复）。
    /// 没有屏保在跑时这条广播是空操作。
    /// </summary>
    public static void ApplyToRunningSaver()
    {
        if (App.UiSmokeProfile is not null) return;
        try
        {
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero,
                "Environment", SMTO_ABORTIFHUNG, 2000, out _);
        }
        catch (Exception ex)
        {
            Program.Log("SystemSaverService.ApplyToRunningSaver", ex);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam,
        string lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
