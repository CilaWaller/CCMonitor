using System;
using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using CCMonitor.V4.Prototype.Controls;
using CCMonitor.V4.Prototype.Services.Config;

namespace CCMonitor.V4.Prototype.Services;

public enum GlassEffectLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
    Frosted = 3,
}

/// <summary>
/// Global liquid-glass intensity (低 / 中 / 高). Drives GlassCard thickness, tint and gloss.
/// Persisted to %LOCALAPPDATA%\CCMonitor\glass.json so the choice survives a restart.
/// </summary>
public static class GlassEffectSettings
{
    private static readonly string SettingsPath = Path.Combine(Core.UiSettings.LocalConfigDir, "glass.json");

    public static GlassEffectLevel Current { get; private set; } = GlassEffectLevel.High;

    public static event EventHandler? Changed;

    public static string DisplayName(GlassEffectLevel level) => level switch
    {
        GlassEffectLevel.Low => "低",
        GlassEffectLevel.High => "高",
        GlassEffectLevel.Frosted => "高",
        _ => "中",
    };

    public static void Initialize()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return;
            }

            var json = File.ReadAllText(SettingsPath);
            var model = JsonSerializer.Deserialize<GlassSettingsFile>(json);
            if (model is not null && Enum.IsDefined(typeof(GlassEffectLevel), model.Level))
            {
                Current = Normalize((GlassEffectLevel)model.Level);
            }
        }
        catch (Exception ex)
        {
            Program.Log("GlassEffectSettings.Initialize", ex);
        }
    }

    public static void Set(GlassEffectLevel level) => _ = TrySet(level);

    private static GlassEffectLevel Normalize(GlassEffectLevel value) => value == GlassEffectLevel.Frosted ? GlassEffectLevel.High : value;

    public static bool TrySet(GlassEffectLevel level)
    {
        level = Normalize(level);
        if (level == Current) return true;

        try
        {
            AtomicConfigFile.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(new GlassSettingsFile { Level = (int)level }));
        }
        catch (Exception ex)
        {
            Program.Log("GlassEffectSettings.Save", ex);
            return false;
        }

        Current = level;
        try
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Program.Log("GlassEffectSettings.Changed", ex);
        }
        return true;
    }

    /// <summary>Re-applies the current level to every GlassCard under <paramref name="root"/>.</summary>
    public static void ApplyTo(UIElement? root)
    {
        if (root is null)
        {
            return;
        }

        Walk(root);
    }

    private static void Walk(DependencyObject node)
    {
        if (node is GlassCard card)
        {
            card.ApplyLevel(Current);
        }

        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            Walk(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i));
        }
    }

    private sealed class GlassSettingsFile
    {
        public int Level { get; set; } = (int)GlassEffectLevel.Medium;
    }

    // Visual helpers kept local so GlassCard stays independent of the enum's numeric order.
    internal static double ThicknessFor(GlassEffectLevel level) => level switch
    {
        GlassEffectLevel.Low => 14d,
        GlassEffectLevel.High => 28d,
        GlassEffectLevel.Frosted => 28d,
        _ => 21d,
    };

    internal static double BlurFor(GlassEffectLevel level) => level switch
    {
        GlassEffectLevel.Low => 10d,
        GlassEffectLevel.High => 21d,
        GlassEffectLevel.Frosted => 21d,
        _ => 16d,
    };

    internal static byte TintAlphaFor(GlassEffectLevel level) => level switch
    {
        GlassEffectLevel.Low => 0x94,
        GlassEffectLevel.High => 0xAA,
        GlassEffectLevel.Frosted => 0xAA,
        _ => 0xA0,
    };

    internal static double GlossOpacityFor(GlassEffectLevel level) => level switch
    {
        GlassEffectLevel.Low => 0.22,
        GlassEffectLevel.High => 0.27,
        GlassEffectLevel.Frosted => 0.27,
        _ => 0.24,
    };

    internal static Brush TintBrushFor(GlassEffectLevel level) =>
        new SolidColorBrush(Color.FromArgb(TintAlphaFor(level), 0xFF, 0xFF, 0xFF));
}
