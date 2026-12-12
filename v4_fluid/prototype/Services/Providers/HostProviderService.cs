using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services.Providers;

/// <summary>
/// Host-side provider extension layer. ccm_core.dll still owns the four built-in
/// kinds; plugins add cards beside them without touching the C ABI. Credentials
/// and definitions are plain JSON under %APPDATA%\CCMonitor\providers so a new
/// machine can restore them from one exported config file.
/// </summary>
public sealed class HostProviderService
{
    private static readonly Lazy<HostProviderService> Lazy = new(() => new HostProviderService());
    public static HostProviderService Instance => Lazy.Value;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, ProviderPluginDefinition> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HostProviderAccount> _accounts = new();
    private readonly Dictionary<string, PluginQueryOutcome> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lastFetch = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _running = new(StringComparer.OrdinalIgnoreCase);
    private bool _backgroundBusy;
    private long _nextBackgroundCheck;
    private bool _loaded;
    private bool _accountsDamaged;
    private bool _pluginsDamaged;

    /// <summary>May be raised on a worker. Views marshal updates to their own dispatcher.</summary>
    public event EventHandler? Updated;

    private void InvalidateLocked(string id)
    {
        if(_running.Remove(id,out var inflight))inflight.Cancel();
        _nextBackgroundCheck = 0;
        _lastFetch.Remove(id);
        _cache.Remove(id);
    }

    private void ClearResultsLocked()
    {
        foreach(var pending in _running.Values.ToArray())pending.Cancel();
        _running.Clear();
        _nextBackgroundCheck = 0;
        _lastFetch.Clear();
        _cache.Clear();
        SaveSaverQuotasLocked();
    }

    private void SaveSaverQuotasLocked()
    {
        try { SaverQuotaFeed.Publish(_accounts.Where(a=>_plugins.ContainsKey(a.PluginId)&&PluginCatalog.Enabled("http",a.PluginId)).ToList(), _cache); }
        catch (Exception ex) { Program.Log("HostProviderService.SaverQuotaFeed", ex); }
    }

