using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>One device seen in the DHCP lease file or the neighbour table.</summary>
public sealed class RouterClientEntry
{
    public string Mac { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public long LeaseRemainingSeconds { get; set; } = -1;
    public string NeighState { get; set; } = string.Empty;
    public string Iface { get; set; } = string.Empty;

    /// <summary>The MAC is in a radio assoclist: the device reaches the router over Wi-Fi.</summary>
    public bool Wireless { get; set; }

    /// <summary>无线设备关联的射频接口（ra0 / rai0 …）；有线为空。用于查 SSID 与频段。</summary>
    public string WirelessIface { get; set; } = string.Empty;

    /// <summary>信号强度（dBm，负值）。0 = 未取到（有线或无 iw 支持）。</summary>
    public int SignalDbm { get; set; }

    /// <summary>协商速率（Mbps）。0 = 未取到。无线为链路速率，有线为网口速率。</summary>
    public double RxRateMbps { get; set; }
    public double TxRateMbps { get; set; }

    /// <summary>
    /// 有线设备的网口速率（100 / 1000 / 2500 Mbps）。
    /// 由所属 lan 端口的 sysfs speed 推得，-1 表示未取到。
    /// </summary>
    public int LinkSpeedMbps { get; set; } = -1;

    /// <summary>
    /// 速率文案（2026-12-03 用户要求）：
    ///   有线 → 网口档位（百兆 / 千兆 / 2.5G）
    ///   无线 → 协商链路速率
    /// </summary>
    public string RateText
    {
        get
        {
            if (Wireless)
            {
                if (TxRateMbps <= 0 && RxRateMbps <= 0) return "—";
                var tx = TxRateMbps > 0 ? TxRateMbps : RxRateMbps;
                return $"{tx:0.#} Mbps";
            }

            return LinkSpeedMbps switch
            {
                100 => "百兆",
                1000 => "千兆",
                2500 => "2.5G",
                5000 => "5G",
                10000 => "万兆",
                > 0 => $"{LinkSpeedMbps} Mbps",
                _ => "—",
            };
        }
    }

    /// <summary>有线是否走千兆及以上（用于着色）。</summary>
    public bool IsFastLink => !Wireless && LinkSpeedMbps >= 1000;

    /// <summary>设备卡片右上角的信号条：0 格 = 无信号/有线，1…4 格。</summary>
    public int SignalBars => !Wireless || SignalDbm == 0 ? 0
        : SignalDbm >= -50 ? 4
        : SignalDbm >= -60 ? 3
        : SignalDbm >= -70 ? 2
        : 1;

    /// <summary>信号文字：有线显示 —，无线显示 -59 dBm。</summary>
    public string SignalText => Wireless && SignalDbm != 0 ? $"{SignalDbm} dBm" : "—";

    /// <summary>Neighbour entry is REACHABLE/DELAY/PROBE: recently exchanged traffic.</summary>
    public bool Active => NeighState is "REACHABLE" or "DELAY" or "PROBE";

    /// <summary>From a lease, not from traffic: address was handed out at some point.</summary>
    public bool Leased => LeaseRemainingSeconds >= 0;

    /// <summary>Vendor from the bundled offline OUI table; empty when the prefix is unknown.</summary>
    public string Vendor => RouterOui.Lookup(Mac);

    /// <summary>Name line: the DHCP hostname, else the vendor, else a neutral placeholder.</summary>
    public string NameText => Hostname.Length > 0 ? Hostname
        : Vendor.Length > 0 ? $"{Vendor} 设备"
        : "未知设备";

    /// <summary>Second line: vendor next to the MAC, so the row says what the device is.</summary>
    public string MacText => Vendor.Length > 0 ? $"{Mac} · {Vendor}" : Mac;

    public string VendorText => Vendor.Length > 0 ? Vendor : "—";

    /// <summary>Model / category: hostname pattern first, OUI vendor second, never a guess.</summary>
    public string ModelText => RouterDeviceModel.Guess(Hostname, Mac, Vendor);

    public string StatusText => Active ? "在线" : Leased ? "仅租约" : "离线";

    public string LeaseText => LeaseRemainingSeconds >= 0
        ? (LeaseRemainingSeconds >= 3600
            ? $"剩 {LeaseRemainingSeconds / 3600}h {(LeaseRemainingSeconds % 3600) / 60:00}m"
            : $"剩 {Math.Max(0, LeaseRemainingSeconds / 60)}m")
        : "静态 / 无租约";

    public string AccessText => Wireless
        ? "Wi-Fi"
        : Iface.Length == 0
            ? "—"
            : Iface.Equals("wan", StringComparison.OrdinalIgnoreCase) || Iface.Equals("wan6", StringComparison.OrdinalIgnoreCase) ? "WAN"
            : Iface == "br-lan" ? "LAN"
            : Iface.StartsWith("br-", StringComparison.Ordinal) ? Iface[3..]
            : Iface;

    /// <summary>
    /// 设备分类（台账最左侧图标）。判定顺序：主机名关键字 → 厂商 → 型号文本 → 兜底。
    /// 只用已有证据推断，不做无依据猜测；判不出就是「未知」。
    /// </summary>
    public RouterDeviceKind Kind => RouterDeviceClassifier.Classify(Hostname, Vendor, ModelText);

    /// <summary>分类图标字形（Segoe Fluent Icons）。</summary>
    public string KindGlyph => Kind switch
    {
        RouterDeviceKind.Computer => "\uE7F4",   // PC
        RouterDeviceKind.Phone => "\uE8EA",      // 手机
        RouterDeviceKind.Tablet => "\uE70A",     // 平板
        RouterDeviceKind.Tv => "\uE7F6",         // 电视
        RouterDeviceKind.Printer => "\uE749",    // 打印机
        RouterDeviceKind.Camera => "\uE722",     // 摄像头
        RouterDeviceKind.Speaker => "\uE7F5",    // 音箱
        RouterDeviceKind.Iot => "\uE9CA",        // 智能家居
        RouterDeviceKind.Router => "\uE968",     // 网络设备
        _ => "\uE9CE",                           // 未知
    };

    public string KindText => Kind switch
    {
        RouterDeviceKind.Computer => "电脑",
        RouterDeviceKind.Phone => "手机",
        RouterDeviceKind.Tablet => "平板",
        RouterDeviceKind.Tv => "电视",
        RouterDeviceKind.Printer => "打印机",
        RouterDeviceKind.Camera => "摄像头",
        RouterDeviceKind.Speaker => "音箱",
        RouterDeviceKind.Iot => "智能家居",
        RouterDeviceKind.Router => "网络设备",
        _ => "未知",
    };
}

/// <summary>设备分类，用于台账最左侧图标与「设备」列。</summary>
public enum RouterDeviceKind
{
    Unknown = 0,
    Computer,
    Phone,
    Tablet,
    Tv,
    Printer,
    Camera,
    Speaker,
    Iot,
    Router,
}

public static class RouterDeviceClassifier
{
    private static readonly (RouterDeviceKind Kind, string[] Keys)[] HostnameRules =
    {
        (RouterDeviceKind.Computer, new[] { "desktop", "laptop", "notebook", "thinkpad", "macbook", "imac", "windows", "-pc", "pc-" }),
        (RouterDeviceKind.Phone, new[] { "iphone", "phone", "redmi", "oneplus", "oppo", "vivo", "huawei", "honor", "pixel", "galaxy", "sm-" }),
        (RouterDeviceKind.Tablet, new[] { "ipad", "tablet", "pad-" }),
        (RouterDeviceKind.Tv, new[] { "appletv", "chromecast", "mi-box", "shield", "-tv" }),
        (RouterDeviceKind.Printer, new[] { "printer", "brother", "epson" }),
        (RouterDeviceKind.Camera, new[] { "camera", "ipc", "cam-" }),
        (RouterDeviceKind.Speaker, new[] { "speaker", "homepod", "echo", "sound" }),
        (RouterDeviceKind.Router, new[] { "router", "openwrt", "mesh", "switch" }),
    };

