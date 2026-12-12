using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using CCMonitor.V4.Prototype.Controls;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Devices;

namespace CCMonitor.V4.Prototype.Pages;

public sealed partial class PerformancePage : Page
{
    private readonly CoreSysmonService _sysmonService = AppServices.Sysmon;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _isOnScreen;
    private int _tick;
    private bool _paused;

    /// <summary>可选的采样间隔（毫秒）。1 s 为实时档，其余对齐 C 版的 15/30/90 s 档位。</summary>
    private static readonly int[] RateOptionsMs = { 1000, 2000, 5000, 15000, 30000, 90000 };
    private int _rateMs = 1000;
    private bool _suppressRateEvent;
    private bool _sampling;
    private bool _refreshPending;
    private int _sampleVersion;

    public PerformancePage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        CpuHistory.Configure(54, 119, 232, percentage: true);
        NetUpHistory.Configure(17, 169, 157);
        DiskReadHistory.Configure(144, 116, 221);
        DiskWriteHistory.Configure(17, 169, 157);
        SubText.Text = Environment.OSVersion.Version.Build >= 22000 ? "本机 · Windows 11" : "本机 · Windows";
        MetricsRoot.SizeChanged += (_, e) => ArrangePage(e.NewSize.Width - 48);
        ArrangePage(1000);

