using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Net;

namespace CCMonitor.V4.Prototype.Services;

public static partial class TaskbarBarWindow
{
    // 材质和仪表在屏幕像素中计算。真实任务栏受高度和可用宽度共同约束，
    // 预览将同一个布局放在高分辨率离屏表面，交给 XAML 等比缩放。
    public readonly record struct TileMetrics(int Width, int Height, int TileWidth, int Gap,
        int Outer, double Scale, int FlagWidth)
    {
        internal static TileMetrics For(BarStyleSpec style, int count, int targetHeight, int maxWidth, bool showFlag)
        {
            double cell = style.CellWidth;
            double space = style.CellGap;
            double scale = Math.Clamp(targetHeight / TileBaseBarH, 0.35, 2);
            TileMetrics Calculate(double factor)
            {
                int outer = Math.Max(1, (int)Math.Round(TileBaseOuter * factor));
                int gap = Math.Max(1, (int)Math.Round(space * factor));
                int tw = Math.Max(24, (int)Math.Round(cell * factor));
                int height = Math.Max(24, (int)Math.Round(TileBaseBarH * factor));
                int flag = showFlag ? Math.Max(16, (int)Math.Round(tw * .62)) : 0;
                int width = outer * 2 + count * tw + (count - 1) * gap + (showFlag ? flag + gap : 0);
                return new(width, height, tw, gap, outer, factor, flag);
            }
            var layout = Calculate(scale);
            if (layout.Width > maxWidth)
                layout = Calculate(Math.Max(.30, scale * maxWidth / layout.Width));
            return layout;
        }
    }

    internal sealed record BarFrame(int Width, int Height, int[] Pixels);
    internal sealed record BarGallery(BarFrame? Selected, Dictionary<string, BarFrame> Samples,
        bool Light, string Label, string Value);

    // 每个预览周期只采集一次，同一批样本绘制所有缩略图。此方法可整个在工作线程执行。
    internal static BarGallery RenderGallery(BarStyleSpec selected, IReadOnlyList<PreviewSegment> preview,
        IReadOnlyList<(string Label, string Value, int Color)> system)
    {
        var tiles = BuildTiles(system, preview);
        var pair = tiles.Take(2).ToList();
        var samples = new Dictionary<string, BarFrame>();
        // 07A uses a navy stage until the bar is attached to a live taskbar.
        bool light = IsOpen && LightTaskbar();
        bool showFlag = UiSettings.Current.BarShowIp;
        string country = showFlag && App.UiSmokeProfile is null ? IpGeoService.Current.CountryCode : string.Empty;
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new InvalidOperationException("无法创建悬浮条离屏画布");
        try
        {
            BarFrame Render(BarStyleSpec spec, List<TileData> items, bool flag, int height)
            {
                var metrics = TileMetrics.For(spec, items.Count, height, 2480, flag);
                return new(metrics.Width, metrics.Height, RenderTileBuffer(dc, items, metrics, country, spec, light));
            }
            // Render only the chosen binary. Browsing the page must not execute every installed plugin.

            var full = selected.Tiles ? Render(selected, tiles, showFlag, 128) : null;
            return new(full, samples, light, pair[0].Label, pair[0].Value);
        }
        finally { DeleteDC(dc); }
    }

}
