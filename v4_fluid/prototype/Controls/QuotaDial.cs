using System;
using System.Collections.Generic;
using System.Linq;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace CCMonitor.V4.Prototype.Controls;

// The dial and the legend are generated from the same ordered window objects.
// Additional plugin windows stay readable even when all three rings are occupied.
internal static class QuotaDial
{
    private static readonly Color Ink = Color.FromArgb(255,23,40,63);
    private static readonly Color Muted = Color.FromArgb(255,96,112,133);
    private static readonly Color[] Tones = {
        Color.FromArgb(255,54,119,232), Color.FromArgb(255,19,174,160), Color.FromArgb(255,145,118,220)
    };

    private static TextBlock Label(string text, double size, Color color, bool strong = false)
        => new()
        {
            Text = text, FontSize = size, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = new SolidColorBrush(color), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

    private static string Period(string level) => QuotaLevels.Label(level) switch
    {
        "5小时" => "5 小时", "1小时" => "1 小时", "周" => "每周", "月" => "每月",
        "Code Review" => "代码审查", var name => name,
    };

    private static int Order(WindowSnapshot window) => QuotaLevels.Label(window.Level) switch
    {
        "1小时" or "5小时" or "会话" => 0, "周" => 1, "月" or "Code Review" => 2, _ => 3,
    };

    private static string Countdown(long ms)
    {
        if (ms <= 0) return "—";
        try
        {
            TimeSpan remaining = DateTimeOffset.FromUnixTimeMilliseconds(ms) - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return "已重置";
            if (remaining.Days > 0) return $"{remaining.Days} 天 {remaining.Hours} 时";
            if (remaining.Hours > 0) return $"{remaining.Hours} 时 {remaining.Minutes} 分";
            return remaining.Minutes > 0 ? $"{remaining.Minutes} 分" : "< 1 分";
        }
        catch (ArgumentOutOfRangeException) { return "—"; }
    }

    private static string Balance(WindowSnapshot w)
    {
        var text = w.Extra?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(text)) return "—";
        int pos = text.IndexOfAny(new[] { ':', '：' });
        return pos >= 0 && pos + 1 < text.Length ? text[(pos + 1)..].Trim() : text;
    }