    /// <summary>Runs from the shell tick even while the overview is hidden.</summary>
    public async Task RefreshBackgroundAsync()
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (_backgroundBusy || now < _nextBackgroundCheck) return;
            _backgroundBusy = true;
            _nextBackgroundCheck = now + 15000;
        }
        try { await Task.Run(() => RefreshAllAsync(force: false)).ConfigureAwait(false); }
        catch (Exception ex) { Program.Log("HostProviderService.Background", ex); }
        finally { lock (_gate) _backgroundBusy = false; }
    }

    public static string ProvidersDir => Path.Combine(UiSettings.ConfigDir, "providers");
    public static string PluginsDir => Path.Combine(ProvidersDir, "plugins");
    private static string AccountsPath => Path.Combine(ProvidersDir, "accounts.json");

    private HostProviderService() { }

    public IReadOnlyList<ProviderPluginDefinition> Plugins
    {
        get { EnsureLoaded(); lock (_gate) return _plugins.Values.OrderBy(p => p.Name).ToList(); }
    }

    public IReadOnlyList<HostProviderAccount> Accounts
    {
        get { EnsureLoaded(); lock (_gate) return _accounts.OrderBy(a => a.Order).ThenBy(a => a.Name).ToList(); }
    }

    public ProviderPluginDefinition? GetPlugin(string id)
    {
        EnsureLoaded();
        lock (_gate) return _plugins.TryGetValue(id ?? string.Empty, out var p) ? p : null;
    }

    public HostProviderAccount? GetAccount(string id)
    {
        EnsureLoaded();
        lock (_gate) return _accounts.FirstOrDefault(a => a.Id == id);
    }

    public bool HasEnabledAccounts => Accounts.Any(a => a.Enabled && PluginCatalog.Enabled("http",a.PluginId));

    public void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            Directory.CreateDirectory(PluginsDir);
            
            LoadPlugins();
            LoadAccounts();
            _loaded = true;
        }
    }

    /// <summary>
    /// Drops the in-memory plugin/account cache and re-reads the providers
    /// directory. Used by the portable-config rollback path after restoring
    /// the original files. Only the derived saver feed is invalidated.
    /// </summary>
    public void ReloadAll()
    {
        lock (_gate)
        {
            _loaded = false;
            _plugins.Clear();
            _accounts.Clear();
            ClearResultsLocked();
        }
        EnsureLoaded();
    }

    internal void RefreshDefinitions()
    {
        EnsureLoaded();
        lock (_gate)
        {
            var before = _plugins.ToDictionary(x => x.Key, x => JsonSerializer.Serialize(x.Value, JsonOptions));
            LoadPlugins();
            foreach (var account in _accounts)
                if (!_plugins.TryGetValue(account.PluginId, out var plugin) ||
                    before.GetValueOrDefault(account.PluginId) != JsonSerializer.Serialize(plugin, JsonOptions) ||
                    !PluginCatalog.Enabled("http", account.PluginId))
                    InvalidateLocked(account.Id);
            SaveSaverQuotasLocked();
        }
        Updated?.Invoke(this, EventArgs.Empty);
    }

    private static IEnumerable<string> PluginFiles()
    {
        string dir=Path.Combine(PluginCatalog.Root,"providers");
        if(Directory.Exists(dir))
        {
            foreach(string file in Directory.EnumerateFiles(dir,"*.json")) yield return file;
            foreach(string path in Directory.EnumerateDirectories(dir)){
                string file=Path.Combine(path,"provider.json");
                if(File.Exists(file))yield return file;
            }
        }
        foreach(string file in Directory.EnumerateFiles(PluginsDir,"*.json")){
            // 4.12 seeded a second bundled definition into the profile. Do not revive a removed package.
            if(!Path.GetFileNameWithoutExtension(file).Equals("commandcode",StringComparison.OrdinalIgnoreCase))
                yield return file;
        }
    }

    public void EnablePlugin(string id,bool enabled)
    {
        EnsureLoaded();
        lock(_gate)
        {
            PluginCatalog.SetEnabled("http",id,enabled);
            foreach(var a in _accounts.Where(a=>a.PluginId.Equals(id,StringComparison.OrdinalIgnoreCase)))
                InvalidateLocked(a.Id);
            SaveSaverQuotasLocked();
        }
        Updated?.Invoke(this,EventArgs.Empty);
    }

    // Shared by single-plugin import, archive preflight, and full restore.
    public static bool ValidatePlugin(ProviderPluginDefinition? def, out string error)
    {
        error = string.Empty;
        if (def is null || string.IsNullOrWhiteSpace(def.Id) || string.IsNullOrWhiteSpace(def.Name))
        { error = "插件必须包含 id 和 name"; return false; }
        if (!ValidPluginId(def.Id.Trim()))
        { error = "插件 id 只能包含字母、数字、下划线和短横线"; return false; }
        if(def.AdapterVersion is not (0 or 1))
        {error="不支持的适配器版本";return false;}
        if(def.AdapterVersion==0 && (string.IsNullOrWhiteSpace(def.Request?.Url)
            || !Uri.TryCreate(def.Request.Url,UriKind.Absolute,out var uri)
            || uri.Scheme is not ("http" or "https")))
        {error="插件必须包含有效的 HTTP(S) 查询地址";return false;}
        def.Request ??= new();
        def.Fields ??= new();
        def.Request.Headers ??= new();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (def.Fields.Any(f => f is null || string.IsNullOrWhiteSpace(f.Key) || !keys.Add(f.Key)))
        { error = "插件字段 key 不能为空或重复"; return false; }
        if(def.AdapterVersion==1){
            if(!ProviderAdapters.Installed(def.Id)){
                error="请先安装完整供应商插件包："+def.Id;
                return false;
            }
            return true;
        }
        if (def.Mapping?.Windows is not { Count: > 0 } windows
            || windows.Any(w => w is null || string.IsNullOrWhiteSpace(w.Level)))
        { error = "插件必须包含有效的 mapping.windows 和 level"; return false; }
        return true;
    }

    private static bool ValidPluginId(string id) => !string.IsNullOrWhiteSpace(id)
        && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    private void LoadPlugins()
    {
        _pluginsDamaged = false;
        _plugins.Clear();
        foreach (var file in PluginFiles())
        {
            try
            {
                var def = JsonSerializer.Deserialize<ProviderPluginDefinition>(
                    File.ReadAllText(file), JsonOptions);
                if(def?.AdapterVersion==1 && !ProviderAdapters.Installed(def.Id))continue;
                if (def is null || !ValidatePlugin(def, out _))
                {
                    _pluginsDamaged = true;
                    continue;
                }
                if(def.AdapterVersion==1 && (!ProviderAdapters.Installed(def.Id)
                   || !Path.GetFullPath(file).Equals(PluginCatalog.FileFor("providers",def.Id,"provider.json"),StringComparison.OrdinalIgnoreCase)))
                    continue;
                if(_plugins.ContainsKey(def.Id.Trim()))continue;
                def.Id = def.Id.Trim();
                def.DisplayType = ProviderDisplayTypeCatalog.Normalize(def.DisplayType);
                _plugins[def.Id] = def;
            }
            catch (Exception ex)
            {
                _pluginsDamaged = true;
                Program.Log("HostProviderService.LoadPlugins:" + Path.GetFileName(file), ex);
            }
        }
    }

    private void LoadAccounts()
    {
        _accountsDamaged = false;
        _accounts.Clear();
        if (!File.Exists(AccountsPath))
        {
            // First run: show the CommandCode card the user asked for, even
            // before a key is pasted. Deleting it persists an empty list.
            if (_plugins.ContainsKey(BuiltInProviderPlugins.CommandCodeId))
            {
                _accounts.Add(new HostProviderAccount
                {
                    Id = "commandcode-1",
                    PluginId = BuiltInProviderPlugins.CommandCodeId,
                    Name = "CommandCode",
                    Enabled = true,
                    DisplayType = "windows",
                    Order = 0,
                });
                SaveAccountsLocked();
            }
            return;
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<HostProviderAccount>>(
                File.ReadAllText(AccountsPath), JsonOptions) ?? throw new InvalidDataException("账号清单无效");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var account in list)
            {
                if (account is null || string.IsNullOrWhiteSpace(account.Id) || string.IsNullOrWhiteSpace(account.PluginId)
                    || !ids.Add(account.Id))
                    throw new InvalidDataException("账号清单存在空项或重复 ID");
                account.Credentials = new(account.Credentials ?? new(), StringComparer.OrdinalIgnoreCase);
                account.DisplayType = ProviderDisplayTypeCatalog.Normalize(account.DisplayType);
                _accounts.Add(account);
            }
        }
        catch (Exception ex)
        {
            _accounts.Clear();
            _accountsDamaged = true;
            SaveSaverQuotasLocked();
            Program.Log("HostProviderService.LoadAccounts", ex);
        }
    }

    public HostProviderAccount AddAccount(string pluginId, string? name = null,
        IReadOnlyDictionary<string, string>? credentials = null)
    {
        EnsureLoaded();
        lock (_gate)
        {
            if (!PluginCatalog.Enabled("http",pluginId) || !_plugins.TryGetValue(pluginId, out var def))
                throw new InvalidOperationException("未找到插件 " + pluginId);

            var account = new HostProviderAccount
            {
                Id = MakeId(pluginId),
                PluginId = def.Id,
                Name = string.IsNullOrWhiteSpace(name) ? def.Name : name.Trim(),
                Enabled = true,
                DisplayType = ProviderDisplayTypeCatalog.Normalize(def.DisplayType),
                Order = _accounts.Count == 0 ? 0 : _accounts.Max(a => a.Order) + 1,
            };
            if (credentials is not null)
                account.Credentials = new(credentials, StringComparer.OrdinalIgnoreCase);
            _accounts.Add(account);
            try { SaveAccountsLocked(); }
            catch { _accounts.Remove(account); throw; }
            return account;
        }
    }

    public void RemoveAccount(string id)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == id);
            if (account is null) return;
            int index = _accounts.IndexOf(account);
            _accounts.RemoveAt(index);
            try { SaveAccountsLocked(); }
            catch { _accounts.Insert(index, account); throw; }
            InvalidateLocked(id);
            SaveSaverQuotasLocked();
        }
    }

    public void SetEnabled(string id, bool enabled)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == id);
            if (account is null) return;
            if (account.Enabled == enabled) return;
            account.Enabled = enabled;
            try { SaveAccountsLocked(); }
            catch { account.Enabled = !enabled; throw; }
            InvalidateLocked(id);
            SaveSaverQuotasLocked();
        }
    }

    public void Move(string id, int delta)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var ordered = _accounts.OrderBy(a => a.Order).ThenBy(a => a.Name).ToList();
            int index = ordered.FindIndex(a => a.Id == id);
            if (index < 0) return;
            int target = Math.Clamp(index + delta, 0, ordered.Count - 1);
            if (target == index) return;
            ordered.RemoveAt(index);
            ordered.Insert(target, GetAccountLocked(id)!);
            for (int i = 0; i < ordered.Count; i++) ordered[i].Order = i;
            SaveAccountsLocked();
        }
    }

    public void MoveToTop(string id)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var ordered = _accounts.OrderBy(a => a.Order).ThenBy(a => a.Name).ToList();
            var account = ordered.FirstOrDefault(a => a.Id == id);
            if (account is null) return;
            ordered.Remove(account);
            ordered.Insert(0, account);
            for (int i = 0; i < ordered.Count; i++) ordered[i].Order = i;
            SaveAccountsLocked();
        }
    }

    public void SetCredentials(string id, IReadOnlyDictionary<string, string> values)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == id);
            if (account is null) return;
            var previous = account.Credentials;
            var next = new Dictionary<string, string>(previous, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in values)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                next[pair.Key] = pair.Value ?? string.Empty;
            }
            account.Credentials = next;
            try { SaveAccountsLocked(); }
            catch { account.Credentials = previous; throw; }
            InvalidateLocked(id);
            SaveSaverQuotasLocked();
        }
    }

    public string GetCredential(string id, string key, bool reveal)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == id);
            string value = account is not null && account.Credentials.TryGetValue(key, out var v) ? v : string.Empty;
            if (!reveal && value.Length > 0) return value.Length <= 8 ? "••••" : value[..3] + "…" + value[^4..];
            return value;
        }
    }

    public bool HasCredentials(HostProviderAccount account, ProviderPluginDefinition plugin)
    {
        if(!PluginCatalog.Enabled("http",plugin.Id))return false;
        foreach(var field in plugin.Fields.Where(f=>f.Required))
            if(string.IsNullOrWhiteSpace(account.Credentials.GetValueOrDefault(field.Key)))return false;
        if(plugin.AdapterVersion==1)
            return ProviderAdapters.Ready(plugin.Id,new Dictionary<string,string>(account.Credentials,StringComparer.OrdinalIgnoreCase));
        return plugin.Fields.Count==0 || account.Credentials.Values.Any(v=>!string.IsNullOrWhiteSpace(v));
    }

    public OverviewSnapshot Merge(OverviewSnapshot core)
    {
        EnsureLoaded();
        lock (_gate)
        {
            var cards = new List<ProviderCardSnapshot>(core.Providers.Count + _accounts.Count);
            cards.AddRange(core.Providers);

            foreach (var account in _accounts.OrderBy(a => a.Order).ThenBy(a => a.Name))
            {
                if (!PluginCatalog.Enabled("http",account.PluginId) || !_plugins.TryGetValue(account.PluginId, out var plugin)) continue;
                bool hasCredentials = HasCredentials(account, plugin);
                _cache.TryGetValue(account.Id, out var outcome);
                if (!hasCredentials || !account.Enabled) outcome = null;
                cards.Add(new ProviderCardSnapshot
                {
                    Id = "host:" + account.Id,
                    Name = account.Name,
                    DisplayType = ProviderDisplayTypeCatalog.Normalize(account.DisplayType),
                    Kind = -2,
                    KindSlug = plugin.Id,
                    KindName = plugin.Name,
                    IsHostProvider = true,
                    HostAccountId = account.Id,
                    Enabled = account.Enabled,
                    HasCredentials = hasCredentials,
                    Status = !hasCredentials ? 3 : outcome?.Status ?? -1,
                    Error = !hasCredentials ? "未配置 API Key" : outcome?.Error ?? string.Empty,
                    Windows = outcome?.Windows ?? Array.Empty<WindowSnapshot>(),
                });
            }

            return new OverviewSnapshot
            {
                RefreshedAt = core.RefreshedAt,
                Error = _accountsDamaged ? "插件账号清单无法读取，请检查 providers/accounts.json 或从备份恢复。" : core.Error,
                Providers = cards,
            };
        }
    }

    public async Task<bool> RefreshAllAsync(bool force, CancellationToken ct = default)
    {
        EnsureLoaded();
        string[] ids;
        lock (_gate) ids = _accounts.Where(a => a.Enabled && PluginCatalog.Enabled("http",a.PluginId)).Select(a => a.Id).ToArray();
        // Do not let a slow endpoint delay every other provider. Limit to four
        // concurrent requests and share the in-flight guard with manual refresh.
        int changed = 0;
        await Parallel.ForEachAsync(ids, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4, CancellationToken = ct,
        }, async (id, token) =>
        {
            if (await RefreshOneAsync(id, force, token).ConfigureAwait(false))
                Interlocked.Exchange(ref changed, 1);
        }).ConfigureAwait(false);
        return changed != 0;
    }

    public async Task<bool> RefreshOneAsync(string accountId, bool force, CancellationToken ct = default)
    {
        EnsureLoaded();
        ProviderPluginDefinition plugin;
        Dictionary<string, string> credentials;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct=request.Token;
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == accountId);
            if (account is null || !account.Enabled || !PluginCatalog.Enabled("http",account.PluginId) || !_plugins.TryGetValue(account.PluginId, out plugin!)
                || _running.ContainsKey(accountId) || ct.IsCancellationRequested) return false;
            var interval = RefreshSchedule.Normalize(UiSettings.Current.AutoRefreshMinutes) * 60000L;
            if (!force && _lastFetch.TryGetValue(accountId, out var at)
                && Environment.TickCount64 - at < interval) return false;
            if (!HasCredentials(account, plugin)) return false;

            credentials = new Dictionary<string, string>(account.Credentials, StringComparer.OrdinalIgnoreCase);
            _running[accountId] = request;
        }

        try
        {
            var outcome = await ProviderPluginEngine.QueryAsync(plugin, credentials, ct).ConfigureAwait(false);
            lock (_gate)
            {
                // Account removal, edits, disabling, plugin replacement and restore
                // invalidate the request object even if the same id is reused.
                if (ct.IsCancellationRequested || !PluginCatalog.Enabled("http",plugin.Id) || _running.GetValueOrDefault(accountId) != request) return false;
                _cache[accountId] = outcome;
                _lastFetch[accountId] = Environment.TickCount64;
                SaveSaverQuotasLocked();
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){return false;}
        finally
        {
            lock (_gate)
                if (_running.GetValueOrDefault(accountId) == request) _running.Remove(accountId);
        }
        try { Updated?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Program.Log("HostProviderService.Updated", ex); }
        return true;
    }

    public PluginQueryOutcome? GetCached(string accountId)
    {
        lock (_gate) return _cache.GetValueOrDefault(accountId);
    }

    public ProviderPluginDefinition ImportPlugin(string json, out string error)
    {
        EnsureLoaded();
        error = string.Empty;
        try
        {
            var def = JsonSerializer.Deserialize<ProviderPluginDefinition>(json, JsonOptions);
            if (!ValidatePlugin(def, out error) || def is null) return null!;
            if(def.AdapterVersion!=0 || ProviderAdapters.Installed(def.Id.Trim().ToLowerInvariant()))
            {error="请将适配器完整目录放入 Plugins/providers，然后重启。";return null!;}
            def.DisplayType = ProviderDisplayTypeCatalog.Normalize(def.DisplayType);

            def.Id = def.Id.Trim().ToLowerInvariant();
            string path = Path.Combine(PluginsDir, def.Id + ".json");
            lock (_gate)
            {
                AtomicConfigFile.WriteAllText(path, JsonSerializer.Serialize(def, JsonOptions));
                _plugins[def.Id] = def;
                foreach (var account in _accounts.Where(a => a.PluginId.Equals(def.Id, StringComparison.OrdinalIgnoreCase)))
                    InvalidateLocked(account.Id);
                SaveSaverQuotasLocked();
            }
            return def;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null!;
        }
    }

    public bool DeletePlugin(string id, out string error)
    {
        EnsureLoaded();
        error = string.Empty;
        if (!ValidPluginId(id)) { error = "插件 id 无效"; return false; }
        if (ProviderAdapters.Installed(id))
        {
            error = "独立插件请先停用，然后移出对应目录";
            return false;
        }
        lock (_gate)
        {
            if (_accounts.Any(a => a.PluginId.Equals(id, StringComparison.OrdinalIgnoreCase)))
            {
                error = "仍有供应商实例在使用该插件，请先删除实例";
                return false;
            }
        }
        string path = Path.Combine(PluginsDir, id + ".json");
        try
        {
            if (File.Exists(path)) File.Delete(path);
            lock (_gate) _plugins.Remove(id);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Raw definition JSON for the import/export dialog.</summary>
    public string GetPluginJson(string id)
    {
        var plugin = GetPlugin(id);
        return plugin is null ? string.Empty : JsonSerializer.Serialize(plugin, JsonOptions);
    }

    public string ExportAccountsJson()
    {
        var (_, accounts) = CaptureForBackup();
        return JsonSerializer.Serialize(accounts, JsonOptions);
    }

    internal (List<ProviderPluginDefinition> Plugins, List<HostProviderAccount> Accounts) CaptureForBackup()
    {
        EnsureLoaded();
        lock (_gate)
        {
            if (_accountsDamaged || _pluginsDamaged) ReloadAll();
            if (_accountsDamaged || _pluginsDamaged)
                throw new InvalidDataException("插件定义或账号清单无法读取。请先保留原文件并修复 providers 目录中的 JSON，再重试。");
            return (Plugins.ToList(), Accounts.ToList());
        }
    }

    /// <summary>
    /// 全量恢复入口（PortableConfigService 的 format=2 使用）：
    /// 插件定义和实例都整表替换，先把账号清空，再删除不在导入清单里的
    /// 自定义插件文件，最后重建账号。内置 CommandCode 插件始终保留。
    /// 任何校验失败都在落盘前退出，不会先删一半再报错。
    /// </summary>
    public bool ReplaceAll(string pluginsJson, string accountsJson, out string error)
    {
        EnsureLoaded();
        error = string.Empty;
        try
        {
            var defs = string.IsNullOrWhiteSpace(pluginsJson)
                ? new List<ProviderPluginDefinition>()
                : JsonSerializer.Deserialize<List<ProviderPluginDefinition>>(pluginsJson, JsonOptions);
            if (defs is null) { error = "插件清单 JSON 无效"; return false; }

            var normalized = new Dictionary<string, ProviderPluginDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in defs)
            {
                if (!ValidatePlugin(def, out error)) return false;
                def.Id = def.Id.Trim().ToLowerInvariant();
                if (normalized.ContainsKey(def.Id))
                { error = $"插件 id 重复：{def.Id}"; return false; }
                def.DisplayType = ProviderDisplayTypeCatalog.Normalize(def.DisplayType);
                normalized[def.Id] = def;
            }

            var accounts = string.IsNullOrWhiteSpace(accountsJson)
                ? new List<HostProviderAccount>()
                : JsonSerializer.Deserialize<List<HostProviderAccount>>(accountsJson, JsonOptions);
            if (accounts is null) { error = "供应商实例 JSON 无效"; return false; }

            var pluginIds = new HashSet<string>(normalized.Keys, StringComparer.OrdinalIgnoreCase);
            pluginIds.Add(BuiltInProviderPlugins.CommandCodeId);
            var accountIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var account in accounts)
            {
                if (account is null || string.IsNullOrWhiteSpace(account.Id)
                    || string.IsNullOrWhiteSpace(account.PluginId) || string.IsNullOrWhiteSpace(account.Name))
                { error = "供应商实例必须包含 id、pluginId 和 name"; return false; }
                if (!pluginIds.Contains(account.PluginId))
                { error = $"供应商实例 {account.Id} 引用了未导入的插件 {account.PluginId}"; return false; }
                if (!accountIds.Add(account.Id))
                { error = $"供应商实例 id 重复：{account.Id}"; return false; }
                account.Credentials ??= new Dictionary<string, string>();
            }

            lock (_gate)
            {
                // 1) 清理旧账号和缓存；文件等插件重建后再统一写。
                _accounts.Clear();
                ClearResultsLocked();

                // 2) 只保留导入清单和内置插件，其余自定义插件文件移除。
                foreach (var file in Directory.EnumerateFiles(PluginsDir, "*.json").ToList())
                {
                    string id = Path.GetFileNameWithoutExtension(file);
                    if (id.Equals(BuiltInProviderPlugins.CommandCodeId, StringComparison.OrdinalIgnoreCase)
                        || normalized.ContainsKey(id))
                        continue;
                    File.Delete(file);
                }

                // Only plain JSON definitions belong to the writable profile.
                foreach (var def in normalized.Values)
                {
                    if(def.AdapterVersion==1 || ProviderAdapters.Installed(def.Id))continue;
                    AtomicConfigFile.WriteAllText(
                        Path.Combine(PluginsDir, def.Id + ".json"),
                        JsonSerializer.Serialize(def, JsonOptions));
                }
                
                LoadPlugins();

                for (int i = 0; i < accounts.Count; i++)
                {
                    var account = accounts[i];
                    if (!_plugins.ContainsKey(account.PluginId))
                    { error = $"插件 {account.PluginId} 不可用，实例 {account.Id} 未导入"; return false; }
                    account.Order = i;
                    _accounts.Add(account);
                }
                SaveAccountsLocked(replaceDamaged: true);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool ImportAccountsJson(string json, out string error)
    {
        EnsureLoaded();
        error = string.Empty;
        try
        {
            var list = JsonSerializer.Deserialize<List<HostProviderAccount>>(json, JsonOptions);
            if (list is null) { error = "账号 JSON 无效"; return false; }
            lock (_gate)
            {
                if (_accountsDamaged) { error = "无法合并到损坏的账号清单，请先恢复备份。"; return false; }
                foreach (var account in list)
                {
                    if (account is null || string.IsNullOrWhiteSpace(account.Id) || string.IsNullOrWhiteSpace(account.PluginId))
                        continue;
                    if (!_plugins.ContainsKey(account.PluginId)) continue;
                    account.Credentials ??= new Dictionary<string, string>();
                    InvalidateLocked(account.Id);
                    _accounts.RemoveAll(a => a.Id == account.Id);
                    _accounts.Add(account);
                }
                for (int i = 0; i < _accounts.Count; i++) _accounts[i].Order = i;
                SaveAccountsLocked();
                SaveSaverQuotasLocked();
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private HostProviderAccount? GetAccountLocked(string id) =>
        _accounts.FirstOrDefault(a => a.Id == id);

    private void SaveAccountsLocked(bool replaceDamaged = false)
    {
        if (_accountsDamaged && !replaceDamaged)
            throw new InvalidDataException("插件账号文件读取失败，已阻止覆盖。请先恢复备份。");
        AtomicConfigFile.WriteAllText(
            AccountsPath,
            JsonSerializer.Serialize(_accounts, JsonOptions));
        _accountsDamaged = false;
    }

    private static string MakeId(string pluginId)
    {
        string safe = new string(pluginId.Where(char.IsLetterOrDigit).ToArray());
        return (safe.Length == 0 ? "provider" : safe[..Math.Min(safe.Length, 32)]) + "-" + Guid.NewGuid().ToString("N");
    }
}
