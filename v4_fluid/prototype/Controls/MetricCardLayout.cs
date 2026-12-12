using System;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>本机和远程详情共用排列规则。断点取卡片区的实际宽度，不包含侧栏和页边距。</summary>
internal static class MetricCardLayout
{
    internal const double TwoColumnWidth = 700;
    internal const double CardRadius = 14;

    // 只裁切整高填充层，保留玻璃外沿阴影。标题、操作按钮和悬浮提示仍在各页面管理。
    internal static GlassCard CreateGpuMetricCard(Grid content, Grid cells, double minHeight)
    {
        RoundedClip.Apply(cells, CardRadius);
        return new GlassCard
        {
            Style = (Style)Application.Current.Resources["GlassCard"],
            Content = content,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(CardRadius),
            MinHeight = minHeight,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
    }

    internal static void Arrange(Grid grid, FrameworkElement toolbar, FrameworkElement memory,
        FrameworkElement graphics, FrameworkElement network, FrameworkElement disk, double width)
    {
        var compact = width < TwoColumnWidth;
        if (compact == (grid.RowDefinitions.Count == 5)) return;

        if (compact)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        Grid.SetRow(toolbar, compact ? 1 : 0);
        Grid.SetColumn(toolbar, compact ? 0 : 1);
        Grid.SetColumnSpan(toolbar, compact ? 2 : 1);
        toolbar.Margin = compact ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        grid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        grid.ColumnSpacing = compact ? 0 : 14;
        Grid.SetColumn(memory, 0);
        Grid.SetRow(memory, 1);
        Grid.SetColumn(graphics, compact ? 0 : 1);
        Grid.SetColumnSpan(graphics, compact ? 2 : 1);
        Grid.SetRow(graphics, compact ? 2 : 1);
        Grid.SetRow(network, compact ? 3 : 2);
        Grid.SetColumn(disk, compact ? 0 : 1);
        Grid.SetRow(disk, compact ? 4 : 2);
        if (!compact)
        {
            grid.RowDefinitions.RemoveAt(4);
            grid.RowDefinitions.RemoveAt(3);
        }
    }

    internal static void SizeMemoryFill(Border fill, FrameworkElement host, double percent)
    {
        fill.Width = double.IsNaN(percent) ? 0 : host.ActualWidth * Math.Clamp(percent, 0, 100) / 100.0;
    }

    // 满高电池与 CPU 小柱均在数值下层。每个控件只在颜色跨档时更换画刷。
    internal static void TintColumn(Border fill, double percent, bool memory = false, bool cpu = false)
    {
        var level = percent >= 90 ? 2 : percent >= 70 ? 1 : 0;
        if (fill.Tag is int previous && previous == level) return;
        fill.Tag = level;
        var color = level switch
        {
            2 => Color.FromArgb(255, 0xEC, 0x55, 0x66),
            1 => Color.FromArgb(255, 0xF0, 0xA2, 0x34),
            _ when memory => Color.FromArgb(255, 0x0C, 0xB7, 0xA1),
            _ => Color.FromArgb(255, 0x36, 0x77, 0xFF),
        };
        Color Tint(byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
        // 柱顶会经过指标文字。用色阶界定高度，避免描边在数值中间形成横线。
        fill.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new GradientStop { Offset = 0, Color = Tint(cpu ? (byte)47 : (byte)52) },
                new GradientStop { Offset = 1, Color = Tint(cpu ? (byte)20 : (byte)82) },
            },
        };
    }

    internal static void DrawCoreBars(Grid host, ReadOnlySpan<double> values)
    {
        if (host.Children.Count != values.Length)
        {
            host.Children.Clear();
            host.ColumnDefinitions.Clear();
            for (var i = 0; i < values.Length; i++)
            {
                host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var bar = new Border
                {
                    CornerRadius = new CornerRadius(3, 3, 0, 0),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = 1,
                };
                Grid.SetColumn(bar, i);
                host.Children.Add(bar);
            }
        }

        var height = host.ActualHeight;
        if (height <= 0) return;
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] < 0) continue;
            var pct = Math.Clamp(double.IsNaN(values[i]) ? 0 : values[i], 0, 100);
            var bar = (Border)host.Children[i];
            bar.Height = Math.Max(1, height * pct / 100.0);
            TintColumn(bar, pct, cpu: true);
        }
    }
}
