using System;
using System.Collections.Generic;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>共享动态纵轴的双序列折线；专供 WAN 收发速率实测样本。</summary>
public sealed class DualSparkline : Grid
{
    private readonly List<(double Down, double Up)> _samples = new();
    private readonly Polyline _downLine = new() { StrokeThickness = 2 };
    private readonly Polyline _upLine = new() { StrokeThickness = 2 };
    private readonly Ellipse _downHead = new() { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
    private readonly Ellipse _upHead = new() { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
    private int _capacity = 24;

    public DualSparkline()
    {
        IsHitTestVisible = false;
        Children.Add(_downLine);
        Children.Add(_upLine);
        Children.Add(_downHead);
        Children.Add(_upHead);
        SizeChanged += (_, _) => Redraw();
        Configure(Color.FromArgb(255, 54, 119, 255), Color.FromArgb(255, 12, 183, 161));
    }

    public void Configure(Color down, Color up, int capacity = 24)
    {
        _capacity = Math.Max(2, capacity);
        _downLine.Stroke = _downHead.Fill = new SolidColorBrush(down);
        _upLine.Stroke = _upHead.Fill = new SolidColorBrush(up);
        Redraw();
    }

    public void Push(double down, double up)
    {
        if (!double.IsFinite(down) || !double.IsFinite(up) || down < 0 || up < 0) return;
        _samples.Add((down, up));
        if (_samples.Count > _capacity) _samples.RemoveAt(0);
        Redraw();
    }

    public void Clear()
    {
        _samples.Clear();
        Redraw();
    }

    private void Redraw()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        if (_samples.Count == 0)
        {
            _downLine.Points = new PointCollection();
            _upLine.Points = new PointCollection();
            _downHead.Visibility = _upHead.Visibility = Visibility.Collapsed;
            return;
        }

        double max = 0;
        foreach (var sample in _samples) max = Math.Max(max, Math.Max(sample.Down, sample.Up));
        max = max <= 0 ? 1 : max * 1.08;
        double width = ActualWidth, height = ActualHeight;
        var downPoints = new PointCollection();
        var upPoints = new PointCollection();
        for (int i = 0; i < _samples.Count; i++)
        {
            double x = _samples.Count == 1 ? width - 1 : i * width / (_samples.Count - 1);
            downPoints.Add(new Point(x, height - 1 - _samples[i].Down / max * (height - 2)));
            upPoints.Add(new Point(x, height - 1 - _samples[i].Up / max * (height - 2)));
        }
        _downLine.Points = downPoints;
        _upLine.Points = upPoints;
        MoveHead(_downHead, downPoints[^1]);
        MoveHead(_upHead, upPoints[^1]);
    }

    private static void MoveHead(Ellipse head, Point point)
    {
        head.Visibility = Visibility.Visible;
        head.Margin = new Thickness(Math.Max(0, point.X - head.Width / 2), Math.Max(0, point.Y - head.Height / 2), 0, 0);
    }
}
