using CCMonitor.V4.Prototype.Services.Config;

namespace CCMonitor.V4.Prototype.Services.Core;

/// <summary>
/// UI-owned settings that core does not persist through the ABI
/// (core keeps providers/proxy; refresh cadence and backup target are host-side).
/// </summary>
public sealed class UiSettings
{
    /// <summary>0 = legacy file (pre-2026-12). Used to migrate defaults once.</summary>
    public int SettingsVersion { get; set; }
    public string Proxy { get; set; } = string.Empty;
    /// <summary>zh-CN / en-US. 设置页和左侧导航即时切换，其他页面逐步接入。</summary>
    public string Language { get; set; } = "zh-CN";
    public string BackupUrl { get; set; } = string.Empty;
    public string BackupUser { get; set; } = string.Empty;
    public string BackupSavePath { get; set; } = string.Empty;
    /// <summary>配置备份文件默认保存目录；只在本机使用，不写进跨设备恢复包。</summary>
    public string PortableExportDir { get; set; } = string.Empty;
    public int AutoRefreshMinutes { get; set; } = 20;
    // Floating bar (v2 parity): system grid, capsule background, opacity %, font px, saved position.
    public bool BarSystem { get; set; } = true;
    public bool BarCapsule { get; set; } = true;
    /// <summary>
    /// true = 悬浮栏文字直接画在任务栏上（无胶囊/背板）；false = 4.5.0 的
    /// 毛玻璃胶囊。默认 true，满足“文字原生嵌入任务栏”。
    /// </summary>
    public bool BarBareText { get; set; } = true;
    /// <summary>Floating bar should come back automatically on the next launch.</summary>
    public bool BarEnabled { get; set; } = true;

    // Which items the strip prints (user-selectable, same idea as TrafficMonitor).
    public bool BarShowCpu { get; set; } = true;
    public bool BarShowRam { get; set; } = true;
    public bool BarShowGpu { get; set; } = true;
    public bool BarShowVram { get; set; } = true;
    /// <summary>
    /// 条首显示当前出口 IP 的国家/地区国旗（点位卡片和原生嵌字两套版式共用）。
    /// 系统屏保（CCMonitor.scr）不读这个开关，国旗只在任务栏悬浮条上出现。
    /// </summary>
    public bool BarShowIp { get; set; } = true;

    /// <summary>
    /// 悬浮条版式由 BarStyleCatalog 统一维护。
    /// 字体、分隔符、是否画圆点、是否用方块柱状图都由 BarStyleCatalog 决定，
    /// 设置页预览和任务栏真实绘制读同一个值。
    /// </summary>
    public string BarStyle { get; set; } = "glass";

    /// <summary>低注意力点阵的色板 id：auto / emerald / ice / violet / amber / coral / graphite / multi。</summary>
    public string BarPalette { get; set; } = "auto";

    // Native screen-saver modules (read by CCMonitor.scr).
    public bool SaverShowClock { get; set; } = true;
    public bool SaverShowQuota { get; set; } = true;
    public bool SaverShowMetrics { get; set; } = true;

    /// <summary>
    /// 屏保主题 id 见 SaverThemeIds。
    /// CCMonitor.scr 读同一个键决定版式；缺省或旧配置无此键 = editorial。
    /// 切换主题只改这个值，不复制/替换 .scr 文件。
    /// </summary>
    public string SaverTheme { get; set; } = "editorial";

    public string SaverEngine => PluginCatalog.Face(SaverTheme).Engine;
    public string SaverAccent => PluginCatalog.Face(SaverTheme).Accent;
    public int BarOpacity { get; set; } = 100;
    public int BarFontSize { get; set; }
    public int BarX { get; set; } = -1;
    public int BarY { get; set; } = -1;

    /// <summary>性能页采样间隔（毫秒）。1000 = 实时档，其余对齐 C 版 15/30/90 s。</summary>
    public int PerformanceRefreshMs { get; set; } = 1000;

    /// <summary>
    /// 屏保参与显示的屏幕下标集合。空数组 = 全部屏幕（默认），与 C 版语义一致。
    /// CCMonitor.scr 读取同一份设置决定在哪块屏上绘制。
    /// </summary>
    public int[] SaverDisplayIndexes { get; set; } = Array.Empty<int>();

