using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using WinRT.Interop;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Full-screen saver: a quiet 1120x720 composition scaled to the screen.
/// Clock + date top-left, one row of four metrics (CPU / RAM / CUDA / VRAM),
/// quota column on the right (provider, remaining %, reset countdown).
/// No history chart, no vertical rule — the spare version of the v2 layout.
/// Any key or click closes it.
/// </summary>
public static class SaverOverlayWindow
{
    private const double DesignW = 1120;
    private const double DesignH = 720;

    private const double ClockX = 64, ClockY = 64;
    private const double DateX = 68, DateY = 200;
    private const double GridX0 = 64, GridDX = 124, GridY0 = 286;
    private const double HintX = 64, HintY = 640;
    private const double RightX = 636, RightW = 424;
    private const double TitleY = 68, NameY = 108, RowPitch = 28, BlockGap = 26;
    private const double LabelW = 64, TrackX = 708, TrackW = 190;
    private const double ValueX = 906, ResetX = 984;

    private static Window? _window;
    private static DispatcherTimer? _ticker;
    private static DispatcherTimer? _autoClose;

    private static FrameworkElement? _canvas;
    private static TextBlock? _clock;
    private static TextBlock? _date;
    private static readonly TextBlock[] MetricValues = new TextBlock[4];
    private static StackPanel? _providers;
    private static bool _providerRefreshInFlight;
    private static DateTime _lastProviderRefresh = DateTime.MinValue;

    private static readonly Color Ink = Color.FromArgb(0xFF, 0xF2, 0xF5, 0xF8);
    private static readonly Color Dim = Color.FromArgb(0xFF, 0x93, 0x9D, 0xAB);
    private static readonly Color Faint = Color.FromArgb(0xFF, 0x5E, 0x68, 0x76);
    private static readonly Color Accent = Color.FromArgb(0xFF, 0x54, 0xC8, 0xC0);

    public static bool IsOpen => _window is not null;

