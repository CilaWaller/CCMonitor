using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Threading.Tasks;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Net;
using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Pages;

public sealed partial class BarPage : Page
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _viewQueue =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private bool _syncing;
    private bool _rendering;
    private int _quotaBuildVersion;
    private IReadOnlyList<ProviderCardSnapshot> _quotaProviders = Array.Empty<ProviderCardSnapshot>();
    private bool _previewPending;
    private bool _reordering;
    private bool _oneQuotaColumn;
    private DispatcherTimer? _previewTimer;

    public BarPage()
    {
        InitializeComponent();
        PluginDirectoryMonitor.Attach(this, () =>
        {
            BuildPreviewStyleOptions();
            UpdateStyleSelection();
            CaptureRealPreview();
        });
        _syncing = true;
        OpacitySlider.Minimum = 30;
        OpacitySlider.Maximum = 100;
        OpacitySlider.StepFrequency = 1;
        FontSlider.Minimum = 8;
        FontSlider.Maximum = 20;
        FontSlider.StepFrequency = 1;
        FontSlider.Value = 12;
        PositionSlider.Minimum = 0;
        PositionSlider.Maximum = 100;
        PositionSlider.StepFrequency = 1;
        NavigationCacheMode = NavigationCacheMode.Required;
        if (App.UiSmokeProfile is null)
            IpGeoService.Updated += info => DispatcherQueue.TryEnqueue(UpdateIpPanel);
        SizeChanged += (_, _) => ApplyContentWidth();
        Unloaded += (_, _) =>
        {
            CoreEventService.Updated -= OnQuotaUpdated;
            AppServices.HostProviders.Updated -= OnQuotaUpdated;
            ConnectivityService.Changed -= OnConnectivityChanged;
            ConnectivityService.Updated -= OnConnectivityChanged;
            ++_quotaBuildVersion;
        };
        Loaded += (_, _) =>
        {
            CoreEventService.Updated += OnQuotaUpdated;
            AppServices.HostProviders.Updated += OnQuotaUpdated;
            ConnectivityService.Changed += OnConnectivityChanged;
            ConnectivityService.Updated += OnConnectivityChanged;
            ApplyContentWidth();
            SyncSettings();
            SyncPositionUi();
            BuildQuotaItems();
            BuildLatencyItems();

            BuildPreviewStyleOptions();

            UpdateIpPanel();
            // 页面打开就顺手补一次过期查询；命中缓存时是空操作。
            if (App.UiSmokeProfile is null && IpToggle.IsOn) IpGeoService.KickIfStale();
            StatusText.Text = TaskbarBarWindow.StateText;
            SyncButtons();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                RefreshSegments();
                CaptureRealPreview();
            });

            // 真实截图预览跟着悬浮条走，不靠静态 XAML。
            _previewTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _previewTimer.Tick -= OnPreviewTimerTick;
            _previewTimer.Tick += OnPreviewTimerTick;
            _previewTimer.Start();
        };
        Unloaded += (_, _) => _previewTimer?.Stop();
        // Re-wrap the preview when the card width changes (window resize).
        PreviewBar.SizeChanged += (_, _) =>
        {
            if (IsLoaded) RefreshSegments();
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!IsLoaded) return;
        // 页面缓存复用：每次切回来都按最新供应商列表重建“显示内容”，
        // 否则刚在总览页添加的套餐会一直停在旧列表里。
        SyncSettings();
        BuildQuotaItems();
        BuildLatencyItems();
        RefreshSegments();
    }

    private void OnPreviewTimerTick(object? sender, object e)
    {
        // 慢采样跨过定时器周期时，保留本次结果。只有用户操作才排队重绘。
        if (!_rendering) RefreshSegments();
        StatusText.Text = TaskbarBarWindow.StateText;
        SyncButtons();
    }

    /// <summary>
    /// 构建「套餐余量」勾选项。条目来自总览页的供应商列表，
    /// 勾选结果写进 UiSettings.BarQuotaIds（空集合 = 全部）。
    /// 对应 C 版 bar->items[] + 每实例勾选的语义。
    /// </summary>
    private void BuildQuotaItems()
    {
        _ = BuildQuotaItemsAsync();
    }

    private void OnQuotaUpdated(object? sender, EventArgs e) =>
        _viewQueue.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            BuildQuotaItems();
            RefreshSegments();
        });

    private async Task BuildQuotaItemsAsync()
    {
        if (QuotaItemHost is null) return;
        int version = ++_quotaBuildVersion;
        IReadOnlyList<ProviderCardSnapshot> providers;
        try
        {
            // core + host 查询放到后台；结果回来之前保留旧列表，页面不冻结。
            providers = await QuotaSelectionService.EnabledProvidersAsync();
        }
        catch (Exception ex)
        {
            Program.Log("BarPage.BuildQuotaItems", ex);
            return;
        }
        if (!IsLoaded || version != _quotaBuildVersion) return;
        if (QuotaSelectionService.EnsureNewProvidersSelected(providers))
        {
            TaskbarBarWindow.Repaint();
            SystemSaverService.ApplyToRunningSaver();
        }
        _quotaProviders = providers;
        RenderQuotaItems(providers);
    }

    private void RenderQuotaItems(IReadOnlyList<ProviderCardSnapshot> providers)
    {
        if (QuotaItemHost is null) return;
        QuotaItemHost.Children.Clear();
        QuotaItemHost.ColumnDefinitions.Clear();
        QuotaItemHost.RowDefinitions.Clear();
        int columns = _reordering || _oneQuotaColumn ? 1 : 2;
        for (int i=0;i<columns;i++) QuotaItemHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,GridUnitType.Star) });
        Reorder.Visibility = providers.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (providers.Count == 0)
        {
            QuotaEmptyText.Visibility = Visibility.Visible;
            return;
        }
        QuotaEmptyText.Visibility = Visibility.Collapsed;

        var selected = UiSettings.Current.BarQuotaIds ?? Array.Empty<string>();
        var ordered = QuotaSelectionService.OrderedForDisplay(providers);
        var selectedOrder = QuotaSelectionService.SelectedInOrder(providers);

        foreach (var provider in ordered)
        {
            var id = provider.Id;
            bool isSelected = QuotaSelectionService.IsSelected(id, selected);
            int selectedIndex = -1;
            for (int i = 0; i < selectedOrder.Count; i++)
            {
                if (string.Equals(selectedOrder[i].Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIndex = i;
                    break;
                }
            }

            var label = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(provider.Name) ? provider.KindName : provider.Name,
                Style = TryStyle("Body"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            // 显示状态提示：查询失败/未配置的条目勾上也读不到数据
            var stateText = new TextBlock
            {
                Text = provider.StateText,
                Style = TryStyle("Tiny"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };

            var check = new CheckBox
            {
                IsChecked = isSelected,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Content = label,
            };
            check.Checked += (_, _) => ToggleQuota(id, true);
            check.Unchecked += (_, _) => ToggleQuota(id, false);

            var orderButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed,
            };
            var up = new Button
            {
                Content = "↑",
                Style = TryStyle("GhostButton"),
                FontSize = 12,
                MinWidth = 26,
                MinHeight = 24,
                Padding = new Thickness(0),
                IsEnabled = isSelected && selectedIndex > 0,
            };
            ToolTipService.SetToolTip(up, "上移一位（任务栏/屏保同时生效）");
            up.Click += (_, _) => MoveQuota(id, -1);

            var down = new Button
            {
                Content = "↓",
                Style = TryStyle("GhostButton"),
                FontSize = 12,
                MinWidth = 26,
                MinHeight = 24,
                Padding = new Thickness(0),
                IsEnabled = isSelected && selectedIndex >= 0 && selectedIndex < selectedOrder.Count - 1,
            };
            ToolTipService.SetToolTip(down, "下移一位（任务栏/屏保同时生效）");
            down.Click += (_, _) => MoveQuota(id, 1);

            orderButtons.Children.Add(up);
            orderButtons.Children.Add(down);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(check, 0);
            Grid.SetColumn(stateText, 1);
            Grid.SetColumn(orderButtons, 2);
            grid.Children.Add(check);
            grid.Children.Add(stateText);
            grid.Children.Add(orderButtons);

            ToolTipService.SetToolTip(check, provider.Name + " · " + provider.StateText);
            stateText.Visibility = _reordering ? Visibility.Visible : Visibility.Collapsed;
            orderButtons.Visibility = _reordering && isSelected ? Visibility.Visible : Visibility.Collapsed;
            int iRow = QuotaItemHost.Children.Count;
            if (iRow % columns == 0) QuotaItemHost.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            Grid.SetColumn(grid,iRow%columns); Grid.SetRow(grid,iRow/columns);
            QuotaItemHost.Children.Add(grid);
        }
    }

    private void MoveQuota(string id, int delta)
    {
        if (_quotaProviders.Count == 0) return;
        if (!QuotaSelectionService.MoveSelectedInOrder(id, delta, _quotaProviders)) return;
        RenderQuotaItems(_quotaProviders);
        TaskbarBarWindow.Repaint();
        SystemSaverService.ApplyToRunningSaver();
        RefreshSegments();
        CaptureRealPreview();
    }

    /// <summary>
    /// 「延迟测试」勾选项：目标来自设置页的连通性测试列表，勾选结果写进
    /// connectivity.json 的 ShowInBar；勾选的目标跟在套餐余量之后显示在悬浮条上。
    /// </summary>
    private void BuildLatencyItems() => RenderLatencyItems();

    private void OnConnectivityChanged(object? sender, EventArgs e) =>
        _viewQueue.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            RenderLatencyItems();
            RefreshSegments();
            TaskbarBarWindow.Repaint();
        });

    private void RenderLatencyItems()
    {
        if (LatencyItemHost is null) return;
        LatencyItemHost.Children.Clear();
        LatencyItemHost.ColumnDefinitions.Clear();
        LatencyItemHost.RowDefinitions.Clear();
        int columns = _oneQuotaColumn ? 1 : 2;
        for (int i = 0; i < columns; i++)
            LatencyItemHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var targets = ConnectivityService.TargetsSnapshot();
        LatencyEmptyText.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LatencyHintText.Text = targets.Count == 0 ? string.Empty : "勾选的目标显示在套餐余量之后";

        foreach (var target in targets)
        {
            var id = target.Id;
            var check = new CheckBox
            {
                IsChecked = target.ShowInBar,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = target.Name,
                    Style = TryStyle("Body"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };
            ToolTipService.SetToolTip(check, target.Name + " · " + target.Url);
            check.Checked += (_, _) => ToggleLatency(id, true);
            check.Unchecked += (_, _) => ToggleLatency(id, false);

            string latencyText = "未测试";
            Brush latencyBrush = TryBrush("TextTertiaryBrush", UiPalette.TextSecondary);
            if (ConnectivityService.TryGetResult(id, out var latencyResult))
            {
                latencyText = latencyResult.Text;
                latencyBrush = TryBrush(latencyResult.Ok ? "SuccessBrush" : "DangerBrush", UiPalette.Danger);
            }
            var latency = new TextBlock
            {
                Text = latencyText,
                Style = TryStyle("Tiny"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Foreground = latencyBrush,
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(latency, 1);
            grid.Children.Add(check);
            grid.Children.Add(latency);

            int index = LatencyItemHost.Children.Count;
            if (index % columns == 0)
                LatencyItemHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(grid, index % columns);
            Grid.SetRow(grid, index / columns);
            LatencyItemHost.Children.Add(grid);
        }
    }

    private void ToggleLatency(string id, bool show)
    {
        ConnectivityService.SetShowInBar(id, show);
        TaskbarBarWindow.Repaint();
        RefreshSegments();
    }

    /// <summary>
    /// 双栏卡片必须跟随视口宽度；否则左侧卡片按内容自然宽度撑开，
    /// 右侧「显示效果」会被挤出窗口（默认 1040 宽时尤其明显）。
    /// </summary>
    private void ApplyContentWidth()
    {
        if (OptionsGrid is null) return;
        double width = ActualWidth - 48;
        if (width <= 0) return;
        PageHint.Visibility = width >= 530 ? Visibility.Visible : Visibility.Collapsed;
        PreviewStyleCombo.Width = width >= 480 ? 164 : 125;
        bool single = width >= 710 && width < 840 || width < 435;
        if (_oneQuotaColumn != single)
        {
            _oneQuotaColumn = single;
            RenderQuotaItems(_quotaProviders);
            RenderLatencyItems();
        }
        bool stacked = width < 710;
        OptionsGrid.RowSpacing = stacked ? 14 : 0;
        // 窄窗先呈现皮肤和预览，避免隔着整张显示项列表才能切换皮肤。
        Grid.SetRow(ContentCard, stacked ? 1 : 0);
        Grid.SetColumnSpan(ContentCard, stacked ? 2 : 1);
        Grid.SetRow(AppearanceCard, 0);
        Grid.SetColumn(AppearanceCard, stacked ? 0 : 1);
        Grid.SetColumnSpan(AppearanceCard, stacked ? 2 : 1);
    }

    private void BuildPreviewStyleOptions()
    {
        PreviewStyleCombo.Items.Clear();
        foreach (var style in BarStyleCatalog.All)
            PreviewStyleCombo.Items.Add(new ComboBoxItem { Content = style.Name, Tag = style.Id });
        SyncPreviewStyleOption();
    }

    private void SyncPreviewStyleOption()
    {
        if (PreviewStyleCombo is null) return;
        var id = BarStyleCatalog.Normalize(UiSettings.Current.BarStyle);
        foreach (var item in PreviewStyleCombo.Items.OfType<ComboBoxItem>())
        {
            if (!string.Equals(item.Tag?.ToString(), id, StringComparison.OrdinalIgnoreCase)) continue;
            bool prior = _syncing;
            _syncing = true;
            try { PreviewStyleCombo.SelectedItem = item; }
            finally { _syncing = prior; }
            return;
        }
    }

    private void OnPreviewStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || PreviewStyleCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return;
        SelectBarStyle(id);
    }

    private void SelectBarStyle(string id)
    {
        var settings = UiSettings.Current;
        settings.BarStyle = BarStyleCatalog.Normalize(id);
        try { settings.Save(); } catch (Exception ex) { Program.Log("BarPage.SelectBarStyle", ex); }

        UpdateStyleSelection();
        SyncPreviewStyleOption();
        TaskbarBarWindow.Repaint();
        SyncPositionUi();
        RefreshSegments();
        CaptureRealPreview();
    }

    private void UpdateStyleSelection()
    {
        var skin = BarStyleCatalog.Get(UiSettings.Current.BarStyle);
        CapsuleRow.Visibility = skin.Renderer is "prism" or "tide" ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(PreviewStyleCombo,skin.Desc);
    }

    private void OnReorder(object sender, RoutedEventArgs e)
    {
        _reordering = !_reordering;
        Reorder.Content = _reordering ? "完成" : "调整顺序";
        RenderQuotaItems(_quotaProviders);
    }

    private void SyncButtons()
    {
        bool opened = TaskbarBarWindow.IsOpen;
        OpenAction.Visibility = opened ? Visibility.Collapsed : Visibility.Visible;
        CloseAction.Visibility = opened ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleQuota(string providerId, bool isSelected)
    {
        QuotaSelectionService.SetSelected(providerId, isSelected, _quotaProviders);

        // 勾选变化会改变「已显示列表」的先后和上下移按钮可用性；
        // 不能只刷新右侧预览，否则列表里的 ↑↓ 状态会和实际顺序脱节。
        RenderQuotaItems(_quotaProviders);
        TaskbarBarWindow.Repaint();
        RefreshSegments();
        // 屏保进程读取同一份 ui-settings.json，立即通知它重读。
        SystemSaverService.ApplyToRunningSaver();
    }

    private void OnOpenBarClicked(object sender, RoutedEventArgs e)
    {
        if (App.UiSmokeProfile is not null)
        {
            StatusText.Text = "仅限预览";
            return;
        }
        TaskbarBarWindow.Open();
        StatusText.Text = TaskbarBarWindow.IsOpen ? TaskbarBarWindow.StateText : "打开失败";
        UiSettings.Current.BarEnabled = TaskbarBarWindow.IsOpen;
        UiSettings.Current.Save();
        SyncPositionUi();
        RefreshSegments();
    }

    private void OnHideBarClicked(object sender, RoutedEventArgs e)
    {
        TaskbarBarWindow.Close();
        StatusText.Text = "已关闭";
        RefreshSegments();
        UiSettings.Current.BarEnabled = false;
        UiSettings.Current.Save();
        SyncPositionUi();
    }

    private void SyncSettings()
    {
        _syncing = true;
        try
        {
            var settings = UiSettings.Current;
            SystemToggle.IsOn = settings.BarSystem;
            CapsuleToggle.IsOn = settings.BarCapsule;
            CpuToggle.IsEnabled = RamToggle.IsEnabled = GpuToggle.IsEnabled = VramToggle.IsEnabled = settings.BarSystem;
            CpuToggle.IsChecked = settings.BarShowCpu;
            RamToggle.IsChecked = settings.BarShowRam;
            GpuToggle.IsChecked = settings.BarShowGpu;
            VramToggle.IsChecked = settings.BarShowVram;
            if (IpToggle is not null) IpToggle.IsOn = settings.BarShowIp;
            OpacitySlider.Value = Math.Clamp(settings.BarOpacity, 30, 100);
            FontSlider.Value = settings.BarFontSize > 0 ? Math.Clamp(settings.BarFontSize, 8, 20) : 12;
            UpdateValueLabels();
            UpdateStyleSelection();
        }
        finally { _syncing = false; }
        SyncPreviewStyleOption();
    }

    private void SyncPositionUi()
    {
        SyncButtons();
        var percent = TaskbarBarWindow.HorizontalPercent();
        _syncing = true;
        PositionSlider.IsEnabled = percent.HasValue;
        PositionSlider.Value = percent ?? 50;
        PositionValueText.Text = percent.HasValue ? $"{percent.Value}%" : "—";
        PositionHint.Text = percent.HasValue ? "拖动滑块调整位置，自动避开系统托盘。" : "打开悬浮条后可调整位置，自动避开系统托盘。";
        _syncing = false;
    }

    private void UpdateValueLabels()
    {
        OpacityValueText.Text = $"{OpacitySlider.Value:0}%";
        FontValueText.Text = $"{FontSlider.Value:0} px";
    }

    private void OnSystemToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        CpuToggle.IsEnabled = RamToggle.IsEnabled = GpuToggle.IsEnabled = VramToggle.IsEnabled = SystemToggle.IsOn;
        UiSettings.Current.BarSystem = SystemToggle.IsOn;
        UiSettings.Current.Save();
        TaskbarBarWindow.Repaint();

        RefreshSegments();
    }

    private void OnCapsuleToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        UiSettings.Current.BarCapsule = CapsuleToggle.IsOn;
        UiSettings.Current.Save();
        TaskbarBarWindow.Repaint();
        RefreshSegments();
    }

    private void OnIpToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        UiSettings.Current.BarShowIp = IpToggle.IsOn;
        if (App.UiSmokeProfile is null && IpToggle.IsOn) IpGeoService.KickIfStale();
        UiSettings.Current.Save();
        UpdateIpPanel();
        TaskbarBarWindow.Repaint();
        RefreshSegments();
    }

    private async void OnIpRefreshClicked(object sender, RoutedEventArgs e)
    {
        if (App.UiSmokeProfile is not null) return;
        IpRefreshButton.IsEnabled = false;
        IpSubText.Text = "正在查询出口 IP…";
        try
        {
            await IpGeoService.RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            Program.Log("BarPage.IpRefresh", ex);
        }
        finally
        {
            IpRefreshButton.IsEnabled = true;
            UpdateIpPanel();
            TaskbarBarWindow.Repaint();
        }
    }

    /// <summary>把当前 IP 归属结果贴到「网络」区（国旗 + 地址 + 国家/城市 + 时间）。</summary>
    private void UpdateIpPanel()
    {
        if (IpFlagHost is null) return;
        IpPanel.Visibility = IpToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        // 隔离预览也不读取正常用户的出口地址缓存。
        if (App.UiSmokeProfile is not null)
        {
            IpFlagHost.Child = FlagKit.Build(string.Empty, 40, 27);
            IpText.Text = "预览模式未查询出口 IP";
            IpSubText.Text = "正常使用时每 10 分钟自动刷新";
            IpRefreshButton.IsEnabled = false;
            return;
        }
        var geo = IpGeoService.Current;
        try
        {
            IpFlagHost.Child = FlagKit.Build(geo.CountryCode, 40, 27);
        }
        catch (Exception ex)
        {
            Program.Log("BarPage.UpdateIpPanel", ex);
        }

        if (geo.HasData)
        {
            var place = string.IsNullOrWhiteSpace(geo.City)
                ? geo.CountryName
                : $"{geo.CountryName} · {geo.City}";
            var code = string.IsNullOrWhiteSpace(geo.CountryCode) ? string.Empty : $" ({geo.CountryCode})";
            IpText.Text = string.IsNullOrWhiteSpace(geo.Ip) ? $"{place}{code}" : $"{geo.Ip}  {place}{code}";
            IpSubText.Text = geo.UpdatedUtc == default
                ? "尚未成功识别"
                : $"更新于 {geo.UpdatedUtc.ToLocalTime():HH:mm} · 10 分钟内自动刷新";
        }
        else
        {
            IpText.Text = "未识别到出口 IP";
            IpSubText.Text = string.IsNullOrWhiteSpace(geo.LastError)
                ? "网络不可达时保留上一次结果"
                : geo.LastError;
        }
    }

    private void OnItemToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var settings = UiSettings.Current;
        settings.BarShowCpu = CpuToggle.IsChecked == true;
        settings.BarShowRam = RamToggle.IsChecked == true;
        settings.BarShowGpu = GpuToggle.IsChecked == true;
        settings.BarShowVram = VramToggle.IsChecked == true;
        settings.Save();
        TaskbarBarWindow.Repaint();

        RefreshSegments();
    }

    private void OnOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateValueLabels();
        if (_syncing) return;
        UiSettings.Current.BarOpacity = (int)Math.Round(e.NewValue);
        UiSettings.Current.Save();
        TaskbarBarWindow.Repaint();
        RefreshSegments();
    }

    private void OnFontChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateValueLabels();
        if (_syncing) return;
        UiSettings.Current.BarFontSize = (int)Math.Round(e.NewValue);
        UiSettings.Current.Save();
        TaskbarBarWindow.Repaint();
        RefreshSegments();
    }

    private void OnPositionChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncing) return;
        int percent = (int)Math.Round(e.NewValue);
        PositionValueText.Text = $"{percent}%";
        TaskbarBarWindow.SetHorizontalPercent(percent);
    }

    private void RefreshSegments()
    {
        _ = RefreshSegmentsAsync();
    }

    private async Task RefreshSegmentsAsync()
    {
        if (_rendering)
        {
            _previewPending = true;
            return;
        }
        _rendering = true;
        try
        {
            do
            {
                _previewPending = false;
                var style = BarStyleCatalog.Get(UiSettings.Current.BarStyle);
                var result = await Task.Run(() =>
                {
                    var data = TaskbarBarWindow.PreviewData();
                    var gallery = TaskbarBarWindow.RenderGallery(style, data.Preview, data.System);
                    return (data, gallery);
                });
                if (!IsLoaded) return;
                if (_previewPending || style.Id != UiSettings.Current.BarStyle) continue;
                RenderStylePreviews(result.gallery, style);
                if (!style.Tiles) RenderSegments(result.data.Preview, result.data.System);
                if (TaskbarBarWindow.IsOpen && App.UiSmokeProfile is null) CaptureRealPreview();
            } while (_previewPending);
        }
        catch (Exception ex)
        {
            Program.Log("BarPage.RefreshSegments", ex);
        }
        finally
        {
            _rendering = false;
        }
    }

    private static WriteableBitmap ToBitmap(TaskbarBarWindow.BarFrame frame)
    {
        var bitmap = new WriteableBitmap(frame.Width, frame.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(MemoryMarshal.AsBytes(frame.Pixels.AsSpan()));
        bitmap.Invalidate();
        return bitmap;
    }

    private void RenderStylePreviews(TaskbarBarWindow.BarGallery gallery, BarStyleSpec style)
    {
        var backdrop = new SolidColorBrush(gallery.Light
            ? Color.FromArgb(255, 220, 230, 244)
            : Color.FromArgb(255, 23, 35, 57));
        if (gallery.Selected is null)
        {
            SkinPreviewImage.Visibility = Visibility.Collapsed;
            SkinPreviewImage.Source = null;
            return;
        }
        TaskbarStrip.Background = backdrop;
        PreviewBar.Visibility = Visibility.Collapsed;
        PreviewShot.Visibility = Visibility.Collapsed;
        SkinPreviewImage.Source = ToBitmap(gallery.Selected);
        SkinPreviewImage.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(TaskbarStrip, $"{style.Name} · 实时采样 · 按任务栏高度等比缩放，最多显示 20 项指标");
    }

    private void RenderSegments(
        IReadOnlyList<TaskbarBarWindow.PreviewSegment> segments,
        IReadOnlyList<(string Label, string Value, int Color)> system)
    {
        SegmentHost.Children.Clear();
        SystemGridHost.Children.Clear();

        var settings = UiSettings.Current;
        var style = BarStyleCatalog.Get(settings.BarStyle);
        bool light = TaskbarBarWindow.IsLightTaskbar();
        double font = Math.Min(15, (settings.BarFontSize > 0 ? Math.Clamp(settings.BarFontSize, 8, 20) : 12) * style.SizeScale);
        var nameColor = ColorFromInt(TaskbarBarWindow.NameColorArgb);
        var muted = ColorFromInt(TaskbarBarWindow.MutedColorArgb);

        // 四种版式都是原生嵌字：预览条自身透明，只显示文字；
        // 底色用当前任务栏的浅/深样张，和真实条保持同一对比关系。
        TaskbarStrip.Background = new SolidColorBrush(light
            ? Color.FromArgb(0xFF, 0xF2, 0xF3, 0xF5)
            : Color.FromArgb(0xFF, 0x1F, 0x23, 0x28));
        PreviewBar.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        PreviewBar.Opacity = 1;
        PreviewBar.CornerRadius = new CornerRadius(4);

        double systemW = 0;
        if (system.Count > 0)
        {
            var colW = new double[2];
            for (int i = 0; i < system.Count; i++)
            {
                double w = MeasureText(system[i].Label, font, false, style.FontFace) + 5
                         + MeasureText(system[i].Value, font, true, style.FontFace);
                colW[i % 2] = Math.Max(colW[i % 2], w);
            }
            int cols = system.Count > 1 ? 2 : 1;
            systemW = cols > 1 ? colW[0] + 14 + colW[1] : colW[0];

            for (int i = 0; i < system.Count; i++)
            {
                var cell = BuildCell(system[i].Label, system[i].Value, system[i].Color, font, muted, style);
                Grid.SetRow(cell, i / 2);
                Grid.SetColumn(cell, i % 2);
                SystemGridHost.Children.Add(cell);
            }
        }

        double width = PreviewBar.ActualWidth > 0 ? PreviewBar.ActualWidth : 520;
        double avail = Math.Max(120, width - 20 - (systemW > 0 ? 20 + systemW : 0));

        StackPanel line = NewLine();
        double current = 0;
        // 条首的国旗在预览里也画出来，否则「设置页看到的内容」和任务栏上
        // 那条的真实内容对不上（用户已经反馈过一次预览不一致）。
        if (settings.BarShowIp)
        {
            double flagH = Math.Max(10, font);
            double flagW = flagH * FlagKit.Aspect;
            var code = App.UiSmokeProfile is null ? IpGeoService.Current.CountryCode : string.Empty;
            var flag = FlagKit.Build(code, flagW, flagH);
            flag.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(flag);
            current = flagW + 10;
        }
        foreach (var segment in segments)
        {
            double segmentWidth = SegmentWidth(segment, font, style);
            if (current > 0 && current + 16 + segmentWidth > avail)
            {
                SegmentHost.Children.Add(line);
                line = NewLine();
                current = 0;
            }
            line.Children.Add(BuildSegment(segment, font, nameColor, style));
            current = current == 0 ? segmentWidth : current + 16 + segmentWidth;
        }
        if (line.Children.Count > 0) SegmentHost.Children.Add(line);

        // Measure the actual rendered rows/cells. Font line boxes vary by family and
        // style; a guessed `font + 3` clipped the first and last provider on narrow cards.
        PreviewContentGrid.Measure(new Windows.Foundation.Size(Math.Max(80, width - 20), double.PositiveInfinity));
        PreviewBar.Height = Math.Max(44, Math.Ceiling(PreviewContentGrid.DesiredSize.Height + 8));

        if (settings.BarCapsule)
            PreviewBar.CornerRadius = new CornerRadius(Math.Max(4, PreviewBar.Height / 2));

        // 4.5.0 预览：始终画同源 XAML，不做窗口截图。透明/深色背板
        // 在真实任务栏上的差异由版式样张说明，避免 PrintWindow 黑底失真。
        PreviewShot.Visibility = Visibility.Collapsed;
        PreviewBar.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(TaskbarStrip, $"{style.Name} · {style.FontFace} · 实时采样 · 字号适应任务栏缩放");
    }

    /// <summary>抓真实悬浮条所在的屏幕矩形，直接显示像素；失败则保留 XAML 预览。</summary>
    private void CaptureRealPreview()
    {
        if (!TaskbarBarWindow.IsOpen || App.UiSmokeProfile is not null)
        {
            ShowHandPreview("悬浮条关闭中，显示同源预览");
            return;
        }

        // 任务栏条会被任务栏自身或其它窗口遮住，桌面 BitBlt 抓到的
        // 往往只是任务栏底色。直接让条窗口 PrintWindow 出像素，
        // 设置页看到的才是任务栏上那条本身的真实渲染。
        var shot = TaskbarBarWindow.CapturePrimaryBar();
        if (shot is null)
        {
            ShowHandPreview("窗口抓取不可用，显示同源预览");
            return;
        }

        SkinPreviewImage.Visibility = Visibility.Collapsed;
        PreviewShot.Source = shot;
        PreviewShot.Visibility = Visibility.Visible;
        PreviewBar.Visibility = Visibility.Collapsed;

        // 截图是物理像素；XAML 的 Width 是逻辑像素。除一次 DPI，
        // 预览在屏幕上的物理尺寸才和任务栏那一条一致。
        double raster = XamlRoot?.RasterizationScale ?? 1.0;
        if (raster <= 0) raster = 1.0;
        double logicalWidth = shot.PixelWidth / raster;
        PreviewShot.Width = Math.Min(980, Math.Max(80, logicalWidth));
        PreviewShot.Height = Math.Max(24, PreviewShot.Width * shot.PixelHeight / Math.Max(1.0, shot.PixelWidth));
        ToolTipService.SetToolTip(TaskbarStrip, $"真实任务栏条 · 屏幕像素直出 · 条高/卡片按任务栏高度等比缩放（每 4 秒刷新）");
    }

    private void ShowHandPreview(string note)
    {
        PreviewShot.Source = null;
        PreviewShot.Visibility = Visibility.Collapsed;
        if (BarStyleCatalog.Get(UiSettings.Current.BarStyle).Tiles && SkinPreviewImage.Source is not null)
        {
            PreviewBar.Visibility = Visibility.Collapsed;
            SkinPreviewImage.Visibility = Visibility.Visible;
            return;
        }
        SkinPreviewImage.Visibility = Visibility.Collapsed;
        PreviewBar.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(TaskbarStrip, note);
    }

    private static StackPanel NewLine() => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 16,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static double SegmentWidth(TaskbarBarWindow.PreviewSegment segment, double font, BarStyleSpec style)
    {
        if (style.IsStacked)
        {
            double nameW = MeasureText(segment.Name, font, true, style.FontFace);
            double valueW = 0;
            foreach (var value in segment.Values) valueW += 5 + MeasureText(value.Text, font, true, style.FontFace);
            return Math.Max(nameW, Math.Max(0, valueW - 5));
        }

        double width = style.Dots ? 10 : 0;
        width += MeasureText(segment.Name, font, true, style.FontFace);
        foreach (var value in segment.Values) width += 5 + MeasureText(value.Text, font, true, style.FontFace);
        return width;
    }

    private static double MeasureText(string text, double font, bool bold, string fontFace)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = font,
            FontFamily = new FontFamily(fontFace),
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        block.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return block.DesiredSize.Width;
    }

    private static UIElement BuildSegment(TaskbarBarWindow.PreviewSegment segment, double font, Color nameColor, BarStyleSpec style)
    {
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (style.Dots)
        {
            header.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(nameColor),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        header.Children.Add(new TextBlock
        {
            Text = segment.Name,
            FontSize = font,
            FontFamily = new FontFamily(style.FontFace),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(nameColor),
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (!style.IsStacked)
        {
            foreach (var (text, color) in segment.Values)
            {
                header.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = font,
                    FontFamily = new FontFamily(style.FontFace),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(ColorFromInt(color)),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            return header;
        }

        var values = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var (text, color) in segment.Values)
        {
            values.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = font,
                FontFamily = new FontFamily(style.FontFace),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ColorFromInt(color)),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var stack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(header);
        stack.Children.Add(values);
        return stack;
    }

    private static FrameworkElement BuildCell(string label, string value, int color, double font, Color muted, BarStyleSpec style)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = font,
            FontFamily = new FontFamily(style.FontFace),
            Foreground = new SolidColorBrush(muted),
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = font,
            FontFamily = new FontFamily(style.FontFace),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ColorFromInt(color)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return stack;
    }

    private static Color ColorFromInt(int value)
    {
        if (value == 0) return UiPalette.BrandBlue;
        return Color.FromArgb(
            (byte)((value >> 24) & 0xFF),
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)(value & 0xFF));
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

    private static Brush TryBrush(string key, Color fallback) =>
        TryBrush(key) ?? new SolidColorBrush(fallback);

    private static Style? TryStyle(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Style s) return s;
        }
        catch
        {
            // ignore
        }
        return null;
    }
}



