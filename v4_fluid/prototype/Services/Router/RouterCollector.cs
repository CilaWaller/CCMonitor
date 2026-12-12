using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CCMonitor.V4.Prototype.Services.Router;

public sealed class RouterThermalReading
{
    public string Name { get; init; } = string.Empty;
    public string Device { get; init; } = string.Empty;
    public double Celsius { get; init; }
}

public sealed class RouterWifiRadio
{
    public string Device { get; init; } = string.Empty;
    public string Ssid { get; init; } = string.Empty;
    public int Channel { get; init; }
    public string BandGhz { get; init; } = string.Empty;
    public string HtMode { get; init; } = string.Empty;
    public int TxPowerDbm { get; init; }
    public int SignalDbm { get; init; }
    public int NoiseDbm { get; init; }
    public double RateMbps { get; init; }
    public int Clients { get; init; }

    public string BandLabel =>
        BandGhz.StartsWith("2.", StringComparison.Ordinal) ? "2.4 GHz"
        : BandGhz.StartsWith("5.", StringComparison.Ordinal) ? "5 GHz"
        : BandGhz.StartsWith("6.", StringComparison.Ordinal) ? "6 GHz"
        : "—";
}

/// <summary>One snapshot of the router's counters (first or second sample).</summary>
public sealed class RouterSample
{
    public double UptimeSeconds { get; set; }
    public long CpuTotal { get; set; }
    public long CpuBusy { get; set; }
    public List<(long Total, long Busy)> Cores { get; } = new();
    public double Load1 { get; set; }
    public double Load5 { get; set; }
    public double Load15 { get; set; }
    public long MemTotalKb { get; set; }
    public long MemAvailableKb { get; set; } = -1;
    public Dictionary<string, (long Rx, long Tx)> Interfaces { get; } = new(StringComparer.Ordinal);
    public int ConntrackCount { get; set; } = -1;
    public int LeaseCount { get; set; } = -1;
    public string WanAddress { get; set; } = string.Empty;
    public string LanAddress { get; set; } = string.Empty;
    public long OverlayTotalKb { get; set; }
    public long OverlayUsedKb { get; set; }
    public List<RouterThermalReading> Thermal { get; } = new();
    public List<RouterWifiRadio> Radios { get; } = new();
}

public sealed class RouterInterfaceRate
{
    public long RxTotal { get; init; }
    public long TxTotal { get; init; }
    public double RxBytesPerSec { get; init; }
    public double TxBytesPerSec { get; init; }
}

public sealed class RouterMetrics
{
    public double UptimeSeconds { get; set; }
    public double CpuPercent { get; set; } = double.NaN;
    public List<double> CorePercents { get; } = new();
    public double Load1 { get; set; }
    public double Load5 { get; set; }
    public double Load15 { get; set; }
    public long MemTotalKb { get; set; }
    public long MemAvailableKb { get; set; } = -1;
    public double MemUsedPercent { get; set; } = double.NaN;
    public Dictionary<string, RouterInterfaceRate> Interfaces { get; } = new(StringComparer.Ordinal);
    public int ConntrackCount { get; set; } = -1;
    public int LeaseCount { get; set; } = -1;
    public string WanAddress { get; set; } = string.Empty;
    public string LanAddress { get; set; } = string.Empty;
    public long OverlayTotalKb { get; set; }
    public long OverlayUsedKb { get; set; }
    public List<RouterThermalReading> Thermal { get; } = new();
    public List<RouterWifiRadio> Radios { get; } = new();
    public TimeSpan SampleInterval { get; set; }
}

/// <summary>
/// Live performance collection: one command returns two samples plus static
/// radio/thermal/disk info; deltas are computed locally so the router never sleeps
/// longer than the 1 s window.
/// </summary>
public static class RouterCollector
{
    // An imported profile or discovered interface name is data, never shell syntax.
    internal static bool ValidInterface(string? name) => !string.IsNullOrEmpty(name)
        && name.Length <= 64 && name[0] != '-' && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