    /// <summary>
    /// 供应商卡片/套餐条目的统一显示顺序（core + host 跨分组）。
    /// 空数组 = 跟随合并快照的原始顺序；总览、悬浮条、屏保、任务栏都读这一份，
    /// 避免各页面各自排序、互不同步。
    /// </summary>
    public string[] ProviderOrderIds { get; set; } = Array.Empty<string>();

    /// <summary>
    /// 悬浮条要显示的套餐条目 id 集合（来自总览页供应商）。
    /// 空数组 = 显示全部已启用条目，与 C 版 bar->items[] 的语义一致。
    /// 具体先后由 <see cref="ProviderOrderIds"/> 决定，不再依赖数组顺序。
    /// </summary>
    public string[] BarQuotaIds { get; set; } = Array.Empty<string>();

    /// <summary>
    /// 已经出现在「显示内容」列表里的供应商 id。用来区分「用户主动取消勾选」
    /// 和「新添加、还没进过列表」：只有后者会自动补进 BarQuotaIds。
    /// </summary>
    public string[] BarQuotaKnownIds { get; set; } = Array.Empty<string>();

    /// <summary>Closing the main window hides it to the tray instead of exiting.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 自动屏保总开关（系统级 CCMonitor.scr，写 HKCU\Control Panel\Desktop）。
    /// 2026-12-04 起默认开启：装好即有「空闲后自动屏保」，屏保页可关，
    /// 关掉的选择存进本文件后不会再被启动逻辑强行打开。
    /// </summary>
    public bool SaverEnabled { get; set; } = true;
    public int SaverIdleMinutes { get; set; } = 10;

    // Page backdrop: "preset" (one of BackdropService.Presets) or "custom" (user image).
    public string BackgroundMode { get; set; } = "preset";
    public string BackgroundPreset { get; set; } = BackdropService.DefaultPresetId;
    public string BackgroundImagePath { get; set; } = string.Empty;

    public static string ConfigDir => App.UiSmokeProfile ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CCMonitor");

    /// <summary>
    /// 某些受限令牌（安装器提权、受管沙箱）拿不到 Roaming 的写权限。
    /// 此时退回 LocalAppData，保证悬浮条开关/位置仍能落盘，而不是每秒
    /// 抛一次 UnauthorizedAccessException。
    /// </summary>
    internal static string LocalConfigDir => App.UiSmokeProfile ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CCMonitor");

    public static string DefaultBackupDir => Path.Combine(ConfigDir, "backups");

    public static string DefaultPortableExportDir
    {
        get
        {
            if (App.UiSmokeProfile is not null) return DefaultBackupDir;
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return string.IsNullOrWhiteSpace(docs)
                ? DefaultBackupDir
                : Path.Combine(docs, "CCMonitorBackups");
        }
    }

    private static readonly string FilePath = Path.Combine(ConfigDir, "ui-settings.json");
    private static readonly string LocalFilePath = Path.Combine(LocalConfigDir, "ui-settings.json");
    private static bool _useLocalFallback;
    private static readonly object Sync = new();
    private static UiSettings? _current;
    internal static bool LoadFailed { get; private set; }
    internal const string LoadFailureMessage =
        "无法读取 ui-settings.json，已暂停写入。请保留原文件，修复它或将它移出配置目录，再重新启动或载入备份。";

    public static UiSettings Current
    {
        get
        {
            lock (Sync)
            {
                if (_current is null) _current = Load();
                return _current;
            }
        }
    }

    public static void Reload()
    {
        lock (Sync) _current = Load();
    }

    public void Save() => _ = WriteDisk(this);

    /// <summary>Same as <see cref="Save"/> but reports whether the file really landed.</summary>
    public bool TrySave() => WriteDisk(this);

