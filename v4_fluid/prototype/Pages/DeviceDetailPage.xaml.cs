using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

using CCMonitor.V4.Prototype.Controls;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Devices;

namespace CCMonitor.V4.Prototype.Pages;

/// <summary>独显趋势优先展示，下方保留每张显卡和逻辑核的完整读数。</summary>
public sealed partial class DeviceDetailPage : Page
{

    /// <summary>由设备卡点击时写入，页面由 Activator 创建，不能走导航参数。</summary>
    public static string PendingDeviceId { get; set; } = string.Empty;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DeviceEntry? _device;
    private long? _lastAttempt;
    private bool _sampling;
    private bool _active;
    private int _loadVersion;
    private bool _initializingRate = true;

    private IReadOnlyList<GpuMetric> _graphics = Array.Empty<GpuMetric>();

    public DeviceDetailPage()
    {
        InitializeComponent();
        CpuHistory.Configure(54, 119, 232, percentage: true);
        LoadHistory.Configure(17, 169, 157);
        NetUpHistory.Configure(17, 169, 157);
        DiskReadHistory.Configure(144, 116, 221);
        DiskWriteHistory.Configure(17, 169, 157);
        MetricsRoot.SizeChanged += (_, e) => ArrangePage(e.NewSize.Width - 48);
        ArrangePage(1000);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _timer.Tick += OnTick;
        GpuCardsHost.CardHidden += OnGpuCardHidden;

    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_active) return;
        _active = true;
        PageScroll.ChangeView(null, 0d, null, true);

        var device = string.IsNullOrEmpty(PendingDeviceId)
            ? DeviceStore.All.FirstOrDefault(d => d.Kind is DeviceKind.Ubuntu or DeviceKind.FnOS)
            : DeviceStore.Get(PendingDeviceId);
        if (!ReferenceEquals(_device, device))
        {
            GpuCardsHost.Reset();
            _graphics = Array.Empty<GpuMetric>();
            CpuHistory.Clear();
            ResetGpu("等待显卡采样");
            Apply(new DeviceSnapshot { Online = true, GpuUnknown = true });
        }
        _device = device;
        RateBox.IsEnabled = device is not null;
        if (device is null)
        {
            NameText.Text = "设备不存在";
            SubText.Text = "回到设备页重新添加";
            RestoreGpuLink.Visibility = Visibility.Collapsed;
            return;
        }

        NameText.Text = device.Name;
        ToolTipService.SetToolTip(NameText, device.Name);
        SubText.Text = DeviceIcons.KindLabel(device.Kind);
        ToolTipService.SetToolTip(SubText, device.Target);

        _initializingRate = true;
        BuildRateBox(device.RefreshSeconds);
        _initializingRate = false;