    private static readonly (RouterDeviceKind Kind, string[] Keys)[] VendorRules =
    {
        (RouterDeviceKind.Computer, new[] { "intel", "micro-star", "asustek", "dell", "lenovo", "hewlett", "gigabyte", "asrock" }),
        (RouterDeviceKind.Phone, new[] { "xiaomi", "huawei", "oppo", "vivo", "oneplus", "samsung", "apple", "honor", "realme", "motorola" }),
        (RouterDeviceKind.Printer, new[] { "brother", "seiko epson", "canon" }),
        (RouterDeviceKind.Tv, new[] { "sony", "tcl", "hisense", "skyworth", "sharp" }),
        (RouterDeviceKind.Camera, new[] { "hikvision", "dahua", "axis", "uniview" }),
        (RouterDeviceKind.Router, new[] { "tp-link", "netgear", "d-link", "ruijie", "h3c", "ubiquiti", "mikrotik" }),
    };

    /// <summary>
    /// 三段推断：主机名命中 → 厂商命中 → 型号文本键包含 → 未知。
    /// 不做「猜一半」：任一段都没有证据时返回 Unknown，由 UI 显示中性图标。
    /// </summary>
    public static RouterDeviceKind Classify(string? hostname, string? vendor, string? modelText)
    {
        var host = (hostname ?? string.Empty).ToLowerInvariant();
        if (host.Length > 0)
        {
            foreach (var (kind, keys) in HostnameRules)
            {
                foreach (var k in keys)
                {
                    if (host.Contains(k, StringComparison.Ordinal)) return kind;
                }
            }
        }

        var ven = (vendor ?? string.Empty).ToLowerInvariant();
        if (ven.Length > 0)
        {
            foreach (var (kind, keys) in VendorRules)
            {
                foreach (var k in keys)
                {
                    if (ven.Contains(k, StringComparison.Ordinal)) return kind;
                }
            }
        }

        // 型号文本本身就是分类名（Windows PC / Realtek / 一加 …）
        var model = (modelText ?? string.Empty).ToLowerInvariant();
        if (model.Length > 0)
        {
            if (model.Contains("windows", StringComparison.Ordinal) || model.Contains("linux", StringComparison.Ordinal))
                return RouterDeviceKind.Computer;
            if (model.Contains("手机", StringComparison.Ordinal) || model.Contains("phone", StringComparison.Ordinal))
                return RouterDeviceKind.Phone;
            if (model.Contains("打印机", StringComparison.Ordinal) || model.Contains("printer", StringComparison.Ordinal))
                return RouterDeviceKind.Printer;
            if (model.Contains("电视", StringComparison.Ordinal) || model.Contains("tv", StringComparison.Ordinal))
                return RouterDeviceKind.Tv;
        }

        return RouterDeviceKind.Unknown;
    }
}


/// <summary>A physical port as reported by ubus network.device status.</summary>
public sealed class RouterPortEntry
{
    public string Name { get; set; } = string.Empty;
    public bool Up { get; set; }
    public bool Carrier { get; set; }
    public int SpeedMbps { get; set; } = -1;
    public bool FullDuplex { get; set; }

