using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CCMonitor.V4.Prototype.Services.Net;

/// <summary>国旗图元的种类。全部用归一化坐标（0..1，y 向下）描述。</summary>
internal enum FlagShapeKind
{
    Rect,
    Circle,
    Polygon,
}

/// <summary>
/// 一面旗的一个图元。用「形状清单」而不是位图，是为了让任务栏 GDI 绘制
/// 和 WinUI 预览/屏保用同一份定义：位图要么糊、要么各端各画一套走形。
/// </summary>
internal readonly struct FlagShape
{
    public FlagShape(FlagShapeKind kind, double x, double y, double w, double h,
        double r, uint rgb, double[]? points = null)
    {
        Kind = kind;
        X = x;
        Y = y;
        W = w;
        H = h;
        R = r;
        Rgb = rgb;
        Points = points ?? Array.Empty<double>();
    }

    public FlagShapeKind Kind { get; }
    public double X { get; }
    public double Y { get; }
    public double W { get; }
    public double H { get; }
    public double R { get; }
    public uint Rgb { get; }
    public double[] Points { get; }
}

/// <summary>
/// 常用国家/地区国旗库 + 光栅化。内置的都是「一眼能认出来」的简化画法：
/// 细节按 20~40 px 的实际显示尺寸取舍，不追求官方制式比例。
/// 未收录的国家回退成灰色地球，绝不显示成别国旗帜。
/// </summary>
public static class FlagKit
{
    /// <summary>宽高比（3:2 惯例）。任务栏和屏保都按这个比例排布。</summary>
    public const double Aspect = 1.45;

    private static readonly Dictionary<string, FlagShape[]> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已收录的国家/地区代码（两位 ISO-3166-1 alpha-2，另有 EU）。</summary>
    public static IReadOnlyCollection<string> SupportedCodes => Specs.Keys;

    public static bool IsKnown(string? code) =>
        !string.IsNullOrWhiteSpace(code) && Specs.ContainsKey(code.Trim().ToUpperInvariant());

    public static string Normalize(string? code)
    {
        var value = (code ?? string.Empty).Trim().ToUpperInvariant();
        // 只认两个 ASCII 字母：两字中文（"中国"）的 Length 也是 2，不能混过去。
        if (value.Length == 2 && char.IsAsciiLetter(value[0]) && char.IsAsciiLetter(value[1]))
            return value;
        return string.Empty;
    }

