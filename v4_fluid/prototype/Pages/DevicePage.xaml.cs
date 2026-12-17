using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

using CCMonitor.V4.Prototype.Controls;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Devices;

namespace CCMonitor.V4.Prototype.Pages;

/// <summary>
/// 设备性能总览：速览卡只保留「是谁 + 在线状态 + 四个百分比」，
/// 左右两栏各占一半，细节（每张显卡、内存、磁盘）全部放进详情页。
/// </summary>
public sealed partial class DevicePage : Page
{
    private static readonly int[] RefreshOptions = { 3, 5, 10, 15, 30, 60, 300 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<DeviceCardView> _cards = new();
    private bool _active;
    private int _loadVersion;

    public DevicePage()
    {
        InitializeComponent();
        Header.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 605;
            Grid.SetRow(Actions, compact ? 1 : 0);
            Grid.SetColumn(Actions, compact ? 0 : 1);
            Grid.SetColumnSpan(Actions, compact ? 2 : 1);
            Actions.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _timer.Tick += OnTick;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_active) return;
        _active = true;
        // 页面实例是缓存复用的：设备可能在别处加过/删过，台账和卡片对不上就重建
        if (_cards.Count == 0 || !SameDevices()) Rebuild();
        _timer.Start();
        DispatcherQueue.TryEnqueue(() => PageScroll.ChangeView(null, 0, null, true));
        _ = RefreshAllAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _active = false;
        _loadVersion++;
        _timer.Stop();
    }

    private void OnTick(object? sender, object e)
    {
        if (!_active) return;
        var now = Environment.TickCount64;
        foreach (var card in _cards)
        {
            if (card.Sampling) continue;
            if (card.LastAttempt is long at && now - at < card.Device.RefreshSeconds * 1000L) continue;
            _ = SampleCardAsync(card);
        }
    }

    /// <summary>当前卡片顺序与设备台账是否一致（新增/删除/改顺序后需要重建）。</summary>
    private bool SameDevices()
    {
        var devices = DeviceStore.All;
        if (devices.Count != _cards.Count) return false;
        for (var i = 0; i < devices.Count; i++)
        {
            var card = _cards[i];
            if (!ReferenceEquals(devices[i], card.Device)) return false;

            // 详情页可能改过刷新间隔：同步台账值，免得两页各记一份
            var seconds = devices[i].RefreshSeconds;
            if (card.IntervalBox.SelectedItem is not ComboBoxItem choice || !Equals(choice.Tag, seconds))
            {
                SetIntervalOptions(card.IntervalBox, seconds);
            }
        }
        return true;
    }

    private void Rebuild()
    {
        CardsHost.Children.Clear();
        _cards.Clear();

        var devices = DeviceStore.All;

        foreach (var device in devices)
        {
            CardsHost.Children.Add(BuildCard(device, out var view));
            _cards.Add(view);
        }
        ArrangeCards(CardsHost.ActualWidth);

        EmptyStateCard.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary();
    }

