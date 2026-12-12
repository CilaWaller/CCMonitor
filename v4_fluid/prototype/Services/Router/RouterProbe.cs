using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>Raw result of the discovery script, before it is folded into a profile.</summary>
public sealed class RouterProbeResult
{
    public string Kernel { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string SystemModel { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string BoardName { get; set; } = string.Empty;
    public string Vendor { get; set; } = string.Empty;
    public string Distro { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Revision { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string WanInterface { get; set; } = string.Empty;
    public string LanInterface { get; set; } = string.Empty;
    public string ConntrackPath { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
    public string LeaseFile { get; set; } = string.Empty;
    public bool HasUbus { get; set; }
    public List<string> Interfaces { get; } = new();
    public List<string> Wireless { get; } = new();
    public List<RouterThermalChannel> Thermal { get; } = new();
    public Dictionary<string, string> Tools { get; } = new();
    public HashSet<string> Files { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Router discovery: target normalization, SSH banner parsing, and the one-shot
/// probe script that fills a profile. Everything here is pure (no I/O) so it can
/// be unit tested against captured router output.
/// </summary>
public static class RouterProbe
{
    /// <summary>
    /// Read-only discovery script. `ubus call system board` is preferred; the
    /// release file and /tmp/sysinfo/model cover firmware without ubus.
    /// </summary>
    public const string Script = """
        echo "==BOARD=="; ubus call system board 2>/dev/null
        echo "==REL=="; cat /etc/openwrt_release 2>/dev/null
        echo "==SYS=="; cat /tmp/sysinfo/model 2>/dev/null; uname -r 2>/dev/null; cat /proc/sys/kernel/hostname 2>/dev/null
        echo "==NET=="; ls /sys/class/net 2>/dev/null
        echo "==ROUTE=="; ip route show default 2>/dev/null
        echo "==WIFI=="; iwinfo 2>/dev/null | sed -n 's/^\([A-Za-z0-9_.-][A-Za-z0-9_.-]*\) .*ESSID:.*/\1/p'; ls -d /sys/class/net/*/phy80211 2>/dev/null | sed 's#/sys/class/net/##; s#/phy80211##'
        echo "==LEASEFILES=="; ls /tmp/dhcp.leases /var/lib/misc/dnsmasq.leases /var/run/dnsmasq/dhcp.leases 2>/dev/null
        echo "==HWMON=="; for h in /sys/class/hwmon/hwmon*; do echo "$h $(cat $h/name 2>/dev/null) $(cat $h/temp1_input 2>/dev/null)"; done
        echo "==THERMAL=="; for z in /sys/class/thermal/thermal_zone*; do echo "$(cat $z/type 2>/dev/null) $(cat $z/temp 2>/dev/null) $(basename $z)"; done
        echo "==LS=="; ls /proc/net/nf_conntrack /proc/net/ip_conntrack /proc/loadavg /proc/meminfo 2>/dev/null; ls -d /overlay /tmp 2>/dev/null
        echo "==TOOLS=="; for t in iwinfo iw ubus opkg nft iptables ethtool swconfig; do printf "%s=%s\n" $t "$(command -v $t || echo none)"; done
        echo "==END=="
        """;

    /// <summary>Accepts "192.0.2.1", "http://192.0.2.1", "root@host:2222", "host/path".</summary>
    public static (string Host, int Port) NormalizeTarget(string raw, int fallbackPort = 22)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return (string.Empty, fallbackPort);

        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                var p = uri.IsDefaultPort ? fallbackPort : uri.Port;
                return (uri.Host, p);
            }
        }

        // strip user@ and any trailing path
        var at = text.LastIndexOf('@');
        if (at >= 0) text = text[(at + 1)..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];

        // IPv6 in brackets: [fe80::1]:22
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close > 0)
            {
                var host = text[1..close];
                var rest = text[(close + 1)..];
                var port = rest.StartsWith(':') && int.TryParse(rest[1..], out var pp) ? pp : fallbackPort;
                return (host, port);
            }
        }

        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out var parsed))
        {
            return (text[..colon], parsed);
        }

        return (text, fallbackPort);
    }

    /// <summary>SSH-2.0-dropbear_2022.83 → "dropbear 2022.83"; SSH-2.0-OpenSSH_9.6 → "OpenSSH 9.6".</summary>
    public static string DescribeBanner(string? bannerLine)
    {
        if (string.IsNullOrWhiteSpace(bannerLine)) return string.Empty;
        var value = bannerLine.Trim();
        if (value.StartsWith("SSH-2.0-", StringComparison.Ordinal)) value = value[8..];
        // drop leading comments such as "SSH-2.0-dropbear_2022.83\r"
        value = value.TrimEnd('\r', '\n');

        if (value.StartsWith("dropbear_", StringComparison.OrdinalIgnoreCase))
            return "dropbear " + value["dropbear_".Length..];
        if (value.StartsWith("OpenSSH_", StringComparison.OrdinalIgnoreCase))
            return "OpenSSH " + value["OpenSSH_".Length..];
        return value.Length > 48 ? value[..48] : value;
    }

