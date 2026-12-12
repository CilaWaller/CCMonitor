using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>性能页的单指标实测趋势。占用率采用 0–100 纵轴，吞吐量与负载根据本窗口样本缩放。</summary>
public sealed class MetricTrend : Grid
{
    private readonly List<double> _samples = new();
    private readonly Polygon _area = new() { StrokeThickness = 0 };
    private readonly Polyline _line = new() { StrokeThickness = 2.2 };
    private readonly Ellipse _last = new() { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
    private readonly Grid _guides = new() { Visibility = Visibility.Collapsed };
    private double _ceiling;
    private int _capacity;

    public MetricTrend()
    {
        IsHitTestVisible = false;
        for (int i = 0; i < 3; i++)
            _guides.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++)
        {
            var guide = new Border
            {
                Height = 1, Background = new SolidColorBrush(Color.FromArgb(255, 232, 238, 247)),
                VerticalAlignment = i == 3 ? VerticalAlignment.Bottom : VerticalAlignment.Top
            };
            SetRow(guide, Math.Min(i, 2));
            _guides.Children.Add(guide);
        }
        Children.Add(_guides);
        Children.Add(_area);
        Children.Add(_line);
        Children.Add(_last);
        Configure(54, 119, 232);
        SizeChanged += (_, _) => Draw();
    }

    public void Configure(byte r, byte g, byte b, bool percentage = false)
    {
        _capacity = percentage ? 90 : 40;
        _ceiling = percentage ? 100 : 0;
        _guides.Visibility = percentage ? Visibility.Visible : Visibility.Collapsed;
        _line.Stroke = _last.Fill = new SolidColorBrush(Color.FromArgb(255, r, g, b));
        _area.Fill = new SolidColorBrush(Color.FromArgb(22, r, g, b));
        Draw();
    }

    public void Push(double value)
    {
        if (!double.IsFinite(value) || value < 0) { Clear(); return; }
        _samples.Add(_ceiling > 0 ? Math.Min(value, _ceiling) : value);
        if (_samples.Count > _capacity) _samples.RemoveAt(0);
        Draw();
    }

    public void Clear()
    {
        if (_samples.Count == 0) return;
        _samples.Clear();
        Draw();
    }

    private void Draw()
    {
        if (ActualWidth <= 6 || ActualHeight <= 6) return;
        int n = _samples.Count;
        if (n == 0)
        {
            _area.Points = new PointCollection();
            _line.Points = new PointCollection();
            _last.Visibility = Visibility.Collapsed;
            return;
        }

        var maximum = _ceiling > 0 ? _ceiling : Math.Max(.01, _samples.Max() * 1.08);
        var curve = new PointCollection();
        var fill = new PointCollection();
        double bottom = ActualHeight - 3, right = ActualWidth - 3;
        for (int i = 0; i < n; i++)
        {
            var x = n == 1 ? right : 1 + (right - 1) * i / (n - 1);
            var point = new Point(x, bottom - (bottom - 3) * _samples[i] / maximum);
            curve.Add(point);
            if (n > 1) fill.Add(point);
        }
        if (n > 1)
        {
            fill.Add(new Point(right, bottom));
            fill.Add(new Point(1, bottom));
        }
        _area.Points = fill;
        _line.Points = curve;
        _last.Margin = new Thickness(right - 3, curve[n - 1].Y - 3, 0, 0);
        _last.Visibility = Visibility.Visible;
    }
}

/// <summary>两种性能布局共用断点和细条。仅移动现有控件，不中断采样。</summary>
internal static class MetricPageLayout
{
    public static void Place(Grid host, int columns)
    {
        int rows = (host.Children.Count + columns - 1) / columns;
        if (host.ColumnDefinitions.Count == columns && host.RowDefinitions.Count == rows) return;
        host.RowDefinitions.Clear();
        host.ColumnDefinitions.Clear();
        for (int i = 0; i < columns; i++) host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < rows; i++) host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < host.Children.Count; i++)
        {
            Grid.SetRow((FrameworkElement)host.Children[i], i / columns);
            Grid.SetColumn((FrameworkElement)host.Children[i], i % columns);
        }
    }

    public static void Adapt(double width, Grid headline, Grid hero, Grid summary, Grid activity,
        FrameworkElement toolbar, FrameworkElement subtitle, FrameworkElement chart, FrameworkElement number)
    {
        bool compact = width < 770;
        bool vertical = width < 620;
        Grid.SetRow(toolbar, compact ? 1 : 0);
        Grid.SetColumn(toolbar, compact ? 0 : 1);
        Grid.SetColumnSpan(toolbar, compact ? 2 : 1);
        toolbar.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        headline.Margin = new Thickness(0, 0, 0, compact ? 0 : 13);
        subtitle.Visibility = width < 430 ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(chart, vertical ? 1 : 0);
        Grid.SetColumn(chart, vertical ? 0 : 1);
        Grid.SetColumnSpan(number, vertical ? 2 : 1);
        Grid.SetColumnSpan(chart, vertical ? 2 : 1);
        hero.ColumnDefinitions[0].Width = new GridLength(vertical ? 0 : 210);
        hero.ColumnSpacing = vertical ? 0 : width < 880 ? 25 : 44;
        hero.RowSpacing = vertical ? 12 : 0;
        Place(summary, width < 650 ? 1 : 3);
        Place(activity, width < 720 ? 1 : 2);
    }

    public static void Cores(Grid host, double[] readings)
    {
        int count = Math.Min(readings.Length, 96);
        if (host.Children.Count != count)
        {
            host.Children.Clear();
            host.ColumnDefinitions.Clear();
            host.ColumnSpacing = count > 48 ? 1 : count > 20 ? 2 : 4;
            for (int i = 0; i < count; i++)
            {
                host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cell = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 234, 240, 248)), CornerRadius = new CornerRadius(4),
                    Child = new Border { Background = new SolidColorBrush(Color.FromArgb(255, 54, 119, 232)), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Bottom }
                };
                Grid.SetColumn(cell, i);
                host.Children.Add(cell);
            }
        }
        for (int i = 0; i < count; i++)
        {
            var cell = (Border)host.Children[i];
            var value = readings[i];
            ((Border)cell.Child).Height = double.IsFinite(value) && value > 0 ? Math.Clamp(value, 0, 100) * host.Height / 100 : 0;
        }
    }

    public static void Progress(Grid track, Border fill, double value)
    {
        var pct = !double.IsFinite(value) || value < 0 ? 0 : Math.Clamp(value, 0, 100);
        if (track.Tag is not double)
            track.SizeChanged += (_, e) => fill.Width = e.NewSize.Width * (double)track.Tag / 100;
        track.Tag = pct;
        fill.Width = track.ActualWidth * pct / 100;
    }

    public static string Capacity(double usedMb, double totalMb)
    {
        if (!double.IsFinite(usedMb) || !double.IsFinite(totalMb) || usedMb < 0 || totalMb <= 0) return "暂无容量数据";
        return totalMb >= 1024 ? $"{usedMb / 1024:0.#} / {totalMb / 1024:0.#} GB" : $"{usedMb:0} / {totalMb:0} MB";
    }
}