    public static FrameworkElement Create(ProviderCardSnapshot provider)
    {
        var host = new Grid { VerticalAlignment = VerticalAlignment.Center, ColumnSpacing = 18 };
        var leading = new ColumnDefinition { Width = new GridLength(142) };
        host.ColumnDefinitions.Add(leading);
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var windows = provider.Windows.Where(w => !QuotaLevels.IsBalance(w.Level)).OrderBy(Order).ToArray();
        var balances = provider.Windows.Where(w => QuotaLevels.IsBalance(w.Level)).ToArray();
        bool cash = windows.Length == 0 && balances.Length != 0;
        var visual = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        host.Children.Add(visual);
        var legend = new StackPanel { Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(legend, 1);
        host.Children.Add(legend);
        var gauges = new List<MistGauge>();
        int count = Math.Min(3, windows.Length);
        var tones = new List<Color>();
        for (int i = 0; i < count; i++)
        {
            int rank = Order(windows[i]);
            Color color = Tones[rank < 3 ? rank : i];
            if (tones.Contains(color)) color = Tones.First(c => !tones.Contains(c));
            tones.Add(color);
            var gauge = new MistGauge(false) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            gauges.Add(gauge);
            visual.Children.Add(gauge);
        }
        if (cash) visual.Children.Add(new Ellipse { Fill = new SolidColorBrush(Color.FromArgb(255,240,245,255)) });
        var mark = ProviderIcon.Create(provider.Kind, provider.IsHostProvider && !string.IsNullOrWhiteSpace(provider.KindName)
            ? provider.KindName : provider.Name, cash ? 78 : 35);
        if (mark is Border tile)
        {
            tile.BorderThickness = new Thickness(0);
            tile.Background = null;
            if (!cash && tile.Child is TextBlock initials) initials.Foreground = new SolidColorBrush(Ink);
            if (!cash && tile.Child is Viewbox box && box.Child is Microsoft.UI.Xaml.Shapes.Path glyph)
                glyph.Fill = new SolidColorBrush(Ink);
        }
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.VerticalAlignment = VerticalAlignment.Center;
        visual.Children.Add(mark);
        var layoutRows = new List<(Grid Grid, TextBlock Amount, TextBlock Time, bool Heading)>();
        var labels = new List<Grid>();
        var times = new List<(TextBlock Target, long Timestamp)>();
        bool mixed = windows.Any(w => w.ShowUsed) && windows.Any(w => !w.ShowUsed);
        void Highlight(int index)
        {
            for (int j=0;j<count;j++) gauges[j].Opacity = index < 0 || j == index ? 1 : .24;
            for (int j=0;j<labels.Count;j++) labels[j].Background = index == j
                ? new SolidColorBrush(Color.FromArgb(255,235,243,255)) : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        void AddLine(int index, WindowSnapshot? item)
        {
            bool heading = item is null;
            var row = new Grid { ColumnSpacing = 6, Padding = new Thickness(4,1,4,1), CornerRadius = new CornerRadius(6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var basis = mixed ? "额度" : windows[0].ShowUsed ? "已用" : "剩余";
            string label = item == null ? "周期" : Period(item.Level);
            var period = Label(label,heading?13:15,heading?Muted:Ink);
            if (index >= 0 && index < count)
            {
                row.Children.Add(new Ellipse { Width=9, Height=9, Fill=new SolidColorBrush(tones[index]),
                    HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Center });
                period.Margin = new Thickness(17,0,0,0);
            }
            row.Children.Add(period);
            var valueColor = item == null ? Muted : item.UsedPercent >= 90 ? Color.FromArgb(255,205,53,77)
                : item.UsedPercent >= 70 ? Color.FromArgb(255,169,96,11) : Ink;
            var amount = Label(item == null ? basis : (mixed ? (item.ShowUsed ? "已用 " : "剩余 ") : "") + item.PercentText,
                heading ? 13 : 20, valueColor, !heading);
            amount.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(amount,1);
            row.Children.Add(amount);
            var time = Label(item == null ? "距重置" : Countdown(item.ResetMs),heading?13:14,Muted);
            time.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(time,2);
            row.Children.Add(time);
            if (item != null)
            {
                labels.Add(row);
                row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                if (index < count)
                {
                    row.PointerEntered += (_,_) => Highlight(index);
                    row.PointerExited += (_,_) => Highlight(-1);
                }
                if (item.ResetMs > 0) times.Add((time,item.ResetMs));
                ToolTipService.SetToolTip(row, $"{label} · {(item.ShowUsed ? "已用" : "剩余")} {item.PercentText}" +
                    (string.IsNullOrWhiteSpace(item.Extra) ? "" : "\n" + item.Extra));
            }
            layoutRows.Add((row,amount,time,heading));
            legend.Children.Add(row);
        }
        TextBlock? balance = null;
        if (windows.Length > 0)
        {
            AddLine(-1,null);
            for (int i=0;i<windows.Length;i++) AddLine(i,windows[i]);
        }
        foreach (var item in balances)
        {
            string text = Balance(item);
            legend.Children.Add(Label("可用余额",15,Muted));
            balance = Label(text,cash?38:20,text.StartsWith("-") ? Color.FromArgb(255,205,53,77) : Ink,true);
            ToolTipService.SetToolTip(balance, item.Extra);
            legend.Children.Add(balance);
            if (item.ResetMs > 0)
            {
                var time = Label(Countdown(item.ResetMs),14,Muted);
                times.Add((time,item.ResetMs));
                legend.Children.Add(time);
            }
        }
        if (times.Count > 0)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            void Update() { foreach (var (target,stamp) in times) target.Text = Countdown(stamp); }
            timer.Tick += (_,_) => Update();
            host.Loaded += (_,_) => { Update(); timer.Start(); };
            host.Unloaded += (_,_) => timer.Stop();
        }
        void Arrange(double width)
        {
            bool large = width >= 455;
            bool split = width < (mixed ? 435 : 370);
            double d = large ? 150 : split ? 98 : 120;
            if (width < 280) d=78;
            host.ColumnSpacing = large ? 30 : 10;
            host.MinHeight = large ? 154 : 123;
            leading.Width = new GridLength(d + (large ? 12 : 0));
            visual.Width = visual.Height = d;
            legend.Spacing = large ? 9 : split ? 3 : 6;
            if (balance != null && cash) balance.FontSize = large ? 40 : split ? 26 : 33;
            if (cash) mark.Width = mark.Height = Math.Min(78,d*.7);
            for (int i=0;i<count;i++)
            {
                double step = d * (count == 3 ? .211 : .26);
                var gauge = gauges[i];
                gauge.Width = gauge.Height = d - step * (count - i - 1);
                gauge.Set(windows[i].DisplayPercent,"","",tones[i], d * (count == 3 ? .071 : .089));
            }
            foreach (var (row,value,time,heading) in layoutRows)
            {
                row.ColumnDefinitions[1].Width = new GridLength(mixed ? 89 : large ? 61 : 51);
                row.ColumnDefinitions[2].Width = new GridLength(split ? 0 : large ? 97 : 84);
                row.ColumnSpacing = split ? 2 : 6;
                time.Visibility = split && heading ? Visibility.Collapsed : Visibility.Visible;
                Grid.SetRow(time,split ? 1 : 0);
                Grid.SetColumn(time,split ? 0 : 2);
                Grid.SetColumnSpan(time,split ? 2 : 1);
                if (!heading)
                {
                    value.FontSize = mixed ? 14 : large ? 21 : split ? 16 : 18;
                    time.FontSize = large ? 14 : 12;
                    if (split && time.Text == "—") time.Visibility = Visibility.Collapsed;
                }
            }
        }
        Arrange(400);
        host.SizeChanged += (_,args) => { if (args.NewSize.Width != args.PreviousSize.Width) Arrange(args.NewSize.Width); };
        return host;
    }
}