    private static UiSettings Load()
    {
        LoadFailed = false;
        try
        {
            // A successful fallback write can coexist with a stale roaming copy.
            var localNewer = File.Exists(LocalFilePath) && (!File.Exists(FilePath)
                || File.GetLastWriteTimeUtc(LocalFilePath) > File.GetLastWriteTimeUtc(FilePath));
            var source = localNewer ? LocalFilePath : FilePath;
            if (!File.Exists(source)) source = null;
            if (source is not null)
            {
                var text = File.ReadAllText(source);
                var loaded = System.Text.Json.JsonSerializer.Deserialize<UiSettings>(text);
                if (loaded is not null)
                {
                    // 老配置或手工编辑的 JSON 里显式存了 null 数组时，反序列化会把
                    // 属性覆盖成 null；下游 foreach/IndexOf 会直接 NRE。这里统一兜底
                    // 为空数组，字段名与默认语义不变。
                    loaded.SaverDisplayIndexes ??= Array.Empty<int>();
                    loaded.ProviderOrderIds ??= Array.Empty<string>();
                    loaded.BarQuotaIds ??= Array.Empty<string>();
                    loaded.BarQuotaKnownIds ??= Array.Empty<string>();

                    loaded.AutoRefreshMinutes = RefreshSchedule.Normalize(loaded.AutoRefreshMinutes);
                    loaded.SaverIdleMinutes = loaded.SaverIdleMinutes is 2 or 5 or 10 or 20
                        ? loaded.SaverIdleMinutes : 10;
                    loaded.BackgroundMode ??= "preset";
                    loaded.BackgroundImagePath ??= string.Empty;
                    if (loaded.BackgroundPreset is null or "prism") loaded.BackgroundPreset = BackdropService.DefaultPresetId;
                    var before = loaded.SettingsVersion;
                    if (string.IsNullOrWhiteSpace(loaded.BackupSavePath))
                        loaded.BackupSavePath = DefaultBackupDir;
                    if (string.IsNullOrWhiteSpace(loaded.PortableExportDir))
                        loaded.PortableExportDir = DefaultPortableExportDir;
                    // One-time migration: the bar used to ship without its glass
                    // capsule, which is why it looked "flattened into the taskbar".
                    if (loaded.SettingsVersion < 1)
                    {
                        loaded.SettingsVersion = 1;
                        loaded.BarCapsule = true;
                    }
                    // v2: the strip is now a WS_CHILD of Shell_TrayWnd, so saved
                    // positions switched from screen coords to taskbar-client coords.
                    // Old values would place the bar at the wrong spot -> recenter once.
                    if (loaded.SettingsVersion < 2)
                    {
                        loaded.SettingsVersion = 2;
                        // Horizontal position is equivalent in client space (the
                        // taskbar client starts at x=0); only the vertical offset
                        // needs a fresh centered placement.
                        loaded.BarY = -1;
                    }
                    // v3 (2026-12-04): 自动屏保改为默认开启。老配置只强制打开这一次，
                    // 之后用户在屏保页关掉会被尊重（版本号已升到 3，不再重跑本分支）。
                    if (loaded.SettingsVersion < 3)
                    {
                        loaded.SettingsVersion = 3;
                        loaded.SaverEnabled = true;
                    }
                    // v4 (2026-12-08): 屏保改成单 .scr 内置四主题，新增 SaverTheme。
                    // 老配置没有这个键 → 反序列化得到 null/空，统一落到 editorial；
                    // 非法/已废弃的 id 也在这里归一，避免 .scr 里出现未知主题。
                    if (loaded.SettingsVersion < 4)
                    {
                        loaded.SettingsVersion = 4;
                        loaded.SaverTheme = NormalizeSaverTheme(loaded.SaverTheme);
                    }
                    else
                    {
                        loaded.SaverTheme = NormalizeSaverTheme(loaded.SaverTheme);
                    }
                    // v5 (2026-12-09): 老配置统一回到 4.5.0 的毛玻璃胶囊；
                    // 原生透明版式已按用户要求撤回。
                    if (loaded.SettingsVersion < 5)
                    {
                        loaded.SettingsVersion = 5;
                        loaded.BarStyle = "glass";
                    }
                    // v6 (2026-12-09): 「显示内容」记住已经见过的供应商，新供应商
                    // 第一次出现时自动勾进 BarQuotaIds；用户之后手动取消的不会被重加。
                    if (loaded.SettingsVersion < 6)
                    {
                        loaded.SettingsVersion = 6;
                        loaded.BarQuotaKnownIds ??= Array.Empty<string>();
                    }
                    // 旧文件里可能还存着 "native"（v5 试用期写入）；归一化到
                    // 当前存在的版式，避免悬浮条静默回退到第一条却让设置页无选中项。
                    loaded.BarStyle = CCMonitor.V4.Prototype.Services.BarStyleCatalog.Normalize(loaded.BarStyle);
                    // v7 (2026-12-10): 点阵色板入口已移除，历史配色统一回到自动分档；
                    // 语言切换入口也已收起，避免只翻译导航/设置页造成半中半英。
                    if (loaded.SettingsVersion < 7)
                    {
                        loaded.SettingsVersion = 7;
                        loaded.BarPalette = "auto";
                        loaded.Language = "zh-CN";
                    }
                    else
                    {
                        loaded.BarPalette = "auto";
                        loaded.Language = "zh-CN";
                    }
                    // 迁移后立刻落盘：否则下次启动 SettingsVersion 仍是旧值，
                    // 迁移分支会每次重跑（虽然幂等，但会覆盖用户的开关）。
                    using var document=System.Text.Json.JsonDocument.Parse(text);
                    if (loaded.SettingsVersion != before || !document.RootElement.TryGetProperty("SaverEngine",out var engine)
                        || engine.ValueKind!=System.Text.Json.JsonValueKind.String || engine.GetString()!=loaded.SaverEngine)
                        WriteLocked(loaded);
                    return loaded;
                }
                throw new InvalidDataException("ui-settings.json 为空。");
            }
        }
        catch (Exception ex)
        {
            LoadFailed = true;
            Program.Log("UiSettings.Load", ex);
        }

        // 全新安装（无 ui-settings.json）：默认值即最新版语义（自动屏保默认开），
        // SettingsVersion 直接给当前版，避免下次加载时重跑历史迁移。
        return new UiSettings
        {
            BarStyle = "prism",
            SaverTheme = "luna",
            BarEnabled = !LoadFailed,
            SaverEnabled = !LoadFailed,
            BackupSavePath = DefaultBackupDir,
            PortableExportDir = DefaultPortableExportDir,
            SettingsVersion = 7,
        };
    }

