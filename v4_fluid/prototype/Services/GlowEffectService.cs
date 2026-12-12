using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Card hover treatments. Modes:
/// off    - unchanged
/// glow   - accent rim + subtle accent tint
/// lens   - light-sweep rim + subtle white tint
/// chroma - two-tone rim + subtle coral tint
/// The comparison page renders the same four looks statically.
/// </summary>
public static class GlowEffectService
{
    private sealed class State
    {
        public Border Border = null!;
        public Brush? OriginalBrush;
        public Brush? OriginalBackground;
        public Thickness OriginalThickness;
    }

    private static readonly ConditionalWeakTable<Border, State> States = new();

    public static string Mode { get; set; } = "glow";

    public static void Attach(UIElement root)
    {
        Walk(root);
    }

    private static void Walk(DependencyObject node)
    {
        if (node is Border border && IsCard(border))
        {
            AttachCard(border);
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is not null)
            {
                Walk(child);
            }
        }
    }

    private static bool IsCard(Border border)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return false;
        }

        return ReferenceEquals(border.Style, resources["Card"]) ||
               ReferenceEquals(border.Style, resources["CardTight"]);
    }

    private static void AttachCard(Border border)
    {
        if (States.TryGetValue(border, out _))
        {
            return;
        }

        var state = new State
        {
            Border = border,
            OriginalBrush = border.BorderBrush,
            OriginalBackground = border.Background,
            OriginalThickness = border.BorderThickness,
        };
        States.Add(border, state);

        border.PointerEntered += (_, _) => Apply(state, true);
        border.PointerExited += (_, _) => Apply(state, false);
    }

    private static void Apply(State state, bool hovering)
    {
        var border = state.Border;

        if (!hovering || Mode == "off")
        {
            border.BorderBrush = state.OriginalBrush;
            border.Background = state.OriginalBackground;
            border.BorderThickness = state.OriginalThickness;
            return;
        }

        border.BorderThickness = new Thickness(2);

        switch (Mode)
        {
            case "lens":
                border.BorderBrush = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(1, 1),
                    GradientStops =
                    {
                        new GradientStop { Color = AccentColor(), Offset = 0 },
                        new GradientStop { Color = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), Offset = 0.55 },
                        new GradientStop { Color = AccentColor(), Offset = 1 },
                    },
                };
                border.Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
                break;

            case "chroma":
                border.BorderBrush = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(1, 0),
                    GradientStops =
                    {
                        new GradientStop { Color = SecondaryColor(), Offset = 0 },
                        new GradientStop { Color = AccentColor(), Offset = 0.5 },
                        new GradientStop { Color = Color.FromArgb(0xFF, 0x7F, 0x77, 0xDD), Offset = 1 },
                    },
                };
                border.Background = new SolidColorBrush(Color.FromArgb(0x0E, 0xD8, 0x5A, 0x30));
                break;

            default:
                border.BorderBrush = new SolidColorBrush(AccentColor()) { Opacity = 0.75 };
                border.Background = new SolidColorBrush(Color.FromArgb(0x10, 0x0F, 0x6C, 0xBD));
                break;
        }
    }

    public static Color AccentColor() =>
        Application.Current?.RequestedTheme == ApplicationTheme.Dark
            ? Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF)
            : Color.FromArgb(0xFF, 0x0F, 0x6C, 0xBD);

    public static Color SecondaryColor() =>
        Application.Current?.RequestedTheme == ApplicationTheme.Dark
            ? Color.FromArgb(0xFF, 0xF0, 0x99, 0x7B)
            : Color.FromArgb(0xFF, 0xD8, 0x5A, 0x30);

    public static Brush Tint(bool dark, byte alpha, Color color) =>
        new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
}
