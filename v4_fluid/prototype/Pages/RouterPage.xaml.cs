using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.Foundation;

using CCMonitor.V4.Prototype.Controls;
using CCMonitor.V4.Prototype.Services.Router;

namespace CCMonitor.V4.Prototype.Pages;

/// <summary>
/// Router page. Sampling starts in Loaded and stops in Unloaded, so the SSH
/// session lives exactly as long as this page is on screen.
/// </summary>
public sealed partial class RouterPage : Page
{
    private static readonly Color Success = UiPalette.Success;
    private static readonly Color Warning = UiPalette.Warning;
    private static readonly Color Danger = UiPalette.Danger;
    private static readonly Color Muted = UiPalette.TextSecondary;
    private static readonly Color Accent = UiPalette.Accent;

    private readonly List<RouterLatencyTarget> _latencyTargets = RouterLatencyTargetStore.Load();
    private readonly Dictionary<string, RouterLatencyResult> _latencyResults = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>最近一次采集的射频列表：设备卡片靠它把 iface 映射到 SSID / 频段。</summary>
    private IReadOnlyList<RouterWifiRadio>? _radios;
    /// <summary>已连接设备卡当前列数（0 = 尚未测量宽度）。</summary>
    private int _deviceColumns;
    private bool _loaded;
    private bool _suppressCombo;
    private readonly HashSet<string> _pendingLatency = new(StringComparer.OrdinalIgnoreCase);
    private bool LatencyBusy => _pendingLatency.Count > 0;
    private double _natScale = 1024;
    private readonly List<(long Time, double Down, double Up)> _wanHistory = new();
    private int _viewVersion;
    private RouterMetrics? _drawnMetrics;