        // 恢复被删掉的显卡卡（事件只在构造里订阅一次，页面是缓存复用的，不能每次 Loaded 都 +=）
        GpuCardsHost.HiddenKeys.Clear();
        foreach (var key in device.HiddenGpus) GpuCardsHost.HiddenKeys.Add(key);
        RestoreGpuLink.Visibility = device.HiddenGpus.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _timer.Start();
        await SampleAsync();
    }

    /// <summary>在显卡卡上点 ×：把这张卡的 key 写进设备台账，退出再进来仍然隐藏。</summary>
    private void OnGpuCardHidden(string hiddenKey)
    {
        var device = _device;
        if (device is null) return;
        var current = DeviceStore.Get(device.Id);
        if (current is null) return;
        if (!current.HiddenGpus.Contains(hiddenKey))
        {
            var keys = new List<string>(current.HiddenGpus) { hiddenKey };
            if (!DeviceStore.SetHiddenGpus(current.Id, keys))
            {
                GpuCardsHost.HiddenKeys.Remove(hiddenKey);
                GpuCardsHost.Reset();
                ErrorText.Text = "无法保存显卡显示设置，请检查设备清单的写入权限。";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
        }
        RestoreGpuLink.Visibility = Visibility.Visible;
        ApplyGraphics(_graphics);
    }

    private void OnRestoreGpuClick(object sender, RoutedEventArgs e)
    {
        if (_device is null) return;
        if (!DeviceStore.SetHiddenGpus(_device.Id, new List<string>()))
        {
            ErrorText.Text = "无法恢复显卡显示设置，请检查设备清单的写入权限。";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        GpuCardsHost.HiddenKeys.Clear();
        GpuCardsHost.Reset();
        RestoreGpuLink.Visibility = Visibility.Collapsed;
        ApplyGraphics(_graphics);
        OnRefreshClick(sender, e);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _active = false;
        _timer.Stop();
        _loadVersion++;
        _sampling = false;
        _lastAttempt = null;
    }

    private void BuildRateBox(int seconds)
    {
        RateBox.Items.Clear();
        var options = new[] { 3, 5, 10, 15, 30, 60, 300, seconds }.Distinct().OrderBy(value => value).ToArray();
        foreach (var value in options)
        {
            RateBox.Items.Add(new ComboBoxItem { Content = $"{value} 秒", Tag = value });
        }
        RateBox.SelectedIndex = Array.IndexOf(options, seconds);
    }

    private void OnRateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingRate || _device is null) return;
        if (RateBox.SelectedItem is not ComboBoxItem item || item.Tag is not int seconds) return;
        if (!DeviceStore.SetRefresh(_device.Id, seconds))
        {
            _initializingRate = true;
            try { BuildRateBox(_device.RefreshSeconds); }
            finally { _initializingRate = false; }
            ErrorText.Text = "无法保存采样间隔，请检查设备清单的写入权限。";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        _lastAttempt = null;
    }

    private async void OnTick(object? sender, object e)
    {
        if (!_active || _device is null || _sampling) return;
        if (_lastAttempt is long at && Environment.TickCount64 - at < _device.RefreshSeconds * 1000L) return;
        await SampleAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await SampleAsync();

    private void OnBackClick(object sender, RoutedEventArgs e)
        => CCMonitor.V4.Prototype.MainWindow.Instance?.ShowPage("devices");

    private async Task SampleAsync()
    {
        if (!_active || _device is null || _sampling) return;
        var loadVersion = _loadVersion;
        _sampling = true;
        try
        {
            var snapshot = await DeviceProbeService.SampleAsync(_device);
            if (!_active || App.IsExiting || snapshot is null || loadVersion != _loadVersion) return;
            _lastAttempt = Environment.TickCount64;
            Apply(snapshot);
        }
        catch (Exception ex)
        {
            Program.Log("DeviceDetailPage.Sample", ex);
        }
        finally
        {
            if (loadVersion == _loadVersion) _sampling = false;
        }
    }

    private void ArrangePage(double width)
    {
        MetricPageLayout.Adapt(width, Headline, HeroBody, SummaryGrid, ActivityGrid, SamplerToolbar, SubText, HeroCharts, PrimaryNumber);
    }

    private static string Pct(double value) => !double.IsFinite(value) || value < 0 ? "—" : $"{Math.Clamp(value, 0, 100):0}%";
    private static string Load(double value) => !double.IsFinite(value) || value < 0 ? "—" : $"{value:0.##}";

    private void ResetGpu(string reason)
    {
        GpuValueText.Text = "—";
        GpuCapacity.Text = reason;
        ToolTipService.SetToolTip(GpuValueText,null);
        MetricPageLayout.Progress(GpuMemTrack, GpuMemFill, double.NaN);
    }

    private void ApplyGraphics(IReadOnlyList<GpuMetric> graphics)
    {
        _graphics = graphics;
        GpuCardsHost.Update(graphics);
        var gpu = GpuCardsHost.PreferredVisibleGpu(graphics);
        if (gpu is null)
        {
            ResetGpu(graphics.Any(g => g.HasGpu) ? "已隐藏全部显卡" : "未检测到显卡");
            return;
        }
        var utilization = double.IsFinite(gpu.GpuPercent) ? gpu.GpuPercent : gpu.CudaPercent;
        var mem = gpu.IsIntegrated ? gpu.SharedPercent : gpu.MemPercent;
        GpuValueText.Text = Pct(utilization);
        ToolTipService.SetToolTip(GpuValueText,gpu.Name);
        GpuCapacity.Text = gpu.IsIntegrated
            ? "共享显存 " + MetricPageLayout.Capacity(gpu.SharedUsedMb, gpu.SharedTotalMb)
            : "显存 " + MetricPageLayout.Capacity(gpu.MemUsedMb, gpu.MemTotalMb);
        MetricPageLayout.Progress(GpuMemTrack, GpuMemFill, mem);
    }

    private void Apply(DeviceSnapshot s)
    {
        ErrorText.Visibility = s.Online ? Visibility.Collapsed : Visibility.Visible;
        if (!s.Online)
        {
            ErrorText.Text = "连接失败：" + FirstLine(s.Error);
            TrendStatus.Text = "离线 · 上次读数";
            return;
        }
        TrendStatus.Text = double.IsFinite(s.CpuPercent) ? "实时采样" : "等待采样";
        if (!s.GpuUnknown) ApplyGraphics(s.Gpus);
        var os = string.IsNullOrWhiteSpace(s.OsName) ? (_device is null ? "—" : DeviceIcons.KindLabel(_device.Kind)) : s.OsName;
        SubText.Text = string.IsNullOrWhiteSpace(s.Uptime) ? os : $"{os} · 运行 {s.Uptime}";
        CpuValueText.Text = Pct(s.CpuPercent);
        var cores = s.Cores > 0 ? $"{s.Cores} 逻辑核" : "逻辑核未知";
        PrimaryCaption.Text = cores;
        TemperatureText.Text = double.IsFinite(s.CpuTempC) ? $"{s.CpuTempC:0} °C" : "—";
        CpuLoadText.Text = Load(s.Load1);
        if (double.IsFinite(s.CpuPercent)) CpuHistory.Push(s.CpuPercent);
        MetricPageLayout.Cores(CoreBarsHost, s.CorePercents);
        MemValueText.Text = Pct(s.MemPercent);
        MemDetails.Text = MetricPageLayout.Capacity(s.MemUsedBytes / 1048576d, s.MemTotalBytes / 1048576d);
        MetricPageLayout.Progress(MemTrack, MemFill, s.MemPercent);
        MemAvailText.Text = s.MemTotalBytes > 0 && s.MemTotalBytes >= s.MemUsedBytes
            ? FormatBytes(s.MemTotalBytes - s.MemUsedBytes) : "—";
        LoadValueText.Text = Load(s.Load1);
        LoadDetails.Text = $"5 分钟 {Load(s.Load5)}    15 分钟 {Load(s.Load15)}";
        LoadHistory.Push(s.Load1);

        NetDownHistory.Push(s.NetDownBps);
        NetUpHistory.Push(s.NetUpBps);
        DiskReadHistory.Push(s.DiskReadBps);
        DiskWriteHistory.Push(s.DiskWriteBps);
        NetDownText.Text = FormatRate(s.NetDownBps);
        NetUpText.Text = FormatRate(s.NetUpBps);
        NetAdapterText.Text = string.IsNullOrWhiteSpace(s.NetInterface) ? "—" : s.NetInterface;
        UptimeText.Text = string.IsNullOrWhiteSpace(s.Uptime) ? "—" : s.Uptime;
        DiskReadText.Text = FormatRate(s.DiskReadBps);
        DiskWriteText.Text = FormatRate(s.DiskWriteBps);
        DiskStatusText.Text = DiskReadText.Text == "—" && DiskWriteText.Text == "—" ? "等待计数" : "读写速率";
        TopProcessText.Text = s.TopProcesses.Length > 0 ? string.Join(" · ", s.TopProcesses) : "—";
    }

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

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "未知错误";
        var line = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n')[0].Trim();
        return line.Length > 160 ? line[..160] + "…" : line;
    }

}
