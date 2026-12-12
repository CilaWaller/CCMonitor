using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using CCMonitor.V4.Prototype.Services.Config;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>One thermal sensor discovered on the router (hwmon channel).</summary>
public sealed class RouterThermalChannel
{
    public string Name { get; set; } = string.Empty;   // e.g. mt7915_phy0
    public string Device { get; set; } = string.Empty; // e.g. hwmon0
    public string InputFile { get; set; } = string.Empty;
}

/// <summary>
/// What the router can actually report. The page renders cards from this set,
/// so a switch/router swap never leaves an empty card behind.
/// </summary>
public sealed class RouterCapabilities
{
    public bool System { get; set; }
    public bool Memory { get; set; }
    public bool Wireless { get; set; }
    public bool Temperature { get; set; }
    public bool CpuTemperature { get; set; }
    public bool Nat { get; set; }
    public bool Storage { get; set; }
    public bool DhcpLeases { get; set; }
    public bool LoadAverage { get; set; }

    public IEnumerable<string> Summary()
    {
        if (System) yield return "系统指标";
        if (Memory) yield return "内存";
        if (Wireless) yield return "无线";
        if (Temperature) yield return "温度";
        if (Nat) yield return "NAT 连接";
        if (Storage) yield return "存储";
        if (DhcpLeases) yield return "DHCP 租约";
        if (!CpuTemperature) yield return "CPU 温度不可用";
    }
}

/// <summary>
/// Persisted connection + discovery result for one router. Password is never
/// stored here: it lives in the Windows Credential Manager under
/// <c>CCMonitor/Router/&lt;host&gt;:&lt;port&gt;</c>.
/// </summary>
public sealed class RouterProfile
{
    // Device-backed profiles live for the current selection only. Never copy a
    // device password to the legacy router store or include it in routers.json.
    [JsonIgnore]
    internal Models.DeviceEntry? SourceDevice { get; set; }

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Alias { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string User { get; set; } = "root";

    /// <summary>Pinned host key fingerprint, "SHA256:&lt;base64&gt;". Empty = not confirmed yet.</summary>
    public string Fingerprint { get; set; } = string.Empty;
    /// <summary>SSH identification string, e.g. "dropbear_2022.83" or "OpenSSH_9.6".</summary>
    public string Banner { get; set; } = string.Empty;

    // ---- discovery result (filled by RouterProbe) ----
    public string Model { get; set; } = string.Empty;
    public string BoardName { get; set; } = string.Empty;
    public string SystemModel { get; set; } = string.Empty;
    public string Vendor { get; set; } = string.Empty;
    public string Distro { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Revision { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
    public string Kernel { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string WanInterface { get; set; } = string.Empty;
    public string LanInterface { get; set; } = string.Empty;
    public string ConntrackPath { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
    /// <summary>Lease file actually found on the router; dnsmasq may use /var/lib/misc.</summary>
    public string LeaseFile { get; set; } = "/tmp/dhcp.leases";

    public List<string> AllInterfaces { get; set; } = new();
    /// <summary>Physical ports for the panel (wan/lanN/ethN), discovered from /sys/class/net.</summary>
    public List<string> PortDevices { get; set; } = new();
    public List<string> WirelessInterfaces { get; set; } = new();
    public List<RouterThermalChannel> ThermalChannels { get; set; } = new();
    public RouterCapabilities Capabilities { get; set; } = new();
    public Dictionary<string, string> Tools { get; set; } = new();

    public DateTime? LastProbeUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }

    /// <summary>Display name: user alias, else model, else host.</summary>
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Alias) ? Alias
        : !string.IsNullOrWhiteSpace(Model) ? Model
        : Host;

    [JsonIgnore]
    public string Endpoint => $"{Host}:{Port}";

    [JsonIgnore]
    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (Kernel.Length > 0) parts.Add($"内核 {Kernel}");
            if (Model.Length > 0 && DisplayName != Model) parts.Add(Model);
            if (Host.Length > 0) parts.Add($"{User}@{Host}");
            return string.Join(" · ", parts);
        }
    }

    public RouterProfile Clone()
    {
        var json = JsonSerializer.Serialize(this);
        return JsonSerializer.Deserialize<RouterProfile>(json) ?? new RouterProfile();
    }
}

/// <summary>routers.json — list of configured routers, credentials excluded.</summary>
public static class RouterProfileStore
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string FilePath => Path.Combine(Core.UiSettings.ConfigDir, "routers.json");

    public static List<RouterProfile> Load()
    {
        lock (Sync)
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<RouterProfile>();
                var text = File.ReadAllText(FilePath);
                var list = JsonSerializer.Deserialize<List<RouterProfile>>(text, Json);
                if (list is null) return new List<RouterProfile>();
                var deduped = Dedupe(list);
                if (deduped.Count != list.Count) Save(deduped);   // rewrite the file once, not every read
                return deduped;
            }
            catch
            {
                return new List<RouterProfile>();
            }
        }
    }

    /// <summary>
    /// One entry per endpoint. Older builds appended a fresh profile on every
    /// probe of the same router, which left duplicate rows in the device picker;
    /// the most recently successful copy wins.
    /// </summary>
    private static List<RouterProfile> Dedupe(List<RouterProfile> list)
    {
        var result = new List<RouterProfile>(list.Count);
        foreach (var profile in list)
        {
            if (string.IsNullOrWhiteSpace(profile.Host)) continue;
            var index = result.FindIndex(p =>
                p.Host.Equals(profile.Host, StringComparison.OrdinalIgnoreCase) &&
                p.Port == profile.Port &&
                p.User.Equals(profile.User, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
            {
                result.Add(profile);
                continue;
            }

            var kept = result[index];
            var keptAt = kept.LastSuccessUtc ?? DateTime.MinValue;
            var thisAt = profile.LastSuccessUtc ?? DateTime.MinValue;
            if (thisAt > keptAt) result[index] = profile;
        }
        return result;
    }

    public static bool Save(IEnumerable<RouterProfile> profiles)
    {
        lock (Sync)
        {
            try
            {
                AtomicConfigFile.WriteAllText(
                    FilePath,
                    JsonSerializer.Serialize(profiles.ToList(), Json));
                return true;
            }
            catch (Exception ex)
            {
                // The caller keeps its in-memory list, but import must know the
                // disk write failed so it can roll back the whole transaction.
                CCMonitor.V4.Prototype.Program.Log("RouterProfileStore.Save", ex);
                return false;
            }
        }
    }

    public static void Upsert(RouterProfile profile)
    {
        var list = Load();

        // Match by id first, then by endpoint: a probe that started from a new
        // object must update the saved router instead of adding a second copy.
        var index = list.FindIndex(p => p.Id == profile.Id);
        if (index < 0)
        {
            index = list.FindIndex(p =>
                p.Host.Equals(profile.Host, StringComparison.OrdinalIgnoreCase) &&
                p.Port == profile.Port &&
                p.User.Equals(profile.User, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) profile.Id = list[index].Id;
        }

        if (index >= 0) list[index] = profile; else list.Add(profile);
        Save(list);
    }

    public static void Remove(string id)
    {
        var list = Load();
        list.RemoveAll(p => p.Id == id);
        Save(list);
    }

    public static RouterProfile? Find(string id) => Load().FirstOrDefault(p => p.Id == id);
}
