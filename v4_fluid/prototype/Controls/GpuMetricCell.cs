using System;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>显卡指标单元，浅色轨道内按有效读数绘制短条；CUDA 卡可用曲线代替短条。</summary>
public sealed class GpuMetricCell : Grid
{
    private readonly Border _fill;
    private readonly Run _number;
    private readonly Run _unit;
    private readonly TextBlock _sub;
    private readonly Grid _track;
    private readonly Sparkline? _spark;
    private double _percent = double.NaN;
    private double _trendMax = double.NaN;
    private Brush? _trendBrush;

    public GpuMetricCell(string label, double topInset, bool separator, bool memory = false, bool trend = false)
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        // 透明底保留整列的点击范围与提示，空槽沿用卡片本身的底色。
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _track = new Grid { Height = 5, CornerRadius = new CornerRadius(3), Background = Paint("TrackBrush"), Margin = new Thickness(0, 4, 0, 4) };
        _fill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(memory ? UiPalette.ChartTeal : UiPalette.ChartBlue),
            Width = 0, CornerRadius = new CornerRadius(3),
            IsHitTestVisible = false,
        };
        _track.Children.Add(_fill);

        var content = new StackPanel
        {
            Spacing = 2,
            Padding = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, topInset, 0, 0),
            IsHitTestVisible = false,
        };
        if (separator)
        {
            Children.Add(new Border
            {
                Width = 1, Height = 48,
                Margin = new Thickness(0, topInset, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = Paint("DividerBrush"),
                IsHitTestVisible = false,
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = label,
            Style = Look("Tiny"),
            Foreground = Paint("TextSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var value = new TextBlock
        {
            Style = Look("MonoLarge"),
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = Paint("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _number = new Run { Text = "--" };
        _unit = new Run { FontSize = 12, FontWeight = FontWeights.Medium, Foreground = Paint("TextSecondaryBrush") };
        value.Inlines.Add(_number);
        value.Inlines.Add(_unit);
        content.Children.Add(value);
        if (trend)
        {
            // 曲线替代短条：同一格内保留数字，下方画历史走势。
            _spark = new Sparkline { Height = 26, Margin = new Thickness(0, 8, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            content.Children.Add(_spark);
        }
        else
        {
            content.Children.Add(_track);
        }
        _sub = new TextBlock
        {
            Style = Look("Tiny"),
            Foreground = Paint("TextSecondaryBrush"),
            Visibility = Visibility.Collapsed,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        content.Children.Add(_sub);
        Children.Add(content);
        _track.SizeChanged += (_, _) => UpdateFill();
    }

    /// <summary>曲线模式：推入一个历史样本；max 变化时重新配置刻度。</summary>
    public void SetTrend(double value, double max, Brush stroke)
    {
        if (_spark is null) return;
        if (!double.IsFinite(max) || max <= 0) max = 100;
        if (!_trendMax.Equals(max) || !ReferenceEquals(_trendBrush, stroke))
        {
            _trendMax = max;
            _trendBrush = stroke;
            _spark.Configure(stroke, 60, max);
        }
        _spark.Push(value);
    }

    public void Set(double percent, string text, string sub = "")
    {
        _percent = percent;
        var number = text.TrimEnd('%');
        if (text.EndsWith(" °C", StringComparison.Ordinal)) number = text[..^3];
        _number.Text = number;
        _unit.Text = text[number.Length..];
        _sub.Text = sub;
        _sub.Visibility = string.IsNullOrWhiteSpace(sub) ? Visibility.Collapsed : Visibility.Visible;
        UpdateFill();
    }

    private void UpdateFill()
    {
        _fill.Width = double.IsFinite(_percent) && _percent > 0
            ? _track.ActualWidth * Math.Clamp(_percent, 0, 100) / 100.0 : 0;
    }

    internal static Style Look(string key) => (Style)Application.Current.Resources[key];

    internal static Brush Paint(string key) => (Brush)Application.Current.Resources[key];
}