    public static string FingerprintOf(byte[] hostKey)
    {
        var hash = SHA256.HashData(hostKey);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    /// <summary>Folds a probe result into a profile and derives the capability set.</summary>
    public static RouterProfile Apply(RouterProfile profile, RouterProbeResult result)
    {
        profile.Kernel = result.Kernel;
        profile.Hostname = result.Hostname;
        profile.SystemModel = result.SystemModel;
        profile.Model = result.Model.Length > 0 ? result.Model : result.SystemModel;
        profile.BoardName = result.BoardName;
        profile.Vendor = result.Vendor;
        profile.Distro = result.Distro;
        profile.Version = result.Version;
        profile.Revision = result.Revision;
        profile.Target = result.Target;
        profile.Arch = result.Arch;
        profile.WanInterface = result.WanInterface;
        profile.LanInterface = result.LanInterface;
        profile.ConntrackPath = result.ConntrackPath;
        profile.StoragePath = result.StoragePath;
        profile.LeaseFile = result.LeaseFile.Length > 0 ? result.LeaseFile : "/tmp/dhcp.leases";

        profile.AllInterfaces = result.Interfaces.ToList();
        profile.PortDevices = result.Interfaces.Where(IsPortCandidate).ToList();
        // DSA keeps eth0 as the CPU port; when real lanN exist they are the panel ports.
        if (profile.PortDevices.Any(p => Regex.IsMatch(p, @"^lan\d+$", RegexOptions.IgnoreCase)))
            profile.PortDevices.RemoveAll(p => Regex.IsMatch(p, @"^eth\d+(\.\d+)?$", RegexOptions.IgnoreCase));
        profile.WirelessInterfaces = result.Wireless.ToList();
        profile.ThermalChannels = result.Thermal.ToList();
        profile.Tools = new Dictionary<string, string>(result.Tools);

        var caps = new RouterCapabilities
        {
            System = profile.Kernel.Length > 0 || profile.Model.Length > 0,
            Memory = result.Files.Contains("/proc/meminfo"),
            LoadAverage = result.Files.Contains("/proc/loadavg"),
            DhcpLeases = result.LeaseFile.Length > 0,
            Nat = profile.ConntrackPath.Length > 0,
            Storage = profile.StoragePath.Length > 0,
            Wireless = profile.WirelessInterfaces.Count > 0,
            Temperature = profile.ThermalChannels.Count > 0,
            CpuTemperature = profile.ThermalChannels.Any(c =>
                c.Name.Contains("cpu", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("soc", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("thermal", StringComparison.OrdinalIgnoreCase)),
        };
        profile.Capabilities = caps;

        profile.Alias = profile.Alias.Length > 0 ? profile.Alias : profile.Model;
        profile.LastProbeUtc = DateTime.UtcNow;
        return profile;
    }

    /// <summary>Parses the output of <see cref="Script"/>.</summary>
    public static RouterProbeResult Parse(string output)
    {
        var result = new RouterProbeResult();
        if (string.IsNullOrWhiteSpace(output)) return result;

        var sections = SplitSections(output);
        string Section(string name) => sections.TryGetValue(name, out var v) ? v : string.Empty;

        var boardJson = Section("BOARD").Trim();
        if (boardJson.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(boardJson);
                var root = doc.RootElement;
                result.HasUbus = true;
                result.Kernel = Str(root, "kernel");
                result.Hostname = Str(root, "hostname");
                result.SystemModel = Str(root, "system");
                result.Model = Str(root, "model");
                result.BoardName = Str(root, "board_name");
                if (root.TryGetProperty("release", out var rel))
                {
                    result.Distro = Str(rel, "distribution");
                    result.Version = Str(rel, "version");
                    result.Revision = Str(rel, "revision");
                    result.Target = Str(rel, "target");
                    result.Description = Str(rel, "description");
                }
            }
            catch (JsonException)
            {
                // ubus printed something unexpected; fall through to the release file
            }
        }

        // release file: KEY='value' lines
        foreach (var line in Section("REL").Split('\n'))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim().Trim('\'', '"');
            switch (key)
            {
                case "DISTRIB_ID": if (result.Distro.Length == 0) result.Distro = value; break;
                case "DISTRIB_RELEASE": if (result.Version.Length == 0) result.Version = value; break;
                case "DISTRIB_REVISION": if (result.Revision.Length == 0) result.Revision = value; break;
                case "DISTRIB_TARGET": if (result.Target.Length == 0) result.Target = value; break;
                case "DISTRIB_ARCH": result.Arch = value; break;
                case "DISTRIB_DESCRIPTION": if (result.Description.Length == 0) result.Description = value; break;
            }
        }

        // SYS block: model / kernel / hostname, each on its own line, any may be missing
        var sysLines = Section("SYS").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (sysLines.Count > 0)
        {
            if (result.Model.Length == 0) result.Model = sysLines[0];
            if (sysLines.Count > 1 && result.Kernel.Length == 0) result.Kernel = sysLines[1];
            if (sysLines.Count > 2 && result.Hostname.Length == 0) result.Hostname = sysLines[2];
        }

        foreach (var line in Section("NET").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim();
            if (name.Length > 0) result.Interfaces.Add(name);
        }

        var route = Section("ROUTE");
        var devMatch = Regex.Match(route, @"\bdev\s+(\S+)");
        if (devMatch.Success) result.WanInterface = devMatch.Groups[1].Value;

        if (result.Interfaces.Contains("br-lan")) result.LanInterface = "br-lan";
        else
        {
            var bridge = result.Interfaces.FirstOrDefault(i => i.StartsWith("br-", StringComparison.Ordinal));
            if (bridge != null) result.LanInterface = bridge;
        }

        // Wireless interfaces: whatever iwinfo lists first on each row plus the
        // netdevs that own a phy80211 link. Covers phy0-ap0, wlan0, ra0, wl0 …
        var seenWireless = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Section("WIFI").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (name.Length == 0 || name == "lo" || name.StartsWith("==", StringComparison.Ordinal)) continue;
            if (!Regex.IsMatch(name, @"^[A-Za-z0-9_.-]+$")) continue;
            if (Regex.IsMatch(name, @"^(eth|br-|pppoe|veth|tun|tap|wg|docker|ifb|bond)", RegexOptions.IgnoreCase)) continue;
            if (seenWireless.Add(name)) result.Wireless.Add(name);
        }

        foreach (var line in Section("LEASEFILES").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = line.Trim();
            if (path.Length > 0 && result.LeaseFile.Length == 0) result.LeaseFile = path;
            if (path.Length > 0) result.Files.Add(path);
        }

        foreach (var line in Section("THERMAL").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !long.TryParse(parts[1], out var milli)) continue;
            result.Thermal.Add(new RouterThermalChannel
            {
                Device = parts.Length > 2 ? parts[2] : "thermal",
                Name = parts[0],
                InputFile = parts.Length > 2 ? $"/sys/class/thermal/{parts[2]}/temp" : string.Empty,
            });
        }

