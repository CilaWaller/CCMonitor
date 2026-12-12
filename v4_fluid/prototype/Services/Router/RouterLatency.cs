using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using CCMonitor.V4.Prototype.Services.Config;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>One latency probe target. Host is a domain or an IP literal.</summary>
public sealed class RouterLatencyTarget
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public bool IsCustom { get; set; }
}

public enum RouterLatencyStatus
{
    NotRun,
    Ok,
    Timeout,
    Failed,
}

/// <summary>
/// Result of one probe run, measured from the router's own uplink. curl gives the
/// connect/TLS/total split, which is what "can I reach this service" actually means;
/// ICMP ping is the fallback when the firmware has no curl.
/// </summary>
public sealed class RouterLatencyResult
{
    public string TargetId { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public int HttpCode { get; init; }
    public double ConnectMs { get; init; }
    public double TlsMs { get; init; }
    public double TotalMs { get; init; }
    public int LossPercent { get; init; }
    public double MinMs { get; init; }
    public double AvgMs { get; init; }
    public double MaxMs { get; init; }
    public bool UsedPing { get; init; }
    public RouterLatencyStatus Status { get; init; }
    public string Error { get; init; } = string.Empty;
    public DateTime MeasuredAtUtc { get; init; } = DateTime.UtcNow;

    public string StatusText => Status switch
    {
        RouterLatencyStatus.Ok => "正常",
        RouterLatencyStatus.Timeout => "超时",
        RouterLatencyStatus.Failed => "失败",
        _ => "未测",
    };

    /// <summary>Headline number: TLS handshake for https, total for plain ICMP.</summary>
    public double HeadlineMs => UsedPing ? AvgMs : TlsMs > 0 ? TlsMs : TotalMs;

    public string LatencyText => Status == RouterLatencyStatus.Ok ? FormatMs(HeadlineMs) : "—";

    public string DetailText => Status switch
    {
        RouterLatencyStatus.NotRun => "点击右上按钮开始测试",
        RouterLatencyStatus.Ok when UsedPing => LossPercent > 0
            ? $"ICMP · 丢包 {LossPercent}% · {MinMs:0}/{AvgMs:0}/{MaxMs:0} ms"
            : $"ICMP · {MinMs:0}/{AvgMs:0}/{MaxMs:0} ms",
        RouterLatencyStatus.Ok => $"TCP {ConnectMs:0} ms · TLS {FormatMs(TlsMs)} · 总 {FormatMs(TotalMs)} · HTTP {HttpCode}",
        RouterLatencyStatus.Timeout => $"HTTP {HttpCode} · 连接超时（{FormatMs(TotalMs)}）",
        RouterLatencyStatus.Failed => Error.Length > 0 ? Error : "无法解析或连接",
        _ => "尚未测试",
    };

    public string TimeText => Status == RouterLatencyStatus.NotRun
        ? "—"
        : MeasuredAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string FormatMs(double ms)
    {
        if (ms <= 0) return "—";
        if (ms < 1) return "<1 ms";
        return ms >= 1000
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.00} s", ms / 1000)
            : string.Format(CultureInfo.InvariantCulture, "{0:0} ms", ms);
    }
}

/// <summary>
/// Target list persistence. Lives next to routers.json so it survives restarts,
/// and is shared by every router profile (latency is per-target, not per-device).
/// </summary>
public static class RouterLatencyTargetStore
{
    private static readonly string FilePath = Path.Combine(Core.UiSettings.ConfigDir, "latency-targets.json");

    private static readonly RouterLatencyTarget[] Defaults =
    {
        new() { Id = "google", Name = "Google", Host = "www.google.com" },
        new() { Id = "chatgpt", Name = "ChatGPT", Host = "chatgpt.com" },
        new() { Id = "gemini", Name = "Gemini", Host = "gemini.google.com" },
    };

