using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>
/// Offline OUI table for the device list. The full IEEE MA-L registry ships as
/// <c>Assets\oui.csv</c> ("AABBCC,Vendor", 40k+ prefixes); a small built-in map
/// covers the common brands when the file is missing (dev runs outside the package).
/// Only the vendor is derived from the MAC prefix — the firmware never reports a
/// model, so anything unknown stays "—" instead of being guessed.
/// </summary>
public static class RouterOui
{
    private static readonly Lazy<Dictionary<string, string>> Table = new(Load);

    /// <summary>Vendor for a MAC ("aa:bb:cc:dd:ee:ff" or "aa-bb-..."); empty when unknown.</summary>
    public static string Lookup(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return string.Empty;
        var hex = mac.Replace("-", string.Empty).Replace(":", string.Empty).Trim().ToUpperInvariant();
        if (hex.Length < 6) return string.Empty;
        return Table.Value.TryGetValue(hex[..6], out var vendor) ? vendor : string.Empty;
    }

    private static Dictionary<string, string> Load()
    {
        var map = new Dictionary<string, string>(42000, StringComparer.Ordinal);

        // Fallback when Assets\oui.csv is not next to the exe.
        foreach (var pair in Builtin)
        {
            map[pair.Key] = pair.Value;
        }

        try
        {
            // 发布包里的表是 Brotli 压缩过的（1.22 MB → 约 0.35 MB），
            // 开发目录里仍是明文 csv，两种都认。
            var dir = Path.Combine(AppContext.BaseDirectory, "Assets");
            var packed = Path.Combine(dir, "oui.csv.br");
            var plain = Path.Combine(dir, "oui.csv");
            IEnumerable<string>? lines = null;
            if (File.Exists(packed)) lines = ReadBrotliLines(packed);
            else if (File.Exists(plain)) lines = File.ReadLines(plain);

            if (lines is not null)
            {
                foreach (var line in lines)
                {
                    var comma = line.IndexOf(',');
                    if (comma != 6) continue;
                    var prefix = line[..6].ToUpperInvariant();
                    var vendor = line[(comma + 1)..].Trim();
                    var shortName = Shorten(vendor);
                    if (shortName.Length > 0) map[prefix] = shortName;
                }
            }
        }
        catch
        {
            // A missing or locked registry just means the built-in subset is used.
        }

        return map;
    }

    private static IEnumerable<string> ReadBrotliLines(string path)
    {
        using var file = File.OpenRead(path);
        using var brotli = new BrotliStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(brotli, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null) yield return line;
    }