        _timer.Tick += (_, _) =>
        {
            if (!_paused && _isOnScreen) _ = RefreshSampleAsync();
        };
        GpuCardsHost.CardHidden += _ =>
        {
            RestoreGpuLink.Visibility = Visibility.Visible;
            ApplyGraphics(_graphics);
        };
        BuildRateOptions();
        Loaded += (_, _) =>
        {
            if (_isOnScreen) return;
            _isOnScreen = true;
            PageScroll.ChangeView(null, 0d, null, true);
            BuildRateOptions();
            if (_paused) return;
            _timer.Start();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => { if (_isOnScreen && !_paused) _ = RefreshSampleAsync(force: true); });
        };
        Unloaded += (_, _) =>
        {
            _isOnScreen = false;
            _timer.Stop();
            _refreshPending = false;
            _sampleVersion++;
        };
    }

    private void OnRestoreGpuClick(object sender, RoutedEventArgs e)
    {
        GpuCardsHost.HiddenKeys.Clear();
        GpuCardsHost.Reset();
        RestoreGpuLink.Visibility = Visibility.Collapsed;
        _ = RefreshSampleAsync(force: true);
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseLabel.Text = _paused ? "继续" : "暂停";
        PauseIcon.Glyph = _paused ? "\uE768" : "\uE769";
        TrendStatus.Text = _paused ? "已暂停" : "实时采样";
        SamplingStatusText.Text = "●  " + TrendStatus.Text;
        SamplingStatusText.Foreground = TryBrush(_paused ? "TextSecondaryBrush" : "SuccessBrush");
        if (_paused)
        {
            _timer.Stop();
            _refreshPending = false;
            _sampleVersion++;
            return;
        }
        _timer.Start();
        _ = RefreshSampleAsync(force: true);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshSampleAsync(force: true);

    /// <summary>本页只从「设备」卡进入，提供显着的返回入口。</summary>
    private void OnBackToDevicesClick(object sender, RoutedEventArgs e)
        => MainWindow.Instance?.ShowPage("devices");

    private void ArrangePage(double width)
    {
        MetricPageLayout.Adapt(width, Headline, HeroBody, SummaryGrid, ActivityGrid, SamplerToolbar, SubText, HeroCharts, PrimaryNumber);
        SamplingStatusText.Visibility = width < 475 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>填充刷新速率选项，并恢复上次选择（持久化在 ui-settings.json）。</summary>
    private void BuildRateOptions()
    {
        _suppressRateEvent = true;
        try
        {
            RateBox.Items.Clear();
            foreach (var ms in RateOptionsMs)
            {
                RateBox.Items.Add(new ComboBoxItem { Content = FormatRate(ms), Tag = ms });
            }

            _rateMs = Math.Clamp(UiSettings.Current.PerformanceRefreshMs, 1000, 90000);
            var idx = Array.IndexOf(RateOptionsMs, _rateMs);
            if (idx < 0)
            {
                // 旧配置里的值不在预设档位：就近落入
                idx = 0;
                for (var i = 0; i < RateOptionsMs.Length; i++)
                {
                    if (RateOptionsMs[i] <= _rateMs) idx = i;
                }
                _rateMs = RateOptionsMs[idx];
            }
            RateBox.SelectedIndex = idx;
            ApplyRate(_rateMs);
        }
        finally
        {
            _suppressRateEvent = false;
        }
    }

    private static string FormatRate(int ms) => ms < 1000
        ? $"{ms} 毫秒"
        : ms % 1000 == 0
            ? $"{ms / 1000} 秒"
            : $"{ms / 1000.0:0.#} 秒";

    private void OnRateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRateEvent) return;
        if (RateBox.SelectedItem is not ComboBoxItem item || item.Tag is not int ms) return;

        _rateMs = ms;
        ApplyRate(ms);

        // 持久化：屏保/悬浮条与本页共用同一份 ui-settings.json
        var settings = UiSettings.Current;
        settings.PerformanceRefreshMs = ms;
        try { settings.Save(); } catch (Exception ex) { Program.Log("PerformancePage.OnRateChanged", ex); }
    }

    private void ApplyRate(int ms)
    {
        _timer.Interval = TimeSpan.FromMilliseconds(ms);
    }

    private async Task RefreshSampleAsync(bool force = false)
    {
        if (!_isOnScreen || App.IsExiting || (_paused && !force)) return;
        if (_sampling)
        {
            _refreshPending |= force;
            return;
        }
        _sampling = true;
        var version = _sampleVersion;
        var tick = _tick++;
        var wantTop = force || _rateMs >= 5000 || tick % 5 == 0;
        var wantHost = force || _rateMs > 1000 || tick % 2 == 0;
        try
        {
            ApplyCoreSample(_sysmonService.Sample());
            var (host, gpus, top, cores) = await Task.Run(() =>
            {
                var metrics = wantHost ? HostMetricsService.Sample(includeGpu: true) : null;
                var graphics = metrics is null ? null : LocalGpuProbe.Sample(metrics.MemTotalBytes);
                var processes = wantTop ? TopProcessService.Sample(2) : null;
                return (metrics, graphics, processes, HostMetricsService.SamplePerCoreCpu());
            });
            if (!_isOnScreen || App.IsExiting || version != _sampleVersion) return;
            if (host is not null && gpus is not null) ApplyHostSample(host, gpus);
            if (top is not null) ApplyTopProcesses(top);
            DrawCoreBars(cores);
        }
        catch (Exception ex)
        {
            Program.Log("PerformancePage.RefreshSample", ex);
        }
        finally
        {
            _sampling = false;
            if (_refreshPending)
            {
                _refreshPending = false;
                _ = RefreshSampleAsync(force: true);
            }
        }
    }

    private void ApplyCoreSample(SysStatsSnapshot s)
    {
        PrimaryCaption.Text = $"{Environment.ProcessorCount} 逻辑核";
        CpuHistory.Push(s.Cpu);
        CpuValueText.Text = s.Cpu < 0 ? "—" : $"{Math.Clamp(s.Cpu, 0, 100):0}%";
        MemValueText.Text = s.Mem < 0 ? "—" : $"{Math.Clamp(s.Mem, 0, 100):0}%";
        MetricPageLayout.Progress(MemTrack, MemFill, s.Mem);
    }

    private IReadOnlyList<GpuMetric> _graphics = Array.Empty<GpuMetric>();

    private void ApplyGraphics(IReadOnlyList<GpuMetric> graphics)
    {
        _graphics = graphics;
        GpuCardsHost.Update(graphics);
        var gpu = GpuCardsHost.PreferredVisibleGpu(graphics);
        var usage = gpu is null ? double.NaN : !double.IsFinite(gpu.GpuPercent) ? gpu.CudaPercent : gpu.GpuPercent;
        var memory = gpu is null ? double.NaN : gpu.IsIntegrated ? gpu.SharedPercent : gpu.MemPercent;
        GpuValueText.Text = double.IsFinite(usage) && usage >= 0 ? $"{usage:0}%" : "—";
        VramValueText.Text = double.IsFinite(memory) && memory >= 0 ? $"{memory:0}%" : "—";
        GpuDetails.Text = gpu?.Name ?? (graphics.Any(g => g.HasGpu) ? "已隐藏全部显卡" : "未检测到显卡");
        ToolTipService.SetToolTip(GpuDetails, GpuDetails.Text);
        VramDetails.Text = gpu is null ? "—" : gpu.IsIntegrated
            ? MetricPageLayout.Capacity(gpu.SharedUsedMb, gpu.SharedTotalMb)
            : MetricPageLayout.Capacity(gpu.MemUsedMb, gpu.MemTotalMb);
        MetricPageLayout.Progress(GpuTrack, GpuFill, usage);
        MetricPageLayout.Progress(VramTrack, VramFill, memory);
    }

    private void ApplyHostSample(HostMetrics m, IReadOnlyList<GpuMetric> graphics)
    {
        ThreadValueText.Text = m.Threads < 0 ? "—" : m.Threads.ToString("N0");
        FreqValueText.Text = m.CpuCurrentMhz == 0 ? "—" : $"{m.CpuCurrentMhz / 1000d:0.00} GHz";
        if (m.MemTotalBytes == 0)
        {
            MemDetails.Text = "—";
            MemAvailText.Text = "—";
        }
        else
        {
            var used = m.MemTotalBytes - Math.Min(m.MemAvailBytes, m.MemTotalBytes);
            MemDetails.Text = MetricPageLayout.Capacity(used / 1048576d, m.MemTotalBytes / 1048576d);
            MemAvailText.Text = FormatBytes(m.MemAvailBytes);
        }

        // 每张显卡一张卡：核显 3D + 虚拟显存，独显 3D / CUDA / VRAM / 温度
        ApplyGraphics(graphics);
        NetDownHistory.Push(m.NetDownBytesPerSec);
        NetUpHistory.Push(m.NetUpBytesPerSec);
        DiskReadHistory.Push(m.DiskReadBytesPerSec);
        DiskWriteHistory.Push(m.DiskWriteBytesPerSec);
        NetDownText.Text = FormatRate(m.NetDownBytesPerSec);
        NetUpText.Text = FormatRate(m.NetUpBytesPerSec);
        NetAdapterText.Text = string.IsNullOrWhiteSpace(m.NetAdapter) ? "—" : m.NetAdapter;
        ToolTipService.SetToolTip(NetAdapterText, NetAdapterText.Text);

        DiskReadText.Text = FormatRate(m.DiskReadBytesPerSec);
        DiskWriteText.Text = FormatRate(m.DiskWriteBytesPerSec);

        DiskStatusText.Text = DiskReadText.Text == "—" && DiskWriteText.Text == "—" ? "等待计数" : "读写速率";
        ThermalText.Text = double.IsNaN(m.ThermalCelsius) ? "—" : $"{m.ThermalCelsius:0.0} °C";


    }

    private void ApplyTopProcesses(IReadOnlyList<(string Name, double Percent)> top)
    {
        TopProcessText.Text = top.Count == 0
            ? "采样中…"
            : string.Join(" · ", top.Select(t => $"{t.Name} {t.Percent:0}%"));
    }

    private void DrawCoreBars(double[] values) => MetricPageLayout.Cores(CoreBarsHost, values);

    private static string FormatBytes(ulong bytes)
    {
        const double kb = 1024d, mb = kb * 1024, gb = mb * 1024;
        if (bytes >= gb) return $"{bytes / gb:0.0} GB";
        if (bytes >= mb) return $"{bytes / mb:0} MB";
        if (bytes >= kb) return $"{bytes / kb:0} KB";
        return $"{bytes} B";
    }

    private static string FormatRate(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || bytesPerSecond < 0) return "—";
        const double kb = 1024d, mb = kb * 1024;
        if (bytesPerSecond >= mb) return $"{bytesPerSecond / mb:0.0} MB/s";
        if (bytesPerSecond >= kb) return $"{bytesPerSecond / kb:0.0} KB/s";
        return $"{bytesPerSecond:0} B/s";
    }

    private static Brush? TryBrush(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b) return b;
        }
        catch
        {
            // ignore
        }
        return null;
    }
}
