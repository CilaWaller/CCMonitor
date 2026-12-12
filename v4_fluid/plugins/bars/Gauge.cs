using System;
using System.Linq;
using System.Collections.Generic;
using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Net;
using CCMonitor.V4.Prototype.Services.Core;
using static CCMonitor.V4.Prototype.Services.TaskbarBarWindow;
public sealed class BarPlugin : IBarPlugin
{
#if MICRO
    private static int Mode => 1;
#elif MOON
    private static int Mode => 2;
#elif LENS
    private static int Mode => 3;
#else
    private static int Mode => 4;
#endif
    public int ApiVersion => 1;
    public int[] Render(IntPtr memDc,List<TileData> tiles,TileMetrics metrics,string flagCode,BarStyleSpec style,bool light)
    {
        int[] frame=new int[metrics.Width*metrics.Height];
        DrawGaugeSkin(frame,memDc,tiles,metrics,style,light,flagCode);
        return frame;
    }
    private static int MixRgb(int a, int b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        int MixChannel(int shift)
        {
            int x = (a >> shift) & 255, y = (b >> shift) & 255;
            return (int)(x + (y - x) * t + .5);
        }
        return (MixChannel(16) << 16) | (MixChannel(8) << 8) | MixChannel(0);
    }

    private static void DrawGaugeSkin(int[] pixels, IntPtr dc, List<TileData> tiles, TileMetrics m,
        BarStyleSpec style, bool light, string flagCode)
    {
        var (w, h, tw, gap, outer, scale, flagWidth) = m;
        int ch = h - 2 * outer;
        var settings = UiSettings.Current;
        double alpha = Math.Clamp(settings.BarOpacity, 30, 100) / 100d;
        double textScale = Math.Clamp((settings.BarFontSize > 0 ? settings.BarFontSize : 12) / 12d, .75, 1.25);
        bool micro = Mode==1;
        bool ring = Mode==2, lens = Mode==3;
        int primary = light ? 0x102542 : 0xF3FAFF;
        int secondary = light ? 0x3C5679 : 0xBDCEE7;
        int channel = light ? 0x354A70 : 0xD9E9FF;
        int Px(double n) => Math.Max(1, (int)Math.Round(n * scale));
        int Alpha(int value) => (int)Math.Round(value * alpha);

        void Dot(int x, int y, int r, int rgb, int opacity) =>
            DrawDot(pixels, w, h, x, y, r, rgb | unchecked((int)0xFF000000), (int)(opacity * alpha));

        void Label(string value, int x, double centerY, int available, double font, int rgb, bool right = false)
        {
            int size = Math.Max(7, Px(font * textScale));
            int extent = Measure(value, size, style.FontFace);
            if (extent > available)
            {
                size = Math.Max(6, (int)(size * (double)available / Math.Max(1, extent)));
                extent = Measure(value, size, style.FontFace);
            }
            while (extent > available && value.Length > 1)
            {
                value = value[..^1];
                extent = Measure(value, size, style.FontFace);
            }
            int tx = right ? x + available - extent : x;
            int ty = (int)Math.Round(centerY - size * .68);
            DrawText(pixels, w, h, dc, value, size, tx - 2, ty, rgb | unchecked((int)0xFF000000),
                255, style.FontFace);
        }

        // 棱镜使用通栏透光胶囊，月相用独立镜片，潮汐使用一体的细圆角底板。
        if (settings.BarCapsule && !ring && !micro)
            DrawGlassSurface(pixels, w, h, outer, outer, w - outer * 2, ch,
                lens ? ch / 2.0 : Px(13), light, alpha, lens ? 0x7198B7 : 0x35B8C8, lens);

        int start = outer;
        if (flagWidth > 0)
        {
            if (settings.BarCapsule && ring)
                DrawGlassSurface(pixels, w, h, outer, outer, flagWidth, ch, Px(16), light, alpha, 0x65B9EE, false);
            int fw = Math.Max(6, Math.Min(flagWidth - Px(22), (int)(ch * .58 * FlagKit.Aspect)));
            int fh = Math.Max(4, (int)Math.Round(fw / FlagKit.Aspect));
            FlagKit.Draw(pixels, w, h, outer + (flagWidth - fw) / 2, (h - fh) / 2, fw, fh, flagCode);
            start += flagWidth + gap;
        }
        for (int i = 0; i < tiles.Count; i++)
        {
            var item = tiles[i];
            int x = start + i * (tw + gap);
            bool system = item.Label.ToUpperInvariant() is "CPU" or "GPU" or "CUDA" or "RAM" or "VRAM" or "MEM";
            int tint = style.Accent != 0 ? style.Accent : system ? (light ? 0x167E89 : 0x8ADADE) : (light ? 0x536DD3 : 0xADBAFF);
            double fraction = Math.Clamp(item.Percent * .01, 0, 1);
            if (!ring && !micro && (i > 0 || flagWidth > 0))
                VLine(pixels, w, h, x - gap / 2, outer + Px(11), h - outer - Px(11), channel, Alpha(44));

            if (micro)
            {
                int tx = x + Px(8);
                bool pct = item.Value.Contains('%');
                int room = tw - Px(pct ? 39 : 14);
                Label(item.Label, tx, outer + ch * .27, room, 14, secondary);
                Label(item.Value, tx, outer + ch * .69, room, 22, primary);
                if (pct) for (int j = 0; j < 10; j++)
                    Dot(x + tw - Px(22 - j % 2 * 8), h / 2 + Px(14) - j / 2 * Px(7),
                        Px(2.6), tint, j < Math.Round(fraction * 10) ? 100 : 22);
                continue;
            }
            if (ring)
            {

                int cx = x + Px(27), cy = h / 2, radius = Px(16);
                DrawOrbit(pixels, w, h, cx, cy, radius, Math.Max(1.5, 3.5 * scale),
                    fraction, tint, channel, alpha, light);
                int moon = Px(9);
                for (int dy = -moon; dy <= moon; dy++)
                for (int dx = -moon; dx <= moon; dx++)
                {
                    double edge = moon + .5 - Math.Sqrt(dx*dx + dy*dy);
                    double cut = Math.Sqrt(Math.Pow(dx - moon*.65, 2) + Math.Pow(dy + moon*.36, 2)) - moon + .5;
                    double coverage = Math.Clamp(Math.Min(edge, cut), 0, 1);
                    if (coverage > 0) BlendPixel(pixels,w,h,cx+dx,cy+dy,tint>>16,(tint>>8)&255,tint&255,Alpha((int)(255*coverage)));
                }
                int left = x + Px(51);
                int space = x + tw - Px(6) - left;
                Label(item.Label, left, outer + ch * .293, space, 13.3, secondary);
                Label(item.Value, left, outer + ch * .665, space, 22, primary);
                continue;
            }

            // A currency amount has no percentage denominator.
            if (!item.Value.Contains('%'))
            {
                Label(item.Label, x + Px(15), outer + ch * .32, tw - Px(30), 12.5, secondary);
                Label(item.Value, x + Px(15), outer + ch * .68, tw - Px(30), 18.5, primary);
                continue;
            }
            int inset = Px(lens ? 14 : 10);
            int range = tw - 2 * inset;
            int valueWidth = (int)Math.Round(range * .54);
            double center = outer + ch * (lens ? .36 : .298);
            Label(item.Label, x + inset, center, range - valueWidth - Px(2), 13.5, secondary);
            Label(item.Value, x + tw - inset - valueWidth, center, valueWidth, 20.5, primary, true);
            if (lens)
            {
                int radius = Px(3);
                int x0 = x + inset + radius, y = outer + (int)Math.Round(ch * .719);
                int width = range - 2 * radius;
                int fillWidth = (int)Math.Round(width * fraction);
                int thick = Math.Max(2, Px(3.5));
                int top = y - thick / 2;
                FillRoundRectAt(pixels, w, h, x0, top, width, thick, thick / 2, channel, Alpha(37));
                if (!item.Value.Any(char.IsDigit)) continue;
                if (fillWidth > 0)
                    FillRoundRectAt(pixels, w, h, x0, top, Math.Max(fillWidth, thick), thick, thick / 2, tint, Alpha(222));
                int tip = x0 + fillWidth;
                Dot(tip, y, radius + Px(3), tint, 18);
                Dot(tip, y, radius + 1, 0xFFFFFF, 92);
                Dot(tip, y, radius, tint, 100);
                Dot(tip - radius / 3, y - radius / 3, Math.Max(1, radius / 3), 0xFFFFFF, 82);
            }
            else
            {
                // 单个当前值控制波形的终点高度，无历史数据依赖。
                int bottom = h - outer - Px(3);
                for (int j = 0; j < range; j++)
                {
                    double t = (double)j / Math.Max(1,range-1);
                    int y = bottom - Px(5 + 11*fraction*t + 2.1*Math.Sin(Math.PI*4*t));
                    VLine(pixels,w,h,x+inset+j,y,bottom,tint,Alpha(35));
                    VLine(pixels,w,h,x+inset+j,y-Px(1),y+Px(.7),tint,Alpha(225));
                    if(j==range-1) Dot(x+inset+j,y,Px(2.4),tint,100);
                }
            }
        }
    }