    private void OnCardsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if ((e.PreviousSize.Width < MetricCardLayout.TwoColumnWidth) != (e.NewSize.Width < MetricCardLayout.TwoColumnWidth))
            ArrangeCards(e.NewSize.Width);
    }

    // 只移动已有卡片。缩放窗口不会重建控件或重启采样。
    private void ArrangeCards(double width)
    {
        var columns = width < MetricCardLayout.TwoColumnWidth ? 1 : 2;
        CardsHost.ColumnDefinitions.Clear();
        CardsHost.RowDefinitions.Clear();
        CardsHost.ColumnSpacing = columns == 2 ? 20 : 0;
        for (var i = 0; i < columns; i++)
            CardsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < _cards.Count; i++)
        {
            if (i % columns == 0) CardsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_cards[i].Root, i / columns);
            Grid.SetColumn(_cards[i].Root, i % columns);
        }
    }

    private void UpdateSummary()
    {
        if (DeviceStore.LoadFailed)
        {
            SubtitleText.Text = "设备清单无法读取，已保留原文件。请检查文件或从备份恢复。";
            return;
        }
        var online = _cards.Count(c => c.Snapshot?.Online == true);
        SubtitleText.Text = _cards.Count == 0
            ? "跨设备性能监控 · SSH 与本机指标"
            : $"{_cards.Count} 台设备 · {online} 台在线";
    }

    private async Task RefreshAllAsync()
    {
        await Task.WhenAll(_cards.Select(c => SampleCardAsync(c)).ToArray());
        if (_active) UpdateSummary();
    }

    private async void OnRefreshAllClick(object sender, RoutedEventArgs e)
    {
        await Task.WhenAll(_cards.Select(c => SampleCardAsync(c, manual: true)).ToArray());
    }

    private static void SetIntervalOptions(ComboBox box, int current)
    {
        box.Items.Clear();
        var options = RefreshOptions.Contains(current)
            ? RefreshOptions
            : RefreshOptions.Append(current).OrderBy(value => value).ToArray();
        foreach (var seconds in options)
        {
            box.Items.Add(new ComboBoxItem { Content = $"{seconds} 秒", Tag = seconds });
        }
        box.SelectedIndex = Array.IndexOf(options, current);
    }

    private FrameworkElement BuildCard(DeviceEntry device, out DeviceCardView view)
    {
        var card = new DeviceCardView { Device = device };

        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var iconKey = device.Kind switch
        {
            DeviceKind.Windows => "PcMark",
            DeviceKind.OpenWrt => "GatewayMark",
            DeviceKind.FnOS => "StorageMark",
            _ => "ServerMark",
        };
        header.Children.Add(new Border
        {
            Width = 46, Height = 46, CornerRadius = new CornerRadius(12),
            Background = GetBrush("AccentSoftBrush"), VerticalAlignment = VerticalAlignment.Center,
            Child = (UIElement)((DataTemplate)Resources[iconKey]).LoadContent()
        });

        var titleSp = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        titleSp.Children.Add(new TextBlock
        {
            Text = device.Name,
            Style = GetStyle("SectionTitle"),
            FontSize = 20,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var subtitle = new TextBlock
        {
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        subtitle.Text = BuildSubtitle(device, null);
        titleSp.Children.Add(subtitle);
        Grid.SetColumn(titleSp, 1);
        header.Children.Add(titleSp);
        card.Subtitle = subtitle;

        var interval = new ComboBox
        {
            FontSize = 14,
            MinHeight = 36,
            MinWidth = 0,
            Width = 94,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(interval, $"{device.Name} 采样间隔");
        SetIntervalOptions(interval, device.RefreshSeconds);
        interval.SelectionChanged += (s, _) =>
        {
            if (s is not ComboBox combo || combo.SelectedItem is not ComboBoxItem item) return;
            if (item.Tag is not int seconds || card.Device.RefreshSeconds == seconds) return;
            if (!DeviceStore.SetRefresh(card.Device.Id, seconds))
            {
                SetIntervalOptions(combo, card.Device.RefreshSeconds);
                SubtitleText.Text = "无法保存采样间隔，请检查设备清单的写入权限。";
                return;
            }
            card.LastAttempt = null;
        };
        ToolTipService.SetToolTip(interval, "这台设备的采样间隔（互不影响）");
        card.IntervalBox = interval;
        Grid.SetColumn(interval, 2);
        header.Children.Add(interval);
        header.VerticalAlignment = VerticalAlignment.Top;
        header.HorizontalAlignment = HorizontalAlignment.Stretch;

        // Four independent native gauges keep the quick comparison readable at
        // both card widths; unknown readings remain an empty track with a dash.
        var cellsGrid = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var labels = device.Kind == DeviceKind.OpenWrt ? new[] { "CPU", "内存", "温度", "在线设备" } : new[] { "CPU", "内存", "GPU", "显存" };
        var cells = new MistGauge[4];
        for (var i = 0; i < labels.Length; i++)
        {
            cellsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var cellStack = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
            var cell = new MistGauge { Width = 96, Height = 96, HorizontalAlignment = HorizontalAlignment.Center };
            cell.Set(double.NaN, "—", string.Empty, MetricColor(i), 8);
            cellStack.Children.Add(new Viewbox { Stretch = Stretch.Uniform, MaxWidth = 96, MaxHeight = 96, Child = cell });
            cellStack.Children.Add(new TextBlock { Text = labels[i], Style = GetStyle("Caption"), FontSize = 14, Foreground = GetBrush("TextSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            Grid.SetColumn(cellStack, i);
            cellsGrid.Children.Add(cellStack);
            cells[i] = cell;
        }
        var readings = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 16, 0, 16) };
        readings.Children.Add(cellsGrid);
        Grid.SetRow(readings, 1);
        body.Children.Add(readings);
        body.Children.Add(header);

        card.CpuCell = cells[0];
        card.MemCell = cells[1];
        card.GpuCell = cells[2];
        card.VramCell = cells[3];

        var footer = new Grid
        {
            ColumnSpacing = 8, Padding = new Thickness(0, 20, 0, 0),
            BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = GetBrush("DividerBrush")
        };
        Grid.SetRow(footer, 2);
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var statusRow = new Grid { ColumnSpacing = 16, VerticalAlignment = VerticalAlignment.Center };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var dotAndLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var pill = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = GetBrush("TrackBrush"), VerticalAlignment = VerticalAlignment.Center };
        var pillText = new TextBlock { Style = GetStyle("Caption"), FontSize = 14, Text = "待采样", Foreground = GetBrush("TextSecondaryBrush") };
        dotAndLabel.Children.Add(pill);
        dotAndLabel.Children.Add(pillText);
        statusRow.Children.Add(dotAndLabel);
        card.StatusPill = pill;
        card.StatusText = pillText;

        card.UpdatedText = new TextBlock
        {
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Text = "尚未采样", TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14,
        };
        Grid.SetColumn(card.UpdatedText, 1);
        statusRow.Children.Add(card.UpdatedText);

        card.ErrorLine = new TextBlock
        {
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("DangerBrush"),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 4, 16, 0),
        };
        // 失败详情独占一行，不挤掉时间和末尾的编辑、刷新、删除入口。
        readings.Children.Add(card.ErrorLine);
        footer.Children.Add(statusRow);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var detail = new HyperlinkButton { Content = "详情", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = GetBrush("AccentBrush"), Padding = new Thickness(4, 0, 4, 0) };
        detail.Click += (_, _) => Navigate(card.Device);
        actions.Children.Add(detail);
        var edit = new HyperlinkButton { Content = "编辑", FontSize = 14, Foreground = GetBrush("TextSecondaryBrush"), Padding = new Thickness(4, 0, 4, 0) };
        edit.Click += async (_, _) => await ShowDeviceDialogAsync(card.Device);
        actions.Children.Add(edit);
        var refresh = IconButton("\uE72C", "刷新此设备");
        refresh.Click += async (_, _) => await SampleCardAsync(card, true);
        actions.Children.Add(refresh);
        var more = IconButton("\uE712", "更多操作");
        var menu = new MenuFlyout();
        var remove = new MenuFlyoutItem { Text = "删除此设备", Icon = new FontIcon { Glyph = "\uE74D" } };
        remove.Click += async (_, _) => await RemoveDeviceAsync(card);
        menu.Items.Add(remove);
        more.Flyout = menu;
        actions.Children.Add(more);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);
        body.Children.Add(footer);

        var glass = new GlassCard
        {
            Style = GetStyle("GlassCard"), Padding = new Thickness(24, 28, 24, 24),
            Content = body, CornerRadius = new CornerRadius(16), MinHeight = 340,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        glass.SizeChanged += (_, e) =>
        {
            bool small = e.NewSize.Width < 435;
            glass.MinHeight = small ? 274 : 340;
            glass.Padding = small ? new Thickness(16, 16, 16, 12) : new Thickness(24, 28, 24, 24);
            actions.Spacing = small ? 1 : 13;
            readings.Margin = small ? new Thickness(0, 16, 0, 16) : new Thickness(0, 28, 0, 16);
            card.UpdatedText.Visibility = e.NewSize.Width < 360 ? Visibility.Collapsed : Visibility.Visible;
        };
        AutomationProperties.SetName(glass, $"{device.Name} 设备卡");
        ToolTipService.SetToolTip(glass, CardTooltip(device));
        glass.Tapped += (_, e) =>
        {
            if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;
            if (FindAncestor<ComboBox>(e.OriginalSource as DependencyObject) is not null) return;
            Navigate(device);
        };
        view = card;
        view.Root = glass;
        return glass;
    }

    private async Task SampleCardAsync(DeviceCardView card, bool manual = false)
    {
        if (!_active || App.IsExiting || card.Sampling) return;
        var loadVersion = _loadVersion;
        card.Sampling = true;
        if (manual)
        {
            card.StatusText.Text = "刷新中";
            card.StatusText.Foreground = GetBrush("WarningBrush");
            card.StatusPill.Background = GetBrush("WarningBrush");
        }

        try
        {
            var snapshot = await DeviceProbeService.SampleAsync(card.Device);
            if (!_active || App.IsExiting || loadVersion != _loadVersion || !_cards.Contains(card)) return;
            if (snapshot is null)
            {
                // 上一轮还没回来（同一设备串行采样），别把状态停在「刷新中」
                if (manual) RestoreStatus(card);
                return;
            }
            card.LastAttempt = Environment.TickCount64;
            Apply(card, snapshot);
        }
        catch (Exception ex)
        {
            // 单张卡采样异常不能把 Sampling 卡死，否则这张卡从此不再刷新
            Program.Log("DevicePage.SampleCard", ex);
            if (manual && _active && !App.IsExiting && loadVersion == _loadVersion && _cards.Contains(card))
                RestoreStatus(card);
        }
        finally
        {
            card.Sampling = false;
        }
    }

    /// <summary>把状态徽标还原成上一次的真实在线状态（手动刷新被跳过时用）。</summary>
    private void RestoreStatus(DeviceCardView card)
    {
        var online = card.Snapshot?.Online;
        card.StatusText.Text = online == true ? "在线" : online == false ? "离线" : "待采样";
        card.StatusText.Foreground = GetBrush(online == true ? "SuccessBrush" : online == false ? "DangerBrush" : "TextSecondaryBrush");
        card.StatusPill.Background = GetBrush(online == true ? "SuccessBrush"
            : online == false ? "DangerBrush"
            : "DividerBrush");
    }

    private void Apply(DeviceCardView card, DeviceSnapshot snapshot)
    {
        card.Snapshot = snapshot;

        if (!snapshot.Online)
        {
            card.StatusText.Text = "离线";
            card.StatusText.Foreground = GetBrush("DangerBrush");
            card.StatusPill.Background = GetBrush("DangerBrush");
            card.ErrorLine.Text = "连接失败：" + FirstLine(snapshot.Error);
            ToolTipService.SetToolTip(card.ErrorLine, card.ErrorLine.Text);
            card.ErrorLine.Visibility = Visibility.Visible;
            card.CpuCell.Set(double.NaN, "—", string.Empty, MetricColor(0), 8);
            card.MemCell.Set(double.NaN, "—", string.Empty, MetricColor(1), 8);
            card.GpuCell.Set(double.NaN, "—", string.Empty, MetricColor(2), 8);
            card.VramCell.Set(double.NaN, "—", string.Empty, MetricColor(3), 8);
            card.UpdatedText.Text = $"{DateTime.Now:HH:mm}";
            UpdateSummary();
            return;
        }

        card.StatusText.Text = "在线";
        card.StatusText.Foreground = GetBrush("SuccessBrush");
        card.StatusPill.Background = GetBrush("SuccessBrush");
        card.ErrorLine.Visibility = Visibility.Collapsed;
        card.Subtitle.Text = BuildSubtitle(card.Device, snapshot);

        var cpuPct = snapshot.CpuPercent;
        card.CpuCell.Set(cpuPct, Percent(cpuPct), string.Empty, MetricColor(0), 8);
        ToolTipService.SetToolTip(card.CpuCell, double.IsNaN(snapshot.CpuTempC) ? "无温度传感器" : $"CPU {snapshot.CpuTempC:0} °C");

        // 内存：圆环保留占用比例，中心显示「已用/全部」
        var memTotalGb = snapshot.MemTotalBytes / 1073741824d;
        var memUsedGb = snapshot.MemUsedBytes / 1073741824d;
        card.MemCell.Set(snapshot.MemPercent, PairText(memUsedGb, memTotalGb, "GB"), string.Empty, MetricColor(1), 8);
        ToolTipService.SetToolTip(card.MemCell, memTotalGb > 0 ? $"{memUsedGb:0.#} / {memTotalGb:0.#} GB 已用" : "无内存信息");

        if (card.Device.Kind == DeviceKind.OpenWrt)
        {
            var temp = snapshot.CpuTempC;
            card.GpuCell.Set(temp, double.IsFinite(temp) ? $"{temp:0}°C" : "—", "", MetricColor(2), 8);
            card.VramCell.Set(double.NaN, snapshot.LanDeviceCount?.ToString() ?? "—", "", MetricColor(3), 8);
            ToolTipService.SetToolTip(card.GpuCell, "系统温度");
            ToolTipService.SetToolTip(card.VramCell, "LAN 在线设备，按 IPv4 活跃邻居的 MAC 去重");
        }
        else
        {
            var gpu = snapshot.Gpu;
            var gpuBusy = !gpu.HasGpu ? double.NaN
                : gpu.Kind == GpuKind.Integrated ? gpu.GpuPercent
                : double.IsNaN(gpu.GpuPercent) ? gpu.CudaPercent
                : gpu.GpuPercent;
            card.GpuCell.Set(gpuBusy, Percent(gpuBusy), string.Empty, MetricColor(2), 8);
            ToolTipService.SetToolTip(card.GpuCell, gpu.HasGpu ? gpu.Name : "未检测到显卡");
    
            // 显存：独显专用显存、核显共享显存；圆环中心同样显示「已用/全部」
            var vramPct = gpu.HasGpu ? (gpu.IsIntegrated ? gpu.SharedPercent : gpu.MemPercent) : double.NaN;
            var vramUsed = gpu.HasGpu ? (gpu.IsIntegrated ? gpu.SharedUsedMb : gpu.MemUsedMb) : double.NaN;
            var vramTotal = gpu.HasGpu ? (gpu.IsIntegrated ? gpu.SharedTotalMb : gpu.MemTotalMb) : double.NaN;
            var vramFree = !double.IsNaN(vramUsed) && !double.IsNaN(vramTotal) ? Math.Max(0, vramTotal - vramUsed) : double.NaN;
            card.VramCell.Set(vramPct, VramPairText(vramUsed, vramTotal), string.Empty, MetricColor(3), 8);
            ToolTipService.SetToolTip(card.VramCell, double.IsNaN(vramFree)
                ? "无显存信息"
                : $"{vramUsed:0.#} / {vramTotal:0.#} MB 已用");
        }
        var gpuCount = snapshot.Gpus.Count(g => g.HasGpu);
        card.UpdatedText.Text = $"{snapshot.SampledAt:HH:mm:ss} 采样";
        ToolTipService.SetToolTip(card.UpdatedText, $"{snapshot.SampledAt:HH:mm:ss} 采样" + (gpuCount > 1 ? $" · {gpuCount} 张显卡" : string.Empty));
        UpdateSummary();
    }

    private static string BuildSubtitle(DeviceEntry device, DeviceSnapshot? snapshot)
    {
        if (device.IsLocal) return Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows";
        return string.IsNullOrWhiteSpace(snapshot?.OsName) ? DeviceIcons.KindLabel(device.Kind) : snapshot.OsName;
    }

    private static string CardTooltip(DeviceEntry device)
    {
        var target = device.IsLocal ? "本机（不走 SSH）" : $"{device.User}@{device.Host}:{device.Port}";
        var gpu = device.GpuCount > 0 ? $"\n{device.GpuCount} 张显卡" : string.Empty;
        return device.Kind switch
        {
            DeviceKind.Windows => $"{target}{gpu}\n点击进入性能页",
            DeviceKind.OpenWrt => $"{target}\n点击进入软路由页",
            _ => $"{target}{gpu}\n点击进入设备详情",
        };
    }

    private static Button IconButton(string glyph, string tooltip)
    {
        var button = new Button
        {
            Style = GetStyle("IconButton"),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = glyph, FontSize = 12, Foreground = GetBrushStatic("TextSecondaryBrush") },
        };
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private void Navigate(DeviceEntry device)
    {
        switch (device.Kind)
        {
            case DeviceKind.Windows:
                CCMonitor.V4.Prototype.MainWindow.Instance?.ShowPage("performance");
                break;
            case DeviceKind.OpenWrt:
            {
                if (Services.Router.RouterRuntime.SelectDevice(device))
                {
                    CCMonitor.V4.Prototype.MainWindow.Instance?.ShowPage("router");
                    break;
                }
                // 导入或删除使旧卡失效时，不要跳到另一台路由器。
                goto default;
            }
            default:
                DeviceDetailPage.PendingDeviceId = device.Id;
                CCMonitor.V4.Prototype.MainWindow.Instance?.ShowPage("device-detail");
                break;
        }
    }

    private async Task RemoveDeviceAsync(DeviceCardView card)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除设备",
            Content = $"确定移除「{card.Device.Name}」？只删除本机台账，不会改动远端任何配置。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (!DeviceStore.Remove(card.Device.Id))
        {
            SubtitleText.Text = "无法删除设备，请检查设备清单的写入权限。";
            return;
        }
        Rebuild();
    }

    private async void OnAddDeviceClick(object sender, RoutedEventArgs e) => await ShowDeviceDialogAsync(null);

    /// <summary>新增与编辑共用一套对话框；Windows 类型只允许本机、隐藏 SSH 字段。</summary>
    private async Task ShowDeviceDialogAsync(DeviceEntry? existing)
    {
        var target = existing?.Clone() ?? new DeviceEntry();
        var isNew = existing is null;
        var radios = new List<RadioButton>();
        var probed = new List<GpuMetric>();

        var root = new StackPanel { Spacing = 12, Width = 420 };

        var typeGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        typeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        typeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        typeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        typeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var kinds = new[] { DeviceKind.Windows, DeviceKind.OpenWrt, DeviceKind.Ubuntu, DeviceKind.FnOS };
        for (var i = 0; i < kinds.Length; i++)
        {
            var option = kinds[i];
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            content.Children.Add(DeviceIcons.Create(option, 22));
            content.Children.Add(new TextBlock
            {
                Text = DeviceIcons.KindLabel(option),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var radio = new RadioButton
            {
                GroupName = "DeviceKindPick",
                Content = content,
                Tag = option,
                IsChecked = option == (existing?.Kind ?? DeviceKind.Windows),
                MinWidth = 0,
                Padding = new Thickness(8, 4, 8, 4),
            };
            Grid.SetColumn(radio, i % 2);
            Grid.SetRow(radio, i / 2);
            typeGrid.Children.Add(radio);
            radios.Add(radio);
        }
        root.Children.Add(new TextBlock { Text = "设备类型", Style = GetStyle("Caption"), Foreground = GetBrush("TextSecondaryBrush") });
        root.Children.Add(typeGrid);

        var nameBox = new TextBox
        {
            Header = "显示名称",
            PlaceholderText = "例如 客厅 NAS",
            Text = existing?.Name ?? string.Empty,
        };
        root.Children.Add(nameBox);

        var sshPanel = new StackPanel { Spacing = 8 };
        var hostRow = new Grid { ColumnSpacing = 8 };
        hostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        var hostBox = new TextBox { Header = "主机 / IP", PlaceholderText = "nas.example.local", Text = existing?.Host ?? string.Empty };
        var portBox = new TextBox { Header = "端口", Text = (existing?.Port ?? 22).ToString(CultureInfo.InvariantCulture) };
        Grid.SetColumn(hostBox, 0);
        Grid.SetColumn(portBox, 1);
        hostRow.Children.Add(hostBox);
        hostRow.Children.Add(portBox);
        sshPanel.Children.Add(hostRow);

        var userBox = new TextBox { Header = "用户名", PlaceholderText = "用户名", Text = existing?.User ?? "root" };
        var passBox = new PasswordBox { Header = "密码（明文保存）", Password = existing?.Password ?? string.Empty, PasswordRevealMode = PasswordRevealMode.Peek };
        sshPanel.Children.Add(userBox);
        sshPanel.Children.Add(passBox);
        root.Children.Add(sshPanel);

        // ── 显卡探测：本地直接读，远程走一次 SSH ──
        var probeRow = new Grid { ColumnSpacing = 8 };
        probeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        probeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var probeButton = new Button
        {
            Content = "探测显卡",
            Style = GetStyle("SecondaryButton"),
            MinHeight = 30,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
        };
        probeRow.Children.Add(probeButton);
        var probeText = new TextBlock
        {
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Text = existing is { GpuCount: > 0 } ? $"已记录 {existing.GpuCount} 张显卡" : "自动识别核显与独显数量",
        };
        Grid.SetColumn(probeText, 1);
        probeRow.Children.Add(probeText);
        root.Children.Add(probeRow);

        var localHint = new TextBlock
        {
            Text = "Windows 本机直接读取 core 指标与 PDH 计数器，不需要 SSH。",
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextTertiaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        root.Children.Add(localHint);

        var error = new TextBlock
        {
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("DangerBrush"),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
        };
        root.Children.Add(error);

        DeviceKind ChosenKind() => radios.FirstOrDefault(r => r.IsChecked == true)?.Tag as DeviceKind? ?? DeviceKind.Windows;

        void SyncKind()
        {
            var chosen = ChosenKind();
            var remote = chosen != DeviceKind.Windows;
            sshPanel.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
            localHint.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
            if (isNew && string.IsNullOrWhiteSpace(nameBox.Text))
            {
                nameBox.PlaceholderText = chosen switch
                {
                    DeviceKind.OpenWrt => "主路由",
                    DeviceKind.Ubuntu => "Ubuntu 服务器",
                    DeviceKind.FnOS => "fnOS NAS",
                    _ => "本机",
                };
            }
        }
        foreach (var radio in radios) radio.Checked += (_, _) => SyncKind();
        SyncKind();

        // 用当前表单拼一台临时设备，探测成功后再统一落盘
        DeviceEntry BuildDraft()
        {
            var chosen = ChosenKind();
            var remote = chosen != DeviceKind.Windows;
            var draft = new DeviceEntry
            {
                Id = target.Id,
                Kind = chosen,
                Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "探测" : nameBox.Text.Trim(),
                Host = remote ? hostBox.Text.Trim() : string.Empty,
                Port = remote && int.TryParse(portBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536 ? port : 22,
                User = remote ? userBox.Text.Trim() : string.Empty,
                Password = remote ? passBox.Password : string.Empty,
            };
            if (SameHostEndpoint(target, draft)) draft.Fingerprint = target.Fingerprint;
            return draft;
        }

        DeviceEntry? probedDraft = null;
        async Task ProbeAsync(bool quiet)
        {
            if (!probeButton.IsEnabled) return;
            var draft = BuildDraft();
            if (!draft.IsLocal && (!int.TryParse(portBox.Text.Trim(), out int draftPort) || draftPort is < 1 or > 65535))
            {
                probeText.Text = "端口需要是 1–65535 的整数";
                return;
            }
            if (!draft.IsLocal && (string.IsNullOrWhiteSpace(draft.Host) || string.IsNullOrWhiteSpace(draft.User)))
            {
                if (!quiet) probeText.Text = "先填主机地址与用户名";
                return;
            }

            probeButton.IsEnabled = false;
            probeText.Text = "正在探测显卡…";
            try
            {
                var snapshot = await DeviceProbeService.ProbeDraftAsync(draft);
                if (!SameProbeTarget(draft, BuildDraft()))
                {
                    probeText.Text = "连接参数已变更，请重新探测";
                    return;
                }

                probed.Clear();
                probedDraft = null;
                if (!snapshot.Online)
                {
                    probeText.Text = "连不上：" + FirstLine(snapshot.Error);
                    return;
                }

                probed.AddRange(snapshot.Gpus.Where(g => g.HasGpu));
                probedDraft = draft;
                probeText.Text = probed.Count == 0
                    ? "未探测到显卡"
                    : $"探测到 {probed.Count} 张：" + string.Join(" · ", probed.Select(g => $"{ShortName(g.Name)}（{(g.Kind == GpuKind.Integrated ? "核显" : "独显")}）"));
            }
            catch (Exception ex)
            {
                probeText.Text = "探测失败：" + FirstLine(ex.Message);
            }
            finally
            {
                probeButton.IsEnabled = true;
            }
        }

        probeButton.Click += async (_, _) => await ProbeAsync(false);
        // An unfinished edit must never authenticate with a password copied
        // from the old endpoint. Only probe after an explicit user action.
        if (existing is { IsLocal: false })
        {
            void OnEndpointEdited()
            {
                var draft = BuildDraft();
                if (!SameHostEndpoint(existing, draft) || existing.User != draft.User)
                {
                    passBox.Password = string.Empty;
                    probeText.Text = "连接地址已变更，请重新输入密码后探测。";
                }
            }
            hostBox.TextChanged += (_, _) => OnEndpointEdited();
            portBox.TextChanged += (_, _) => OnEndpointEdited();
            userBox.TextChanged += (_, _) => OnEndpointEdited();
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = isNew ? "添加设备" : "编辑设备",
            Content = root,
            PrimaryButtonText = isNew ? "添加" : "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        dialog.Opened += async (_, _) => { if (ChosenKind() == DeviceKind.Windows) await ProbeAsync(true); };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var chosen = ChosenKind();
            var remote = chosen != DeviceKind.Windows;
            var host = hostBox.Text.Trim();
            var user = userBox.Text.Trim();
            var portText = portBox.Text.Trim();
            var port = int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) ? parsedPort : 0;
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                error.Text = "请填一个显示名称。";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            if (remote && (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(user)))
            {
                error.Text = "远程设备需要主机地址与用户名。";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            if (remote && (port is < 1 or > 65535))
            {
                error.Text = "端口需要是 1–65535 的整数。";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            var draft = BuildDraft();
            var endpointChanged = !SameHostEndpoint(target, draft) || target.IsLocal != draft.IsLocal;
            target.Name = nameBox.Text.Trim();
            target.Kind = chosen;
            target.Host = remote ? host : string.Empty;
            target.Port = remote ? port : 22;
            target.User = remote ? user : string.Empty;
            target.Password = remote ? passBox.Password : string.Empty;
            if (target.RefreshSeconds < 3) target.RefreshSeconds = remote ? 10 : 5;
            if (probedDraft is not null && SameProbeTarget(draft, probedDraft))
            {
                target.GpuCount = probed.Count;
                target.GpuSummary = string.Join(" · ", probed.Select(g => $"{ShortName(g.Name)}（{(g.Kind == GpuKind.Integrated ? "核显" : "独显")}）"));
            }
            else if (endpointChanged)
            {
                target.GpuCount = 0;
                target.GpuSummary = string.Empty;
            }
            if (endpointChanged)
            {
                target.Fingerprint = string.Empty;
                target.HiddenGpus = new();
            }

            if (!(isNew ? DeviceStore.Add(target) : DeviceStore.Update(target)))
            {
                error.Text = DeviceStore.LoadFailed ? "设备清单无法读取，已保留原文件。请检查文件或从备份恢复。"
                    : "无法保存设备，请检查设备清单的写入权限。";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            Rebuild();
            await RefreshAllAsync();
        }
    }

    // ── 小工具 ──

    private static bool SameHostEndpoint(DeviceEntry a, DeviceEntry b)
        => string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    private static bool SameProbeTarget(DeviceEntry a, DeviceEntry b)
        => a.Kind == b.Kind && SameHostEndpoint(a, b) && a.User == b.User && a.Password == b.Password;

    private static string Percent(double value) => !double.IsFinite(value) || value < 0 ? "—" : $"{Math.Clamp(value, 0, 100):0}%";

    /// <summary>圆环中心读数：已用/全部，例如 12/32GB。</summary>
    private static string PairText(double used, double total, string unit)
        => !double.IsFinite(used) || !double.IsFinite(total) || total <= 0
            ? "—"
            : $"{used:0.#}/{total:0.#}{unit}";

    /// <summary>显存按总量选单位：≥1 GB 用 GB，否则用 MB。</summary>
    private static string VramPairText(double usedMb, double totalMb)
        => totalMb >= 1024
            ? PairText(usedMb / 1024d, totalMb / 1024d, "GB")
            : PairText(usedMb, totalMb, "MB");

    private static Windows.UI.Color MetricColor(int index) => index switch
    {
        1 => UiPalette.ChartTeal,
        2 => UiPalette.ChartPurple,
        3 => UiPalette.ChartSlate,
        _ => UiPalette.ChartBlue,
    };

    /// <summary>温度按 100 °C 归一，与其它占用同口径显示百分比。</summary>
    private static double TempPercent(double celsius)
        => double.IsNaN(celsius) || celsius <= 0 ? double.NaN : Math.Clamp(celsius, 0, 100);

    private static string ShortName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "显卡";
        var index = name.IndexOf("Graphics", StringComparison.OrdinalIgnoreCase);
        var text = index > 0 ? name[..index].Trim() : name;
        text = text.Replace("NVIDIA GeForce", "RTX", StringComparison.OrdinalIgnoreCase)
                   .Replace("NVIDIA", string.Empty, StringComparison.OrdinalIgnoreCase)
                   .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
                   .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
                   .Replace("  ", " ")
                   .Trim();
        return text.Length > 34 ? text[..34] + "…" : text;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "未知错误";
        var line = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n')[0].Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private static Style GetStyle(string key) => (Style)Application.Current.Resources[key];

    private static Brush GetBrush(string key) => (Brush)Application.Current.Resources[key];

    private static Brush GetBrushStatic(string key) => (Brush)Application.Current.Resources[key];

    private sealed class DeviceCardView
    {
        public required DeviceEntry Device { get; set; }
        public FrameworkElement Root { get; set; } = null!;
        public TextBlock Subtitle { get; set; } = null!;
        public TextBlock ErrorLine { get; set; } = null!;
        public Border StatusPill { get; set; } = null!;
        public TextBlock StatusText { get; set; } = null!;
        public MistGauge CpuCell { get; set; } = null!;
        public MistGauge MemCell { get; set; } = null!;
        public MistGauge GpuCell { get; set; } = null!;
        public MistGauge VramCell { get; set; } = null!;
        public TextBlock UpdatedText { get; set; } = null!;
        public ComboBox IntervalBox { get; set; } = null!;
        public DeviceSnapshot? Snapshot { get; set; }
        public long? LastAttempt { get; set; }
        public bool Sampling { get; set; }
    }
}
