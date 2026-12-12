using Microsoft.Win32;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>HKCU Run key wiring for "开机启动".</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CCMonitorV4";

    public static bool IsEnabled()
    {
        if (App.UiSmokeProfile is not null) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            var value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrEmpty(value);
        }
        catch (Exception ex)
        {
            Program.Log("StartupRegistration.IsEnabled", ex);
            return false;
        }
    }

    public static (bool ok, string message) Set(bool enabled)
    {
        if (App.UiSmokeProfile is not null) return (false, "预览会话未接入开机启动。");
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null) return (false, "无法打开 Run 注册表项");

            if (enabled)
            {
                var exe = Environment.ProcessPath ?? string.Empty;
                if (string.IsNullOrEmpty(exe)) return (false, "拿不到当前进程路径");
                key.SetValue(ValueName, $"\"{exe}\"");
                return (true, "已加入开机启动");
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return (true, "已取消开机启动");
        }
        catch (Exception ex)
        {
            Program.Log("StartupRegistration.Set", ex);
            return (false, ex.Message);
        }
    }
}
