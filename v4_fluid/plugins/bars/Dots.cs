using System;
using System.Linq;
using System.Collections.Generic;
using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Net;
using CCMonitor.V4.Prototype.Services.Core;
using static CCMonitor.V4.Prototype.Services.TaskbarBarWindow;
public sealed class BarPlugin : IBarPlugin
{
    public int ApiVersion => 1;
    public int[] Render(IntPtr memDc,List<TileData> tiles,TileMetrics metrics,string flagCode,BarStyleSpec style,bool light)
    {
        var (width, height, tileW, gap, outer, scale, flagW) = metrics;
        var buffer = new int[width * height];
        int cardEdge = light ? 0xD5D5DC : 0x34343C;
        int cardFill = light ? 0xF7F7F9 : 0x1B1B20;
        int labelColor = unchecked((int)(light ? 0xFF5D5D66 : 0xFF9A9AA4));
        int valueColor = unchecked((int)(light ? 0xFF161619 : 0xFFF6F6F8));
        int emptyDot = unchecked((int)(light ? 0xFFBEBEC6 : 0xFF6A6A72));
        int labelPx = Math.Max(8, (int)Math.Round(11 * scale));
        int valuePx = Math.Max(10, (int)Math.Round(18 * scale));
        int cardPad = Math.Max(4, (int)Math.Round(9 * scale));
        int cardRadius = Math.Max(3, (int)Math.Round(7 * scale));
        int innerRadius = Math.Max(2, cardRadius - 1);
        int bottomPad = Math.Max(2, (int)Math.Round(5 * scale));
        // 「显示效果」里的不透明度对各版式共用；卡片只让底色/点阵
        // 跟随透明度，文字保持不透明，避免调低后看不清数值。
        int opacity = Math.Clamp(UiSettings.Current.BarOpacity, 30, 100);
        int cardEdgeAlpha = (light ? 150 : 210) * opacity / 100;
        int cardFillAlpha = (light ? 235 : 215) * opacity / 100;
        int filledDotAlpha = 220 * opacity / 100;
        int emptyDotAlpha = 90 * opacity / 100;
        int dotRows = scale >= 0.88 ? 3 : 2;
        int dotSize = Math.Max(2, (int)Math.Round(4 * scale));
        int dotGap = Math.Max(1, (int)Math.Round(2 * scale));
        int dotRowGap = Math.Max(1, (int)Math.Round(2 * scale));

        // 网络国旗格：和指标卡同一套描边/底色/缩放，只是更窄；旗面居中，
        // 上下留白随 scale 变化，换任务栏高度不会把旗压扁。
        if (flagW > 0)
        {
            int fx = outer;
            int fy = outer;
            int fh = height - outer * 2;
            if (fh > 4)
            {
                FillRoundRectAt(buffer, width, height, fx, fy, flagW, fh,
                    cardRadius, cardEdge, cardEdgeAlpha);
                FillRoundRectAt(buffer, width, height, fx + 1, fy + 1,
                    Math.Max(1, flagW - 2), Math.Max(1, fh - 2),
                    innerRadius, cardFill, cardFillAlpha);

                int pad = Math.Max(2, (int)Math.Round(4 * scale));
                int innerW = Math.Max(6, flagW - pad * 2);
                int innerH = Math.Max(4, (int)Math.Round(innerW / FlagKit.Aspect));
                int availH = Math.Max(4, fh - pad * 2);
                if (innerH > availH)
                {
                    innerH = availH;
                    innerW = Math.Max(6, (int)Math.Round(innerH * FlagKit.Aspect));
                }
                int flagX = fx + (flagW - innerW) / 2;
                int flagY = fy + (fh - innerH) / 2;
                FlagKit.Draw(buffer, width, height, flagX, flagY, innerW, innerH, flagCode);
            }
        }

        int cardX0 = outer + (flagW > 0 ? flagW + gap : 0);
        for (int i = 0; i < tiles.Count; i++)
        {
            int tx = cardX0 + i * (tileW + gap);
            int ty = outer;
            int th = height - outer * 2;
            FillRoundRectAt(buffer, width, height, tx, ty, tileW, th,
                cardRadius, cardEdge, cardEdgeAlpha);
            FillRoundRectAt(buffer, width, height, tx + 1, ty + 1,
                Math.Max(1, tileW - 2), Math.Max(1, th - 2),
                innerRadius, cardFill, cardFillAlpha);
            TileData tile = tiles[i];

            int labelY = ty + cardPad;
            int valueY = Math.Max(ty + 2, labelY - Math.Max(0, (valuePx - labelPx) / 2));
            int labelW = Measure(tile.Label, labelPx, style.FontFace);
            int valueW = Measure(tile.Value, valuePx, style.FontFace);
            int labelX = tx + cardPad;
            int valueX = tx + (tileW - valueW) / 2;
            // 数字优先居中放在点阵上方；如果和左侧标签会撞在一起，就
            // 退到右上角，仍保持在点阵上方，不覆盖点阵。
            if (valueX < labelX + labelW + Math.Max(1, (int)Math.Round(2 * scale)))
                valueX = tx + tileW - cardPad - valueW;
            valueX = Math.Max(tx + cardPad, Math.Min(valueX, tx + tileW - cardPad - valueW));

            DrawText(buffer, width, height, memDc, tile.Label,
                labelPx, labelX, labelY, labelColor, 255, style.FontFace);
            DrawText(buffer, width, height, memDc, tile.Value,
                valuePx, valueX, valueY, valueColor, 255, style.FontFace);

            int dotBlockH = dotRows * dotSize + (dotRows - 1) * dotRowGap;
            int dotBottom = ty + th - bottomPad;
            int dotY = dotBottom - dotBlockH;
            int dotCount = Math.Clamp(
                (tileW - cardPad * 2 + dotGap) / (dotSize + dotGap), 8, 18);
            int dotW = dotCount * (dotSize + dotGap) - dotGap;
            int dotX = tx + (tileW - dotW) / 2;
            int filled = (int)Math.Round(tile.Percent / 100.0 * dotCount * dotRows);
            for (int d = 0; d < dotCount * dotRows; d++)
            {
                int col = d % dotCount;
                int row = d / dotCount;
                int px = dotX + col * (dotSize + dotGap);
                int py = dotY + row * (dotSize + dotRowGap);
                int color = d < filled ? tile.Color : emptyDot;
                int alpha = d < filled ? filledDotAlpha : emptyDotAlpha;
                FillBlock(buffer, width, height, px, py, dotSize, color, alpha);
            }
        }
        return buffer;
    }

}