    internal static string LeaseFile(RouterProfile? profile) => profile?.LeaseFile switch
    {
        "/var/lib/misc/dnsmasq.leases" or "/var/run/dnsmasq/dhcp.leases" => profile.LeaseFile,
        _ => "/tmp/dhcp.leases",
    };

    /// <summary>Default script (no profile): two phy0-ap0/phy1-ap0 radios, stock paths.</summary>
    public static readonly string Script = ScriptFor(null);

    private const string Template = """
        echo "==S1=="
        echo "UP=$(cut -d' ' -f1 /proc/uptime)"
        echo "CPU=$(grep '^cpu ' /proc/stat | tr -s ' ')"
        echo "CORES=$(grep -E '^cpu[0-9]+ ' /proc/stat | tr -s ' ' | tr '\n' ';')"
        echo "LOAD=$(cat /proc/loadavg)"
        echo "MEMT=$(awk '/^MemTotal:/{print $2}' /proc/meminfo)"
        echo "MEMA=$(awk '/^MemAvailable:/{print $2}' /proc/meminfo)"
        echo "NET=$(tail -n +3 /proc/net/dev | tr -s ' ' | sed 's/^ //' | tr '\n' ';')"
        echo "LEASE=$(wc -l < __LEASES__ 2>/dev/null)"
        echo "DF=$(df -k __STORAGE__ 2>/dev/null | tail -1 | tr -s ' ')"
        echo "WANIP=$(ip -4 -o addr show __WAN__ 2>/dev/null | sed -n 's/.*inet \([0-9.]*\/[0-9]*\).*/\1/p' | head -1)"
        echo "LANIP=$(ip -4 -o addr show __LAN__ 2>/dev/null | sed -n 's/.*inet \([0-9.]*\/[0-9]*\).*/\1/p' | head -1)"
        __CT_LINE__
        for h in /sys/class/hwmon/hwmon*; do
          n=$(cat $h/name 2>/dev/null)
          for f in $h/temp*_input; do
            [ -f "$f" ] && echo "TEMP=$n $(cat $f 2>/dev/null) $(basename $h) $(basename $f)"
          done
        done
        for z in /sys/class/thermal/thermal_zone*; do
          v=$(cat $z/temp 2>/dev/null)
          [ -n "$v" ] && echo "TEMP=$(cat $z/type 2>/dev/null) $v $(basename $z) temp"
        done
        __WIFI_BLOCK__
        sleep 1
        echo "==S2=="
        echo "UP=$(cut -d' ' -f1 /proc/uptime)"
        echo "CPU=$(grep '^cpu ' /proc/stat | tr -s ' ')"
        echo "CORES=$(grep -E '^cpu[0-9]+ ' /proc/stat | tr -s ' ' | tr '\n' ';')"
        echo "NET=$(tail -n +3 /proc/net/dev | tr -s ' ' | sed 's/^ //' | tr '\n' ';')"
        echo "==END=="
        """;

    /// <summary>
    /// One radio per loop iteration. The body used to be unrolled once per radio,
    /// which put a 10.6 KB exec request on the wire; the router's dropbear aborts
    /// any exec above ~9 KB, so the whole sample failed with SshConnectionException
    /// and the page showed 「采集失败」. Keeping one copy of the body in a `for`
    /// loop holds the command at ~1.9 KB no matter how many radios the board has.
    /// </summary>
    private const string WifiLoop = """
        for d in __DEVS__; do
          i=$(iwinfo $d info 2>/dev/null); [ -z "$i" ] && continue
          s=$(echo "$i" | sed -n 's/.*ESSID: "\(.*\)"/\1/p')
          c=$(echo "$i" | sed -n 's/.*Channel: \([0-9]*\).*/\1/p')
          b=$(echo "$i" | sed -n 's/.*Channel: [0-9]* (\([0-9.]*\) GHz).*/\1/p')
          m=$(echo "$i" | sed -n 's/.*HT Mode: *(\([A-Za-z0-9\/]*\)).*/\1/p' | head -1)
          [ -z "$m" ] && m=$(echo "$i" | sed -n 's/.*HT Mode: *\([A-Za-z0-9\/]*\).*/\1/p' | head -1)
          t=$(echo "$i" | sed -n 's/.*Tx-Power: *\([0-9][0-9]*\) dBm.*/\1/p' | head -1)
          g=$(echo "$i" | sed -n 's/.*Signal: *\(-[0-9][0-9]*\) dBm.*/\1/p' | head -1)
          n=$(echo "$i" | sed -n 's/.*Noise: *\(-[0-9][0-9]*\) dBm.*/\1/p' | head -1)
          r=$(echo "$i" | sed -n 's/.*Bit Rate: *\([0-9][0-9.]*\) MBit\/s.*/\1/p' | head -1)
          k=$(iwinfo $d assoclist 2>/dev/null | grep -c "dBm /")
          echo "WIFI=$d|$s|$c|$b|$m|$t|$g|$n|$r|$k"
        done
        """;