    public static List<RouterLatencyTarget> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<List<RouterLatencyTarget>>(json);
                if (loaded is { Count: > 0 })
                {
                    var clean = loaded
                        .Where(t => IsValidHost(t.Host) && t.Name.Length > 0)
                        .ToList();
                    if (clean.Count > 0)
                    {
                        foreach (var target in clean)
                            if (target.Id.Length == 0) target.Id = Slug(target.Name);
                        return clean;
                    }
                }
            }
        }
        catch (Exception)
        {
            // unreadable store simply falls back to defaults
        }

        return Defaults.Select(d => new RouterLatencyTarget
        {
            Id = d.Id, Name = d.Name, Host = d.Host, IsCustom = false,
        }).ToList();
    }

    public static void Save(IEnumerable<RouterLatencyTarget> targets)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            AtomicConfigFile.WriteAllText(FilePath, JsonSerializer.Serialize(
                targets.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // a failed save only loses the custom list; the page keeps working
        }
    }

    public static string NewId(string name)
    {
        var slug = Slug(name);
        var id = slug;
        var n = 2;
        var taken = Load().Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (taken.Contains(id)) id = $"{slug}{n++}";
        return id;
    }

    /// <summary>Domain / host / IPv4 / IPv6 literal; rejects shell metacharacters.</summary>
    public static bool IsValidHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253) return false;
        return Regex.IsMatch(host, @"^[A-Za-z0-9](?:[A-Za-z0-9._\-:]*[A-Za-z0-9])?$");
    }

    private static string Slug(string name)
    {
        var lower = new string(name.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c)).ToArray());
        return lower.Length > 0 ? lower : "target";
    }
}

/// <summary>
/// Probes run on the router, so the numbers describe the router's own uplink.
/// https via curl gives connect/TLS/total and the HTTP code (the practical
/// "reachable" signal, since ICMP is often filtered); firmware without curl
/// falls back to busybox ping.
/// </summary>
public static class RouterLatency
{
    public static string ScriptFor(IReadOnlyList<RouterLatencyTarget> targets)
    {
        var body = string.Join("\n", targets.Where(t => RouterLatencyTargetStore.IsValidHost(t.Host)
            && !string.IsNullOrWhiteSpace(t.Id)
            && t.Id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')).Select(t =>
            $"LAT_PROBE '{t.Id}' '{t.Host}'"));

        return $$"""
            LAT_PROBE() {
              id="$1"; host="$2"
              if command -v curl >/dev/null 2>&1; then
                res=$(curl -sS -o /dev/null --connect-timeout 6 --max-time 10 \
                  -w '%{http_code}|%{remote_ip}|%{time_connect}|%{time_appconnect}|%{time_total}' \
                  "https://$host" 2>/dev/null)
                rc=$?
                [ -z "$res" ] && res="000||0|0|0"
                echo "LAT=curl|$id|$host|$res|$rc"
                return
              fi
              out=$(ping -c 4 -W 2 "$host" 2>/dev/null)
              if [ -z "$out" ]; then
                echo "LAT=ping|$id|$host||-1|0 0 0"
                return
              fi
              addr=$(echo "$out" | sed -n '1s/.*(\([0-9A-Za-z:.]*\)).*/\1/p')
              loss=$(echo "$out" | tr '\n' ' ' | sed -n 's/.* \([0-9][0-9]*\)% packet loss.*/\1/p')
              rtt=$(echo "$out" | tr '\n' ' ' | sed -n 's/.*min\/avg\/max[^=]*= *\([0-9.]*\)\/\([0-9.]*\)\/\([0-9.]*\).*/\1 \2 \3/p')
              [ -z "$loss" ] && loss=100
              echo "LAT=ping|$id|$host|$addr|$loss|$rtt"
            }
            {{body}}
            echo "==END=="
            """;
    }