    /// <param name="previewSeconds">When &gt; 0 the overlay closes itself after this many seconds.</param>
    public static void Show(int previewSeconds = 0)
    {
        if (_window is not null)
        {
            _window.Activate();
            return;
        }

        try
        {
            var window = new Window { Title = "CCMonitor 屏保" };
            BuildContent();
            window.Content = _canvas;

            window.Closed += (_, _) =>
            {
                _ticker?.Stop();
                _autoClose?.Stop();
                _ticker = null;
                _autoClose = null;
                _canvas = null;
                _clock = null;
                _date = null;
                _providers = null;
                Array.Clear(MetricValues, 0, MetricValues.Length);
                _window = null;
                _providerRefreshInFlight = false;
                _lastProviderRefresh = DateTime.MinValue;
            };

            _window = window;
            window.Activate();

            var appWindow = AppWindow.GetFromWindowId(
                Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(window)));

            var presenter = OverlappedPresenter.Create();
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            appWindow.SetPresenter(presenter);
            appWindow.IsShownInSwitchers = false;

            var display = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
            var bounds = display.OuterBounds;
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));

            SetForegroundWindow(WindowNative.GetWindowHandle(window));
            if (_canvas is { } root)
            {
                root.KeyDown += (_, _) => Close();
                root.PointerPressed += (_, _) => Close();
                root.Focus(FocusState.Programmatic);
            }

            Tick();
            _ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _ticker.Tick += (_, _) => Tick();
            _ticker.Start();

            if (previewSeconds > 0)
            {
                _autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(previewSeconds) };
                _autoClose.Tick += (_, _) => Close();
                _autoClose.Start();
            }

            Program.Log($"SaverOverlayWindow: opened preview={previewSeconds}");
        }
        catch (Exception ex)
        {
            Program.Log("SaverOverlayWindow.Show", ex);
            _window = null;
        }
    }

    public static void Close()
    {
        try
        {
            _window?.Close();
        }
        catch (Exception ex)
        {
            Program.Log("SaverOverlayWindow.Close", ex);
        }
        finally
        {
            _window = null;
        }
    }

    // --------------------------- composition ---------------------------

    private static TextBlock Label(string value, double size, Color color, bool light = false)
    {
        return new TextBlock
        {
            Text = value,
            FontSize = size,
            FontFamily = new FontFamily(light ? "Segoe UI Light" : "Microsoft YaHei UI"),
            FontWeight = light ? Microsoft.UI.Text.FontWeights.Light : Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(color),
        };
    }

    private static void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
    }

    private static void BuildContent()
    {
        var canvas = new Canvas
        {
            Width = DesignW,
            Height = DesignH,
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x0A, 0x0A, 0x0C)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsTabStop = true,
        };

        var settings = UiSettings.Current;

        if (settings.SaverShowClock)
        {
            _clock = Label("--:--", 84, Ink, light: true);
            Place(_clock, ClockX, ClockY);
            canvas.Children.Add(_clock);

            _date = Label("—", 17, Dim);
            Place(_date, DateX, DateY);
            canvas.Children.Add(_date);
        }

        if (settings.SaverShowMetrics)
        {
            string[] labels = { "CPU", "内存", "CUDA", "显存" };
            for (int i = 0; i < 4; i++)
            {
                var label = Label(labels[i], 12, Faint);
                Place(label, GridX0 + i * GridDX, GridY0);
                canvas.Children.Add(label);

                var value = Label("—", 28, Ink);
                Place(value, GridX0 + i * GridDX, GridY0 + 22);
                MetricValues[i] = value;
                canvas.Children.Add(value);
            }
        }

        var hint = Label("按任意键或点击退出", 12, Faint);
        Place(hint, HintX, HintY);
        canvas.Children.Add(hint);

        if (settings.SaverShowQuota)
        {
            var rightTitle = Label("配额监控 · 剩余比例", 13, Dim);
            Place(rightTitle, RightX, TitleY);
            canvas.Children.Add(rightTitle);

            _providers = new StackPanel { Width = RightW, Spacing = 0 };
            Place(_providers, RightX, NameY);
            canvas.Children.Add(_providers);
        }

        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x0A, 0x0A, 0x0C)),
        };
        root.Children.Add(canvas);
        root.SizeChanged += (_, e) =>
        {
            var scale = Math.Min(e.NewSize.Width / DesignW, e.NewSize.Height / DesignH);
            canvas.RenderTransformOrigin = new Point(0.5, 0.5);
            var s = scale <= 0 ? 1 : scale;
            canvas.RenderTransform = new ScaleTransform { ScaleX = s, ScaleY = s };
        };
        _canvas = root;

        Canvas.SetLeft(canvas, 0);
    }

    private static void Tick()
    {
        var now = DateTime.Now;
        if (_clock is not null) _clock.Text = now.ToString("HH:mm");
        if (_date is not null) _date.Text = $"{now:yyyy年M月d日} {Weekday(now)}";

        try
        {
            var sys = AppServices.Sysmon.Sample();
            var host = HostMetricsService.Sample();

            if (MetricValues[0] is { } cpu) cpu.Text = sys.Cpu < 0 ? "—" : $"{sys.Cpu:0}%";
            if (MetricValues[1] is { } mem) mem.Text = sys.Mem < 0 ? "—" : $"{sys.Mem:0}%";
            if (MetricValues[2] is { } gpu)
                gpu.Text = HostMetrics.HasNvidia && !double.IsNaN(host.GpuPercent) ? $"{host.GpuPercent:0}%" : "—";
            if (MetricValues[3] is { } vram) vram.Text = "—";

            // 供应商排行每 5 秒刷新一次即可；以前每秒同步 GetOverview，
            // 屏保预览会被网络查询卡住。现在后台取样，UI 只贴结果。
            if ((now - _lastProviderRefresh).TotalSeconds >= 5)
            {
                _lastProviderRefresh = now;
                _ = RefreshProvidersAsync();
            }
        }
        catch (Exception ex)
        {
            Program.Log("SaverOverlayWindow.Tick", ex);
        }
    }

    private static async Task RefreshProvidersAsync()
    {
        if (_providers is null || _providerRefreshInFlight) return;
        _providerRefreshInFlight = true;
        try
        {
            var snap = await Task.Run(() => new CoreQueryService().GetOverview());
            if (_providers is null) return;
            RenderProviders(snap);
        }
        catch (Exception ex)
        {
            Program.Log("SaverOverlayWindow.RefreshProviders", ex);
        }
        finally
        {
            _providerRefreshInFlight = false;
        }
    }

    private static void RenderProviders(OverviewSnapshot snap)
    {
        if (_providers is null) return;
        _providers.Children.Clear();

        if (snap.Providers.Count == 0)
        {
            _providers.Children.Add(Label("暂无供应商", 13, Faint));
            return;
        }

        foreach (var provider in snap.Providers.Take(5))
        {
            var block = new StackPanel { Spacing = 0 };
            block.Children.Add(Label(provider.Name, 17, Ink));

            if (!provider.Enabled)
            {
                block.Children.Add(Label("已停用", 12, Faint));
            }
            else if (!provider.HasCredentials)
            {
                block.Children.Add(Label("未配置凭据", 12, Faint));
            }
            else if (provider.Windows.Count == 0)
            {
                block.Children.Add(Label(provider.IsPending ? "正在查询…" : provider.IsError ? "查询失败" : "暂无数据", 12, Faint));
            }
            else
            {
                var ordered = provider.Windows
                    .Select((w, i) => (w, i))
                    .OrderBy(x => QuotaLevels.Rank(x.w.Level))
                    .ThenBy(x => x.i)
                    .Select(x => x.w);
                foreach (var window in ordered.Take(4))
                {
                    block.Children.Add(BuildQuotaRow(window));
                }
            }

            var spacer = new Border { Height = BlockGap };
            block.Children.Add(spacer);
            _providers.Children.Add(block);
        }
    }

    private static FrameworkElement BuildQuotaRow(WindowSnapshot window)
    {
        var row = new Grid { Height = RowPitch };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LabelW) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TrackX - LabelW) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TrackW) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ValueX - TrackX - TrackW) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ResetX - ValueX) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = Label(QuotaLevels.Label(window.Level), 12, Dim);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 0);
        row.Children.Add(label);

        // Balance providers (DeepSeek) show the amount, not a percentage — the
        // v2 saver prints the money figure on the same row (saver_render.c).
        if (QuotaLevels.IsBalance(window.Level))
        {
            var amount = Label(string.IsNullOrWhiteSpace(window.Extra) ? "—" : window.Extra.Trim(), 12.5,
                Color.FromArgb(0xFF, 0x3F, 0x8F, 0x5F));
            amount.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(amount, 2);
            Grid.SetColumnSpan(amount, 3);
            row.Children.Add(amount);
            return row;
        }

        double remaining = double.IsFinite(window.UsedPercent) ? Math.Clamp(100 - window.UsedPercent, 0, 100) : 0;
        double used = double.IsFinite(window.UsedPercent) ? Math.Clamp(window.UsedPercent, 0, 100) : 0;
        bool showUsed = window.ShowUsed;
        double display = showUsed ? used : remaining;
        var track = new ProgressBar
        {
            Value = display,
            Height = 4,
            CornerRadius = new CornerRadius(4),
            Foreground = new SolidColorBrush(showUsed
                ? (used >= 90 ? Color.FromArgb(0xFF, 0xE4, 0x56, 0x4F)
                    : used >= 70 ? Color.FromArgb(0xFF, 0xE0, 0xA2, 0x3C) : Accent)
                : (remaining <= 10 ? Color.FromArgb(0xFF, 0xE4, 0x56, 0x4F)
                    : remaining <= 30 ? Color.FromArgb(0xFF, 0xE0, 0xA2, 0x3C) : Accent)),
            Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(track, 2);
        row.Children.Add(track);

        var value = Label(double.IsFinite(window.UsedPercent) ? $"{display:0}%" : "—", 12.5, Ink);
        value.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(value, 3);
        row.Children.Add(value);

        var reset = Label(FormatReset(window.ResetMs), 11.5, Faint);
        reset.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(reset, 4);
        row.Children.Add(reset);

        return row;
    }

    private static string FormatLevel(string level) => QuotaLevels.Label(level);

    private static string FormatReset(long resetMs)
    {
        if (resetMs <= 0) return "—";
        var span = TimeSpan.FromMilliseconds(resetMs);
        if (span.TotalHours >= 24) return $"{(int)span.TotalDays}天{span.Hours}h";
        if (span.TotalMinutes >= 60) return $"{(int)span.TotalHours}h{span.Minutes}m";
        return $"{Math.Max(1, (int)span.TotalMinutes)}m";
    }

    private static string Weekday(DateTime value) => value.DayOfWeek switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}