    /// <summary>
    /// Builds the collection script for a specific router: radio names, lease file,
    /// conntrack path and overlay mount all come from the probe, so the same code
    /// works on DSA and swconfig boards, on /tmp or /var/lib/misc lease files, and
    /// on systems without conntrack at all.
    /// </summary>
    public static string ScriptFor(RouterProfile? profile)
    {
        var wireless = profile?.WirelessInterfaces is { Count: > 0 } list
            ? list
            : new List<string> { "phy0-ap0", "phy1-ap0" };

        // Radios travel as one space-separated word list inside a single `for` loop;
        // see WifiLoop for why the body must not be unrolled per device.
        var devices = string.Join(' ', wireless.Where(ValidInterface));

        var wifi = WifiLoop.Replace("__DEVS__", devices.Length > 0 ? devices : "phy0-ap0");

        var conntrack = profile?.ConntrackPath is "/proc/net/nf_conntrack" or "/proc/net/ip_conntrack"
            ? profile.ConntrackPath : string.Empty;
        var leases = LeaseFile(profile);
        var storage = profile?.StoragePath == "/tmp" ? "/tmp" : "/overlay";

        return Template
            .Replace("__CT_LINE__", conntrack.Length > 0
                ? $"echo \"CT=$(wc -l < {conntrack} 2>/dev/null)\""
                : "echo \"CT=-1\"")
            .Replace("__LEASES__", leases)
            .Replace("__STORAGE__", storage)
            .Replace("__WAN__", ValidInterface(profile?.WanInterface) ? profile!.WanInterface : "wan")
            .Replace("__LAN__", ValidInterface(profile?.LanInterface) ? profile!.LanInterface : "br-lan")
            .Replace("__WIFI_BLOCK__", wifi.TrimEnd('\n'));
    }

