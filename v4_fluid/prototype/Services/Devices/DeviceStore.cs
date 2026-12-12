using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services.Devices;

/// <summary>
/// 设备台账：%APPDATA%\CCMonitor\devices.json，明文 JSON，改完立刻落盘。
/// 首次运行只添加本机，远程设备由用户添加或从备份恢复。
/// 之后的增删改全部以文件为准，不再自动补种。
/// </summary>
public static class DeviceStore
{
    private static readonly object Sync = new();
    private static readonly List<DeviceEntry> Items = new();
    private static bool _loaded;
    private static bool _loadFailed;
    internal static bool LoadFailed { get { EnsureLoaded(); lock (Sync) return _loadFailed; } }

    private static string FilePath => Path.Combine(UiSettings.ConfigDir, "devices.json");

    public static event Action? Changed;

    public static IReadOnlyList<DeviceEntry> All
    {
        get
        {
            EnsureLoaded();
            lock (Sync) return Items.ToList();
        }
    }

    public static DeviceEntry? Get(string id)
    {
        EnsureLoaded();
        lock (Sync) return Items.FirstOrDefault(d => d.Id == id);
    }

    public static bool Add(DeviceEntry device)
    {
        EnsureLoaded();
        lock (Sync)
        {
            if (Items.Any(d => d.Id == device.Id) || !PersistLocked([.. Items, device])) return false;
            Items.Add(device);
        }
        Changed?.Invoke();
        return true;
    }

    public static bool Update(DeviceEntry device)
    {
        EnsureLoaded();
        lock (Sync)
        {
            var index = Items.FindIndex(d => d.Id == device.Id);
            if (index < 0) return false;
            var previous = Items[index];
            if (string.Equals(previous.Host, device.Host, StringComparison.OrdinalIgnoreCase) && previous.Port == device.Port)
                device.Fingerprint = previous.Fingerprint;
            var next = Items.ToList();
            next[index] = device;
            if (!PersistLocked(next)) return false;
            Items[index] = device;
        }
        DeviceProbeService.Forget(device.Id);
        Changed?.Invoke();
        return true;
    }

    /// <summary>只改采样间隔之类的轻量字段，避免整卡重建。</summary>
    public static bool SetRefresh(string id, int seconds)
    {
        EnsureLoaded();
        lock (Sync)
        {
            var item = Items.FirstOrDefault(d => d.Id == id);
            if (item is null) return false;
            int previous = item.RefreshSeconds;
            item.RefreshSeconds = Math.Clamp(seconds, 3, 600);
            if (PersistLocked(Items)) return true;
            item.RefreshSeconds = previous;
            return false;
        }
    }

    /// <summary>记住用户删掉的显卡卡（空集合表示全部恢复显示）。</summary>
    public static bool SetHiddenGpus(string id, IEnumerable<string> keys)
    {
        EnsureLoaded();
        lock (Sync)
        {
            var item = Items.FirstOrDefault(d => d.Id == id);
            if (item is null) return false;
            var previous = item.HiddenGpus;
            item.HiddenGpus = keys.Distinct(StringComparer.Ordinal).ToList();
            if (PersistLocked(Items)) return true;
            item.HiddenGpus = previous;
            return false;
        }
    }

    /// <summary>连接成功后回写钉住的主机指纹。</summary>
    public static void SetFingerprint(DeviceEntry device, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return;
        EnsureLoaded();
        lock (Sync)
        {
            // 已删除或更换的条目不能被旧采样写回，已有的钉扎记录也不能被覆盖。
            if (!Items.Contains(device) || !string.IsNullOrWhiteSpace(device.Fingerprint)) return;
            device.Fingerprint = fingerprint;
            if (!PersistLocked(Items)) device.Fingerprint = string.Empty;
        }
    }

    public static bool Remove(string id)
    {
        EnsureLoaded();
        lock (Sync)
        {
            var next = Items.Where(d => d.Id != id).ToList();
            if (next.Count == Items.Count || !PersistLocked(next)) return false;
            Items.RemoveAll(d => d.Id == id);
        }
        DeviceProbeService.Forget(id);
        Changed?.Invoke();
        return true;
    }