    public bool IsWan => Name.Equals("wan", StringComparison.OrdinalIgnoreCase);
    public string SpeedText => SpeedMbps > 0 ? $"{SpeedMbps} Mbps {(FullDuplex ? "全双工" : "半双工")}" : "—";
}

/// <summary>The lan DHCP pool plus its static reservations, read from /etc/config/dhcp.</summary>
public sealed class RouterDhcpSummary
{
    public string Interface { get; set; } = "lan";
    public int Start { get; set; } = -1;
    public int Limit { get; set; } = -1;
    public string LeaseTime { get; set; } = string.Empty;
    public int StaticHosts { get; set; } = -1;
    public int ActiveLeases { get; set; } = -1;

    public int Capacity => Start >= 0 && Limit > 0 ? Limit : -1;
    public double UsedPercent => Capacity > 0 && ActiveLeases >= 0
        ? Math.Min(100, ActiveLeases * 100.0 / Capacity)
        : double.NaN;
}

/// <summary>Inventory snapshot: clients, ports, DHCP pool. Read-only, no writes.</summary>
public sealed class RouterInventory
{
    public List<RouterClientEntry> Clients { get; } = new();
    public List<RouterPortEntry> Ports { get; } = new();
    public RouterDhcpSummary Dhcp { get; set; } = new();
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;