    public RouterPage()
    {
        InitializeComponent();
        MemCardHost.SizeChanged += (_, _) => SetMemFill(_drawnMetrics?.MemUsedPercent ?? double.NaN);
        CpuTrack.SizeChanged += (_, _) => SetCpuFill(_drawnMetrics?.CpuPercent ?? double.NaN);
        WanPlot.SizeChanged += (_, _) => RenderTraffic();
        TempSpark.Configure(new SolidColorBrush(UiPalette.ChartPurple), 60, 110);

        NatSpark.Configure(new SolidColorBrush(UiPalette.ChartSlate), 60, _natScale);
        RouterHeader.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 580;
            RouterHeader.RowSpacing = stacked ? 10 : 0;
            Grid.SetColumnSpan(RouterIdentity, stacked ? 2 : 1);
            Grid.SetRow(RouterActions, stacked ? 1 : 0);
            Grid.SetColumn(RouterActions, stacked ? 0 : 1);
            Grid.SetColumnSpan(RouterActions, stacked ? 2 : 1);
            DeviceCombo.Width = Math.Clamp(e.NewSize.Width - 144, 100, 190);
        };
        RouterOverview.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 690;
            RouterOverview.RowSpacing = stacked ? 20 : 0;
            Grid.SetColumnSpan(RouterMetrics, stacked ? 2 : 1);
            Grid.SetRow(LatencyCard, stacked ? 1 : 0);
            Grid.SetColumn(LatencyCard, stacked ? 0 : 1);
            Grid.SetColumnSpan(LatencyCard, stacked ? 2 : 1);
        };
        RouterPrimary.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 700;
            RouterPrimary.RowSpacing = stacked ? 20 : 0;
            Grid.SetColumnSpan(WanCard, stacked ? 2 : 1);
            Grid.SetRow(SystemCard, stacked ? 1 : 0);
            Grid.SetColumn(SystemCard, stacked ? 0 : 1);
            Grid.SetColumnSpan(SystemCard, stacked ? 2 : 1);
        };
        LatencyHeader.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 290;
            LatencyHeader.RowSpacing = stacked ? 8 : 0;
            Grid.SetRow(LatencyActions, stacked ? 1 : 0);
            Grid.SetColumn(LatencyActions, stacked ? 0 : 1);
            Grid.SetColumnSpan(LatencyActions, stacked ? 2 : 1);
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        RenderLatencyRows();

        // 单页布局：概览与延迟测试不再分页签（2026-12-02 用户要求）
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        RouterRuntime.Service.StatusChanged += OnStatusChanged;
        ResetView();
        ReloadProfiles();
        RouterRuntime.Activate();
        UpdateStatus(RouterRuntime.Service.Status);
        Render();

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_loaded) return;
            if (App.RouterLatencyTab)
                LatencyCard.StartBringIntoView();
            else
                RouterScroll.ChangeView(null, 0, null, true);
        });
        if (App.RouterLatencyTab) _ = RunLatencyAsync(_latencyTargets.ToList());
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        ++_viewVersion;
        RouterRuntime.Service.StatusChanged -= OnStatusChanged;
        RouterRuntime.Deactivate();
    }

    private void OnStatusChanged(RouterStatus status)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_loaded || App.IsExiting || !ReferenceEquals(RouterRuntime.Service.Status, status)) return;
            if (status.State == RouterLinkState.Paused)
                ResetView();
            UpdateStatus(status);
            Render();
        });
    }

    private void ReloadProfiles()
    {
        var profiles = RouterRuntime.Profiles();
        var current = RouterRuntime.Current ?? RouterRuntime.SelectDefault();

        _suppressCombo = true;
        DeviceCombo.Items.Clear();
        foreach (var profile in profiles)
        {
            DeviceCombo.Items.Add(new ComboBoxItem
            {
                Content = profile.DisplayName,
                Tag = profile.Id,
            });
        }
        var index = current is null ? -1 : profiles.FindIndex(p => p.Id == current.Id);
        DeviceCombo.SelectedIndex = index;
        _suppressCombo = false;

        RefreshButton.IsEnabled = current is not null;
    }

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _suppressCombo) return;
        if (DeviceCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return;

        var profile = RouterRuntime.Profiles().FirstOrDefault(p => p.Id == id);
        if (profile is null || ReferenceEquals(profile, RouterRuntime.Current)) return;

        ResetView();
        RouterRuntime.Select(profile);
        if (_loaded) RouterRuntime.Activate();
        Render();
    }

    /// <summary>
    /// 连接管理归位到软路由页：地址、端口、用户、密码、探测与保存都在这里，
    /// 不再要求用户绕到「设置 → 软路由连接」。
    /// </summary>
    private async void OnManageRouterClick(object sender, RoutedEventArgs e)
        => await ShowRouterDialogAsync(RouterRuntime.Current);

    private async Task ShowRouterDialogAsync(RouterProfile? profile)
    {
        var hostBox = new TextBox
        {
            Header = "地址",
            PlaceholderText = "192.0.2.1",
            FontSize = 12,
            Text = profile?.Host ?? string.Empty,
        };
        var portBox = new TextBox
        {
            Header = "端口",
            Text = (profile?.Port ?? 22).ToString(),
            FontSize = 12,
        };
        var userBox = new TextBox
        {
            Header = "用户",
            Text = string.IsNullOrWhiteSpace(profile?.User) ? "root" : profile!.User,
            FontSize = 12,
        };
        var passwordBox = new PasswordBox
        {
            Header = "密码",
            PlaceholderText = profile is null
                ? "首次连接必须填写"
                : "留空则沿用已保存的密码",
            FontSize = 12,
        };
        var status = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Muted),
            Text = profile is null
                ? "填地址和密码后点「探测并保存」。"
                : "留空密码将沿用本机已保存的凭据；修改地址后会新建/更新档案。",
        };

        var fields = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumnSpan(hostBox, 1);
        fields.Children.Add(hostBox);
        Grid.SetColumn(portBox, 1);
        fields.Children.Add(portBox);
        Grid.SetRow(userBox, 1);
        Grid.SetColumnSpan(userBox, 2);
        fields.Children.Add(userBox);
        Grid.SetRow(passwordBox, 2);
        Grid.SetColumnSpan(passwordBox, 2);
        fields.Children.Add(passwordBox);
        Grid.SetRow(status, 3);
        Grid.SetColumnSpan(status, 2);
        fields.Children.Add(status);

        var dialog = new ContentDialog
        {
            Title = profile is null ? "添加路由器连接" : "路由器连接管理",
            Content = fields,
            PrimaryButtonText = "探测并保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var host = hostBox.Text.Trim();
                var port = int.TryParse(portBox.Text.Trim(), out var parsedPort) && parsedPort > 0
                    ? parsedPort : 22;
                var user = userBox.Text.Trim();
                if (user.Length == 0) user = "root";

                if (host.Length == 0)
                {
                    status.Text = "地址不能为空。";
                    status.Foreground = new SolidColorBrush(Danger);
                    args.Cancel = true;
                    return;
                }

                var password = passwordBox.Password;
                if (password.Length == 0 && profile is not null)
                    password = RouterCredentials.Load(profile) ?? string.Empty;
                if (password.Length == 0)
                {
                    status.Text = "首次添加需要填写密码。";
                    status.Foreground = new SolidColorBrush(Danger);
                    args.Cancel = true;
                    return;
                }

                var candidate = profile?.Clone() ?? new RouterProfile();
                candidate.Host = host;
                candidate.Port = port;
                candidate.User = user;

                status.Text = "正在连接路由器并读取系统信息…";
                status.Foreground = new SolidColorBrush(Muted);

                var probed = await RouterRuntime.Service.ProbeAsync(candidate, password);
                if (probed is null)
                {
                    status.Text = "探测失败：" + RouterRuntime.Service.Status.Detail;
                    status.Foreground = new SolidColorBrush(Danger);
                    args.Cancel = true;
                    return;
                }

                RouterRuntime.ReloadProfiles();
                var saved = RouterRuntime.Profiles()
                    .FirstOrDefault(p => p.Host.Equals(probed.Host, StringComparison.OrdinalIgnoreCase)
                                         && p.Port == probed.Port) ?? probed;
                RouterRuntime.Select(saved);
                ReloadProfiles();
                if (_loaded) RouterRuntime.Activate();
                UpdateStatus(RouterRuntime.Service.Status);
                Render();

                status.Text = $"已保存：{probed.Model} · {probed.Distro} {probed.Version} · {probed.Arch}";
                status.Foreground = new SolidColorBrush(Success);
            }
            catch (Exception ex)
            {
                Program.Log("RouterPage.OnManageRouterClick", ex);
                status.Text = "探测失败：" + ex.Message;
                status.Foreground = new SolidColorBrush(Danger);
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private void OnBackToDevicesClick(object sender, RoutedEventArgs e)
        => MainWindow.Instance?.ShowPage("devices");

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        int version = _viewVersion;
        RefreshButton.IsEnabled = false;
        try
        {
            var sample = await RouterRuntime.Service.RefreshAsync();
            if (!IsCurrentView(version) || !RouterRuntime.IsActivated || sample is null) return;
            await RouterRuntime.Service.RefreshInventoryAsync();
            if (IsCurrentView(version)) Render();
        }
        finally
        {
            if (IsCurrentView(version)) RefreshButton.IsEnabled = true;
        }
    }

    private bool IsCurrentView(int version) => _loaded && !App.IsExiting && version == _viewVersion;

    private void ResetView()
    {
        ++_viewVersion;
        _pendingLatency.Clear();
        RefreshButton.IsEnabled = LatencyAllButton.IsEnabled = LatencyAddButton.IsEnabled = true;
        _latencyResults.Clear();
        LatencyFooter.Text = string.Empty;
        RenderLatencyRows();
        _radios = null;
        _drawnMetrics = null;
        CpuValue.Text = MemValue.Text = TempValue.Text = NatValue.Text = DownValue.Text = UpValue.Text = "—";
        UptimeText.Text = LoadText.Text = WanAddrText.Text = LanText.Text = DeviceCountText.Text = "—";
        CpuHint.Text = MemHint.Text = TempHint.Text = NatHint.Text = string.Empty;
        ToolTipService.SetToolTip(WanIfText, null);
        ToolTipService.SetToolTip(CpuHint, null);
        ToolTipService.SetToolTip(TempHint, null);
        SetCpuFill(double.NaN);
        DeviceCardsHost.Children.Clear();
        OnlineSummary.Text = "—";
        TempSpark.Clear();
        NatSpark.Clear();
        _natScale = 1024;
        NatSpark.Configure(new SolidColorBrush(UiPalette.ChartSlate), 60, _natScale);
        _wanHistory.Clear();
        RenderTraffic();
        SetMemFill(double.NaN);
    }

    private void UpdateStatus(RouterStatus status)
    {
        var (text, color) = status.State switch
        {
            RouterLinkState.Online => ("已连接", Success),
            RouterLinkState.Connecting => ("连接中", Muted),
            RouterLinkState.Paused => ("已暂停", Muted),
            RouterLinkState.AuthFailed => ("认证失败", Danger),
            RouterLinkState.HostKeyMismatch => ("指纹变更", Danger),
            RouterLinkState.Unreachable => ("不可达", Warning),
            RouterLinkState.CommandFailed => ("采集失败", Warning),
            RouterLinkState.Error => ("异常", Danger),
            _ => ("未配置", Muted),
        };

        StateText.Text = text;
        StateDot.Fill = new SolidColorBrush(color);
        StateText.Foreground = new SolidColorBrush(color);

        var profile = RouterRuntime.Current;
        SubtitleText.Text = profile is null
            ? "请在设备页添加路由器"
            : $"{profile.DisplayName} · {(string.IsNullOrWhiteSpace(profile.Distro) ? "OpenWrt" : profile.Distro)} {profile.Version}".Trim();
        ToolTipService.SetToolTip(SubtitleText, profile is null ? SubtitleText.Text : $"{profile.DisplayName} · {profile.Endpoint}");
        ToolTipService.SetToolTip(StatePill, status.Detail + (RouterRuntime.IsActivated
            ? "\n页面可见才采集，切页即断开" : "\n已暂停采集"));
    }

    private void Render()
    {
        RenderMetrics();
        RenderInventory();
    }

    private void SetCpuFill(double value) =>
        CpuFill.Width = double.IsFinite(value) ? Math.Clamp(value, 0, 100) * CpuTrack.ActualWidth / 100 : 0;

    // Plot measured samples against elapsed time, including gaps from slow SSH requests.
    // Never stretch two fresh readings across a fabricated two-minute history.
    private void RenderTraffic()
    {
        double width = WanPlot.ActualWidth, height = WanPlot.ActualHeight;
        if (width <= 0 || height <= 0) return;
        const long spanMs = 120_000;
        long now = Environment.TickCount64;
        _wanHistory.RemoveAll(sample => now - sample.Time > spanMs);
        double max = 0.01;
        foreach (var item in _wanHistory)
            max = Math.Max(max, Math.Max(item.Down, item.Up) * 1.1);

        void Series(Polyline line, Polygon area, Ellipse marker, bool down)
        {
            var path = new PointCollection();
            var fill = new PointCollection();
            foreach (var item in _wanHistory)
            {
                double x = width * (1.0 - (now - item.Time) / (double)spanMs);
                var point = new Point(x, height - 1 - (down ? item.Down : item.Up) / max * (height - 2));
                if (path.Count == 0) fill.Add(new Point(x, height));
                path.Add(point);
                fill.Add(point);
            }
            marker.Visibility = path.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (path.Count > 0)
            {
                var tip = path[^1];
                marker.Margin = new Thickness(tip.X - 3, tip.Y - 3, 0, 0);
                fill.Add(new Point(tip.X, height));
            }
            line.Points = path;
            area.Points = fill;
        }
        Series(DownLine, DownShade, DownHead, true);
        Series(UpLine, UpShade, UpHead, false);
    }

    private void RenderMetrics()
    {
        var metrics = RouterRuntime.Service.LastMetrics;
        if (metrics is null || ReferenceEquals(_drawnMetrics, metrics)) return;
        _drawnMetrics = metrics;

        CpuValue.Text = double.IsNaN(metrics.CpuPercent) ? "—" : $"{metrics.CpuPercent:0}";
        CpuHint.Text = metrics.CorePercents.Count > 0
            ? $"{metrics.CorePercents.Count} 核 · 负载 {metrics.Load1:0.00} / {metrics.Load5:0.00}"
            : $"负载 {metrics.Load1:0.00} / {metrics.Load5:0.00}";
        SetCpuFill(metrics.CpuPercent);
        ToolTipService.SetToolTip(CpuHint, metrics.CorePercents.Count == 0 ? CpuHint.Text :
            string.Join(" · ", metrics.CorePercents.Select((n, i) => $"CPU{i} {n:0}%")));
        MemValue.Text = double.IsNaN(metrics.MemUsedPercent) ? "—" : $"{metrics.MemUsedPercent:0}";
        MemHint.Text = !double.IsNaN(metrics.MemUsedPercent)
            ? $"已用 {(metrics.MemTotalKb - metrics.MemAvailableKb) / 1024} MB / {metrics.MemTotalKb / 1024} MB"
            : "无内存数据";
        SetMemFill(metrics.MemUsedPercent);

        if (metrics.Thermal.Count > 0)
        {
            double hottest = metrics.Thermal.Max(t => t.Celsius);
            TempValue.Text = hottest.ToString("0.0");
            TempHint.Text = string.Join(" · ", metrics.Thermal.Take(3).Select(t => $"{t.Name} {t.Celsius:0.0}"));
            ToolTipService.SetToolTip(TempHint, TempHint.Text);
            TempSpark.Push(hottest);
        }
        else
        {
            TempValue.Text = "—";
            TempHint.Text = "该固件未暴露温度";
            ToolTipService.SetToolTip(TempHint, null);
            TempSpark.Clear();
        }

        NatValue.Text = metrics.ConntrackCount >= 0 ? metrics.ConntrackCount.ToString() : "—";
        if (metrics.ConntrackCount >= 0)
        {
            if (metrics.ConntrackCount > _natScale)
            {
                _natScale = metrics.ConntrackCount * 1.25;
                NatSpark.Configure(new SolidColorBrush(UiPalette.ChartSlate), 60, _natScale);
            }
            NatSpark.Push(metrics.ConntrackCount);
        }
        else NatSpark.Clear();
        NatHint.Text = metrics.LeaseCount < 0 ? "未读取到 DHCP 租约" : $"DHCP 租约 {metrics.LeaseCount} 条";

        var wanIface = RouterRuntime.Current?.WanInterface;
        if (string.IsNullOrWhiteSpace(wanIface) || !metrics.Interfaces.ContainsKey(wanIface)) wanIface = "wan";
        var wan = RouterCollector.Rate(metrics, wanIface);
        if (wan is not null)
        {
            var down = wan.RxBytesPerSec * 8 / 1_000_000;
            var up = wan.TxBytesPerSec * 8 / 1_000_000;
            DownValue.Text = (down >= 10 ? down.ToString("0.0") : down.ToString("0.00")) + " Mbps";
            UpValue.Text = (up >= 10 ? up.ToString("0.0") : up.ToString("0.00")) + " Mbps";
            var rxGb = wan.RxTotal / 1024d / 1024d / 1024d;
            var txGb = wan.TxTotal / 1024d / 1024d / 1024d;
            ToolTipService.SetToolTip(WanIfText,
                $"接口 {wanIface} · 累计收 {rxGb:0.00} GB · 发 {txGb:0.00} GB · 接收采样 {DateTime.Now:HH:mm:ss}");
            if (double.IsFinite(down) && double.IsFinite(up) && down >= 0 && up >= 0)
                _wanHistory.Add((Environment.TickCount64, down, up));
        }
        else
        {
            DownValue.Text = "—";
            UpValue.Text = "—";
            ToolTipService.SetToolTip(WanIfText, $"接口 {wanIface} 未返回速率");
        }
        RenderTraffic();

        UptimeText.Text = FormatUptime(metrics.UptimeSeconds);
        LoadText.Text = $"{metrics.Load1:0.00} / {metrics.Load5:0.00} / {metrics.Load15:0.00}";
        WanAddrText.Text = metrics.WanAddress.Length > 0
            ? metrics.WanAddress
            : $"{wanIface} · 未取到地址";
        LanText.Text = metrics.LanAddress.Length > 0
            ? metrics.LanAddress
            : RouterRuntime.Current?.LanInterface ?? "—";

        _radios = metrics.Radios;
    }

    /// <summary>
    /// 已连接设备卡片（有线 + 无线）。
    /// 参考卡片： 图标 ｜ 名称 + 徽标(DNS/接入/地址) + SSID·频段 ｜ 信号 · 速率。
    /// 无线设备额外显示信号 dBm 与协商速率；有线只显示接入方式与协商速率。
    /// </summary>
    private void RenderInventory()
    {
        var inventory = RouterRuntime.Service.LastInventory;
        DeviceCardsHost.Children.Clear();

        if (inventory is null)
        {
            OnlineSummary.Text = DeviceCountText.Text = "—";
            return;
        }

        var connected = inventory.Clients.Where(c => c.Active).ToList();
        OnlineSummary.Text = DeviceCountText.Text = connected.Count == 0
            ? "无在线设备"
            : $"{connected.Count} 台在线";

        if (connected.Count == 0)
        {
            DeviceCardsHost.RowDefinitions.Clear();
            DeviceCardsHost.ColumnDefinitions.Clear();
            DeviceCardsHost.Children.Add(new TextBlock
            {
                Text = "当前没有在线设备",
                FontSize = 12,
                Foreground = new SolidColorBrush(Muted),
            });
            return;
        }

        // 左右两张卡片：宽时两列，窄时单列。每次重排都重建行列定义。
        int columns = _deviceColumns > 0 ? _deviceColumns : 1;
        DeviceCardsHost.Children.Clear();
        DeviceCardsHost.ColumnDefinitions.Clear();
        DeviceCardsHost.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++)
            DeviceCardsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row < (connected.Count + columns - 1) / columns; row++)
            DeviceCardsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < connected.Count; i++)
        {
            var card = BuildDeviceCard(connected[i]);
            Grid.SetRow(card, i / columns);
            Grid.SetColumn(card, i % columns);
            DeviceCardsHost.Children.Add(card);
        }
    }

    /// <summary>设备卡在 560 DIP 以上排两列（左右卡片），以下单列。</summary>
    private void OnDeviceCardsHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        int columns = e.NewSize.Width >= 560 ? 2 : 1;
        if (columns == _deviceColumns) return;
        _deviceColumns = columns;
        RenderInventory();
    }

    private FrameworkElement BuildDeviceCard(RouterClientEntry client)
    {
        var card = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 8, 8, 8) };

        // 列：图标 | 主体 | 信号/速率
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 1) 设备分类图标（电脑 / 手机 / 打印机 …），带浅色底
        var badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(UiPalette.WithAlpha(Accent, 20)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new FontIcon
            {
                Glyph = client.KindGlyph,
                FontSize = 16,
                Foreground = new SolidColorBrush(Accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(badge, 0);
        card.Children.Add(badge);

        // 2) 主体：名称 / 徽标行 / 无线信息
        var body = new StackPanel { Spacing = 4 };
        body.Children.Add(new TextBlock
        {
            Text = client.NameText,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        // 徽标行：接入方式 + 地址（+ 有线的 DNS 提示）
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        badges.Children.Add(BuildChip(client.AccessText, Accent));
        if (!string.IsNullOrEmpty(client.Ip))
        {
            badges.Children.Add(BuildChip(client.Ip, Muted));
        }
        if (client.Wireless)
        {
            var band = RadioBandOf(client.WirelessIface);
            if (band.Length > 0) badges.Children.Add(BuildChip(band, UiPalette.Success));
        }
        else
        {
            badges.Children.Add(BuildChip("有线", Warning));
        }
        body.Children.Add(badges);

        // 无线第二行：SSID · 频段
        if (client.Wireless)
        {
            var ssid = RadioSsidOf(client.WirelessIface);
            var parts = new List<string>();
            if (ssid.Length > 0) parts.Add(ssid);
            if (!string.IsNullOrEmpty(client.WirelessIface)) parts.Add(client.WirelessIface);
            if (parts.Count > 0)
            {
                body.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", parts),
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Muted),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
        }

        Grid.SetColumn(body, 1);
        card.Children.Add(body);

        // 3) 右侧：信号条 + dBm；下行速率
        var right = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        var sigRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        sigRow.Children.Add(BuildSignalBars(client.SignalBars));
        sigRow.Children.Add(new TextBlock
        {
            Text = client.SignalText,
            FontSize = 12,
            Foreground = new SolidColorBrush(client.Wireless && client.SignalDbm != 0
                ? (client.SignalDbm >= -60 ? Success : client.SignalDbm >= -70 ? Warning : Danger)
                : Muted),
        });
        right.Children.Add(sigRow);

        var rate = client.RateText;
        right.Children.Add(new TextBlock
        {
            Text = rate,
            FontSize = 12,
            Foreground = new SolidColorBrush(client.Wireless
                ? Muted
                : (client.IsFastLink ? Success : Warning)),
            HorizontalAlignment = HorizontalAlignment.Right,
        });
        Grid.SetColumn(right, 2);
        card.Children.Add(right);

        // WinUI 3 简约条目框：细描边 + 圆角浅底，不再叠加玻璃外沿与浮层阴影。
        var surface = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrush("CardBackgroundBrush"),
            BorderBrush = ThemeBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = card,
        };
        surface.PointerEntered += (_, _) => surface.Background = ThemeBrush("NavHoverBrush");
        surface.PointerExited += (_, _) => surface.Background = ThemeBrush("CardBackgroundBrush");
        return surface;
    }

    /// <summary>按主题字典取画笔；缺省时退回透明，避免建卡时抛异常。</summary>
    private static Brush ThemeBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static Border BuildChip(string text, Color color) => new()
    {
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 1, 8, 1),
        Background = new SolidColorBrush(Color.FromArgb(24, color.R, color.G, color.B)),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(color),
        },
    };

    /// <summary>四格信号条：亮起的格数 = SignalBars。</summary>
    private static UIElement BuildSignalBars(int bars)
    {
        var host = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (var i = 0; i < 4; i++)
        {
            var lit = i < bars;
            host.Children.Add(new Border
            {
                Width = 3,
                Height = 4 + i * 3,
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(lit
                    ? (bars >= 3 ? Success : bars == 2 ? Warning : Danger)
                    : UiPalette.NeutralOverlay),
            });
        }
        return host;
    }

    /// <summary>
    /// 设备状态卡片中的内存用量细条。
    /// </summary>
    private void SetMemFill(double percent)
    {
        if (MemFill is null || MemCardHost is null) return;
        if (double.IsNaN(percent) || percent < 0) { MemFill.Width = 0; return; }

        var hostWidth = MemCardHost.ActualWidth;
        if (hostWidth <= 0) return;

        var target = Math.Clamp(percent, 0, 100) / 100.0 * hostWidth;
        MemFill.Width = target;
    }

    private string RadioSsidOf(string iface)    {
        if (string.IsNullOrEmpty(iface) || _radios is null) return string.Empty;
        var radio = _radios.FirstOrDefault(r => string.Equals(r.Device, iface, StringComparison.OrdinalIgnoreCase));
        return radio?.Ssid ?? string.Empty;
    }

    private string RadioBandOf(string iface)
    {
        if (string.IsNullOrEmpty(iface) || _radios is null) return string.Empty;
        var radio = _radios.FirstOrDefault(r => string.Equals(r.Device, iface, StringComparison.OrdinalIgnoreCase));
        return radio is null ? string.Empty : BandLabel(radio.BandGhz);
    }


    private async void OnLatencyAllClick(object sender, RoutedEventArgs e)
        => await RunLatencyAsync(_latencyTargets.ToList());

    private async void OnLatencyAddClick(object sender, RoutedEventArgs e)
    {
        if (LatencyBusy) return;
        int version = _viewVersion;
        var nameBox = new TextBox { PlaceholderText = "例如 Netflix", Header = "名称", FontSize = 12 };
        var hostBox = new TextBox { PlaceholderText = "域名或 IP，例如 netflix.com", Header = "目标", FontSize = 12 };
        var panel = new StackPanel { Spacing = 8, Width = 320 };
        panel.Children.Add(nameBox);
        panel.Children.Add(hostBox);
        panel.Children.Add(new TextBlock
        {
            Text = "从路由器出口测 HTTPS 延迟；若固件没有 curl，则测 ICMP 往返时延。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Muted),
            TextWrapping = TextWrapping.Wrap,
        });

        var dialog = new ContentDialog
        {
            Title = "添加自定义目标",
            Content = panel,
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !IsCurrentView(version)) return;

        var name = nameBox.Text.Trim();
        var host = hostBox.Text.Trim();
        if (name.Length == 0 || !RouterLatencyTargetStore.IsValidHost(host))
        {
            LatencyFooter.Text = "添加失败：名称不能为空，目标只能是域名或 IP（不含空格与特殊字符）";
            return;
        }

        if (_latencyTargets.Any(t => t.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
        {
            LatencyFooter.Text = $"该目标已存在：{host}";
            return;
        }

        var target = new RouterLatencyTarget
        {
            Id = RouterLatencyTargetStore.NewId(name),
            Name = name,
            Host = host,
            IsCustom = true,
        };
        _latencyTargets.Add(target);
        RouterLatencyTargetStore.Save(_latencyTargets);
        RenderLatencyRows();
        await RunLatencyAsync(new[] { target });
    }

    private async Task RunLatencyAsync(IReadOnlyList<RouterLatencyTarget> targets)
    {
        if (!_loaded || LatencyBusy || targets.Count == 0) return;
        if (RouterRuntime.Current is null)
        {
            foreach (var target in targets)
                _latencyResults[target.Id] = new RouterLatencyResult
                {
                    TargetId = target.Id,
                    Host = target.Host,
                    Status = RouterLatencyStatus.Failed,
                    Error = "未选择路由器",
                    MeasuredAtUtc = DateTime.UtcNow,
                };
            RenderLatencyRows();
            LatencyFooter.Text = "未选择设备：请先在「设备」页添加或编辑路由器";
            return;
        }

        int version = _viewVersion;
        foreach (var target in targets)
        {
            _pendingLatency.Add(target.Id);
            _latencyResults.Remove(target.Id);
        }
        RenderLatencyRows();
        LatencyAllButton.IsEnabled = false;
        LatencyAddButton.IsEnabled = false;
        LatencyFooter.Text = $"正在从路由器出口测试 {targets.Count} 个目标…";
        try
        {
            var results = await RouterRuntime.Service.MeasureLatencyAsync(targets);
            if (!IsCurrentView(version) || !RouterRuntime.IsActivated) return;
            var returned = results.Select(result => result.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var result in results) _latencyResults[result.TargetId] = result;
            foreach (var target in targets.Where(target => !returned.Contains(target.Id)))
            {
                _latencyResults[target.Id] = new RouterLatencyResult
                {
                    TargetId = target.Id,
                    Host = target.Host,
                    Status = RouterLatencyStatus.Failed,
                    Error = "本次测试未返回结果",
                    MeasuredAtUtc = DateTime.UtcNow,
                };
            }
            var missing = targets.Count(target => !returned.Contains(target.Id));
            LatencyFooter.Text = missing == 0
                ? $"本次测试完成 · {DateTime.Now:HH:mm:ss}"
                : $"{missing} 个目标未返回结果 · 检查路由器连接后重试";
        }
        finally
        {
            if (IsCurrentView(version))
            {
                _pendingLatency.Clear();
                LatencyAllButton.IsEnabled = true;
                LatencyAddButton.IsEnabled = true;
                RenderLatencyRows();
            }
        }
    }

    private void RenderLatencyRows()
    {
        LatencyRows.Children.Clear();
        foreach (var target in _latencyTargets)
            LatencyRows.Children.Add(BuildLatencyRow(target));
        LatencyHint.Text = "从路由器测量 HTTPS 延迟，无 curl 时测 ICMP 往返。";
    }

    private FrameworkElement BuildLatencyRow(RouterLatencyTarget target)
    {
        _latencyResults.TryGetValue(target.Id, out var result);
        bool pending = _pendingLatency.Contains(target.Id);
        var statusColor = result?.Status switch
        {
            RouterLatencyStatus.Ok => Success,
            RouterLatencyStatus.Timeout => Warning,
            RouterLatencyStatus.Failed => Danger,
            _ => pending ? Accent : Muted,
        };
        var row = new Grid
        {
            ColumnSpacing = 8,
            MinHeight = 64,
            BorderBrush = new SolidColorBrush(UiPalette.HairlineStroke),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(statusColor) });
        var identity = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(new TextBlock
        {
            Text = target.Name,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        identity.Children.Add(new TextBlock
        {
            Text = target.Host,
            FontSize = 12,
            Foreground = new SolidColorBrush(Muted),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        ToolTipService.SetToolTip(identity, target.Name + "\n" + target.Host);
        Grid.SetColumn(identity, 1);
        row.Children.Add(identity);

        // The router returns a single headline reading. Do not infer a trend from one request.
        var value = new TextBlock
        {
            Text = pending ? "测试中" : result is null ? "未测" :
                result.Status != RouterLatencyStatus.Ok ? result.StatusText :
                !double.IsFinite(result.HeadlineMs) || result.HeadlineMs <= 0 ? "无数据" :
                result.HeadlineMs < 1 ? "<1 ms" : $"{result.HeadlineMs:0} ms",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(statusColor),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (result is not null)
        {
            string method = result.UsedPing ? "ICMP 平均往返" : result.TlsMs > 0 ? "HTTPS 握手" : "HTTPS 请求";
            ToolTipService.SetToolTip(value, $"{(result.Error.Length > 0 ? result.Error : method)} · {result.TimeText}");
        }
        Grid.SetColumn(value, 2);
        row.Children.Add(value);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button ActionButton(string glyph, string label)
        {
            var button = new Button
            {
                Width = 30, Height = 30, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0), IsEnabled = !LatencyBusy,
                Content = new FontIcon { Glyph = glyph, FontSize = 12, Foreground = new SolidColorBrush(Muted) },
            };
            ToolTipService.SetToolTip(button, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            buttons.Children.Add(button);
            return button;
        }
        ActionButton("\uE72C", "测试 " + target.Name).Click += async (_, _) => await RunLatencyAsync(new[] { target });
        if (target.IsCustom)
            ActionButton("\uE74D", "移除 " + target.Name).Click += (_, _) => RemoveLatencyTarget(target);
        Grid.SetColumn(buttons, 3);
        row.Children.Add(buttons);
        return row;
    }

    private void RemoveLatencyTarget(RouterLatencyTarget target)
    {
        if (LatencyBusy) return;
        _latencyTargets.RemoveAll(t => t.Id == target.Id);
        _latencyResults.Remove(target.Id);
        RouterLatencyTargetStore.Save(_latencyTargets);
        RenderLatencyRows();
        LatencyFooter.Text = $"已移除 {target.Name}";
    }

    private static Border MakePill(string text, Color background, Color foreground, bool outlined = false)
    {
        return new Border
        {
            Background = new SolidColorBrush(background),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 2),
            BorderThickness = outlined ? new Thickness(1) : new Thickness(0),
            BorderBrush = outlined ? new SolidColorBrush(UiPalette.WithAlpha(Accent, 60)) : null,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(foreground),
            },
        };
    }

    private static string FormatUptime(double seconds)    {
        if (seconds <= 0) return "—";
        var span = TimeSpan.FromSeconds(seconds);
        return span.Days > 0
            ? $"{span.Days} 天 {span.Hours} 小时"
            : span.Hours > 0 ? $"{span.Hours} 小时 {span.Minutes} 分" : $"{span.Minutes} 分";
    }

    /// <summary>2.462 → "2.4 GHz", 5.180 → "5 GHz": firmware reports centre frequencies.</summary>
    private static string BandLabel(string ghz)
    {
        if (double.TryParse(ghz, out var value))
            return value < 3 ? "2.4 GHz" : value > 4 ? "5 GHz" : $"{value:0.#} GHz";
        return ghz.Length > 0 ? ghz : "—";
    }
}