        foreach (var line in Section("HWMON").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var device = parts[0].Split('/').Last();
                result.Thermal.Add(new RouterThermalChannel
                {
                    Device = device,
                    Name = parts[1],
                    InputFile = parts.Length > 2 ? $"/sys/class/hwmon/{device}/temp1_input" : string.Empty,
                });
            }
        }

        foreach (var line in Section("LS").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = line.Trim();
            if (path.Length > 0) result.Files.Add(path);
            if (path.EndsWith("nf_conntrack", StringComparison.Ordinal) && result.ConntrackPath.Length == 0)
                result.ConntrackPath = path;
            else if (path.EndsWith("ip_conntrack", StringComparison.Ordinal) && result.ConntrackPath.Length == 0)
                result.ConntrackPath = path;
        }

        if (result.Files.Any(f => f.StartsWith("/overlay"))) result.StoragePath = "/overlay";
        else if (result.Files.Contains("/tmp")) result.StoragePath = "/tmp";

        foreach (var line in Section("TOOLS").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            result.Tools[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }

        // vendor: first token of the system string, e.g. "MediaTek MT7621 ver:1 eco:3"
        if (result.SystemModel.Length > 0)
        {
            var vendor = result.SystemModel.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (vendor != null && vendor.Length > 1) result.Vendor = vendor;
        }
        if (result.StoragePath.Length == 0 && result.Files.Count > 0)
            result.StoragePath = "/overlay"; // OpenWrt default even when ls output was trimmed

        return result;
    }

    private static Dictionary<string, string> SplitSections(string output)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var current = string.Empty;
        var buffer = new StringBuilder();
        foreach (var rawLine in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine;
            if (line.StartsWith("==", StringComparison.Ordinal) && line.EndsWith("==", StringComparison.Ordinal) && line.Length > 4)
            {
                if (current.Length > 0) map[current] = buffer.ToString().Trim('\n');
                current = line.Trim('=').Trim();
                buffer.Clear();
                continue;
            }
            if (current.Length > 0) buffer.Append(line).Append('\n');
        }
        if (current.Length > 0) map[current] = buffer.ToString().Trim('\n');
        return map;
    }

    /// <summary>
    /// Names a physical port across firmware families: wan/wan6, lan1..lanN (DSA),
    /// eth0/eth0.1 (swconfig VLANs), swp0/port1 (some DSA boards).
    /// </summary>
    public static bool IsPortCandidate(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name == "lo" || name.StartsWith("br-", StringComparison.Ordinal)) return false;
        if (name.StartsWith("wan", StringComparison.OrdinalIgnoreCase)) return true;
        if (Regex.IsMatch(name, @"^lan\d+$", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(name, @"^eth\d+(\.\d+)?$", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(name, @"^(swp|port)\d+$", RegexOptions.IgnoreCase)) return true;
        return false;
    }

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
