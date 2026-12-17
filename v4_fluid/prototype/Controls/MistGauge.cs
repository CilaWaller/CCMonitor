using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>A lightweight, native quota ring. Geometry is rebuilt only
/// when its size or value changes; it owns no timers and subscribes to no globals.</summary>
public sealed class MistGauge : Grid
{
    private readonly Ellipse _track;
    private readonly XamlPath _arc;
    private readonly TextBlock _value;
    private readonly TextBlock _caption;
    private double _percent = double.NaN;
    private double _stroke = 8;
    private double _lastWidth = -1, _lastHeight = -1, _lastStroke = -1;
    private Color _lastAccent;

    public MistGauge(bool showCenter = true)
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        IsHitTestVisible = showCenter;
        Background = new SolidColorBrush(Colors.Transparent);
        _track = new Ellipse { Stroke = new SolidColorBrush(UiPalette.ChartTrack), Fill = new SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _arc = new XamlPath { Fill = new SolidColorBrush(Colors.Transparent), StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Children.Add(_track);
        Children.Add(_arc);
        var center = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        _value = new TextBlock { Text = "—", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(UiPalette.TextPrimary), HorizontalAlignment = HorizontalAlignment.Center };
        _caption = new TextBlock { Visibility = Visibility.Collapsed, FontSize = 12, Foreground = new SolidColorBrush(UiPalette.TextSecondary), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (showCenter)
        {
            center.Children.Add(_value);
            center.Children.Add(_caption);
            Children.Add(center);
        }
        SizeChanged += (_, _) => UpdateGeometry();
    }

    public void Set(double percent, string text, string caption, Color accent, double stroke = 8)
    {
        double next = double.IsFinite(percent) && percent >= 0 ? Math.Clamp(percent, 0, 100) : double.NaN;
        bool changed = !(_percent.Equals(next) || double.IsNaN(_percent) && double.IsNaN(next))
            || _value.Text != (string.IsNullOrWhiteSpace(text) ? "—" : text)
            || _caption.Text != (caption ?? string.Empty)
            || !_lastAccent.Equals(accent) || !_stroke.Equals(Math.Max(2, stroke));
        if (!changed) return;
        _percent = next;
        _value.Text = string.IsNullOrWhiteSpace(text) ? "—" : text;
        // 中心读数既可能是 37%，也可能是 12/32GB 这类长文本；按长度收字号，避免溢出圆环。
        _value.FontSize = _value.Text.Length <= 5 ? 18 : _value.Text.Length <= 7 ? 15.5 : 12.5;
        _caption.Text = caption ?? string.Empty;
        _caption.Visibility = _caption.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!_lastAccent.Equals(accent))
            _track.Stroke = new SolidColorBrush(Color.FromArgb(29, accent.R, accent.G, accent.B));
        _stroke = Math.Max(2, stroke);
        if (!_lastAccent.Equals(accent)) _arc.Stroke = new SolidColorBrush(accent);
        _lastAccent = accent;
        _lastWidth = -1;
        UpdateGeometry();
    }

    private void UpdateGeometry()
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        double stroke = Math.Min(_stroke, Math.Max(2, size * .16));
        double radius = Math.Max(1, size / 2 - stroke / 2 - 1);
        double cx = ActualWidth / 2, cy = ActualHeight / 2;
        if (_lastWidth.Equals(ActualWidth) && _lastHeight.Equals(ActualHeight) && _lastStroke.Equals(stroke)) return;
        _lastWidth = ActualWidth; _lastHeight = ActualHeight; _lastStroke = stroke;
        // Ellipse bounds include its centered stroke; add the stroke to the bounds
        // so its centerline matches the arc exactly.
        _track.Width = _track.Height = radius * 2 + stroke;
        _track.StrokeThickness = stroke;
        _arc.StrokeThickness = stroke;
        _arc.Width = ActualWidth;
        _arc.Height = ActualHeight;
        if (!double.IsFinite(_percent) || _percent <= 0)
        {
            _arc.Data = null;
            return;
        }
        if (_percent >= 99.999)
        {
            _arc.Data = new EllipseGeometry { Center = new Point(cx, cy), RadiusX = radius, RadiusY = radius };
            return;
        }
        double angle = (-90 + 360 * _percent / 100) * Math.PI / 180;
        var start = new Point(cx, cy - radius);
        var end = new Point(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments.Add(new ArcSegment { Point = end, Size = new Size(radius, radius), SweepDirection = SweepDirection.Clockwise, IsLargeArc = _percent > 50 });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        _arc.Data = geometry;
    }
}