    public int ActiveClients => Clients.Count(c => c.Active);
    public int LeasedClients => Clients.Count(c => c.Leased);
    public int WiredPortsUp => Ports.Count(p => !p.IsWan && p.Carrier);
}

public static class RouterInventoryReader
{
    private static readonly Regex LanPortPattern = new(@"^lan\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EthPortPattern = new(@"^eth\d+(\.\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Default script (no profile): stock lease path, no sysfs port list.</summary>
    public static readonly string Script = ScriptFor(null);

    private const string Template = """
        echo "==NOW=="
        date +%s
        echo "==LEASES=="
        cat __LEASES__ 2>/dev/null
        echo "==NEIGH=="
        ip -4 neigh show 2>/dev/null
        echo "==DEVS=="
        ubus call network.device status 2>/dev/null
        echo "==SYSFS=="
        __SYSFS__
        echo "==WSTA=="
        __WSTA__
        echo "==STADUMP=="
        __STADUMP__
        echo "==DHCPCFG=="
        cat /etc/config/dhcp 2>/dev/null
        echo "==END=="
        """;

    /// <summary>
    /// Inventory script for a router: lease file from the probe, plus a sysfs
    /// port read so carrier/speed still work on firmware without ubus.
    /// </summary>
    public static string ScriptFor(RouterProfile? profile)
    {
        var leases = RouterCollector.LeaseFile(profile);
        var ports = profile?.PortDevices?.Where(RouterCollector.ValidInterface).ToList() ?? new List<string>();
        var sysfs = ports.Count == 0
            ? "echo \"\""
            : "for d in " + string.Join(" ", ports) + "; do " +
              "echo \"PORT=$d $(cat /sys/class/net/$d/carrier 2>/dev/null) " +
              "$(cat /sys/class/net/$d/operstate 2>/dev/null) " +
              "$(cat /sys/class/net/$d/speed 2>/dev/null) " +
              "$(cat /sys/class/net/$d/duplex 2>/dev/null)\"; done";

        var radios = profile?.WirelessInterfaces?.Where(RouterCollector.ValidInterface).ToList() ?? new List<string>();
        var wsta = radios.Count == 0
            ? "echo \"\""
            : "for d in " + string.Join(" ", radios) + "; do " +
              "iwinfo $d assoclist 2>/dev/null | awk '/^[0-9A-Fa-f][0-9A-Fa-f]:[0-9A-Fa-f][0-9A-Fa-f]/ {print $1}'; done";

        /* 每个无线客户端的信号与协商速率。
         * 两条命令都发，谁有输出用谁：
         *   iw dev X station dump  —— 信息最全（信号 + rx/tx 速率），但部分固件没装 iw
         *   iwinfo X assoclist     —— OpenWrt 自带，一行里带信号，兜底
         * 原样吐出来在 C# 端解析：在 PowerShell→SSH→sh 三层引号里拼 awk 状态机
         * 太容易出错，而且每多一层转义就多一次踩坑机会。 */
        var stadump = radios.Count == 0
            ? "echo \"\""
            : "for d in " + string.Join(" ", radios) + "; do " +
              "echo \"IFACE=$d\"; " +
              "iw dev $d station dump 2>/dev/null; " +
              "iwinfo $d assoclist 2>/dev/null; done";

        return Template
            .Replace("__LEASES__", leases)
            .Replace("__WSTA__", wsta)
            .Replace("__STADUMP__", stadump)
            .Replace("__SYSFS__", sysfs);
    }

    /// <summary>Parses the inventory output; tolerant of missing sections and never throws.</summary>
    public static RouterInventory Parse(string output, RouterProfile? profile = null)
    {
        var inventory = new RouterInventory { AtUtc = DateTime.UtcNow };
        if (string.IsNullOrWhiteSpace(output)) return inventory;

        var now = 0L;
        var leases = new List<(string Mac, string Ip, string Host, long Expire)>();
        var neighbours = new List<(string Ip, string Mac, string Iface, string State)>();
        var devicesJson = new List<string>();
        var dhcpConfig = new List<string>();
        var sysfsPorts = new List<string>();
        var wirelessMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staDump = new List<string>();
        var section = string.Empty;

        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("==", StringComparison.Ordinal) && line.EndsWith("==", StringComparison.Ordinal))
            {
                section = line.Trim('=');
                continue;
            }

            var text = line.Trim();
            switch (section)
            {
                case "NOW":
                    if (long.TryParse(text, out var stamp)) now = stamp;
                    break;
                case "LEASES":
                    if (text.Length > 0) leases.Add(ParseLease(text));
                    break;
                case "NEIGH":
                    if (text.Length > 0) neighbours.Add(ParseNeighbour(text));
                    break;
                case "DEVS":
                    devicesJson.Add(raw);
                    break;
                case "SYSFS":
                    if (text.StartsWith("PORT=", StringComparison.Ordinal)) sysfsPorts.Add(text);
                    break;
                case "WSTA":
                    if (text.Length >= 11) wirelessMacs.Add(NormalizeMac(text));
                    break;
                case "STADUMP":
                    staDump.Add(text);
                    break;
                case "DHCPCFG":
                    dhcpConfig.Add(line);
                    break;
            }
        }

        inventory.AtUtc = now > 0 ? DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime : DateTime.UtcNow;

        /* iw station dump → 每个 MAC 的射频 / 信号 / 速率 */
        var stationInfo = ParseStationDump(staDump);

        foreach (var lease in leases)
        {
            if (lease.Mac.Length == 0) continue;
            var device = new RouterClientEntry
            {
                Mac = lease.Mac,
                Ip = lease.Ip,
                Hostname = lease.Host,
                LeaseRemainingSeconds = lease.Expire > 0 && now > 0 ? Math.Max(0, lease.Expire - now) : -1,
            };
            var neigh = neighbours.FirstOrDefault(n => n.Mac.Equals(lease.Mac, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(neigh.Ip))
            {
                device.NeighState = neigh.State;
                device.Iface = neigh.Iface;
                if (device.Ip.Length == 0) device.Ip = neigh.Ip;
            }
            device.Wireless = wirelessMacs.Contains(device.Mac);
            ApplyStation(device, stationInfo);
            inventory.Clients.Add(device);
        }

        // neighbours without a lease: static-IP devices, phones that skipped DHCP, etc.
        foreach (var neigh in neighbours)
        {
            if (neigh.Mac.Length == 0) continue;
            if (inventory.Clients.Any(c => c.Mac.Equals(neigh.Mac, StringComparison.OrdinalIgnoreCase))) continue;
            var device = new RouterClientEntry
            {
                Mac = neigh.Mac,
                Ip = neigh.Ip,
                NeighState = neigh.State,
                Iface = neigh.Iface,
                Wireless = wirelessMacs.Contains(neigh.Mac),
            };
            ApplyStation(device, stationInfo);
            inventory.Clients.Add(device);
        }

        ApplyPorts(inventory, string.Join('\n', devicesJson), sysfsPorts, profile);

        /* 有线设备的网口速率（2026-12-03）。
         *
         * 固件不给出「哪个 MAC 在哪个物理口」的映射（要 brctl / fdb 才能拿到），
         * 所以这里用整机在用 lan 口的速率档位来推断：同一台交换机上的有线设备
         * 基本都跑同一档。取众数而不是最大值，避免一个 2.5G 上联口把所有
         * 百兆设备都标成千兆。
         *
         * 明确标注为推断：Devinfo 里写"约"，用户能看出来这是估计值。 */
        var wiredSpeeds = inventory.Ports
            .Where(p => !p.IsWan && p.Carrier && p.SpeedMbps > 0)
            .Select(p => p.SpeedMbps)
            .ToList();
        if (wiredSpeeds.Count > 0)
        {
            var mode = wiredSpeeds
                .GroupBy(s => s)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key)
                .First().Key;
            foreach (var c in inventory.Clients)
            {
                if (!c.Wireless) c.LinkSpeedMbps = mode;
            }
        }
        inventory.Dhcp = ParseDhcp(dhcpConfig, leases.Count);

        // Online first, then lease-only, then stale neighbour entries; ties by IP.
        inventory.Clients.Sort((a, b) =>
        {
            var rank = StatusRank(a).CompareTo(StatusRank(b));
            return rank != 0 ? rank : CompareIp(a.Ip, b.Ip);
        });
        return inventory;
    }