    // 双层折边、环境色散和两处非对称高光。底色保持半透明，桌面的真实颜色参与叠合。
    private static void DrawGlassSurface(int[] dst, int width, int height, int x, int y, int w, int h,
        double radius, bool light, double opacity, int tint, bool prism)
    {
        int baseColor = prism ? (light ? 0xF6FBFF : 0x101D2B) : (light ? 0xF4F9FF : 0x12233E);
        int edge = prism ? (light ? 0x80A1BE : 0x8299AE) : (light ? 0x6884B7 : 0xA3C5F5);
        int cool = light ? 0xA9E4EE : 0x348595;
        int warm = light ? 0xD0E3F7 : 0x40556F;
        double rim = Math.Max(1, h * .031);
        for (int row = 0; row < h; row++)
        {
            double v = (row + .5) / h;
            for (int col = 0; col < w; col++)
            {
                double d = RoundSdf(col, row, w, h, radius);
                if (d >= .5) continue;
                double u = (col + .5) / w;
                double distance = Math.Max(0, -d);
                double reflection = Math.Clamp(1 - distance / (rim * 4), 0, 1);
                double top = Math.Max(0, 1 - v * 2.5);
                int backdrop = MixRgb(baseColor, tint, (prism ? .075 : .11) + reflection * .15);
                if (prism)
                {
                    double left = Math.Max(0, 1 - Math.Abs(u - .18) * 3);
                    double right = Math.Max(0, 1 - Math.Abs(u - .83) * 3);
                    backdrop = MixRgb(backdrop, cool, left * v * .34);
                    backdrop = MixRgb(backdrop, warm, right * (1 - v) * .38);
                }
                double glint = Math.Max(0, 1 - Math.Abs(u - .29) * 2.1);
                backdrop = MixRgb(backdrop, 0xFFFFFF, top * top * (.07 + .16 * glint));
                double lip = Math.Clamp(1 - Math.Abs(distance - rim * 1.55) / rim, 0, 1);
                backdrop = MixRgb(backdrop, 0xFFFFFF, lip * (prism ? .52 : .23) * (.22 + .78 * top));
                double stroke = Math.Clamp(rim - distance + .4, 0, 1);
                int line = MixRgb(edge, 0xFFFFFF, top * (.55 + .45 * glint));
                backdrop = MixRgb(backdrop, line, .74 * stroke);
                double a = (prism ? 152 : 195) + 42 * reflection + 14 * top;
                int alpha = (int)Math.Round(a * opacity * Math.Clamp(.5 - d, 0, 1));
                BlendPixel(dst, width, height, x + col, y + row, (backdrop >> 16) & 255,
                    (backdrop >> 8) & 255, backdrop & 255, alpha);
            }
        }
    }