    /// <summary>
    /// IEEE names are legal entities ("Beijing Xiaomi Mobile Software Co., Ltd");
    /// the device column needs a brand, so known makers are collapsed and the rest
    /// lose their corporate suffixes.
    /// </summary>
    private static string Shorten(string vendor)
    {
        // IAB / MA-S blocks are registered to the registry itself, not a maker:
        // the prefix carries no brand, so it must read as unknown instead of
        // putting "IEEE Registration Authority" in the model column.
        if (vendor.Contains("IEEE Registration Authority", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (vendor.Contains("Xiaomi", StringComparison.OrdinalIgnoreCase)) return "Xiaomi";
        if (vendor.Contains("Huawei", StringComparison.OrdinalIgnoreCase)) return "Huawei";
        if (vendor.Contains("Hewlett Packard", StringComparison.OrdinalIgnoreCase) ||
            vendor.StartsWith("HP Inc", StringComparison.OrdinalIgnoreCase)) return "HP";
        if (vendor.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        if (vendor.Contains("Samsung", StringComparison.OrdinalIgnoreCase)) return "Samsung";
        if (vendor.Contains("Apple", StringComparison.OrdinalIgnoreCase)) return "Apple";
        if (vendor.Contains("TP-Link", StringComparison.OrdinalIgnoreCase)) return "TP-Link";
        if (vendor.Contains("MediaTek", StringComparison.OrdinalIgnoreCase)) return "MediaTek";
        if (vendor.Contains("Realtek", StringComparison.OrdinalIgnoreCase)) return "Realtek";
        if (vendor.Contains("Broadcom", StringComparison.OrdinalIgnoreCase)) return "Broadcom";
        if (vendor.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase)) return "Qualcomm";
        if (vendor.Contains("Espressif", StringComparison.OrdinalIgnoreCase)) return "Espressif";
        if (vendor.Contains("Raspberry Pi", StringComparison.OrdinalIgnoreCase)) return "Raspberry Pi";
        if (vendor.Contains("Silicon Laboratories", StringComparison.OrdinalIgnoreCase)) return "Silicon Labs";
        if (vendor.Contains("OnePlus", StringComparison.OrdinalIgnoreCase)) return "OnePlus";
        if (vendor.Contains("Guangdong Oppo", StringComparison.OrdinalIgnoreCase) ||
            vendor.Contains("OPPO", StringComparison.OrdinalIgnoreCase)) return "OPPO";
        if (vendor.Contains("vivo", StringComparison.OrdinalIgnoreCase)) return "vivo";
        if (vendor.Contains("Sony", StringComparison.OrdinalIgnoreCase)) return "Sony";
        if (vendor.Contains("Nintendo", StringComparison.OrdinalIgnoreCase)) return "Nintendo";
        if (vendor.Contains("Dell", StringComparison.OrdinalIgnoreCase)) return "Dell";
        if (vendor.Contains("Lenovo", StringComparison.OrdinalIgnoreCase)) return "Lenovo";
        if (vendor.Contains("ASUSTek", StringComparison.OrdinalIgnoreCase) ||
            vendor.Contains("ASUS", StringComparison.OrdinalIgnoreCase)) return "ASUS";
        if (vendor.Contains("Xerox", StringComparison.OrdinalIgnoreCase)) return "Xerox";

        var text = Corporate.Replace(vendor, string.Empty);
        text = Whitespace.Replace(text, " ").Trim(' ', ',', '.', '-');
        if (text.Length == 0) text = vendor;
        return text.Length <= 26 ? text : text[..26].TrimEnd(' ', ',');
    }

    private static readonly Regex Corporate = new(
        @"\b(Co\.,?\s*Ltd\.?|Ltd\.?|Inc\.?|Corporation|Corp\.?|Limited|GmbH|S\.A\.|AG|B\.V\.|LLC|Company)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(@"\s{2,}", RegexOptions.Compiled);

    /// <summary>Only the brands that matter on a home LAN; the full registry supersedes it.</summary>
    private static readonly Dictionary<string, string> Builtin = new(StringComparer.Ordinal)
    {
        ["000393"] = "Apple",
        ["001B63"] = "Apple",
        ["002608"] = "Apple",
        ["3C0754"] = "Apple",
        ["6C709F"] = "Apple",
        ["8C8590"] = "Apple",
        ["F0DBE2"] = "Apple",
        ["0018FE"] = "Huawei",
        ["0025D3"] = "Huawei",
        ["3400A3"] = "Huawei",
        ["48DB50"] = "Huawei",
        ["6CBEEB"] = "Huawei",
        ["9C9D7E"] = "Xiaomi",
        ["7CC294"] = "Xiaomi",
        ["3425B4"] = "Silicon Labs",
        ["DC4A3E"] = "HP",
        ["782B46"] = "Intel",
        ["002481"] = "HP",
        ["3CD92B"] = "HP",
        ["001B24"] = "Lenovo",
        ["602B58"] = "Lenovo",
        ["0026B9"] = "Dell",
        ["1866DA"] = "Dell",
        ["2C56DC"] = "ASUS",
        ["704D7B"] = "ASUS",
        ["AC220B"] = "ASUS",
        ["B827EB"] = "Raspberry Pi",
        ["DCA632"] = "Raspberry Pi",
        ["001A11"] = "Google",
        ["F4F5E8"] = "Google",
        ["54A050"] = "TP-Link",
        ["9C5322"] = "TP-Link",
        ["50C7BF"] = "TP-Link",
        ["001A79"] = "Roku",
        ["B0A737"] = "Roku",
        ["0013A9"] = "Sony",
        ["30F9ED"] = "Sony",
        ["2C54CF"] = "LG",
        ["88366C"] = "LG",
        ["000D2E"] = "Nintendo",
        ["0009BF"] = "Nintendo",
        ["0026AB"] = "Epson",
        ["001BA9"] = "Brother",
    };
}

