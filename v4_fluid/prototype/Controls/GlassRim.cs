using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>
/// Polished perimeter of a 14 DIP rounded slab. The lower edge exposes more
/// glass than the top. Only the four curved corners and four short edge samples
/// are stored. The centre remains clear and is refracted by the existing canvas.
/// </summary>
internal static class GlassRim
{
    private const int Corner = 18, Strip = 2, Scale = 3;
    private const int Size = Corner * 2 + Strip;
    private static readonly ImageBrush?[] Brushes = new ImageBrush?[9];

    internal static void Populate(Grid rim)
    {
        if (rim.Children.Count > 0) return;
        rim.IsHitTestVisible = false;
        for (int i = 0; i < 3; i++)
        {
            var span = i == 1 ? new GridLength(1, GridUnitType.Star) : new GridLength(Corner);
            rim.ColumnDefinitions.Add(new ColumnDefinition { Width = span });
            rim.RowDefinitions.Add(new RowDefinition { Height = span });
        }
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 3; col++)
        {
            if (row == 1 && col == 1) continue;
            var brush = Brushes[3 * row + col] ??= CreateSlice(col, row);
            // Background brushes never contribute the bitmap's natural size to layout.
            var edge = new Border { Background = brush };
            Grid.SetColumn(edge, col);
            Grid.SetRow(edge, row);
            rim.Children.Add(edge);
        }
    }

    private static ImageBrush CreateSlice(int column, int row)
    {
        static int Origin(int index) => index switch { 0 => 0, 1 => Corner, _ => Corner + Strip };
        int w = (column == 1 ? Strip : Corner) * Scale;
        int h = (row == 1 ? Strip : Corner) * Scale;
        var bytes = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            Shade(Origin(column) + (x + .5) / Scale, Origin(row) + (y + .5) / Scale,
                bytes, (y * w + x) * 4);
        var bitmap = new WriteableBitmap(w, h);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(bytes);
        bitmap.Invalidate();
        return new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Fill };
    }

    private static void Shade(double x, double y, byte[] pixels, int index)
    {
        // Distance to the rounded outline and its local outward normal.
        const double r = 14;
        double dx = x - Math.Clamp(x, r, Size - r);
        double dy = y - Math.Clamp(y, r, Size - r);
        double length = Math.Sqrt(dx * dx + dy * dy);
        double d = r - length;
        if (d < 0 || d >= 13) return;
        double nx = dx / length, ny = dy / length;
        double top = Math.Max(0, -ny), foot = Math.Max(0, ny);
        double key = Math.Max(0, -.56 * nx - .83 * ny);
        double reflected = Math.Max(0, .74 * nx + .67 * ny);
        double depth = 3.8 - 1.8 * top + 2.6 * foot;
        double t = d / depth;

        static double Band(double v, double centre, double width)
        {
            double u = (v - centre) / width;
            return Math.Exp(-u * u);
        }

        double red = 0, green = 0, blue = 0, alpha = 0;
        void Over(double a, int rgb)
        {
            a = Math.Clamp(a, 0, 1);
            red = red * (1 - a) + a * ((rgb >> 16) & 255);
            green = green * (1 - a) + a * ((rgb >> 8) & 255);
            blue = blue * (1 - a) + a * (rgb & 255);
            alpha = alpha * (1 - a) + a;
        }

        // Two interfaces catch light in different directions. The blue-green
        // band darkens through the long lower wall and clears at the face.
        Over((.22 + .21 * foot) * Band(t, .47, .43), 0x9ABBDF);
        Over((.24 + .25 * reflected) * Band(d, .38, .56), 0x4E73A1);
        Over((.62 + .35 * key) * Band(d, 1.22, .85), 0xFFFFFF);
        Over((.38 + .30 * reflected) * Band(t, .40, .19), 0xF0F9FF);
        Over((.08 + .16 * foot + .09 * reflected) * Band(t, .70, .20), 0x7193B9);
        Over((.44 + .45 * key + .25 * foot) * Band(d, depth, 1.06), 0xFFFFFF);
        Over((.10 + .22 * top) * Band(d, depth + .9, 2.25), 0xFFFFFF);
        // The two diagonally opposed glints follow the arc, not the card dimensions.
        double glint = Math.Pow(key, 18) + .9 * Math.Pow(reflected, 24);
        Over(.83 * glint * Band(t, .66, .52), 0xFFFFFF);

        pixels[index] = (byte)Math.Round(blue);
        pixels[index + 1] = (byte)Math.Round(green);
        pixels[index + 2] = (byte)Math.Round(red);
        pixels[index + 3] = (byte)Math.Round(255 * alpha);
    }
}