    private static void DrawOrbit(int[] dst, int width, int height, int cx, int cy, int radius,
        double thickness, double fraction, int tint, int track, double opacity, bool light)
    {
        const double tau = Math.PI * 2;
        int reach = (int)Math.Ceiling(radius + thickness * .5 + 1);
        for (int dy = -reach; dy <= reach; dy++)
        for (int dx = -reach; dx <= reach; dx++)
        {
            double radial = Math.Sqrt(dx * dx + dy * dy);
            double coverage = Math.Clamp(thickness * .5 + .5 - Math.Abs(radial - radius), 0, 1);
            if (coverage <= 0) continue;
            double t = (Math.Atan2(dx, -dy) + tau) % tau / tau;
            bool lit = t < fraction;
            int rgb = lit ? MixRgb(tint, light ? 0x5C71E7 : 0xB0F4FF, .4 * t) : track;
            int alpha = (int)(coverage * opacity * (lit ? 252 : 45));
            BlendPixel(dst, width, height, cx + dx, cy + dy, (rgb >> 16) & 255,
                (rgb >> 8) & 255, rgb & 255, alpha);
        }
        if (fraction <= 0) return;
        int tipX = cx + (int)Math.Round(radius * Math.Sin(fraction * tau));
        int tipY = cy - (int)Math.Round(radius * Math.Cos(fraction * tau));
        int bead = Math.Max(2, (int)(thickness * .83));
        DrawDot(dst, width, height, tipX, tipY, bead, tint | unchecked((int)0xFF000000), (int)(100 * opacity));
        DrawDot(dst, width, height, tipX, tipY, Math.Max(1, bead / 2), -1, (int)(96 * opacity));
    }
    private static double RoundSdf(int x, int y, int w, int h, double radius)
    {
        double px = x + 0.5;
        double py = y + 0.5;
        double hx = w / 2.0 - radius;
        double hy = h / 2.0 - radius;
        double qx = Math.Abs(px - w / 2.0) - hx;
        double qy = Math.Abs(py - h / 2.0) - hy;
        double ox = Math.Max(qx, 0);
        double oy = Math.Max(qy, 0);
        return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - radius;
    }
}
