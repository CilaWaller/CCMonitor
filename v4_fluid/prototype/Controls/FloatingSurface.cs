using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>Lightweight list rows use the compositor shadow, without a separate Win2D surface.</summary>
internal static class FloatingSurface
{
    internal static void Attach(Border card)
    {
        card.Shadow ??= new ThemeShadow();
        card.Translation = new Vector3(0, 0, 8);
    }
}

/// <summary>
/// A shared nine-slice shadow for fixed-size switches. The middle stretches, the corners
/// retain their original profile. It does not change the hit area or the panel's layout.
/// </summary>
public sealed partial class FloatingShadow : Panel
{
    private readonly Image _image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private static readonly Dictionary<string, WriteableBitmap> Cache = new();
    private int _bleed;
    public string Profile { get; set; } = "Track";

    public FloatingShadow()
    {
        IsHitTestVisible = false;
        Children.Add(_image);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_image.Source is null)
        {
            var (radius, pad, lift, spread, density) = Profile switch
            {
                "Knob" => (10, 5, 1.5, 1.6, .42),
                _ => (13, 6, 2.0, 2.0, .23),
            };
            _bleed = pad;
            int edge = pad + radius;
            if (!Cache.TryGetValue(Profile, out var bitmap))
            {
                bitmap = CreateShadow(radius, edge, lift, spread, density);
                Cache[Profile] = bitmap;
            }
            _image.NineGrid = new Thickness(edge);
            _image.Source = bitmap;
        }
        _image.Measure(availableSize);
        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var outer = new Size(finalSize.Width + 2 * _bleed, finalSize.Height + 2 * _bleed);
        _image.Arrange(new Rect(new Point(-_bleed, -_bleed), outer));
        return finalSize;
    }

    private static WriteableBitmap CreateShadow(int radius, int edge, double lift, double spread, double density)
    {
        int side = 2 * edge + 2;
        var pixels = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            double Shade(double offset, double sigma)
            {
                double dx = Math.Max(0, Math.Abs(x + .5 - side / 2d) - 1);
                double dy = Math.Max(0, Math.Abs(y + .5 - side / 2d - offset) - 1);
                double distance = Math.Sqrt(dx * dx + dy * dy) - radius;
                return 1 / (1 + Math.Exp(1.74 * distance / sigma));
            }
            // A soft, cool ambient shadow and a shorter contact shadow at the glass rim.
            double a = density * Shade(lift, spread) + .075 * Shade(.8, 1.25);
            // A glass surface must not show its own shadow through the middle.
            a *= 1 - Shade(0, .45);
            int index = 4 * (y * side + x);
            pixels[index] = (byte)Math.Round(103 * a);
            pixels[index + 1] = (byte)Math.Round(67 * a);
            pixels[index + 2] = (byte)Math.Round(31 * a);
            pixels[index + 3] = (byte)Math.Round(255 * a);
        }
        var source = new WriteableBitmap(side, side);
        using (var stream = source.PixelBuffer.AsStream()) stream.Write(pixels);
        source.Invalidate();
        return source;
    }
}