    public static List<RouterLatencyResult> Parse(string output, IReadOnlyList<RouterLatencyTarget> targets)
    {
        var results = new List<RouterLatencyResult>();
        if (string.IsNullOrWhiteSpace(output)) return results;

        foreach (var rawLine in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("LAT=", StringComparison.Ordinal)) continue;

            var parts = line["LAT=".Length..].Split('|');
            if (parts.Length < 4) continue;

            var mode = parts[0];
            var id = parts[1];
            var host = parts[2];
            var target = targets.FirstOrDefault(t =>
                t.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                t.Host.Equals(host, StringComparison.OrdinalIgnoreCase));

            var result = mode == "curl"
                ? ParseCurl(parts, target, host)
                : ParsePing(parts, target, host);

            if (result is not null) results.Add(result);
        }

        return results;
    }

    private static RouterLatencyResult? ParseCurl(string[] parts, RouterLatencyTarget? target, string host)
    {
        // LAT=curl|id|host|code|ip|connect|appconnect|total[|exit]
        if (parts.Length < 8) return null;

        var code = int.TryParse(parts[3], out var c) ? c : 0;
        var address = parts[4];
        var connect = Num(parts[5]);
        var tls = Num(parts[6]);
        var total = Num(parts[7]);

        // curl can time out during DNS or TCP connect, before remote_ip is set.
        // Older captures omit its exit status, so keep the legacy fallback for those.
        var exitCode = parts.Length > 8 && int.TryParse(parts[8], out var rc) ? rc : (int?)null;
        var status = exitCode switch
        {
            28 => RouterLatencyStatus.Timeout,
            > 0 => RouterLatencyStatus.Failed,
            _ when code >= 100 && (tls > 0 || total > 0) => RouterLatencyStatus.Ok,
            null when code == 0 && address.Length != 0 => RouterLatencyStatus.Timeout,
            _ => RouterLatencyStatus.Failed,
        };

        var error = status switch
        {
            RouterLatencyStatus.Failed when address.Length == 0 => "DNS 解析失败或 HTTPS 无法连接",
            RouterLatencyStatus.Failed => "HTTPS 连接失败",
            RouterLatencyStatus.Timeout => "连接超时",
            _ => string.Empty,
        };

        return new RouterLatencyResult
        {
            TargetId = target?.Id ?? parts[1],
            Host = target?.Host ?? host,
            Address = address,
            HttpCode = code,
            ConnectMs = connect * 1000,
            TlsMs = tls * 1000,
            TotalMs = total * 1000,
            UsedPing = false,
            Status = status,
            Error = error,
            MeasuredAtUtc = DateTime.UtcNow,
        };
    }

    private static RouterLatencyResult? ParsePing(string[] parts, RouterLatencyTarget? target, string host)
    {
        // LAT=ping|id|host|addr|loss|"min avg max"
        if (parts.Length < 6) return null;

        var address = parts[3];
        var loss = int.TryParse(parts[4], out var l) ? l : 100;
        var rtt = parts[5].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var min = rtt.Length > 0 ? Num(rtt[0]) : 0;
        var avg = rtt.Length > 1 ? Num(rtt[1]) : 0;
        var max = rtt.Length > 2 ? Num(rtt[2]) : 0;

        var status = avg > 0
            ? RouterLatencyStatus.Ok
            : loss == 100
                ? RouterLatencyStatus.Timeout
                : RouterLatencyStatus.Failed;

        return new RouterLatencyResult
        {
            TargetId = target?.Id ?? parts[1],
            Host = target?.Host ?? host,
            Address = address,
            LossPercent = loss,
            MinMs = min,
            AvgMs = avg,
            MaxMs = max,
            UsedPing = true,
            Status = status,
            Error = status == RouterLatencyStatus.Failed
                ? "路由器未返回 ping 结果（可能缺少 ping 命令或 DNS 失败）"
                : string.Empty,
            MeasuredAtUtc = DateTime.UtcNow,
        };
    }

    private static double Num(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
}