    private static int StatusRank(RouterClientEntry entry) => entry.Active ? 0 : entry.Leased ? 1 : 2;

    /// <summary>一个无线客户端的物理层信息，来自 iw dev &lt;iface&gt; station dump。</summary>
    private readonly record struct StationInfo(string Iface, int SignalDbm, double RxMbps, double TxMbps);

    /// <summary>
    /// 解析 `iw dev X station dump` 的原始输出。格式示例：
    /// <code>
    /// IFACE=ra0
    /// Station 02:00:00:00:00:01 (on ra0)
    ///         signal:         -52 [-56, -60] dBm
    ///         rx bitrate:     65.0 MBit/s
    ///         tx bitrate:     400.0 MBit/s
    /// </code>
    /// 容错：字段缺失就留默认值，绝不抛异常。
    /// </summary>
    private static Dictionary<string, StationInfo> ParseStationDump(List<string> lines)
    {
        var map = new Dictionary<string, StationInfo>(StringComparer.OrdinalIgnoreCase);
        var iface = string.Empty;
        var mac = string.Empty;
        var signal = 0;
        var rx = 0.0;
        var tx = 0.0;

        void Flush()
        {
            if (mac.Length > 0)
            {
                map[mac] = new StationInfo(
                    string.IsNullOrEmpty(iface) ? "(on " : iface,
                    signal, rx, tx);
            }
            mac = string.Empty;
            signal = 0;
            rx = 0;
            tx = 0;
        }

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("IFACE=", StringComparison.Ordinal))
            {
                Flush();
                iface = line[6..].Trim();
                continue;
            }