    /// <summary>屏保主题 id 白名单；空值/未知一律回 editorial（与 C 侧回退一致）。</summary>
    public static string[] SaverThemeIds => PluginCatalog.Savers.Where(p=>p.Enabled).Select(p=>p.Id).ToArray();

    public static string NormalizeSaverTheme(string? id)
    {
        var value = (id ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var candidate in SaverThemeIds)
            if (candidate == value) return value;
        return PluginCatalog.Face("editorial").Id;
    }

    /// <summary>把设置序列化写盘（迁移与 Save 共用）。</summary>
    private static bool WriteDisk(UiSettings settings)
    {
        lock (Sync)
        {
            // A page or background worker holding a pre-import instance must not
            // overwrite the freshly restored settings.
            if (LoadFailed || (_current is not null && !ReferenceEquals(_current, settings))) return false;
            return WriteLocked(settings);
        }
    }

    private static bool WriteLocked(UiSettings settings)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(settings,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

        if (!_useLocalFallback)
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                WriteAtomic(FilePath, json);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                // 只提示一次，然后永久改用 LocalAppData；不再每秒刷日志。
                _useLocalFallback = true;
                Program.Log("UiSettings.WriteDisk",
                    new InvalidOperationException("Roaming 配置不可写，改用 LocalAppData。"));
            }
            catch (Exception ex)
            {
                Program.Log("UiSettings.WriteDisk", ex);
                return false;
            }
        }

        try
        {
            Directory.CreateDirectory(LocalConfigDir);
            WriteAtomic(LocalFilePath, json);
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("UiSettings.WriteDisk(local)", ex);
            return false;
        }
    }

    /// <summary>
    /// 先写 .tmp 再原子替换；直接 File.WriteAllText 在进程被杀/断电时
    /// 会留下半截 JSON，下一次启动就回退到默认值（悬浮条位置、屏保开关全丢）。
    /// </summary>
    private static void WriteAtomic(string path, string json)
    {
        AtomicConfigFile.WriteAllText(path, json);
    }
}


