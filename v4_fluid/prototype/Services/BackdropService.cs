using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Restrained page backdrops: five quiet presets, the liquid-glass skin and a user image.
/// Custom images are copied into <c>%APPDATA%\CCMonitor\backgrounds</c> and covered by a
/// translucent white wash so photographs stay as quiet as the presets.
/// (Renamed from BackgroundService — it was never a background-task scheduler.)
/// </summary>
public sealed record BackgroundPreset(
    string Id,
    string Name,
    string C1,
    string C2,
    string C3,
    double StripeOpacity,
    double StripeStep);

public static class BackdropService
{
    public const string DefaultPresetId = "mist";

    public static IReadOnlyList<BackgroundPreset> Presets { get; } = new[]
    {
        new BackgroundPreset("mist", "浅雾", "#F4F7FB", "#F4F7FB", "#F4F7FB", 0, 26),
        new BackgroundPreset("sand", "米砂", "#F7F3EC", "#F4EDE4", "#F1E7DA", 0.05, 13),
        new BackgroundPreset("jade", "青雾", "#F2F6F4", "#EAF1EE", "#E3EDE8", 0.05, 13),
        new BackgroundPreset("ink", "淡墨", "#F6F6F7", "#EFEFF1", "#E7E8EB", 0.07, 15),
        new BackgroundPreset("paper", "纸纹", "#F8F6F1", "#F3EFE7", "#EDE8DC", 0.08, 22),
    };

    public static BackgroundPreset Resolve(string? id) =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Presets[0];

    public static bool IsCustom => string.Equals(UiSettings.Current.BackgroundMode, "custom", StringComparison.OrdinalIgnoreCase);

    public static bool IsMist => !IsCustom && string.Equals(Resolve(UiSettings.Current.BackgroundPreset).Id, DefaultPresetId, StringComparison.Ordinal);



    public static string? CustomImagePath
    {
        get
        {
            var path = UiSettings.Current.BackgroundImagePath;
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
        }
    }

    public static LinearGradientBrush BuildBrush(BackgroundPreset preset)
    {
        return new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 1),
            GradientStops =
            {
                new GradientStop { Color = Parse(preset.C1), Offset = 0 },
                new GradientStop { Color = Parse(preset.C2), Offset = 0.5 },
                new GradientStop { Color = Parse(preset.C3), Offset = 1 },
            },
        };
    }

    public static void SetPreset(string id)
    {
        var settings = UiSettings.Current;
        settings.BackgroundMode = "preset";
        settings.BackgroundPreset = id;
        settings.Save();
    }

    /// <summary>Copies the picked image next to the config and switches to custom mode.</summary>
    public static string SetCustom(string sourcePath)
    {
        var dir = Path.Combine(UiSettings.ConfigDir, "backgrounds");
        Directory.CreateDirectory(dir);
        var ext = Path.GetExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
        var target = Path.Combine(dir, "custom" + ext.ToLowerInvariant());

        foreach (var stale in Directory.GetFiles(dir, "custom.*"))
        {
            if (!string.Equals(stale, target, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(stale); } catch { /* ignore */ }
            }
        }

        File.Copy(sourcePath, target, overwrite: true);

        var settings = UiSettings.Current;
        settings.BackgroundMode = "custom";
        settings.BackgroundImagePath = target;
        settings.Save();
        return target;
    }

    public static void ResetToDefault()
    {
        var settings = UiSettings.Current;
        settings.BackgroundMode = "preset";
        settings.BackgroundPreset = DefaultPresetId;
        settings.Save();
    }

    private static Color Parse(string hex)
    {
        var text = hex.TrimStart('#');
        if (text.Length == 6) text = "FF" + text;
        return Color.FromArgb(
            Convert.ToByte(text[..2], 16),
            Convert.ToByte(text.Substring(2, 2), 16),
            Convert.ToByte(text.Substring(4, 2), 16),
            Convert.ToByte(text.Substring(6, 2), 16));
    }
}
