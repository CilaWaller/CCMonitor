using System;
using System.Collections.Generic;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>极简历史曲线：固定容量环形采样，画一条折线 + 淡淡的面，垫在数字卡片底下。</summary>
public sealed class Sparkline : Grid
{
    private readonly List<double> _values = new();
    private readonly Polyline _line = new();
    private readonly Polygon _area = new();
    private readonly Ellipse _head = new()
    {
        Width = 5,
        Height = 5,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
    };
    private int _capacity = 60;
    private double _max = 100;


    public Sparkline()
    {
        IsHitTestVisible = false;
        _area.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(18, 60, 120, 140));
        _area.StrokeThickness = 0;
        _line.StrokeThickness = 1.8;
        Children.Add(_area);
        Children.Add(_line);
        Children.Add(_head);
        SizeChanged += (_, _) => Redraw();
    }

    public void Configure(Brush stroke, int capacity = 60, double max = 100)
    {
        _line.Stroke = stroke;
        // Fill follows the stroke colour so each card keeps its own hue (the old
        // fixed teal blob made the memory card read like a leftover progress bar).
        var color = stroke is SolidColorBrush sb
            ? Windows.UI.Color.FromArgb(10, sb.Color.R, sb.Color.G, sb.Color.B)
            : Windows.UI.Color.FromArgb(10, 60, 120, 140);
        _area.Fill = new SolidColorBrush(color);
        _line.StrokeThickness = 1.8;
        // Solid head dot marks the newest sample, so a flat run still reads as a live
        // curve rather than a divider line.
        _head.Fill = new SolidColorBrush(stroke is SolidColorBrush head
            ? Windows.UI.Color.FromArgb(255, head.Color.R, head.Color.G, head.Color.B)
            : Windows.UI.Color.FromArgb(255, 60, 120, 140));
        _capacity = Math.Max(8, capacity);
        _max = max <= 0 ? 100 : max;
        Redraw();
    }

    public void Push(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
        {
            return;
        }
        _values.Add(Math.Min(value, _max));
        while (_values.Count > _capacity)
        {
            _values.RemoveAt(0);
        }
        Redraw();
    }

    public void Clear()
    {
        _values.Clear();
        Redraw();
    }

    private void Redraw()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var w = ActualWidth;
        var h = ActualHeight;
        var n = _values.Count;

        if (n == 0)
        {
            _line.Points = new PointCollection();
            _area.Points = new PointCollection();
            _head.Visibility = Visibility.Collapsed;
            return;
        }

        if (n == 1)
        {
            // A lone sample drawn across the full width reads as the old progress
            // bar; keep it as a short segment at the right edge until history fills.
            var y1 = h - 1 - Math.Clamp(_values[0] / _max, 0, 1) * (h - 2);
            _line.Points = new PointCollection { new Point(w * 0.55, y1), new Point(w - 1, y1) };
            _area.Points = new PointCollection();
            MoveHead(w - 1, y1);
            return;
        }

        var step = w / (n - 1);
        var linePoints = new PointCollection();
        for (int i = 0; i < n; i++)
        {
            var x = i * step;
            var y = h - 1 - Math.Clamp(_values[i] / _max, 0, 1) * (h - 2);
            linePoints.Add(new Point(x, y));
        }
        _line.Points = linePoints;
        // Keep the area empty on purpose: any fill under a flat line reads as the
        // old progress bar, which the user explicitly rejected.
        _area.Points = new PointCollection();
        MoveHead((n - 1) * step, h - 1 - Math.Clamp(_values[n - 1] / _max, 0, 1) * (h - 2));
    }

    private void MoveHead(double x, double y)
    {
        _head.Visibility = Visibility.Visible;
        _head.Margin = new Thickness(Math.Max(0, x - 2.5), Math.Max(0, y - 2.5), 0, 0);
    }
}

