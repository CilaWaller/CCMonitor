using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Lightweight UI language layer. Covers the navigation and the whole Settings
/// page (where the switch lives), and can be extended page by page.
/// </summary>
public static class LocalizationService
{
    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
        ["总览"] = "Overview",
        ["性能"] = "Performance",
        ["软路由"] = "Router",
        ["密码本"] = "Vault",
        ["悬浮条"] = "Taskbar bar",
        ["屏保"] = "Screensaver",
        ["设置"] = "Settings",
        ["保存更改"] = "Save changes",
        ["恢复默认"] = "Reset defaults",
        ["取消"] = "Cancel",
        ["导入"] = "Import",
        ["已打开："] = "Opened: ",
        ["打开目录失败："] = "Failed to open folder: ",
        ["设置已保存"] = "Settings saved",
        ["已恢复默认值，点「保存更改」写盘"] = "Defaults restored. Click Save changes to write them.",
        ["生成失败："] = "Generate failed: ",
        ["导出失败："] = "Export failed: ",
        ["导入失败："] = "Import failed: ",
        ["已导出"] = "Exported",
        ["已写入"] = "Written",
        ["字符"] = "chars",
        ["导入配置"] = "Import configuration",
        ["配置已恢复："] = "Configuration restored: ",
        ["CCMonitor 配置"] = "CCMonitor configuration",
        ["条"] = "entries",
        ["字段"] = "fields",
        ["个实例"] = "accounts",
        ["个启用"] = "enabled",
        ["未添加"] = "Not added",
        ["尚未添加实例：点「添加 CommandCode」或到总览页右上角添加。"] =
            "No account yet. Click Add CommandCode or use Add provider on Overview.",
        ["已导入"] = "Imported",
        ["CommandCode 实例已存在，到总览页填写 Key 即可。"] =
            "CommandCode already exists; fill its key on Overview.",
        ["已添加 CommandCode 实例；到总览页右键卡片填 API Key。"] =
            "CommandCode added; right-click its card on Overview to enter the API key.",
        ["添加失败："] = "Add failed: ",
        ["未配置"] = "Not configured",
        ["地址和密码都不能为空。"] = "Address and password are required.",
        ["探测中…"] = "Probing…",
        ["探测失败"] = "Probe failed",
        ["自定义图片（白雾 72%）"] = "Custom image (72% white wash)",
        ["预设"] = "Preset",
        ["已复制到剪贴板（含密钥，注意不要公开分享）"] = "Copied to clipboard (contains keys; do not share).",
        ["诊断信息已复制到剪贴板"] = "Diagnostics copied to clipboard.",
        ["复制失败："] = "Copy failed: ",
        ["填地址与密码后点「探测并保存」；密码本机凭据保存，单文件备份会包含。"] =
            "Enter address and password, then Probe and save; the password is kept locally and included in the one-file backup.",
        ["正在连接路由器并读取系统信息…"] = "Connecting and reading router information…",

