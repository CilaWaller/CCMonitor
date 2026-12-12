using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Devices;
using CCMonitor.V4.Prototype.Services.Providers;
using CCMonitor.V4.Prototype.Services.Router;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// The single plain-text, line-oriented file that carries everything needed
/// to rebuild this installation on a new PC: every UI setting, every router,
/// every core provider and host plugin/provider instance and the glass level.
///
/// format=2 is a full snapshot: importing it replaces all of those collections
/// instead of merging into whatever is already on the machine. Older files
/// without a format marker keep the legacy incremental behavior.
///
/// This is both the human-readable snapshot and the restore file. The old
/// zip-based "local backup" and the separate storage-location page were
/// duplicates and have been retired.
/// </summary>
public static class PortableConfigService
{
    public const int CurrentFormat = 2;
    private const int LatestSettingsVersion = 7;
    private const int MaxArchiveBytes = 32 * 1024 * 1024;

    public static string FilePath => Path.Combine(UiSettings.ConfigDir, "ccmonitor.conf");

    private static readonly JsonSerializerOptions FlatJson = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly Dictionary<string, System.Reflection.PropertyInfo> SettingsProperties = typeof(UiSettings)
        .GetProperties()
        .Where(property => property.CanWrite && property.GetIndexParameters().Length == 0
            && property.Name != nameof(UiSettings.PortableExportDir))
        .ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);

    public static string Build()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# CCMonitor 全量配置（明文，含 API Key / 路由器密码，请勿公开分享）");
        sb.AppendLine("# 条目格式：key=value；[section] 分组。format=2 的导入会整表替换全部配置。");
        sb.AppendLine();

        sb.AppendLine("[meta]");
        sb.AppendLine("version=" + AppVersion());
        sb.AppendLine("format=" + CurrentFormat);
        sb.AppendLine("exported=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        sb.AppendLine();

        sb.AppendLine("[app]");
        var settings = UiSettings.Current;
        if (UiSettings.LoadFailed) throw new InvalidDataException(UiSettings.LoadFailureMessage);
        foreach (var p in SettingsProperties.Values.OrderBy(p => p.Name))
        {
            object? value = p.GetValue(settings);
            string text = value switch
            {
                null => string.Empty,
                string s => s,
                bool b => b ? "true" : "false",
                int i => i.ToString(CultureInfo.InvariantCulture),
                int[] ints => string.Join(",", ints),
                string[] strings => string.Join(",", strings.Select(EscapeListValue)),
                _ => string.Empty,
            };
            if (text.Contains('\n') || text.Contains('\r')) text = text.Replace("\r", " ").Replace("\n", " ");
            sb.AppendLine(p.Name + "=" + text);
        }
        sb.AppendLine();

        // 全部软路由，而不是只导出当前连接；密码跟着自己的 profile 走。
        sb.AppendLine("[routers]");
        sb.AppendLine("json=" + JsonSerializer.Serialize(CaptureRouters(), FlatJson));
        sb.AppendLine();

        // core 的四个内置供应商 + 它们的字段值（本地与导出均为明文）。
        if (!CoreRuntime.IsAvailable)
            throw new InvalidDataException("核心服务或供应商配置不可用，无法生成完整备份。");
        sb.AppendLine("[coreproviders]");
        sb.AppendLine("available=true");
        sb.AppendLine("json=" + JsonSerializer.Serialize(CaptureCoreProviders(), FlatJson));
        sb.AppendLine();

        var host = AppServices.HostProviders.CaptureForBackup();
        ValidateAccountList(host.Plugins, host.Accounts);
        sb.AppendLine("[plugins]");
        sb.AppendLine("json=" + JsonSerializer.Serialize(host.Plugins, FlatJson));
        sb.AppendLine();
        sb.AppendLine("[providers]");
        sb.AppendLine("json=" + JsonSerializer.Serialize(host.Accounts, FlatJson));
        sb.AppendLine();

        sb.AppendLine();

        // 设备性能页的台账（含 SSH 密码，明文）。
        sb.AppendLine("[devices]");
        using (var devices = JsonDocument.Parse(DeviceStore.ExportJson()))
            sb.AppendLine("json=" + JsonSerializer.Serialize(devices.RootElement, FlatJson));
        sb.AppendLine();

        // 密码本条目（明文）。4.6.48 之前这一块完全没进备份，换机后密码本是空的。
        var vault = CaptureVault(out var vaultError);
        if (vaultError is not null)
            throw new InvalidDataException("无法生成完整备份，密码本读取失败。请先重新载入密码本。");
        sb.AppendLine("[vault]");
        sb.AppendLine("available=true");
        sb.AppendLine("json=" + JsonSerializer.Serialize(vault, FlatJson));
        sb.AppendLine();

        sb.AppendLine("[glass]");
        sb.AppendLine("level=" + (int)GlassEffectSettings.Current);
        sb.AppendLine();

        return sb.ToString();
    }

    public static void SaveToDisk(string? text = null)
    {
        Directory.CreateDirectory(UiSettings.ConfigDir);
        AtomicConfigFile.WriteAllText(FilePath, text ?? Build());
    }

    /// <summary>
    /// Write the exact same single-file format to a user-picked path.
    /// 4.6.48：passphrase 非空时整份内容先被口令加密，再落盘。
    /// </summary>
    public static void ExportTo(string path, string? passphrase = null, string? text = null)
    {
        var body = text ?? Build();
        ParseForImport(body, out _);

        if (!string.IsNullOrEmpty(passphrase))
            body = ConfigArchiveCrypto.Encrypt(body, passphrase);

        RejectOversizedArchive(Encoding.UTF8.GetByteCount(body));
        AtomicConfigFile.WriteAllText(path, body);
    }

    /// <summary>
    /// 读出备份文件的明文正文（加密文件自动解密）。供界面在真正导入前
    /// 校验口令，避免确认框点完才报“口令不对”。
    /// </summary>
    public static string ReadArchiveText(string path, string? passphrase) =>
        DecodeArchiveText(ReadArchivePayloadAsync(path).GetAwaiter().GetResult(), passphrase);

    public static string DecodeArchiveText(string raw, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidDataException("备份文件为空。");
        RejectOversizedArchive(Encoding.UTF8.GetByteCount(raw));
        return ConfigArchiveCrypto.IsEncrypted(raw)
            ? ConfigArchiveCrypto.Decrypt(raw, passphrase ?? string.Empty)
            : raw;
    }

    public static async Task<string> ReadArchivePayloadAsync(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            RejectOversizedArchive(stream.Length);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, throwOnInvalidBytes: true));
            var text = await reader.ReadToEndAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("备份文件为空。");
            return text;
        }
        catch (FileNotFoundException ex)
        {
            throw new FileNotFoundException("找不到备份文件。", path, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new InvalidDataException("无法读取备份文件：" + ex.Message, ex);
        }
    }

    private static void RejectOversizedArchive(long bytes)
    {
        if (bytes > MaxArchiveBytes)
            throw new InvalidDataException("备份文件超过 32 MB。");
    }

    /// <summary>Checks the archive before confirmation without changing live configuration.</summary>
    public static IReadOnlyList<string> GetImportSections(string text)
    {
        var sections = ParseForImport(text, out _);
        return sections.Where(section => section.Value.Count != 0 && section.Key != "meta"
            && (section.Key is not ("coreproviders" or "vault") || IsAvailable(sections, section.Key)))
            .Select(section => section.Key).ToArray();
    }

    public static string ImportFrom(string path, string? passphrase = null)
    {
        var text = ReadArchiveText(path, passphrase);

        try
        {
            return Apply(text);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("备份文件格式错误：" + ex.Message, ex);
        }
    }

    /// <summary>A pre-import copy of the local state is written before any destructive step.</summary>
    public static string Apply(string text)
    {
        var sections = ParseForImport(text, out bool full);
        bool replaceVault = full && IsAvailable(sections, "vault");

        // 先保存一份本机完整状态（内存快照），解析或中途失败时把所有集合
        // 恢复到同一个事务点，避免只恢复核心供应商、路由密码却已删掉。
        var rollback = CaptureImportSnapshot();
        if (replaceVault && !rollback.VaultAvailable)
            throw new InvalidDataException("无法读取本机密码本，已取消导入以保留当前条目。");

        // 可读的全量配置也先落盘；即使导入失败，用户还能从 ccmonitor.conf 恢复。
        SaveToDisk();

        var notes = new List<string>();
        bool coreChanged = false, vaultChanged = false;
        try
        {
            if (full)
            {
                coreChanged = IsAvailable(sections, "coreproviders") && CoreRuntime.Core != IntPtr.Zero;
                var idMap = ApplyFullCoreProviders(sections, notes);
                ApplyFullHostProviders(sections, notes);
                ApplyFullRouters(sections, notes);
                ApplyApp(sections, resetDefaults: true, idMap, notes);
                ApplyFullDevices(sections, notes);
                ApplyFullVault(sections, notes);
                vaultChanged = replaceVault;
                ApplyFullGlass(sections, notes);
            }
            else
            {
                ApplyApp(sections, resetDefaults: false, new Dictionary<string, string>(), notes);
                ApplyLegacyRouter(sections, notes);
                ApplyLegacyPlugins(sections, notes);
                ApplyLegacyAccounts(sections, notes);
            }
        }
        catch (Exception ex)
        {
            var rollbackError = RestoreImportSnapshot(rollback, coreChanged, vaultChanged);
            var detail = rollbackError.Length == 0
                ? "已恢复到导入前状态"
                : "已尽力恢复，但仍有失败项：" + rollbackError;
            throw new InvalidDataException($"导入失败，{detail}。原因：{ex.Message}", ex);
        }

        return notes.Count == 0 ? "没有可应用的条目" : string.Join("｜", notes);
    }

    private static void ValidateFull(Dictionary<string, Dictionary<string, string>> sections)
    {
        // format=2 is a complete snapshot. Missing sections would otherwise be
        // treated as “empty”, silently clearing live data such as routers or
        // provider accounts. Refuse the file before any collection is touched.
        foreach (var name in new[] { "app", "routers", "coreproviders", "plugins", "providers", "glass" })
        {
            if (!sections.ContainsKey(name))
                throw new InvalidDataException($"备份缺少 [{name}] 段，文件不完整，已拒绝导入。");
        }
        if (!sections["app"].Keys.Any(SettingsProperties.ContainsKey))
            throw new InvalidDataException("备份的 [app] 段缺少可识别的设置，已拒绝导入。");
        foreach (var (key, value) in sections["app"])
        {
            if (SettingsProperties.TryGetValue(key, out var property)
                && ConvertValue(property.PropertyType, value) is null)
                throw new InvalidDataException($"[app] 的 {key} 值无效。");
        }

        foreach (var name in new[] { "vault", "coreproviders" })
        {
            if (sections.TryGetValue(name, out var section) && section.TryGetValue("available", out var flag)
                && !bool.TryParse(flag, out _))
                throw new InvalidDataException($"[{name}] 的 available 标记无效，已拒绝导入。");
        }

        // Parse everything before deleting any live collection. A malformed
        // JSON block must fail the import while the old config is still intact.
        var routers = ParseJson<List<PortableRouter>>(RequireValue(sections, "routers", "json"), "routers");
        if (routers.Any(item => item?.Profile is null || string.IsNullOrWhiteSpace(item.Profile.Host)))
            throw new InvalidDataException("[routers] 存在缺少主机地址的条目。");
        var coreProviders = ParseJson<List<PortableCoreProvider>>(
            RequireValue(sections, "coreproviders", "json"), "coreproviders");
        if (coreProviders.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id)
            || item.Kind < 0 || item.Kind >= NativeCore.CCM_PROVIDER_KIND_COUNT))
            throw new InvalidDataException("[coreproviders] 存在缺少 id 或类型不受支持的条目。");
        if (coreProviders.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != coreProviders.Count)
            throw new InvalidDataException("[coreproviders] 存在重复的 id。");

        var plugins = ParseJson<List<ProviderPluginDefinition>>(RequireValue(sections, "plugins", "json"), "plugins");
        var accounts = ParseJson<List<HostProviderAccount>>(RequireValue(sections, "providers", "json"), "providers");
        ValidatePluginList(plugins);
        ValidateAccountList(plugins, accounts);
        if (sections.ContainsKey("devices") &&
            !DeviceStore.ValidateImportJson(RequireValue(sections, "devices", "json"), out var deviceError))
            throw new InvalidDataException("[devices] " + deviceError);

        // Devices and the vault are optional for backward compatibility.
        if (sections.ContainsKey("vault"))
        {
            var vault = ParseJson<List<PortableVaultItem>>(RequireValue(sections, "vault", "json"), "vault");
            if (vault.Count > CoreVaultService.MaxEntries || vault.Any(item =>
                item is null || !Enum.IsDefined((VaultKind)item.Kind) ||
                !CoreVaultService.IsValidName(item.Name) || item.Fields is null ||
                item.Fields.Any(pair => !CoreVaultService.Supports((VaultKind)item.Kind, (VaultField)pair.Key) ||
                    !CoreVaultService.IsValidValue((VaultField)pair.Key, pair.Value))))
                throw new InvalidDataException("[vault] 条目数量、名称、字段类型或长度不受支持，已拒绝导入。");
        }

        if (!int.TryParse(RequireValue(sections, "glass", "level"), out int glass) || !Enum.IsDefined((GlassEffectLevel)glass))
            throw new InvalidDataException("glass.level 不是有效的玻璃效果档位。");
    }



    private static string RequireValue(Dictionary<string, Dictionary<string, string>> sections, string name, string key)
    {
        var value = SectionValue(sections, name, key, string.Empty);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidDataException($"备份缺少 [{name}] 的 {key}，文件不完整，已拒绝导入。")
            : value;
    }

    private static bool IsAvailable(Dictionary<string, Dictionary<string, string>> sections, string name) =>
        sections.TryGetValue(name, out var section)
        && (!section.TryGetValue("available", out var available)
            || !available.Trim().Equals("false", StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, string> ApplyFullCoreProviders(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        if (!IsAvailable(sections, "coreproviders"))
        {
            notes.Add("核心供应商：导出时 core 不可用，已保留本机现有配置");
            return new Dictionary<string, string>();
        }

        var imported = ParseJson<List<PortableCoreProvider>>(SectionJson(sections, "coreproviders"), "coreproviders");
        var oldSnapshot = CaptureCoreProviders();
        var existing = oldSnapshot
            .Select(p => p.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (imported.Count > 0 && CoreRuntime.Core == IntPtr.Zero)
            throw new InvalidDataException("core 未初始化，无法导入核心供应商");

        if (CoreRuntime.Core == IntPtr.Zero)
            return new Dictionary<string, string>();

        // AddProvider appends a suffix to an existing name. Clear the old
        // collection first, then write the final state only after all additions.
        // Apply owns rollback for all sections, including this one.
        foreach (var oldId in existing)
        {
            int rc = CoreConfigService.RemoveProvider(oldId);
            if (rc != 0 && rc != NativeCore.CCM_ERR_NOT_FOUND)
                throw new InvalidDataException($"移除旧核心供应商失败：{oldId}");
        }
        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in imported)
            RestoreCoreProvider(item, idMap);
        if (CoreConfigService.SaveConfig() != NativeCore.CCM_OK)
            throw new InvalidDataException("核心供应商配置写盘失败。");

        notes.Add($"核心供应商 {imported.Count} 个（旧 {existing.Count} 个已替换）");
        return idMap;
    }

    private static void RestoreCoreProvider(PortableCoreProvider item, Dictionary<string, string> idMap)
    {
        int rc = CoreConfigService.AddProvider(item.Kind,
            string.IsNullOrWhiteSpace(item.Name) ? ProviderKindSpec.Get(item.Kind).DefaultName : item.Name,
            out var newId);
        if (rc != NativeCore.CCM_OK || string.IsNullOrWhiteSpace(newId))
            throw new InvalidDataException($"新增核心供应商失败：{item.Name}");

        idMap[item.Id] = newId;
        foreach (var pair in item.Fields ?? new Dictionary<int, string>())
        {
            if (string.IsNullOrEmpty(pair.Value)) continue;
            if (CoreConfigService.SetProviderField(newId, pair.Key, pair.Value) != NativeCore.CCM_OK)
                throw new InvalidDataException($"写入核心供应商字段失败：{item.Name} / {pair.Key}");
        }
        if (CoreConfigService.SetProviderEnabled(newId, item.Enabled) != NativeCore.CCM_OK)
            throw new InvalidDataException($"写入核心供应商启用状态失败：{item.Name}");
    }

    private static void ApplyFullHostProviders(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        var pluginsJson = SectionJson(sections, "plugins");
        var accountsJson = SectionJson(sections, "providers");
        if (!AppServices.HostProviders.ReplaceAll(pluginsJson, accountsJson, out var error))
            throw new InvalidDataException("供应商插件/实例整表替换失败：" + error);

        notes.Add($"插件 {ParseJson<List<ProviderPluginDefinition>>(pluginsJson, "plugins").Count} 个");
        notes.Add($"供应商实例 {ParseJson<List<HostProviderAccount>>(accountsJson, "providers").Count} 个");
    }

    private static void ApplyFullRouters(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        var imported = ParseJson<List<PortableRouter>>(SectionJson(sections, "routers"), "routers");
        var old = RouterProfileStore.Load();

        var fresh = new List<RouterProfile>();
        foreach (var item in imported)
        {
            var profile = item.Profile;
            if (profile is null || string.IsNullOrWhiteSpace(profile.Host))
                continue;
            if (string.IsNullOrWhiteSpace(profile.Id))
                profile.Id = Guid.NewGuid().ToString("N");
            profile.User = string.IsNullOrWhiteSpace(profile.User) ? "root" : profile.User;
            profile.Port = profile.Port <= 0 ? 22 : profile.Port;
            fresh.Add(profile);
        }

        // 清单与凭据都写成功才算完成，任何写入失败均由外层事务恢复。
        if (!RouterProfileStore.Save(fresh))
            throw new InvalidDataException("routers.json 写入失败");
        foreach (var item in imported)
        {
            if (item.Profile is null || string.IsNullOrWhiteSpace(item.Profile.Host)
                || string.IsNullOrEmpty(item.Password)) continue;
            if (!RouterCredentials.Save(item.Profile, item.Password))
                throw new InvalidDataException($"路由器 {item.Profile.Endpoint} 的凭据写入失败");
        }
        var retainedTargets = imported
            .Where(item => item.Profile is not null && !string.IsNullOrWhiteSpace(item.Profile.Host)
                && !string.IsNullOrEmpty(item.Password))
            .Select(item => RouterCredentials.TargetFor(item.Profile))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in old.Concat(fresh).DistinctBy(RouterCredentials.TargetFor, StringComparer.OrdinalIgnoreCase))
        {
            if (!retainedTargets.Contains(RouterCredentials.TargetFor(profile)) && !RouterCredentials.TryDelete(profile))
                throw new InvalidDataException($"路由器 {profile.Endpoint} 的旧凭据清理失败");
        }
        RouterRuntime.ReloadProfiles();
        notes.Add($"软路由 {fresh.Count} 条（旧 {old.Count} 条已替换）");
    }

    // ------------------------------------------------------------------
    // 导入事务
    // ------------------------------------------------------------------
    private sealed class ImportSnapshot
    {
        public List<PortableCoreProvider> CoreProviders { get; set; } = new();
        public Dictionary<string, string> HostProviderFiles { get; set; } = new();
        public List<PortableRouter> Routers { get; set; } = new();
        public string DevicesJson { get; set; } = "{}";
        public List<PortableVaultItem> VaultItems { get; set; } = new();
        public bool VaultAvailable { get; set; }
        public int GlassLevel { get; set; }
        public string AppSettingsJson { get; set; } = "{}";
        public int SettingsVersion { get; set; }
    }

    private static ImportSnapshot CaptureImportSnapshot()
    {
        var snapshot = new ImportSnapshot
        {
            CoreProviders = CaptureCoreProviders(),
            DevicesJson = DeviceStore.ExportJson(),
            GlassLevel = (int)GlassEffectSettings.Current,
            SettingsVersion = UiSettings.Current.SettingsVersion,
            AppSettingsJson = JsonSerializer.Serialize(UiSettings.Current, FlatJson),
            Routers = CaptureRouters(),
            VaultItems = CaptureVault(out var vaultError),
            VaultAvailable = vaultError is null,
        };

        try
        {
            if (Directory.Exists(HostProviderService.ProvidersDir))
            {
                foreach (var file in Directory.EnumerateFiles(
                             HostProviderService.ProvidersDir, "*.json", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(HostProviderService.ProvidersDir, file);
                    snapshot.HostProviderFiles[rel] = File.ReadAllText(file);
                }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("无法保存插件/供应商导入前快照：" + ex.Message, ex);
        }

        return snapshot;
    }

    private static string RestoreImportSnapshot(ImportSnapshot snapshot, bool coreChanged, bool vaultChanged)
    {
        var errors = new List<string>();

        // 1) host providers: restore exact JSON files, then drop the in-memory cache.
        try
        {
            if (Directory.Exists(HostProviderService.ProvidersDir))
            {
                foreach (var file in Directory.EnumerateFiles(
                             HostProviderService.ProvidersDir, "*.json", SearchOption.AllDirectories).ToList())
                {
                    File.Delete(file);
                }
            }
            Directory.CreateDirectory(HostProviderService.ProvidersDir);
            foreach (var (rel, body) in snapshot.HostProviderFiles)
            {
                var path = Path.Combine(HostProviderService.ProvidersDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                AtomicConfigFile.WriteAllText(path, body);
            }
            AppServices.HostProviders.ReloadAll();
        }
        catch (Exception ex)
        {
            errors.Add("插件/实例恢复失败：" + ex.Message);
            Program.Log("PortableConfigService.RestoreHost", ex);
        }

        // 2) routers.
        try
        {
            var current = RouterProfileStore.Load();
            if (!RouterProfileStore.Save(snapshot.Routers.Select(r => r.Profile)))
                throw new InvalidDataException("路由器清单写盘失败。");
            var authorizedTargets = snapshot.Routers.Where(item => !string.IsNullOrEmpty(item.Password))
                .Select(item => RouterCredentials.TargetFor(item.Profile)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in current)
            {
                if (!authorizedTargets.Contains(RouterCredentials.TargetFor(profile)) && !RouterCredentials.TryDelete(profile))
                    errors.Add("新增路由器凭据清理失败：" + profile.Endpoint);
            }
            foreach (var item in snapshot.Routers)
            {
                if (!string.IsNullOrEmpty(item.Password) && !RouterCredentials.Save(item.Profile, item.Password))
                    errors.Add("路由器凭据恢复失败：" + item.Profile.Endpoint);
            }
            RouterRuntime.ReloadProfiles();
        }
        catch (Exception ex)
        {
            errors.Add("软路由恢复失败：" + ex.Message);
            Program.Log("PortableConfigService.RestoreRouters", ex);
        }

        // 3) core providers.
        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (coreChanged) RestoreCoreProviders(snapshot.CoreProviders, idMap);
        }
        catch (Exception ex)
        {
            errors.Add("核心供应商恢复失败：" + ex.Message);
            Program.Log("PortableConfigService.RestoreCore", ex);
        }

        // 4) UI settings and glass.
        try
        {
            var settings = UiSettings.Current;
            var restored = JsonSerializer.Deserialize<UiSettings>(snapshot.AppSettingsJson, FlatJson);
            if (restored is not null)
            {
                foreach (var prop in typeof(UiSettings).GetProperties()
                             .Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
                {
                    var value = prop.GetValue(restored);
                    if (value is string[] ids && IsProviderIdArray(prop.Name))
                        value = RemapIds(ids, idMap);
                    prop.SetValue(settings, value);
                }
                settings.SettingsVersion = snapshot.SettingsVersion;
                if (!settings.TrySave())
                    throw new InvalidDataException("界面设置写盘失败。");
                UiSettings.Reload();
            }
        }
        catch (Exception ex)
        {
            errors.Add("界面设置恢复失败：" + ex.Message);
            Program.Log("PortableConfigService.RestoreApp", ex);
        }



        try
        {
            if (!DeviceStore.ImportJson(snapshot.DevicesJson, out var error))
                errors.Add("性能设备恢复失败：" + error);
        }
        catch (Exception ex) { errors.Add("性能设备恢复失败：" + ex.Message); }

        try
        {
            if (vaultChanged) ReplaceVault(snapshot.VaultItems);
        }
        catch (Exception ex) { errors.Add("密码本恢复失败：" + ex.Message); }

        try
        {
            if (!GlassEffectSettings.TrySet((GlassEffectLevel)snapshot.GlassLevel))
                errors.Add("玻璃强度恢复失败：无法写入设置。");
        }
        catch (Exception ex) { errors.Add("玻璃强度恢复失败：" + ex.Message); }

        return string.Join("；", errors);
    }

    /// <summary>
    /// Restore providers and track any regenerated IDs for the UI settings.
    /// </summary>
    private static void RestoreCoreProviders(List<PortableCoreProvider> desired, Dictionary<string, string> idMap)
    {
        var errors = new List<string>();
        var current = CaptureCoreProviders();
        foreach (var old in current)
        {
            int rc = CoreConfigService.RemoveProvider(old.Id);
            if (rc != NativeCore.CCM_OK && rc != NativeCore.CCM_ERR_NOT_FOUND)
                errors.Add($"移除当前条目失败：{old.Id}");
        }
        foreach (var item in desired)
        {
            try
            {
                RestoreCoreProvider(item, idMap);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }
        if (CoreConfigService.SaveConfig() != NativeCore.CCM_OK)
            errors.Add("核心供应商配置写盘失败。");
        if (errors.Count > 0)
            throw new InvalidDataException(string.Join("；", errors));
    }

    private static void ApplyApp(
        Dictionary<string, Dictionary<string, string>> sections, bool resetDefaults,
        Dictionary<string, string> idMap, List<string> notes)
    {
        var settings = UiSettings.Current;
        if (resetDefaults)
        {
            var defaults = new UiSettings { SettingsVersion = Math.Max(LatestSettingsVersion, settings.SettingsVersion) };
            // Reset only portable properties. The backup folder belongs to this PC.
            foreach (var p in SettingsProperties.Values)
                p.SetValue(settings, p.GetValue(defaults));
        }

        int applied = 0;
        if (sections.TryGetValue("app", out var app))
        {
            foreach (var pair in app)
            {
                if (!SettingsProperties.TryGetValue(pair.Key, out var prop)) continue;
                try
                {
                    object? value = ConvertValue(prop.PropertyType, pair.Value);
                    if (value is null) continue;
                    if (value is string[] arr && IsProviderIdArray(prop.Name))
                        value = RemapIds(arr, idMap);
                    prop.SetValue(settings, value);
                    applied++;
                }
                catch { /* skip malformed entry */ }
            }
        }
        if (resetDefaults && settings.SettingsVersion < LatestSettingsVersion)
            settings.SettingsVersion = LatestSettingsVersion;
        if (!settings.TrySave())
            throw new InvalidDataException("界面设置写盘失败（Roaming 与 LocalAppData 均不可写）");
        UiSettings.Reload();
        notes.Add(resetDefaults ? $"应用设置 {applied} 条（缺省项回到默认）" : $"应用设置 {applied} 条");
    }



    private static void ApplyFullDevices(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        // 4.6.29 之前的备份没有 [devices]，不能因此拒绝整份配置；有就整份替换。
        if (!sections.ContainsKey("devices")) return;
        var json = SectionJson(sections, "devices");
        if (!DeviceStore.ImportJson(json, out var error))
            throw new InvalidDataException("设备台账整表替换失败：" + error);
        notes.Add($"性能设备 {DeviceStore.All.Count} 台（整表替换）");
    }

    private static void ApplyFullGlass(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        var section = sections.TryGetValue("glass", out var s) ? s : new Dictionary<string, string>();
        int level = Int(section, "level", (int)GlassEffectLevel.Medium); // checked by ValidateFull
        if (!GlassEffectSettings.TrySet((GlassEffectLevel)level))
            throw new InvalidDataException("玻璃强度写盘失败。");
        notes.Add($"玻璃强度 {GlassEffectSettings.DisplayName((GlassEffectLevel)level)}");
    }

    private static void ApplyLegacyRouter(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        if (!sections.TryGetValue("router", out var routerSection)
            || !routerSection.TryGetValue("host", out var hostValue)
            || string.IsNullOrWhiteSpace(hostValue)) return;

        var profiles = RouterProfileStore.Load();
        var profile = profiles.FirstOrDefault(p =>
            p.Host.Equals(hostValue, StringComparison.OrdinalIgnoreCase)
            && p.Port == Int(routerSection, "port", 22));
        bool isNew = profile is null;
        profile ??= new RouterProfile();
        profile.Host = hostValue;
        profile.Port = Int(routerSection, "port", 22);
        profile.User = Get(routerSection, "user", "root");
        profile.Alias = Get(routerSection, "alias", profile.Alias);
        profile.Model = Get(routerSection, "model", profile.Model);
        profile.Distro = Get(routerSection, "distro", profile.Distro);
        profile.Version = Get(routerSection, "version", profile.Version);
        profile.Arch = Get(routerSection, "arch", profile.Arch);
        profile.Kernel = Get(routerSection, "kernel", profile.Kernel);
        profile.Hostname = Get(routerSection, "hostname", profile.Hostname);
        profile.WanInterface = Get(routerSection, "wan", profile.WanInterface);
        profile.LanInterface = Get(routerSection, "lan", profile.LanInterface);
        profile.WirelessInterfaces = List(routerSection, "wireless");
        profile.PortDevices = List(routerSection, "ports");
        if (isNew) profiles.Add(profile);
        if (!RouterProfileStore.Save(profiles))
            throw new InvalidDataException("路由器清单写盘失败。");
        string restoredPassword = Get(routerSection, "password", string.Empty);
        if (restoredPassword.Length > 0 && !RouterCredentials.Save(profile, restoredPassword))
            throw new InvalidDataException("路由器凭据写盘失败。");
        RouterRuntime.ReloadProfiles();
        notes.Add(isNew ? "已导入软路由连接" : "已更新软路由连接");
    }



    private static void ApplyLegacyPlugins(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        int importedPlugins = 0;
        foreach (var (key, section) in sections)
        {
            if (!key.StartsWith("plugin.", StringComparison.OrdinalIgnoreCase)) continue;
            if (!section.TryGetValue("json", out var json) || string.IsNullOrWhiteSpace(json)) continue;
            var def = AppServices.HostProviders.ImportPlugin(json, out var error);
            if (def is null) throw new InvalidDataException("导入旧版插件失败：" + error);
            importedPlugins++;
        }
        if (importedPlugins > 0) notes.Add($"导入插件 {importedPlugins} 个");
    }

    private static void ApplyLegacyAccounts(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        var accounts = new List<HostProviderAccount>();
        foreach (var (key, section) in sections)
        {
            if (!key.StartsWith("provider.", StringComparison.OrdinalIgnoreCase)) continue;
            var account = new HostProviderAccount
            {
                Id = key["provider.".Length..],
                PluginId = Get(section, "plugin", string.Empty),
                Name = Get(section, "name", string.Empty),
                Enabled = !section.TryGetValue("enabled", out var en)
                          || !en.Equals("false", StringComparison.OrdinalIgnoreCase),
                Order = Int(section, "order", accounts.Count),
                DisplayType = ProviderDisplayTypeCatalog.Normalize(Get(section, "displayType", "windows")),
            };
            foreach (var pair in section)
            {
                if (pair.Key.StartsWith("credential.", StringComparison.OrdinalIgnoreCase))
                    account.Credentials[pair.Key["credential.".Length..]] = pair.Value;
            }
            if (account.PluginId.Length > 0) accounts.Add(account);
        }
        if (accounts.Count == 0) return;

        string json = JsonSerializer.Serialize(accounts, FlatJson);
        if (!AppServices.HostProviders.ImportAccountsJson(json, out var error))
            throw new InvalidDataException("供应商恢复失败：" + error);
        notes.Add($"恢复供应商 {accounts.Count} 个");
    }

    private static void ValidatePluginList(List<ProviderPluginDefinition> plugins)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in plugins)
        {
            if (!HostProviderService.ValidatePlugin(def, out var validationError))
                throw new InvalidDataException(validationError);
            if (!ids.Add(def.Id.Trim()))
                throw new InvalidDataException($"插件 id 重复：{def.Id}");
        }
    }

    private static void ValidateAccountList(
        List<ProviderPluginDefinition> plugins, List<HostProviderAccount> accounts)
    {
        var pluginIds = new HashSet<string>(plugins.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        pluginIds.Add(BuiltInProviderPlugins.CommandCodeId);
        var accountIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            if (account is null || string.IsNullOrWhiteSpace(account.Id)
                || string.IsNullOrWhiteSpace(account.PluginId) || string.IsNullOrWhiteSpace(account.Name))
                throw new InvalidDataException("供应商实例必须包含 id、pluginId 和 name");
            if (!pluginIds.Contains(account.PluginId))
                throw new InvalidDataException($"供应商实例 {account.Id} 引用了未导入的插件 {account.PluginId}");
            if (!accountIds.Add(account.Id))
                throw new InvalidDataException($"供应商实例 id 重复：{account.Id}");
        }
    }

    private static T ParseJson<T>(string json, string section)
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(string.IsNullOrWhiteSpace(json) ? "[]" : json, FlatJson);
            if (value is null) throw new InvalidDataException($"{section} 为空或格式错误");
            return value;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidDataException($"{section} JSON 格式错误：{ex.Message}", ex);
        }
    }

    private static string SectionJson(Dictionary<string, Dictionary<string, string>> sections, string name) =>
        sections.TryGetValue(name, out var section) && section.TryGetValue("json", out var value)
            ? value
            : "[]";

    private static string SectionValue(Dictionary<string, Dictionary<string, string>> sections,
        string name, string key, string fallback) =>
        sections.TryGetValue(name, out var section) && section.TryGetValue(key, out var value)
            ? value
            : fallback;

    private static List<PortableRouter> CaptureRouters() =>
        RouterProfileStore.Load().Select(profile => new PortableRouter
        {
            Profile = profile,
            Password = RouterCredentials.Load(profile) ?? string.Empty,
        }).ToList();

    private static List<PortableCoreProvider> CaptureCoreProviders()
    {
        lock (CoreRuntime.Sync) return CaptureCoreProvidersLocked();
    }

    private static List<PortableCoreProvider> CaptureCoreProvidersLocked()
    {
        var list = new List<PortableCoreProvider>();
        if (CoreRuntime.Core == IntPtr.Zero) return list;

        // Read persisted identities, not presentation placeholders or live quota
        // snapshots. A failed read must not appear as an empty collection.
        var core = CoreRuntime.Core;
        if (NativeCore.ccm_provider_count(core, out var count) != NativeCore.CCM_OK)
            throw new InvalidDataException("读取核心供应商数量失败。");
        for (nuint i = 0; i < count; i++)
        {
            var provider = NativeCore.ccm_provider_info_v1.Create();
            if (NativeCore.ccm_provider_get(core, i, ref provider) != NativeCore.CCM_OK)
                throw new InvalidDataException($"读取第 {i + 1} 个核心供应商失败。");
            var item = new PortableCoreProvider
            {
                Id = NativeCore.BytesToUtf8(provider.id),
                Kind = provider.kind,
                Name = NativeCore.BytesToUtf8(provider.name),
                Enabled = provider.enabled != 0,
                Order = (int)i,
                Fields = new Dictionary<int, string>(),
            };
            foreach (var field in ProviderKindSpec.Get(item.Kind).LoadFields())
            {
                var (rc, value) = CoreConfigService.GetProviderField(item.Id, field.Field, reveal: true);
                if (rc != NativeCore.CCM_OK)
                    throw new InvalidDataException($"读取第 {i + 1} 个核心供应商字段失败。");
                if (value.Length != 0) item.Fields[field.Field] = value;
            }
            list.Add(item);
        }
        return list;
    }

    // ------------------------------------------------------------------
    // 密码本（vault）：全量导出 / 整表替换 / 回滚
    // ------------------------------------------------------------------
    private static List<PortableVaultItem> CaptureVault(out string? error)
    {
        lock (CoreRuntime.Sync) return CaptureVaultLocked(out error);
    }

    private static List<PortableVaultItem> CaptureVaultLocked(out string? error)
    {
        error = null;
        var list = new List<PortableVaultItem>();
        var vault = CoreVaultService.Shared;
        if (!vault.IsOpen && !vault.Open().ok)
        {
            error = "密码本未打开";
            return list;
        }

        var entries = vault.LoadAll(out var loadError);
        if (!string.IsNullOrEmpty(loadError))
        {
            error = loadError;
            return list;
        }

        foreach (var entry in entries)
        {
            var item = new PortableVaultItem
            {
                Kind = (int)entry.Kind,
                Name = entry.Name,
                Order = list.Count,
                Fields = new Dictionary<int, string>(),
            };
            for (int slot = 0; slot < entry.Fields.Length; slot++)
            {
                if (!CoreVaultService.Supports(entry.Kind, (VaultField)slot)) continue;
                var (rc, value) = vault.GetField(entry.Index, (VaultField)slot, reveal: true);
                if (rc != NativeCore.CCM_OK)
                {
                    error = "读取密码本条目失败。";
                    return new List<PortableVaultItem>();
                }
                if (!string.IsNullOrEmpty(value)) item.Fields[slot] = value;
            }
            list.Add(item);
        }
        return list;
    }

    private static void ApplyFullVault(
        Dictionary<string, Dictionary<string, string>> sections, List<string> notes)
    {
        // 4.6.48 之前的备份没有 [vault]；不能因此拒绝整份配置，也不能清空本机密码本。
        if (!sections.ContainsKey("vault")) return;

        if (!IsAvailable(sections, "vault"))
        {
            notes.Add("密码本：导出时未打开，已保留本机现有条目");
            return;
        }

        var imported = ParseJson<List<PortableVaultItem>>(SectionJson(sections, "vault"), "vault");
        int oldCount = ReplaceVault(imported);
        notes.Add($"密码本 {imported.Count} 条（旧 {oldCount} 条已替换）");
    }

    private static int ReplaceVault(List<PortableVaultItem> items)
    {
        var vault = CoreVaultService.Shared;
        int current = 0;
        int result = vault.Commit(() =>
        {
            current = vault.LoadAll(out var error).Count;
            if (!string.IsNullOrEmpty(error))
                throw new InvalidDataException("读取密码本失败：" + error);

            for (int i = current - 1; i >= 0; i--)
            {
                int rc = vault.Remove(i);
                if (rc != NativeCore.CCM_OK) return rc;
            }
            foreach (var item in items.OrderBy(x => x.Order))
            {
                int rc = vault.Add((VaultKind)item.Kind, item.Name, out var index);
                if (rc != NativeCore.CCM_OK) return rc;
                foreach (var pair in item.Fields)
                {
                    rc = vault.SetField(index, (VaultField)pair.Key, pair.Value);
                    if (rc != NativeCore.CCM_OK) return rc;
                }
            }
            return NativeCore.CCM_OK;
        });
        if (result != NativeCore.CCM_OK)
            throw new InvalidDataException($"密码本替换失败（{NativeCore.ResultName(result)}）。");
        return current;
    }

    private static bool IsProviderIdArray(string propertyName) => propertyName is nameof(UiSettings.ProviderOrderIds)
            or nameof(UiSettings.BarQuotaIds)
            or nameof(UiSettings.BarQuotaKnownIds);

    private static string[] RemapIds(string[] values, Dictionary<string, string> idMap)
    {
        if (idMap.Count == 0 || values.Length == 0) return values;
        return values.Select(v => idMap.TryGetValue(v, out var mapped) ? mapped : v).ToArray();
    }

    private static Dictionary<string, Dictionary<string, string>> ParseForImport(string text, out bool full)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("备份内容为空。");

        var sections = Parse(text);
        int format = 0;
        if (sections.TryGetValue("meta", out var meta) && meta.TryGetValue("format", out var formatText)
            && (!int.TryParse(formatText, NumberStyles.Integer, CultureInfo.InvariantCulture, out format)
                || format < 0 || format > CurrentFormat))
            throw new InvalidDataException("不支持的配置备份格式。");

        full = format == CurrentFormat;
        if (full)
        {
            ValidateFull(sections);
            return sections;
        }

        // An unmarked legacy archive is incremental. It must contain at least one
        // legacy setting or entry and cannot contain any full-only blocks.
        if (sections.Keys.Any(name => name is "routers" or "coreproviders" or "plugins" or "providers"
                or "devices" or "vault" or "glass"))
            throw new InvalidDataException("全量备份缺少有效的 format 标记。");

        bool hasSettings = sections["app"].Any(item =>
            SettingsProperties.TryGetValue(item.Key, out var property)
            && ConvertValue(property.PropertyType, item.Value) is not null);
        bool hasRouter = sections.TryGetValue("router", out var router)
            && router.TryGetValue("host", out var host) && !string.IsNullOrWhiteSpace(host);
        bool hasProviders = sections.Any(section =>
            (section.Key.StartsWith("plugin.", StringComparison.OrdinalIgnoreCase) &&
             section.Value.TryGetValue("json", out var json) && !string.IsNullOrWhiteSpace(json)) ||
            (section.Key.StartsWith("provider.", StringComparison.OrdinalIgnoreCase) &&
             section.Value.TryGetValue("plugin", out var plugin) && !string.IsNullOrWhiteSpace(plugin)));
        if (!hasSettings && !hasRouter && !hasProviders)
            throw new InvalidDataException("备份内容格式无法识别。");
        return sections;
    }

    private static Dictionary<string, Dictionary<string, string>> Parse(string text)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string section = "app";
        result[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                if (!result.ContainsKey(section))
                    result[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..];

            // Existing archives serialize devices as indented JSON. Continue that
            // block up to the next section because JSON is allowed to span lines.
            if (section == "devices" && key.Equals("json", StringComparison.OrdinalIgnoreCase) && value.Trim() == "{")
            {
                var json = new StringBuilder(value);
                while (i + 1 < lines.Length)
                {
                    string next = lines[i + 1].Trim();
                    if (next.StartsWith("[") && next.EndsWith("]")) break;
                    i++;
                    if (!next.StartsWith("#") && !next.StartsWith(";"))
                        json.Append('\n').Append(lines[i]);
                }
                value = json.ToString();
            }

            if (key.Length > 0) result[section][key] = value;
        }
        return result;
    }

    private static object? ConvertValue(Type type, string text)
    {
        if (type == typeof(string)) return text;
        if (type == typeof(bool)) return bool.TryParse(text, out var b) ? b : null;
        if (type == typeof(int)) return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;
        if (type == typeof(int[]))
        {
            var tokens = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var numbers = new int[tokens.Length];
            for (int index = 0; index < tokens.Length; index++)
            {
                if (!int.TryParse(tokens[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[index]))
                    return null;
            }
            return numbers;
        }
        if (type == typeof(string[])) return ParseList(text).ToArray();
        return null;
    }

    private static string Get(Dictionary<string, string> section, string key, string fallback) =>
        section.TryGetValue(key, out var value) ? value : fallback;

    private static int Int(Dictionary<string, string> section, string key, int fallback) =>
        section.TryGetValue(key, out var value) && int.TryParse(value, out var n) ? n : fallback;

    private static List<string> List(Dictionary<string, string> section, string key) =>
        section.TryGetValue(key, out var value) ? ParseList(value) : new List<string>();

    private static string EscapeListValue(string value) =>
        value.Replace("\\", "\\\\").Replace(",", "\\,");

    private static List<string> ParseList(string value)
    {
        var result = new List<string>();
        var item = new StringBuilder();
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch == '\\' && i + 1 < value.Length && value[i + 1] is '\\' or ',')
                item.Append(value[++i]);
            else if (ch == ',')
            {
                if (item.ToString().Trim() is { Length: > 0 } entry) result.Add(entry);
                item.Clear();
            }
            else item.Append(ch);
        }
        if (item.ToString().Trim() is { Length: > 0 } last) result.Add(last);
        return result;
    }

    private static string AppVersion()
    {
        var v = typeof(PortableConfigService).Assembly.GetName().Version;
        return v is null ? "unknown" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private sealed class PortableRouter
    {
        public RouterProfile Profile { get; set; } = new();
        public string Password { get; set; } = string.Empty;
    }

    private sealed class PortableCoreProvider
    {
        public string Id { get; set; } = string.Empty;
        public int Kind { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public int Order { get; set; }
        public Dictionary<int, string> Fields { get; set; } = new();
    }

    private sealed class PortableVaultItem
    {
        public int Kind { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Order { get; set; }
        public Dictionary<int, string> Fields { get; set; } = new();
    }
}