    /// <summary>Parses the two-sample output into metrics; never throws.</summary>
    public static RouterMetrics Parse(string output)
    {
        var metrics = new RouterMetrics();
        if (string.IsNullOrWhiteSpace(output)) return metrics;

        var s1 = new RouterSample();
        var s2 = new RouterSample();
        var section = 0;
        var lineNo = 0;

        foreach (var rawLine in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line == "==S1==") { section = 1; lineNo = 0; continue; }
            if (line == "==S2==") { section = 2; lineNo = 0; continue; }
            if (section == 0) continue;

            var sample = section == 1 ? s1 : s2;
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                var key = line[..eq];
                var value = line[(eq + 1)..];
                ApplyKey(sample, key, value);
            }
            else if (line.StartsWith("cpu") && line.Contains(' ') && section == 1)
            {
                // fallback: raw /proc/stat lines without the KEY= wrapper
                ApplyCpu(sample, line, isTotal: line.Split(' ')[0] == "cpu", includeCores: true);
            }
            lineNo++;
        }

        FillMetrics(metrics, s1, s2);
        return metrics;
    }

    private static void ApplyKey(RouterSample sample, string key, string value)
    {
        switch (key)
        {
            case "UP":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var up))
                    sample.UptimeSeconds = up;
                break;
            case "CPU":
                ApplyCpu(sample, value, isTotal: true, includeCores: false);
                break;
            case "CORES":
                foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    ApplyCpu(sample, part, isTotal: false, includeCores: true);
                break;
            case "LOAD":
                ApplyLoad(sample, value);
                break;
            case "MEMT":
                if (long.TryParse(value, out var mt)) sample.MemTotalKb = mt;
                break;
            case "MEMA":
                if (long.TryParse(value, out var ma)) sample.MemAvailableKb = ma;
                break;
            case "NET":
                ApplyNet(sample, value);
                break;
            case "CT":
                if (int.TryParse(value, out var ct)) sample.ConntrackCount = ct;
                break;
            case "LEASE":
                if (int.TryParse(value, out var lease)) sample.LeaseCount = lease;
                break;
            case "WANIP":
                if (value.Length > 0) sample.WanAddress = value;
                break;
            case "LANIP":
                if (value.Length > 0) sample.LanAddress = value;
                break;
            case "DF":
                ApplyDf(sample, value);
                break;
            case "TEMP":
                ApplyTemp(sample, value);
                break;
            case "WIFI":
                ApplyWifi(sample, value);
                break;
        }
    }

    private static void ApplyCpu(RouterSample sample, string line, bool isTotal, bool includeCores)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5) return;
        var values = new List<long>();
        for (var i = 1; i < parts.Length; i++)
            if (long.TryParse(parts[i], out var v)) values.Add(v);
        if (values.Count < 4) return;

        var total = values.Take(8).Sum(); // guest counters are already included in user/nice
        var idle = values[3] + (values.Count > 4 ? values[4] : 0); // idle + iowait
        var busy = Math.Max(0, total - idle);

        if (isTotal || parts[0] == "cpu")
        {
            sample.CpuTotal = total;
            sample.CpuBusy = busy;
        }
        if (includeCores && parts[0].StartsWith("cpu", StringComparison.Ordinal) && parts[0].Length > 3)
            sample.Cores.Add((total, busy));
    }

    private static void ApplyLoad(RouterSample sample, string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var l1) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var l5) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var l15))
        {
            sample.Load1 = l1; sample.Load5 = l5; sample.Load15 = l15;
        }
    }

    private static void ApplyNet(RouterSample sample, string value)
    {
        foreach (var entry in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = entry.Trim();
            var colon = text.IndexOf(':');
            if (colon <= 0) continue;
            var name = text[..colon].Trim();
            var numbers = text[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (numbers.Length < 9) continue;
            if (long.TryParse(numbers[0], out var rx) && long.TryParse(numbers[8], out var tx))
                sample.Interfaces[name] = (rx, tx);
        }
    }

    private static void ApplyDf(RouterSample sample, string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Filesystem 1K-blocks Used Available Use% Mounted
        if (parts.Length < 4) return;
        if (long.TryParse(parts[1], out var total)) sample.OverlayTotalKb = total;
        if (long.TryParse(parts[2], out var used)) sample.OverlayUsedKb = used;
    }

    private static void ApplyTemp(RouterSample sample, string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return;
        if (!long.TryParse(parts[1], out var raw)) return;
        sample.Thermal.Add(new RouterThermalReading
        {
            Name = parts[0],
            Device = parts.Length > 2 ? parts[2] : string.Empty,
            Celsius = raw / 1000.0,
        });
    }

    private static void ApplyWifi(RouterSample sample, string value)
    {
        var parts = value.Split('|');
        if (parts.Length < 10) return;
        sample.Radios.Add(new RouterWifiRadio
        {
            Device = parts[0],
            Ssid = parts[1],
            Channel = int.TryParse(parts[2], out var ch) ? ch : 0,
            BandGhz = parts[3],
            HtMode = parts[4],
            TxPowerDbm = int.TryParse(parts[5], out var tp) ? tp : 0,
            SignalDbm = int.TryParse(parts[6], out var sig) ? sig : 0,
            NoiseDbm = int.TryParse(parts[7], out var noise) ? noise : 0,
            RateMbps = double.TryParse(parts[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : 0,
            Clients = int.TryParse(parts[9], out var clients) ? clients : 0,
        });
    }

    private static void FillMetrics(RouterMetrics metrics, RouterSample first, RouterSample second)
    {
        metrics.UptimeSeconds = second.UptimeSeconds > 0 ? second.UptimeSeconds : first.UptimeSeconds;
        metrics.Load1 = second.Load1 > 0 ? second.Load1 : first.Load1;
        metrics.Load5 = second.Load5 > 0 ? second.Load5 : first.Load5;
        metrics.Load15 = second.Load15 > 0 ? second.Load15 : first.Load15;
        metrics.MemTotalKb = second.MemTotalKb > 0 ? second.MemTotalKb : first.MemTotalKb;
        metrics.MemAvailableKb = second.MemAvailableKb >= 0 ? second.MemAvailableKb : first.MemAvailableKb;
        metrics.ConntrackCount = second.ConntrackCount >= 0 ? second.ConntrackCount : first.ConntrackCount;
        metrics.LeaseCount = second.LeaseCount >= 0 ? second.LeaseCount : first.LeaseCount;
        metrics.WanAddress = second.WanAddress.Length > 0 ? second.WanAddress : first.WanAddress;
        metrics.LanAddress = second.LanAddress.Length > 0 ? second.LanAddress : first.LanAddress;
        metrics.OverlayTotalKb = second.OverlayTotalKb > 0 ? second.OverlayTotalKb : first.OverlayTotalKb;
        metrics.OverlayUsedKb = second.OverlayUsedKb > 0 ? second.OverlayUsedKb : first.OverlayUsedKb;
        metrics.Thermal.AddRange(second.Thermal.Count > 0 ? second.Thermal : first.Thermal);
        metrics.Radios.AddRange(second.Radios.Count > 0 ? second.Radios : first.Radios);

        var interval = Math.Max(0.2, second.UptimeSeconds - first.UptimeSeconds);
        metrics.SampleInterval = TimeSpan.FromSeconds(interval);

        if (first.CpuTotal > 0 && second.CpuTotal > first.CpuTotal)
        {
            var dTotal = second.CpuTotal - first.CpuTotal;
            var dBusy = Math.Max(0, second.CpuBusy - first.CpuBusy);
            metrics.CpuPercent = Math.Clamp(dBusy * 100.0 / dTotal, 0, 100);
        }

        var coreCount = Math.Min(first.Cores.Count, second.Cores.Count);
        for (var i = 0; i < coreCount; i++)
        {
            var dTotal = second.Cores[i].Total - first.Cores[i].Total;
            var dBusy = Math.Max(0, second.Cores[i].Busy - first.Cores[i].Busy);
            metrics.CorePercents.Add(dTotal > 0 ? Math.Clamp(dBusy * 100.0 / dTotal, 0, 100) : 0);
        }

        if (metrics.MemTotalKb > 0 && metrics.MemAvailableKb >= 0)
            metrics.MemUsedPercent = Math.Clamp(
                (metrics.MemTotalKb - metrics.MemAvailableKb) * 100.0 / metrics.MemTotalKb, 0, 100);

        var ifaceNames = first.Interfaces.Keys.Intersect(second.Interfaces.Keys);
        foreach (var name in ifaceNames)
        {
            first.Interfaces.TryGetValue(name, out var a);
            second.Interfaces.TryGetValue(name, out var b);
            var rxDelta = Math.Max(0, b.Rx - a.Rx);
            var txDelta = Math.Max(0, b.Tx - a.Tx);
            metrics.Interfaces[name] = new RouterInterfaceRate
            {
                RxTotal = b.Rx,
                TxTotal = b.Tx,
                RxBytesPerSec = rxDelta / interval,
                TxBytesPerSec = txDelta / interval,
            };
        }
    }

    /// <summary>Finds the WAN rate: exact profile match, else the default-route interface, else "wan".</summary>
    public static RouterInterfaceRate? Rate(RouterMetrics metrics, params string[] candidates)
    {
        foreach (var name in candidates)
            if (!string.IsNullOrWhiteSpace(name) && metrics.Interfaces.TryGetValue(name, out var rate))
                return rate;
        return null;
    }
}