    /// <summary>配置备份用：整份台账序列化成明文 JSON（含 SSH 密码）。</summary>
    public static string ExportJson()
    {
        EnsureLoaded();
        lock (Sync)
        {
            if (_loadFailed) throw new InvalidDataException("设备清单无法读取，已保留原文件。请先检查或恢复 devices.json。");
            return JsonSerializer.Serialize(new DeviceFile { Devices = Items }, JsonOptions);
        }
    }

    /// <summary>
    /// 配置恢复用：整份替换（不是合并）。旧设备的 SSH 会话全部丢弃，
    /// 新设备首次采样时重新握手，避免沿用上一个环境的连接。
    /// </summary>
    public static bool ImportJson(string json, out string error)
    {
        if (!TryReadDevices(json, out var fresh, out error)) return false;
        EnsureLoaded();
        List<DeviceEntry> old;
        try
        {
            lock (Sync)
            {
                old = Items.ToList();
                WriteDevices(fresh);
                _loadFailed = false;
                Items.Clear();
                Items.AddRange(fresh);
            }
        }
        catch (Exception ex)
        {
            error = "无法保存设备清单：" + ex.Message;
            return false;
        }

        foreach (var item in old) DeviceProbeService.Forget(item.Id);
        Changed?.Invoke();
        return true;
    }

    internal static bool ValidateImportJson(string json, out string error)
        => TryReadDevices(json, out _, out error);

    private static bool TryReadDevices(string json, out List<DeviceEntry> devices, out string error)
    {
        devices = new List<DeviceEntry>();
        error = string.Empty;
        DeviceFile? doc;
        try
        {
            doc = JsonSerializer.Deserialize<DeviceFile>(json, JsonOptions);
        }
        catch (JsonException)
        {
            error = "设备清单 JSON 格式无效";
            return false;
        }

        if (doc?.Devices is null)
        {
            error = "设备清单缺少 devices 数组";
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in doc.Devices)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
            {
                error = "设备清单包含空条目、无效标识或重复设备";
                return false;
            }

            item.Name = string.IsNullOrWhiteSpace(item.Name) ? item.Kind.ToString() : item.Name.Trim();
            item.Port = item.Port is < 1 or > 65535 ? 22 : item.Port;
            item.RefreshSeconds = Math.Clamp(item.RefreshSeconds <= 0 ? 5 : item.RefreshSeconds, 3, 600);
            if (item.Kind == DeviceKind.Windows) item.Host = string.Empty;
            item.Host ??= string.Empty;
            item.User ??= string.Empty;
            item.Password ??= string.Empty;
            item.Fingerprint ??= string.Empty;
            item.HiddenGpus ??= new();
            devices.Add(item);
        }
        return true;
    }

    private static void EnsureLoaded()
    {
        lock (Sync)
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                if (File.Exists(FilePath))
                {
                    if (TryReadDevices(AtomicConfigFile.ReadAllText(FilePath), out var devices, out var error))
                    {
                        Items.AddRange(devices);
                    }
                    else
                    {
                        _loadFailed = true;
                        Program.Log("DeviceStore.Load: " + error);
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                Program.Log("DeviceStore.Load", ex);
                return;
            }

            Items.Add(new DeviceEntry
            {
                Id = "local-win",
                Name = "本机",
                Kind = DeviceKind.Windows,
            });
            if (!File.Exists(FilePath)) PersistLocked(Items);
        }
    }

    private static bool PersistLocked(List<DeviceEntry> next)
    {
        // A corrupt or unreadable ledger must not be replaced by the next edit.
        // Explicit import is the recovery path.
        if (_loadFailed) return false;
        try
        {
            WriteDevices(next);
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("DeviceStore.Save", ex);
            return false;
        }
    }

    private static void WriteDevices(List<DeviceEntry> devices)
    {
        var json = JsonSerializer.Serialize(new DeviceFile { Devices = devices }, JsonOptions);
        AtomicConfigFile.WriteAllText(FilePath, json);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class DeviceFile
    {
        public int Version { get; set; } = 1;
        public List<DeviceEntry>? Devices { get; set; }
    }
}