            if (line.StartsWith("Station ", StringComparison.Ordinal))
            {
                Flush();
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) mac = NormalizeMac(parts[1]);
                // 有些固件在 "(on xxx)" 里给出真实接口，优先采信
                var onIdx = line.IndexOf("(on ", StringComparison.Ordinal);
                if (onIdx >= 0)
                {
                    var close = line.IndexOf(')', onIdx);
                    if (close > onIdx + 4) iface = line[(onIdx + 4)..close].Trim();
                }
                continue;
            }

            if (line.StartsWith("signal:", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out var s)) signal = s;
                continue;
            }

            if (line.StartsWith("rx bitrate:", StringComparison.Ordinal))
            {
                rx = ParseRate(line);
                continue;
            }

            if (line.StartsWith("tx bitrate:", StringComparison.Ordinal))
            {
                tx = ParseRate(line);
                continue;
            }

            /* iwinfo assoclist 的速率行（实测格式，iw 未安装时走这条）：
             *   RX: 11.0 MBit/s                                    0 Pkts.
             *   TX: 72.0 MBit/s, MCS 7, 20MHz                      0 Pkts. */
            if (line.StartsWith("RX:", StringComparison.Ordinal))
            {
                rx = ParseRate(line);
                continue;
            }
            if (line.StartsWith("TX:", StringComparison.Ordinal))
            {
                tx = ParseRate(line);
                continue;
            }

            /* iwinfo assoclist 兜底格式（没有 Station 头，一行一台）：
             *   02:00:00:00:00:01  -59 dBm / -95 dBm (SNR 36)  1234 ms ago */
            if (MacPrefix.IsMatch(line) && line.Contains("dBm", StringComparison.Ordinal))
            {
                Flush();
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    mac = NormalizeMac(parts[0]);
                    if (int.TryParse(parts[1], out var s)) signal = s;
                }
            }
        }
        Flush();
        return map;
    }

    private static readonly Regex MacPrefix =
        new(@"^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}\s", RegexOptions.Compiled);

    /// <summary>从 "rx bitrate: 65.0 MBit/s" 里取出 65.0。</summary>
    private static double ParseRate(string line)
    {
        var colon = line.IndexOf(':');
        if (colon < 0) return 0;
        var rest = line[(colon + 1)..].Trim();
        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return 0;
        return double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    /// <summary>把 station dump 的结果并进客户端条目。</summary>
    private static void ApplyStation(RouterClientEntry device, Dictionary<string, StationInfo> stations)
    {
        if (!stations.TryGetValue(device.Mac, out var info)) return;
        device.Wireless = true;
        if (!string.IsNullOrEmpty(info.Iface) && info.Iface != "(on ") device.WirelessIface = info.Iface;
        device.SignalDbm = info.SignalDbm;
        device.RxRateMbps = info.RxMbps;
        device.TxRateMbps = info.TxMbps;
    }

    private static int CompareIp(string left, string right)
    {
        var a = left.Split('.');
        var b = right.Split('.');
        if (a.Length == 4 && b.Length == 4)
        {
            for (var i = 0; i < 4; i++)
            {
                if (!int.TryParse(a[i], out var x) || !int.TryParse(b[i], out var y)) break;
                if (x != y) return x.CompareTo(y);
            }
        }
        return string.CompareOrdinal(left, right);
    }

    private static (string Mac, string Ip, string Host, long Expire) ParseLease(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return (string.Empty, string.Empty, string.Empty, -1);
        if (!long.TryParse(parts[0], out var expire)) expire = -1;
        var mac = NormalizeMac(parts[1]);
        var host = parts.Length > 3 && parts[3] != "*" ? parts[3] : string.Empty;
        return (mac, parts[2], host, expire);
    }

    private static (string Ip, string Mac, string Iface, string State) ParseNeighbour(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) return (string.Empty, string.Empty, string.Empty, string.Empty);

        var ip = parts[0];
        var iface = string.Empty;
        var mac = string.Empty;
        for (var i = 1; i < parts.Length - 1; i++)
        {
            if (parts[i] == "dev") iface = parts[i + 1];
            else if (parts[i] == "lladdr") mac = NormalizeMac(parts[i + 1]);
        }
        var state = parts[^1];
        return (ip, mac, iface, state);
    }

    private static string NormalizeMac(string value) =>
        value.Replace('-', ':').Trim().ToLowerInvariant();

    private static void ApplyPorts(RouterInventory inventory, string json, List<string> sysfsLines, RouterProfile? profile)
    {
        var byName = new Dictionary<string, RouterPortEntry>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var name = prop.Name;
                        if (!IsPhysicalPort(name)) continue;
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;

                        var port = new RouterPortEntry { Name = name };
                        if (TryGet(prop.Value, "up", out var up) && up.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            port.Up = up.GetBoolean();
                        if (TryGet(prop.Value, "carrier", out var carrier) && carrier.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            port.Carrier = carrier.GetBoolean();
                        if (TryGet(prop.Value, "speed", out var speed) && speed.ValueKind == JsonValueKind.String)
                        {
                            var text = speed.GetString() ?? string.Empty;
                            var digits = new string(text.TakeWhile(char.IsDigit).ToArray());
                            if (int.TryParse(digits, out var mbps)) port.SpeedMbps = mbps;
                            port.FullDuplex = text.EndsWith("F", StringComparison.OrdinalIgnoreCase);
                        }
                        byName[name] = port;
                    }
                }
            }
            catch (JsonException)
            {
                // older firmware may return plain text; sysfs rows below still fill the panel
            }
        }

        // sysfs fallback: works without ubus, and provides the carrier bit on DSA
        // ports where ubus omits the speed field while the link is down.
        foreach (var line in sysfsLines)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var name = parts[0]["PORT=".Length..];
            if (!IsPhysicalPort(name)) continue;
            if (byName.TryGetValue(name, out var existing) && existing.Carrier) continue;

            var port = new RouterPortEntry { Name = name };
            port.Carrier = parts[1] == "1";
            if (parts.Length > 2) port.Up = parts[2] == "up";
            if (parts.Length > 3 && int.TryParse(parts[3], out var speedMbps) && speedMbps > 0)
                port.SpeedMbps = speedMbps;
            if (parts.Length > 4) port.FullDuplex = parts[4].Equals("full", StringComparison.OrdinalIgnoreCase);
            byName[name] = port;
        }

        // The profile knows which netdevs are real ports; JSON/sysfs only supply values.
        var wanted = profile?.PortDevices is { Count: > 0 } list && list.Count > 0
            ? list.ToList()
            : byName.Keys.ToList();

        // Guard for stale profiles: on DSA boards eth0 is the CPU port, not a panel
        // port, so it must not be listed next to real lanN ports.
        if (wanted.Any(n => LanPortPattern.IsMatch(n)))
            wanted = wanted.Where(n => !EthPortPattern.IsMatch(n)).ToList();

        foreach (var name in wanted)
        {
            inventory.Ports.Add(byName.TryGetValue(name, out var port)
                ? port
                : new RouterPortEntry { Name = name });
        }

        inventory.Ports.Sort((a, b) =>
        {
            if (a.IsWan != b.IsWan) return a.IsWan ? -1 : 1;
            return string.CompareOrdinal(a.Name, b.Name);
        });
    }

    private static bool IsPhysicalPort(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name == "lo" || name.StartsWith("br-", StringComparison.Ordinal)) return false;
        if (name.StartsWith("wan", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("lan", StringComparison.OrdinalIgnoreCase) && name.Length > 3 && char.IsDigit(name[3])) return true;
        if (name.StartsWith("eth", StringComparison.OrdinalIgnoreCase) && name.Length > 3 && char.IsDigit(name[3])) return true;
        if (name.StartsWith("swp", StringComparison.OrdinalIgnoreCase) || name.StartsWith("port", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool TryGet(JsonElement obj, string key, out JsonElement value)
    {
        value = default;
        return obj.TryGetProperty(key, out value);
    }

    private static RouterDhcpSummary ParseDhcp(List<string> lines, int leaseCount)
    {
        var summary = new RouterDhcpSummary { ActiveLeases = leaseCount };
        var inLan = false;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("config ", StringComparison.Ordinal))
            {
                if (line.StartsWith("config host", StringComparison.Ordinal))
                {
                    summary.StaticHosts = (summary.StaticHosts < 0 ? 0 : summary.StaticHosts) + 1;
                }
                else
                {
                    inLan = line.StartsWith("config dhcp 'lan'", StringComparison.Ordinal) ||
                            line.StartsWith("config dhcp \"lan\"", StringComparison.Ordinal);
                }
                continue;
            }
            if (!inLan || !line.StartsWith("option ", StringComparison.Ordinal)) continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            var value = parts[2].Trim('\'', '"');
            switch (parts[1])
            {
                case "start": if (int.TryParse(value, out var start)) summary.Start = start; break;
                case "limit": if (int.TryParse(value, out var limit)) summary.Limit = limit; break;
                case "leasetime": summary.LeaseTime = value; break;
            }
        }

        if (summary.StaticHosts < 0) summary.StaticHosts = 0;
        return summary;
    }
}

