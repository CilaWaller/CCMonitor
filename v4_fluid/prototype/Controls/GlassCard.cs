using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;


using CCMonitor.V4.Prototype.Services;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>
/// Official card visual: liquid-glass refraction of a shared page backdrop (Win2D,
/// no WebView / no IAT hook). Replaces the flat translucent Border cards.
/// </summary>
public sealed class GlassCard : ContentControl
{
    private FrameworkElement? _sheen;
    private FrameworkElement? _gloss;
    private FrameworkElement? _shadow;
    private Grid? _lens;
    private double _sheenStrength = 1;

    public GlassCard()
    {
        DefaultStyleKey = typeof(GlassCard);
        IsTabStop = false;
        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        // Cached pages keep their template across navigation; re-apply on every load
        // so a level changed elsewhere is honoured when the page comes back.
        Loaded += (_, _) =>
        {
            ApplyLevel(GlassEffectSettings.Current);
        };
        Unloaded += (_, _) =>
        {
            if (_sheen is not null) _sheen.Opacity = 0;
            if (_shadow is not null) _shadow.Opacity = .87;
        };
    }

    /// <summary>Element rendered behind the card and distorted by the glass edge.</summary>
    public UIElement? Backdrop
    {
        get => (UIElement?)GetValue(BackdropProperty);
        set => SetValue(BackdropProperty, value);
    }

    public static readonly DependencyProperty BackdropProperty = DependencyProperty.Register(
        nameof(Backdrop), typeof(UIElement), typeof(GlassCard),
        new PropertyMetadata(null));

    /// <summary>Lens edge thickness in DIPs.</summary>
    public double GlassThickness
    {
        get => (double)GetValue(GlassThicknessProperty);
        set => SetValue(GlassThicknessProperty, value);
    }

    public static readonly DependencyProperty GlassThicknessProperty = DependencyProperty.Register(
        nameof(GlassThickness), typeof(double), typeof(GlassCard), new PropertyMetadata(14d));

    /// <summary>Rounded corner radius used by both the glass and the tint layer (inherited Control.CornerRadius).</summary>
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _sheen = GetTemplateChild("PART_Sheen") as FrameworkElement;
        _shadow = GetTemplateChild("PART_Shadow") as FrameworkElement;
        _gloss = GetTemplateChild("PART_Gloss") as FrameworkElement;
        _lens = GetTemplateChild("PART_Lens") as Grid;
        if (_lens is not null) GlassRim.Populate(_lens);
        ApplyLevel(GlassEffectSettings.Current);
    }

    /// <summary>Applies the selected clear or frosted material to this card.</summary>
    public void ApplyLevel(GlassEffectLevel level)
    {
        GlassThickness = GlassEffectSettings.ThicknessFor(level);
        Background = new AcrylicBrush
        {
            TintColor = Microsoft.UI.Colors.White,
            TintOpacity = level switch { GlassEffectLevel.Low => .38, GlassEffectLevel.Medium => .58, _ => .76 },
            FallbackColor = Windows.UI.Color.FromArgb(250, 249, 251, 254)
        };
        _sheenStrength = .48;
        if (_lens is not null) _lens.Opacity = level switch
        {
            GlassEffectLevel.Low => .14,
            GlassEffectLevel.High => .24,
            _ => .19
        };
        if (_gloss is not null)
        {
            _gloss.Opacity = GlassEffectSettings.GlossOpacityFor(level);
        }
    }

    private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_sheen is not null)
        {
            _sheen.Opacity = _sheenStrength;
            if (_shadow is not null) _shadow.Opacity = 1;
        }
    }

    private void OnPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_sheen is not null)
        {
            _sheen.Opacity = 0;
            if (_shadow is not null) _shadow.Opacity = .87;
        }
    }
}