    /// <summary>取一面的图元清单；未知代码返回地球。仅供本程序集内部绘制使用。</summary>
    internal static IReadOnlyList<FlagShape> Get(string? code)
    {
        var key = Normalize(code);
        if (key.Length > 0 && Specs.TryGetValue(key, out var factory))
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(key, out var cached)) return cached;
                var built = factory();
                Cache[key] = built;
                return built;
            }
        }
        lock (Cache)
        {
            if (Cache.TryGetValue("__GLOBE__", out var globe)) return globe;
            var spec = Globe();
            Cache["__GLOBE__"] = spec;
            return spec;
        }
    }

    // ----------------------------- 光栅化 -----------------------------

    /// <summary>
    /// 把一面旗画进 ARGB 缓冲（任务栏 DIB 用）。带 4×4 超采样和圆角裁切，
    /// 小尺寸下边缘也不糊。alpha 逐像素混合，不覆盖任务栏底色。
    /// </summary>
    public static void Draw(int[] dst, int dw, int dh, int x, int y, int w, int h, string? code)
    {
        if (w <= 0 || h <= 0 || dst.Length < dw * dh) return;
        var shapes = Get(code);
        double radius = Math.Min(h * 0.18, w * 0.14);
        const int ss = 4;
        double inv = 1.0 / (ss * ss);

        for (int py = 0; py < h; py++)
        {
            int dy = y + py;
            if (dy < 0 || dy >= dh) continue;
            for (int px = 0; px < w; px++)
            {
                int dx = x + px;
                if (dx < 0 || dx >= dw) continue;

                double r = 0, g = 0, b = 0;
                int hits = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    double ny = (py + (sy + 0.5) / ss) / h;
                    for (int sx = 0; sx < ss; sx++)
                    {
                        double nx = (px + (sx + 0.5) / ss) / w;
                        if (!InsideRound(nx, ny, radius / Math.Max(1, w), radius / Math.Max(1, h))) continue;
                        if (!Sample(shapes, nx, ny, out var sr, out var sg, out var sb)) continue;
                        r += sr; g += sg; b += sb; hits++;
                    }
                }

                if (hits == 0) continue;
                double cov = hits * inv;
                int alpha = (int)Math.Round(255 * cov);
                int cr = (int)Math.Round(r / hits);
                int cg = (int)Math.Round(g / hits);
                int cb = (int)Math.Round(b / hits);
                BlendPixel(dst, dw, dh, dx, dy, cr, cg, cb, alpha);
            }
        }

        // 浅色任务栏上白旗会「消失」，描一圈极淡的边把轮廓留住。
        StrokeRounded(dst, dw, dh, x, y, w, h, radius, 0xFFFFFF, 46);
    }

    private static bool Sample(IReadOnlyList<FlagShape> shapes, double nx, double ny,
        out int r, out int g, out int b)
    {
        r = g = b = 0;
        bool any = false;
        for (int i = 0; i < shapes.Count; i++)
        {
            var s = shapes[i];
            bool hit = s.Kind switch
            {
                FlagShapeKind.Rect => nx >= s.X && nx <= s.X + s.W && ny >= s.Y && ny <= s.Y + s.H,
                // 归一化坐标里 x 被压扁了 Aspect 倍：不修正的话「圆形」会画成横椭圆
                // （地球图标曾经就是这样变成一只眼睛的）。
                FlagShapeKind.Circle => ((nx - s.X) * Aspect) * ((nx - s.X) * Aspect)
                                        + (ny - s.Y) * (ny - s.Y) <= s.R * s.R,
                _ => InsidePolygon(s.Points, nx, ny),
            };
            if (!hit) continue;
            // 黑色（德国、比利时）也是有效颜色，不能靠 r+g+b 判断是否命中。
            any = true;
            r = (int)((s.Rgb >> 16) & 0xFF);
            g = (int)((s.Rgb >> 8) & 0xFF);
            b = (int)(s.Rgb & 0xFF);
        }
        return any;
    }

    private static bool InsidePolygon(double[] pts, double x, double y)
    {
        bool inside = false;
        int count = pts.Length / 2;
        for (int i = 0, j = count - 1; i < count; j = i++)
        {
            double xi = pts[i * 2], yi = pts[i * 2 + 1];
            double xj = pts[j * 2], yj = pts[j * 2 + 1];
            if ((yi > y) != (yj > y) &&
                x < (xj - xi) * (y - yi) / (yj - yi + double.Epsilon) + xi)
                inside = !inside;
        }
        return inside;
    }

    private static bool InsideRound(double nx, double ny, double rx, double ry)
    {
        double cx = Math.Clamp(nx, rx, 1 - rx);
        double cy = Math.Clamp(ny, ry, 1 - ry);
        double dx = (nx - cx) / Math.Max(1e-6, rx);
        double dy = (ny - cy) / Math.Max(1e-6, ry);
        return dx * dx + dy * dy <= 1.0001;
    }

    private static void BlendPixel(int[] dst, int w, int h, int x, int y, int r, int g, int b, int alpha)
    {
        if (alpha <= 0 || x < 0 || y < 0 || x >= w || y >= h) return;
        if (alpha >= 255)
        {
            dst[y * w + x] = unchecked((int)(0xFF000000 | (uint)(r << 16) | (uint)(g << 8) | (uint)b));
            return;
        }
        int index = y * w + x;
        int old = dst[index];
        int oa = (old >> 24) & 0xFF;
        int or = (old >> 16) & 0xFF, og = (old >> 8) & 0xFF, ob = old & 0xFF;
        double sa = alpha / 255.0;
        double da = oa / 255.0;
        double outA = sa + da * (1 - sa);
        if (outA <= 0.0001) { dst[index] = 0; return; }
        int nr = (int)Math.Round((r * sa + or * da * (1 - sa)) / outA);
        int ng = (int)Math.Round((g * sa + og * da * (1 - sa)) / outA);
        int nb = (int)Math.Round((b * sa + ob * da * (1 - sa)) / outA);
        dst[index] = unchecked((int)(((uint)Math.Round(outA * 255) << 24) | ((uint)nr << 16) | ((uint)ng << 8) | (uint)nb));
    }

    private static void StrokeRounded(int[] dst, int dw, int dh, int x, int y, int w, int h,
        double radius, uint rgb, int alpha)
    {
        int r = (int)((rgb >> 16) & 0xFF), g = (int)((rgb >> 8) & 0xFF), b = (int)(rgb & 0xFF);
        for (int py = 0; py < h; py++)
        {
            for (int px = 0; px < w; px++)
            {
                bool edge = px == 0 || py == 0 || px == w - 1 || py == h - 1;
                if (!edge) continue;
                if (!InsideRound((px + 0.5) / w, (py + 0.5) / h,
                        radius / Math.Max(1, w), radius / Math.Max(1, h))) continue;
                BlendPixel(dst, dw, dh, x + px, y + py, r, g, b, alpha);
            }
        }
    }

    // ----------------------------- WinUI 版本 -----------------------------

    /// <summary>
    /// 生成一个可直接塞进 XAML 的国旗元素（设置页预览、屏保用）。
    /// 与任务栏共用同一份图元清单，不会出现「预览一套、实际另一套」。
    /// </summary>
    public static FrameworkElement Build(string? code, double width, double height)
    {
        var canvas = new Canvas { Width = width, Height = height };
        foreach (var shape in Get(code))
        {
            var brush = new SolidColorBrush(FromRgb(shape.Rgb));
            switch (shape.Kind)
            {
                case FlagShapeKind.Rect:
                    {
                        var rect = new Rectangle
                        {
                            Width = Math.Max(1, shape.W * width),
                            Height = Math.Max(1, shape.H * height),
                            Fill = brush,
                        };
                        Canvas.SetLeft(rect, shape.X * width);
                        Canvas.SetTop(rect, shape.Y * height);
                        canvas.Children.Add(rect);
                        break;
                    }
                case FlagShapeKind.Circle:
                    {
                        // R 以「高度」为单位；像素半径 = R * 渲染高度，
                        // 这样圆形在任何宽高比下都是圆的。
                        double radius = shape.R * height;
                        var ellipse = new Ellipse
                        {
                            Width = Math.Max(1, radius * 2),
                            Height = Math.Max(1, radius * 2),
                            Fill = brush,
                        };
                        Canvas.SetLeft(ellipse, shape.X * width - radius);
                        Canvas.SetTop(ellipse, shape.Y * height - radius);
                        canvas.Children.Add(ellipse);
                        break;
                    }
                default:
                    {
                        var polygon = new Polygon
                        {
                            Fill = brush,
                            Points = new PointCollection(),
                        };
                        for (int i = 0; i + 1 < shape.Points.Length; i += 2)
                            polygon.Points.Add(new Point(shape.Points[i] * width, shape.Points[i + 1] * height));
                        canvas.Children.Add(polygon);
                        break;
                    }
            }
        }

        return new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(Math.Min(3, height * 0.18)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)),
            Child = canvas,
        };
    }

    private static Color FromRgb(uint rgb) =>
        Color.FromArgb(0xFF, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    // ----------------------------- 图元helper -----------------------------

    private static FlagShape R(double x, double y, double w, double h, uint rgb) =>
        new(FlagShapeKind.Rect, x, y, w, h, 0, rgb);

    private static FlagShape C(double cx, double cy, double r, uint rgb) =>
        new(FlagShapeKind.Circle, cx, cy, r * 2, r * 2, r, rgb);

    private static FlagShape P(uint rgb, params double[] pts) =>
        new(FlagShapeKind.Polygon, 0, 0, 0, 0, 0, rgb, pts);

    private static FlagShape Star(double cx, double cy, double outer, uint rgb, double rotation = -Math.PI / 2)
    {
        var pts = new double[20];
        double inner = outer * 0.42;
        for (int i = 0; i < 10; i++)
        {
            double angle = rotation + i * Math.PI / 5;
            double radius = i % 2 == 0 ? outer : inner;
            // x 方向按宽高比回缩，五角星在 3:2 的旗面上才是正五角星。
            pts[i * 2] = cx + Math.Cos(angle) * radius / Aspect;
            pts[i * 2 + 1] = cy + Math.Sin(angle) * radius;
        }
        return new FlagShape(FlagShapeKind.Polygon, 0, 0, 0, 0, 0, rgb, pts);
    }

    private static FlagShape Pie(double cx, double cy, double r, double a0, double a1, uint rgb, int steps = 20)
    {
        var pts = new List<double> { cx, cy };
        for (int i = 0; i <= steps; i++)
        {
            double a = (a0 + (a1 - a0) * i / steps) * Math.PI / 180.0;
            pts.Add(cx + Math.Cos(a) * r / Aspect);
            pts.Add(cy + Math.Sin(a) * r);
        }
        return new FlagShape(FlagShapeKind.Polygon, 0, 0, 0, 0, 0, rgb, pts.ToArray());
    }

    private static void Bands(List<FlagShape> list, bool horizontal, params uint[] colors)
    {
        double step = 1.0 / colors.Length;
        for (int i = 0; i < colors.Length; i++)
            list.Add(horizontal ? R(0, i * step, 1, step + 0.002, colors[i])
                                : R(i * step, 0, step + 0.002, 1, colors[i]));
    }

    private static void Cross(List<FlagShape> list, uint rgb, double half)
    {
        list.Add(R(0.5 - half, 0, half * 2, 1, rgb));
        list.Add(R(0, 0.5 - half, 1, half * 2, rgb));
    }

    private static void Nordic(List<FlagShape> list, uint rgb, double half, double offset)
    {
        list.Add(R(offset - half, 0, half * 2, 1, rgb));
        list.Add(R(0, 0.5 - half, 1, half * 2, rgb));
    }

    private static void Rays(List<FlagShape> list, double cx, double cy, double r0, double r1, int count, uint rgb)
    {
        double half = Math.PI / count * 0.55;
        for (int i = 0; i < count; i++)
        {
            double a = i * 2 * Math.PI / count;
            list.Add(P(rgb,
                cx + Math.Cos(a - half) * r0 / Aspect, cy + Math.Sin(a - half) * r0,
                cx + Math.Cos(a) * r1 / Aspect, cy + Math.Sin(a) * r1,
                cx + Math.Cos(a + half) * r0 / Aspect, cy + Math.Sin(a + half) * r0));
        }
    }

    /// <summary>斜向色带（米字旗用）。aspect 修正避免小尺寸下斜带被拉扁。</summary>
    private static void Diag(List<FlagShape> list, bool down, double thickness, uint rgb)
    {
        const double aspect = Aspect;
        double x0 = 0, y0 = down ? 0 : 1, x1 = 1, y1 = down ? 1 : 0;
        double dx = (x1 - x0) * aspect, dy = y1 - y0;
        double len = Math.Sqrt(dx * dx + dy * dy);
        double nx = -dy / len, ny = dx / len;
        double ox = nx * thickness / 2 / aspect, oy = ny * thickness / 2;
        list.Add(P(rgb,
            x0 + ox, y0 + oy, x1 + ox, y1 + oy, x1 - ox, y1 - oy, x0 - ox, y0 - oy));
    }

    private static void UnionJack(List<FlagShape> list)
    {
        list.Add(R(0, 0, 1, 1, 0x012169));
        Diag(list, true, 0.26, 0xFFFFFF);
        Diag(list, false, 0.26, 0xFFFFFF);
        Diag(list, true, 0.13, 0xC8102E);
        Diag(list, false, 0.13, 0xC8102E);
        list.Add(R(0.42, 0, 0.16, 1, 0xFFFFFF));
        list.Add(R(0, 0.38, 1, 0.24, 0xFFFFFF));
        list.Add(R(0.465, 0, 0.07, 1, 0xC8102E));
        list.Add(R(0, 0.44, 1, 0.12, 0xC8102E));
    }

    private static FlagShape[] Globe()
    {
        // 一条赤道 + 一条经线，配合圆形轮廓就是最小可读的「地球」。
        // 线的长度按高度单位算（Aspect 回缩），否则会伸出圆外变成眼睛。
        // 底色不铺满整格：卡片本身有浅/深两套底色，铺满会在浅色任务栏上
        // 变成一块突兀的黑方块。灰色圆盘 + 白线在两种底色上都读得出来。
        double half = 0.30 / Aspect;
        var l = new List<FlagShape>
        {
            C(0.5, 0.5, 0.30, 0x8A94A6),
            R(0.5 - half, 0.485, half * 2, 0.035, 0xFFFFFF),
            R(0.4825, 0.20, 0.035, 0.60, 0xFFFFFF),
        };
        return l.ToArray();
    }

    private static readonly Dictionary<string, Func<FlagShape[]>> Specs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["CN"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xDE2910), Star(0.17, 0.19, 0.095, 0xFFDE00) };
                l.Add(Star(0.35, 0.07, 0.032, 0xFFDE00));
                l.Add(Star(0.43, 0.16, 0.032, 0xFFDE00));
                l.Add(Star(0.43, 0.28, 0.032, 0xFFDE00));
                l.Add(Star(0.36, 0.37, 0.032, 0xFFDE00));
                return l.ToArray();
            },
            ["HK"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xDE2910) };
                for (int i = 0; i < 5; i++)
                {
                    double a = -Math.PI / 2 + i * 2 * Math.PI / 5;
                    l.Add(C(0.5 + Math.Cos(a) * 0.145, 0.5 + Math.Sin(a) * 0.145, 0.11, 0xFFFFFF));
                }
                l.Add(C(0.5, 0.5, 0.045, 0xDE2910));
                return l.ToArray();
            },
            ["MO"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0x00785E) };
                l.Add(C(0.5, 0.46, 0.10, 0xFFFFFF));
                l.Add(C(0.5, 0.44, 0.10, 0x00785E));
                l.Add(C(0.5, 0.36, 0.05, 0xFFFFFF));
                l.Add(Star(0.5, 0.60, 0.075, 0xFFDE00));
                return l.ToArray();
            },
            // TW 不收录单独旗帜：没有合适的官方区域旗可用，交由灰色地球回退，
            // 避免在任务栏上出现有政治歧义的图案。
            ["JP"] = () =>
                new[] { R(0, 0, 1, 1, 0xFFFFFF), C(0.5, 0.5, 0.30, 0xBC002D) },
            ["KR"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xFFFFFF) };
                l.Add(Pie(0.5, 0.5, 0.245, 180, 360, 0xCD2E3A));
                l.Add(Pie(0.5, 0.5, 0.245, 0, 180, 0x0047A0));
                l.Add(C(0.3775, 0.5, 0.1225, 0xCD2E3A));
                l.Add(C(0.6225, 0.5, 0.1225, 0x0047A0));
                double[] corners = { 0.10, 0.14, 0.10, 0.72, 0.74, 0.14, 0.74, 0.72 };
                for (int i = 0; i < corners.Length; i += 2)
                {
                    for (int bar = 0; bar < 3; bar++)
                    {
                        double bx = corners[i], by = corners[i + 1] + bar * 0.045;
                        l.Add(R(bx, by, 0.16, 0.028, 0x111111));
                    }
                }
                return l.ToArray();
            },
            ["SG"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 0.5, 0xED2939),
                    R(0, 0.5, 1, 0.5, 0xFFFFFF),
                    C(0.22, 0.25, 0.17, 0xFFFFFF),
                    C(0.30, 0.25, 0.145, 0xED2939),
                };
                for (int i = 0; i < 5; i++)
                {
                    double a = -Math.PI / 2 + i * 2 * Math.PI / 5;
                    l.Add(Star(0.40 + Math.Cos(a) * 0.075, 0.24 + Math.Sin(a) * 0.075, 0.030, 0xFFFFFF));
                }
                return l.ToArray();
            },
            ["MY"] = () =>
            {
                var l = new List<FlagShape>();
                for (int i = 0; i < 14; i++)
                    l.Add(R(0, i / 14.0, 1, 1 / 14.0 + 0.002, i % 2 == 0 ? 0xCC0001U : 0xFFFFFFU));
                l.Add(R(0, 0, 0.52, 0.5, 0x010066));
                l.Add(C(0.24, 0.25, 0.145, 0xFFCC00));
                l.Add(C(0.30, 0.25, 0.12, 0x010066));
                l.Add(Star(0.42, 0.25, 0.115, 0xFFCC00));
                return l.ToArray();
            },
            ["TH"] = () =>
            {
                var l = new List<FlagShape>();
                Bands(l, true, 0xA51931, 0xFFFFFF, 0x2D2A4A, 0x2D2A4A, 0xFFFFFF, 0xA51931);
                return l.ToArray();
            },
            ["VN"] = () =>
                new[] { R(0, 0, 1, 1, 0xDA251D), Star(0.5, 0.5, 0.22, 0xFFFF00) },
            ["PH"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 0.5, 0x0038A8),
                    R(0, 0.5, 1, 0.5, 0xCE1126),
                    P(0xFFFFFF, 0, 0, 0.44, 0.5, 0, 1),
                    C(0.14, 0.5, 0.075, 0xFCD116),
                };
                Rays(l, 0.14, 0.5, 0.085, 0.13, 8, 0xFCD116);
                return l.ToArray();
            },
            ["ID"] = () => new[] { R(0, 0, 1, 0.5, 0xCE1126), R(0, 0.5, 1, 0.5, 0xFFFFFF) },
            ["IN"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 0.334, 0xFF9933),
                    R(0, 0.334, 1, 0.333, 0xFFFFFF),
                    R(0, 0.667, 1, 0.334, 0x138808),
                    C(0.5, 0.5, 0.105, 0x000080),
                    C(0.5, 0.5, 0.082, 0xFFFFFF),
                    C(0.5, 0.5, 0.028, 0x000080),
                };
                Rays(l, 0.5, 0.5, 0.03, 0.08, 12, 0x000080);
                return l.ToArray();
            },
            ["US"] = () =>
            {
                var l = new List<FlagShape>();
                for (int i = 0; i < 13; i++)
                    l.Add(R(0, i / 13.0, 1, 1 / 13.0 + 0.002, i % 2 == 0 ? 0xB22234U : 0xFFFFFFU));
                l.Add(R(0, 0, 0.42, 7 / 13.0, 0x3C3B6E));
                for (int row = 0; row < 5; row++)
                    for (int col = 0; col < 5; col++)
                        l.Add(C(0.045 + col * 0.082 + (row % 2) * 0.041, 0.045 + row * 0.098, 0.017, 0xFFFFFF));
                return l.ToArray();
            },
            ["CA"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 0.25, 1, 0xD52B1E),
                    R(0.25, 0, 0.5, 1, 0xFFFFFF),
                    R(0.75, 0, 0.25, 1, 0xD52B1E),
                    P(0xD52B1E,
                        0.50, 0.24, 0.55, 0.34, 0.62, 0.30, 0.60, 0.40, 0.70, 0.38,
                        0.64, 0.47, 0.72, 0.50, 0.60, 0.55, 0.62, 0.62, 0.54, 0.60,
                        0.55, 0.73, 0.50, 0.66, 0.45, 0.73, 0.46, 0.60, 0.38, 0.62,
                        0.40, 0.55, 0.28, 0.50, 0.36, 0.47, 0.30, 0.38, 0.40, 0.40,
                        0.38, 0.30, 0.45, 0.34),
                };
                return l.ToArray();
            },
            ["GB"] = () =>
            {
                var l = new List<FlagShape>();
                UnionJack(l);
                return l.ToArray();
            },
            ["DE"] = () => { var l = new List<FlagShape>(); Bands(l, true, 0x000000, 0xDD0000, 0xFFCE00); return l.ToArray(); },
            ["FR"] = () => { var l = new List<FlagShape>(); Bands(l, false, 0x0055A4, 0xFFFFFF, 0xEF4135); return l.ToArray(); },
            ["NL"] = () => { var l = new List<FlagShape>(); Bands(l, true, 0xAE1C28, 0xFFFFFF, 0x21468B); return l.ToArray(); },
            ["IT"] = () => { var l = new List<FlagShape>(); Bands(l, false, 0x009246, 0xFFFFFF, 0xCE2B37); return l.ToArray(); },
            ["BE"] = () => { var l = new List<FlagShape>(); Bands(l, false, 0x000000, 0xFAE042, 0xED2939); return l.ToArray(); },
            ["ES"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 1, 0xAA151B),
                    R(0, 0.25, 1, 0.5, 0xF1BF00),
                    C(0.28, 0.5, 0.065, 0xAA151B),
                    C(0.28, 0.5, 0.042, 0xF1BF00),
                };
                return l.ToArray();
            },
            ["CH"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xD52B1E) };
                l.Add(R(0.42, 0.20, 0.16, 0.60, 0xFFFFFF));
                l.Add(R(0.20, 0.42, 0.60, 0.16, 0xFFFFFF));
                return l.ToArray();
            },
            ["AT"] = () => { var l = new List<FlagShape>(); Bands(l, true, 0xED2939, 0xFFFFFF, 0xED2939); return l.ToArray(); },
            ["PL"] = () => { var l = new List<FlagShape>(); Bands(l, true, 0xFFFFFF, 0xDC143C); return l.ToArray(); },
            ["SE"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0x006AA7) };
                Nordic(l, 0xFECC02, 0.08, 0.36);
                return l.ToArray();
            },
            ["NO"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xBA0C2F) };
                Nordic(l, 0xFFFFFF, 0.13, 0.36);
                Nordic(l, 0x00205B, 0.07, 0.36);
                return l.ToArray();
            },
            ["DK"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xC60C30) };
                Nordic(l, 0xFFFFFF, 0.075, 0.36);
                return l.ToArray();
            },
            ["FI"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0xFFFFFF) };
                Nordic(l, 0x002F6C, 0.09, 0.36);
                return l.ToArray();
            },
            ["RU"] = () => { var l = new List<FlagShape>(); Bands(l, true, 0xFFFFFF, 0x0039A6, 0xD52B1E); return l.ToArray(); },
            ["UA"] = () => { var l = new List<FlagShape>(); Bands(l, true, 0x0057B7, 0xFFD700); return l.ToArray(); },
            ["TR"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 1, 0xE30A17),
                    C(0.38, 0.5, 0.29, 0xFFFFFF),
                    C(0.44, 0.5, 0.235, 0xE30A17),
                    Star(0.62, 0.5, 0.105, 0xFFFFFF),
                };
                return l.ToArray();
            },
            ["AE"] = () =>
            {
                var l = new List<FlagShape>();
                Bands(l, true, 0x00732F, 0xFFFFFF, 0x000000);
                l.Add(R(0, 0, 0.25, 1, 0xFF0000));
                return l.ToArray();
            },
            ["SA"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 1, 0x006C35),
                    R(0.14, 0.40, 0.72, 0.045, 0xFFFFFF),
                    R(0.14, 0.52, 0.66, 0.035, 0xFFFFFF),
                    R(0.20, 0.62, 0.55, 0.03, 0xFFFFFF),
                };
                return l.ToArray();
            },
            ["AU"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0x012169) };
                var jack = new List<FlagShape>();
                UnionJack(jack);
                foreach (var s in jack)
                    l.Add(Scale(s, 0, 0, 0.5, 0.5));
                l.Add(Star(0.24, 0.72, 0.075, 0xFFFFFF));
                l.Add(Star(0.70, 0.26, 0.055, 0xFFFFFF));
                l.Add(Star(0.80, 0.44, 0.055, 0xFFFFFF));
                l.Add(Star(0.66, 0.62, 0.055, 0xFFFFFF));
                l.Add(Star(0.86, 0.68, 0.050, 0xFFFFFF));
                return l.ToArray();
            },
            ["NZ"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0x012169) };
                var jack = new List<FlagShape>();
                UnionJack(jack);
                foreach (var s in jack)
                    l.Add(Scale(s, 0, 0, 0.5, 0.5));
                l.Add(Star(0.68, 0.30, 0.055, 0xCC142B));
                l.Add(Star(0.80, 0.44, 0.055, 0xCC142B));
                l.Add(Star(0.66, 0.58, 0.055, 0xCC142B));
                l.Add(Star(0.78, 0.72, 0.055, 0xCC142B));
                return l.ToArray();
            },
            ["BR"] = () =>
            {
                var l = new List<FlagShape>
                {
                    R(0, 0, 1, 1, 0x009C3B),
                    P(0xFFDF00, 0.5, 0.09, 0.92, 0.5, 0.5, 0.91, 0.08, 0.5),
                    C(0.5, 0.5, 0.225, 0x002776),
                    P(0xFFFFFF, 0.29, 0.40, 0.71, 0.36, 0.70, 0.45, 0.30, 0.49),
                };
                return l.ToArray();
            },
            ["AR"] = () =>
            {
                var l = new List<FlagShape>();
                Bands(l, true, 0x74ACDF, 0xFFFFFF, 0x74ACDF);
                l.Add(C(0.5, 0.5, 0.075, 0xF6B40E));
                Rays(l, 0.5, 0.5, 0.085, 0.13, 12, 0xF6B40E);
                return l.ToArray();
            },
            ["EU"] = () =>
            {
                var l = new List<FlagShape> { R(0, 0, 1, 1, 0x003399) };
                for (int i = 0; i < 12; i++)
                {
                    double a = -Math.PI / 2 + i * 2 * Math.PI / 12;
                    l.Add(Star(0.5 + Math.Cos(a) * 0.26, 0.5 + Math.Sin(a) * 0.26, 0.038, 0xFFCC00));
                }
                return l.ToArray();
            },
        };

    private static FlagShape Scale(FlagShape s, double ox, double oy, double sw, double sh)
    {
        double X = ox + s.X * sw;
        double Y = oy + s.Y * sh;
        switch (s.Kind)
        {
            case FlagShapeKind.Rect:
                return new FlagShape(FlagShapeKind.Rect, X, Y, s.W * sw, s.H * sh, 0, s.Rgb);
            case FlagShapeKind.Circle:
                return new FlagShape(FlagShapeKind.Circle, X, Y, s.W * sw, s.H * sh, s.R * Math.Min(sw, sh), s.Rgb);
            default:
                var pts = new double[s.Points.Length];
                for (int i = 0; i + 1 < pts.Length; i += 2)
                {
                    pts[i] = ox + s.Points[i] * sw;
                    pts[i + 1] = oy + s.Points[i + 1] * sh;
                }
                return new FlagShape(FlagShapeKind.Polygon, 0, 0, 0, 0, 0, s.Rgb, pts);
        }
    }
}