        // Settings page — basics / appearance
        ["基础 · 外观 · 插件 · 单文件迁移"] = "Basics · appearance · plugins · one-file migration",
        ["常规"] = "General",
        ["自动刷新间隔"] = "Refresh interval",
        ["5 分钟"] = "5 minutes",
        ["20 分钟"] = "20 minutes",
        ["60 分钟"] = "60 minutes",
        ["开机启动"] = "Start with Windows",
        ["后台驻留"] = "Keep running in tray",
        ["关闭主窗后隐藏到托盘；托盘右键可打开各页、开关悬浮条或退出"] =
            "Closing the window hides it to the tray; right-click the tray icon to open pages, toggle the bar or exit.",
        ["空闲自动屏保"] = "Idle screensaver",
        ["1 分钟"] = "1 minute",
        ["10 分钟"] = "10 minutes",
        ["写入 Windows 屏保设置，使用系统级 CCMonitor.scr（无应用内覆盖窗）"] =
            "Writes the Windows screensaver setting and uses the native CCMonitor.scr.",
        ["界面与背景"] = "Appearance & background",
        ["克制预设"] = "Restrained presets",
        ["玻璃效果"] = "Glass effect",
        ["厚毛玻璃"] = "Frosted glass",
        ["厚毛玻璃柔化背景，保留通透的圆角和厚边。"] = "Frosted glass softens the background and keeps the rounded, polished edges.",
        ["低"] = "Low",
        ["中"] = "Medium",
        ["高"] = "High",
        ["语言"] = "Language",
        ["低 / 中 / 高影响窗口透明度与模糊强度"] = "Low / medium / high control window opacity and blur.",
        ["背景"] = "Background",
        ["选本地图片"] = "Choose local image",
        ["供应商插件"] = "Provider plugins",
        ["可扩展"] = "Extensible",
        ["插件 = 供应商；类型 = 余额卡片的显示方式。"] =
            "Plugin = supplier; type = how its balance card is drawn.",
        ["导入插件"] = "Import plugin",
        ["添加供应商"] = "Add supplier",
        ["插件规范"] = "Plugin spec",
        ["目录"] = "Folder",
        ["内置 CommandCode · windows 三段额度"] = "Built-in CommandCode · windows, three windows",
        ["配置备份与恢复"] = "Configuration backup & restore",
        ["单文件"] = "Single file",
        ["一个 ccmonitor.conf 保存全部配置；导入即恢复。"] =
            "One ccmonitor.conf holds all settings; import to restore everything.",
        ["生成后可编辑条目；导入会覆盖本机配置。"] =
            "Generate to edit entries; import overwrites this PC's configuration.",
        ["生成"] = "Generate",
        ["导出"] = "Export",
        ["导入恢复"] = "Import & restore",
        ["复制"] = "Copy",
        ["文件：%APPDATA%\\CCMonitor\\ccmonitor.conf"] = "File: %APPDATA%\\CCMonitor\\ccmonitor.conf",
        ["含 API Key 和路由器密码（明文）；只放在自己可信的磁盘。"] =
            "Contains API keys and the router password in plain text; keep it on trusted storage only.",
        ["软路由连接"] = "Router connection",
        ["探测后自动填充型号 / 固件，并保存到本机资料"] =
            "Probe to fill model and firmware, then save the local profile.",
        ["地址"] = "Address",
        ["端口"] = "Port",
        ["用户"] = "User",
        ["密码（备份文件会包含）"] = "Password (included in the backup)",
        ["探测并保存"] = "Probe and save",
        ["诊断与关于"] = "Diagnostics & about",
        ["可选"] = "Optional",
        ["打开配置目录"] = "Open config folder",
        ["复制诊断信息"] = "Copy diagnostics",
        ["版本"] = "Version",
        ["运行时"] = "Runtime",
        ["可选；不参与恢复。卸载时可勾选删除全部数据。"] =
            "Optional; not part of restore. Uninstall can remove all local data.",
        ["CCMonitor v4 · core 已接入"] = "CCMonitor v4 · core connected",
        ["简体中文"] = "Simplified Chinese",
        ["实例"] = "account(s)",
        ["段"] = "fields",
        ["时段 / 周 / 总额度"] = "Windows / week / total",
        ["余额金额"] = "Balance amount",
        ["剩余百分比"] = "Remaining percent",
        ["雾白"] = "Mist",
        ["米砂"] = "Sand",
        ["青雾"] = "Sage",
        ["淡墨"] = "Ash",
        ["纸纹"] = "Paper",
        ["插件规范文件缺失："] = "Plugin spec is missing: ",
        ["打开插件规范失败："] = "Failed to open plugin spec: ",
    };

    public static string CurrentLanguage { get; private set; } = "zh-CN";

    public static event EventHandler? Changed;

    public static bool IsEnglish =>
        CurrentLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public static string T(string zh)
    {
        if (!IsEnglish) return zh;
        return En.TryGetValue(zh, out var en) ? en : zh;
    }

    public static void SetLanguage(string? language, bool notify = true)
    {
        CurrentLanguage = (language ?? "zh-CN").StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? "en-US"
            : "zh-CN";
        if (notify) Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Translates static strings in a page. Dynamic status is translated at its call site.</summary>
    public static void Apply(DependencyObject root)
    {
        if (root is null) return;
        try
        {
            switch (root)
            {
                case TextBlock tb when !string.IsNullOrEmpty(tb.Text):
                    tb.Text = T(tb.Text);
                    break;
                case TextBox box:
                    if (box.Header is string h1) box.Header = T(h1);
                    if (!string.IsNullOrEmpty(box.PlaceholderText)) box.PlaceholderText = T(box.PlaceholderText);
                    break;
                case PasswordBox pwd:
                    if (pwd.Header is string h2) pwd.Header = T(h2);
                    break;
                case ContentControl cc when cc.Content is string s && !string.IsNullOrEmpty(s):
                    cc.Content = T(s);
                    break;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                Apply(VisualTreeHelper.GetChild(root, i));
            }
        }
        catch
        {
            // Translation must never block the settings page.
        }
    }
}
