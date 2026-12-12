using System;
using System.Text.RegularExpressions;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>
/// Best-effort model / category for a client row. OpenWrt only hands us the
/// DHCP hostname and the MAC:
/// <list type="bullet">
/// <item>the hostname is the strongest signal — phones and IoT boxes usually
/// report their own model string, so it is normalised into a readable form;</item>
/// <item>the OUI gives the vendor when the name says nothing;</n>
/// <item>a locally-administered MAC means the device uses a random address
/// (iOS / Android private Wi-Fi), so the OUI is meaningless there.</item>
/// </list>
/// Anything left unknown stays "—": the column never invents a model.
/// </summary>
public static class RouterDeviceModel
{
    /// <summary>Huawei / HONOR model codes look like OXF-AN00, ELS-NX9, JAD-AL50.</summary>
    private static readonly Regex ModelCode = new(
        @"^[A-Za-z]{2,4}-[A-Za-z]{2,4}\d{1,2}([A-Za-z]{1,3})?$",
        RegexOptions.Compiled);

    public static string Guess(string hostname, string mac, string vendor)
    {
        var host = (hostname ?? string.Empty).Trim();
        var lower = host.ToLowerInvariant();

        if (host.Length > 0)
        {
            if (lower.StartsWith("desktop-") || lower.StartsWith("laptop-") ||
                lower.StartsWith("win-") || lower.StartsWith("pc-")) return "Windows PC";
            if (lower.StartsWith("iphone")) return "iPhone";
            if (lower.StartsWith("ipad")) return "iPad";
            if (lower.Contains("macbook") || lower.StartsWith("imac")) return "Mac";

            if (lower.StartsWith("xiaomi-aircondition")) return "小米 空调";
            if (lower.StartsWith("xiaomi-airpurifier") || lower.StartsWith("mi-air")) return "小米 空气净化器";
            if (lower.StartsWith("miasoundbox") || lower.Contains("soundbox")) return "小米 音箱";
            if (lower.StartsWith("xiaomi-router") || lower.Contains("redmi-router")) return "小米 路由器";
            if (lower.StartsWith("redmi-")) return Clean("Redmi", host);
            if (lower.StartsWith("xiaomi-")) return "小米 智能设备";

            if (lower.StartsWith("huawei-") || lower.StartsWith("honor-")) return "华为 / 荣耀";
            if (ModelCode.IsMatch(host)) return "华为 / 荣耀 手机";

            if (lower.StartsWith("oppo-")) return "OPPO";
            if (lower.StartsWith("vivo-")) return "vivo";
            if (lower.StartsWith("oneplus")) return "一加";
            if (lower.StartsWith("realme")) return "realme";
            if (lower.StartsWith("meizu")) return "魅族";

            if (lower.StartsWith("android-")) return "Android 设备";
            if (lower.StartsWith("esp_") || lower.StartsWith("esp32") || lower.StartsWith("espressif")) return "ESP32 模组";
            if (lower.StartsWith("tapo")) return "TP-Link 智能设备";
            if (lower.StartsWith("kasa")) return "TP-Link 智能插座";
            if (lower.StartsWith("sonoff")) return "Sonoff";
            if (lower.StartsWith("tuya")) return "涂鸦 智能设备";
            if (lower.StartsWith("raspberry")) return "树莓派";
            if (lower.StartsWith("openwrt") || lower.StartsWith("kwrt")) return "OpenWrt 设备";

            if (vendor.Length > 0) return vendor;

            // Unknown but readable name: uppercased model codes keep their shape.
            return host.Length <= 24 ? host : host[..24];
        }

        if (vendor.Length > 0) return vendor;
        return IsLocallyAdministered(mac) ? "随机 MAC" : "—";
    }

    /// <summary>Redmi-Note-10-Pro -> "Redmi Note 10 Pro"; drops a trailing random suffix.</summary>
    private static string Clean(string brand, string host)
    {
        var tail = host[brand.Length..].Trim('-', '_', '.');
        tail = tail.Replace('_', ' ').Replace('-', ' ');
        if (tail.Length == 0) return brand;
        return tail.Length > 22 ? $"{brand} {tail[..22]}" : $"{brand} {tail}";
    }

    /// <summary>First octet bit 1 set: iOS / Android private Wi-Fi address, no usable OUI.</summary>
    private static bool IsLocallyAdministered(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return false;
        var text = mac.Replace("-", ":").Trim();
        if (text.Length < 2) return false;
        return int.TryParse(text[..2], System.Globalization.NumberStyles.HexNumber, null, out var first)
            && (first & 0x02) != 0;
    }
}

