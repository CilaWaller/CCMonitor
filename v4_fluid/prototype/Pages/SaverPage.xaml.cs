using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Pages;

public sealed partial class SaverPage : Page
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _viewQueue =
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private bool _syncing;
    private int _quotaBuildVersion;
    private IReadOnlyList<ProviderCardSnapshot> _quotaProviders = Array.Empty<ProviderCardSnapshot>();

    /// <summary>主题 id → 中文显示名 / 一句话说明（与 C 侧 ccm_style_*.name 保持一致）。</summary>
    private static (string Id,string Name,string Desc)[] Themes => PluginCatalog.Savers
        .Where(p=>p.Enabled).Select(p=>(p.Id,p.Name,p.Description)).ToArray();

    public SaverPage()
    {
        InitializeComponent();
        PluginDirectoryMonitor.Attach(this, BuildThemeOptions);
        SubtitleText.Text=$"{Themes.Length} 套主题";
        NavigationCacheMode = NavigationCacheMode.Required;
        Unloaded += (_, _) =>
        {
            CoreEventService.Updated -= OnQuotaUpdated;
            AppServices.HostProviders.Updated -= OnQuotaUpdated;
            ++_quotaBuildVersion;
        };
        Loaded += (_, _) =>
        {
            CoreEventService.Updated += OnQuotaUpdated;
            AppServices.HostProviders.Updated += OnQuotaUpdated;
            BuildDisplays();
            BuildThemeOptions();
            SyncSettings();
        };
        SaverLayout.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 755;
            SaverLayout.ColumnDefinitions[1].MinWidth = stacked ? 0 : 300;
            ArrangeSections(SaverLayout, ThemeCard, RightSettings, stacked);
            SaverHeading.Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal;
            SaverHeading.Spacing = stacked ? 3 : 22;
        };
        ThemePreviewHost.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0)
                ThemePreviewHost.Height = e.NewSize.Width * 9.0 / 16.0;
        };
    }

    private static void ArrangeSections(Grid host, FrameworkElement first, FrameworkElement second, bool stacked)
    {
        host.RowSpacing = stacked ? 14 : 0;
        Grid.SetColumnSpan(first, stacked ? 2 : 1);
        Grid.SetRow(second, stacked ? 1 : 0);
        Grid.SetColumn(second, stacked ? 0 : 1);
        Grid.SetColumnSpan(second, stacked ? 2 : 1);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!IsLoaded) return;
        // 与悬浮条页同样：页面被缓存复用，切回来时按最新供应商重建列表。
        SyncSettings();
    }

    /// <summary>优先使用随本版发布的屏保，避免便携预览误启动已注册的旧版。</summary>
    private static string? ResolveScrPath()
    {
        var bundled = SystemSaverService.SaverPath;
        if (System.IO.File.Exists(bundled)) return bundled;
        if (App.UiSmokeProfile is not null) return null;
        var candidates = new List<string>();
        try
        {
            var registered = SystemSaverService.CurrentScr;
            if (string.Equals(System.IO.Path.GetFileName(registered), "CCMonitor.scr", StringComparison.OrdinalIgnoreCase))
                candidates.Add(registered);
        }
        catch (Exception ex) { Program.Log("SaverPage.ResolveScrPath.current", ex); }

        candidates.Add(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CCMonitor", "Saver", "CCMonitor.scr"));
        candidates.Add(System.IO.Path.Combine(@"C:\Program Files\CCMonitor", "CCMonitor.scr"));

        foreach (var path in candidates)
        {
            try { if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path)) return path; }
            catch { /* 忽略单条候选的 IO 异常，继续下一条 */ }
        }
        return null;
    }

    private void LaunchScr(int previewSeconds)
    {
        if (App.UiSmokeProfile is not null)
        {
            SetStatus("预览会话仅展示主题样张，不启动系统屏保。");
            return;
        }
        var scr = ResolveScrPath();
        if (scr is null)
        {
            SetStatus("未找到 CCMonitor.scr，请先安装或把 .scr 放在程序目录");
            return;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = scr,
                Arguments = "/s /theme:" + UiSettings.Current.SaverEngine
                    + (previewSeconds > 0 ? $" /preview:{previewSeconds}" : string.Empty),
                UseShellExecute = false,
            };
            using var launched = System.Diagnostics.Process.Start(psi);

            var info = new System.IO.FileInfo(scr);
            var theme = Themes.FirstOrDefault(t => t.Id == UiSettings.NormalizeSaverTheme(UiSettings.Current.SaverTheme));
            var stale = info.Length < 120000 ? "（疑似 4.3.5 旧屏保）" : string.Empty;
            SetStatus(previewSeconds > 0
                ? $"正在预览「{theme.Name}」· {previewSeconds} 秒后退出，可移动鼠标提前结束{stale}"
                : $"已启动「{theme.Name}」· {info.Length:N0} B{stale} · 动鼠标或按键盘退出");
            RefreshActiveScrText();
        }
        catch (Exception ex)
        {
            Program.Log("SaverPage.LaunchScr", ex);
            SetStatus("启动屏保失败：" + ex.Message);
        }
    }

    /// <summary>把「实际会启动哪个 .scr、里面是什么主题」显示出来，避免旧文件静默抢占。</summary>
    private void RefreshActiveScrText()
    {
        if (ActiveScrText is null) return;
        try
        {
            var scr = ResolveScrPath();
            var themeName = Themes.FirstOrDefault(t => t.Id == UiSettings.NormalizeSaverTheme(UiSettings.Current.SaverTheme)).Name;
            if (scr is null)
            {
                ThemeInfo.Visibility = Visibility.Visible;
                ActiveScrText.Text = "未找到 CCMonitor.scr，请检查安装目录或重新解压便携包。";
                ActiveScrText.Foreground = TryBrush("WarningBrush") ?? ActiveScrText.Foreground;
                return;
            }
            var info = new System.IO.FileInfo(scr);
            var old = info.Length < 120000;
            var displayPath = App.UiSmokeProfile is null ? scr : info.Name;
            ActiveScrText.Text = $"将启动：{displayPath} · {info.Length:N0} B · 修改 {info.LastWriteTime:yyyy-MM-dd HH:mm} · 主题「{themeName}」"
                + (old ? " · 可能为旧屏保，部分主题不可用" : string.Empty);
            ActiveScrText.Foreground = old
                ? (TryBrush("WarningBrush") ?? ActiveScrText.Foreground)
                : (TryBrush("TextSecondaryBrush") ?? ActiveScrText.Foreground);
        }
        catch (Exception ex)
        {
            Program.Log("SaverPage.RefreshActiveScrText", ex);
        }
    }

    private void OnPreviewClicked(object sender, RoutedEventArgs e) => LaunchScr(6);

    private void OnStartClicked(object sender, RoutedEventArgs e) => LaunchScr(0);

    private void SetStatus(string message)
    {
        SaverHeading.Orientation = Orientation.Vertical;
        SaverHeading.Spacing = 3;
        SubtitleText.Text = message;
    }

    private void OnThemeInfoClick(object sender, RoutedEventArgs e)
    {
        ThemeInfo.Visibility = ThemeInfo.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool _changingTheme;
    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingTheme && !_syncing && ThemeCombo.SelectedItem is ComboBoxItem { Tag: string id })
            SelectTheme(id);
    }

    private void BuildThemeOptions()
    {
        _changingTheme = true;
        try
        {
            ThemeCombo.Items.Clear();
            foreach (var theme in Themes)
                ThemeCombo.Items.Add(new ComboBoxItem { Content = theme.Name, Tag = theme.Id });
            SubtitleText.Text = $"{Themes.Length} 套主题";
            ThemePreviewImage.Tag = null;
        }
        finally { _changingTheme = false; }
        UpdateThemeSelection();
    }

    private void OnQuotaPanelClick(object sender, RoutedEventArgs e)
    {
        bool opening = QuotaDetails.Visibility != Visibility.Visible;
        QuotaDetails.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        QuotaChevron.Glyph = opening ? "\uE70D" : "\uE76C";
    }

    private void OnDisplayPanelClick(object sender, RoutedEventArgs e)
    {
        bool opening = DisplayOptions.Visibility != Visibility.Visible;
        if (opening) BuildDisplays();
        DisplayOptions.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        DisplayChevron.Glyph = opening ? "\uE70E" : "\uE70D";
    }

    /// <summary>点选主题：写 SaverTheme（只改设置，不换 .scr 文件），并让运行中的屏保立即重读。</summary>
    private void SelectTheme(string id)
    {
        var normalized = UiSettings.NormalizeSaverTheme(id);
        var settings = UiSettings.Current;
        if (settings.SaverTheme != normalized)
        {
            var previous = settings.SaverTheme;
            settings.SaverTheme = normalized;
            if (!settings.TrySave())
            {
                settings.SaverTheme = previous;
                UpdateThemeSelection();
                SetStatus("主题未保存，请检查配置文件的写入权限。");
                return;
            }
            SystemSaverService.ApplyToRunningSaver();
        }
        UpdateThemeSelection();
        RefreshActiveScrText();

        SubtitleText.Text = $"{Themes.Length} 套主题";
    }

    private void UpdateThemeSelection()
    {
        var current = UiSettings.NormalizeSaverTheme(UiSettings.Current.SaverTheme);
        var meta = Themes.FirstOrDefault(t => t.Id == current);
        if (string.IsNullOrEmpty(meta.Id)) meta = Themes[0];
        if (ThemePreviewImage.Tag as string != meta.Id)
        {
            ThemePreviewImage.Source = new BitmapImage(new Uri(PluginCatalog.FileFor("savers",PluginCatalog.Face(meta.Id).Engine,"preview.png")));
            ThemePreviewImage.Tag = meta.Id;
        }
        ThemeDescText.Text = meta.Desc;
        ThemeActiveText.Text = meta.Name;
        ToolTipService.SetToolTip(ThemePreviewImage, meta.Desc);
        _changingTheme = true;
        try { ThemeCombo.SelectedItem = ThemeCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(x => x.Tag as string == current); }
        finally { _changingTheme = false; }
    }

    private void SyncSettings()
    {
        _syncing = true;
        try
        {
            var settings = UiSettings.Current;
            // The switch controls this app's own idle watcher as well as Windows.
            // RegistrationText reports any mismatch with the actual OS state.
            IdleToggle.IsOn = settings.SaverEnabled;
            ClockToggle.IsOn = settings.SaverShowClock;
            MetricsToggle.IsOn = settings.SaverShowMetrics;
            QuotaToggle.IsOn = settings.SaverShowQuota;

            BuildQuotaItems();
            UpdateQuotaAvailability();

            int minutes = settings.SaverIdleMinutes;
            foreach (var item in IdleMinutesBox.Items.OfType<ComboBoxItem>())
            {
                if (int.TryParse(item.Tag?.ToString(), out var tag) && tag == minutes)
                {
                    IdleMinutesBox.SelectedItem = item;
                    break;
                }
            }

            UpdateThemeSelection();
            RefreshActiveScrText();
            RefreshRegistrationText();
        }
        finally
        {
            // 2026-12-10: 任何一步抛异常都不能把 _syncing 永久留在 true，
            // 否则之后用户改下拉/开关时所有事件都被静默忽略，界面显示变了但
            // ui-settings.json 和注册表仍是旧值（表现为“10 分钟 / 空闲 2 分钟”）。
            _syncing = false;
        }
    }

    /// <summary>
    /// 「显示内容」的套餐列表：与悬浮条设置页共用同一份 BarQuotaIds，
    /// 数据也走 core + HostProviderService 合并后的 overview，新供应商会
    /// 第一次出现时自动加进来。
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
        });

    private async Task BuildQuotaItemsAsync()
    {
        if (QuotaItemHost is null) return;
        int version = ++_quotaBuildVersion;
        IReadOnlyList<ProviderCardSnapshot> providers;
        try
        {
            // 和悬浮条页一样：后台合并 core + host，主线程只负责把结果贴到 UI。
            providers = await QuotaSelectionService.EnabledProvidersAsync();
        }
        catch (Exception ex)
        {
            Program.Log("SaverPage.BuildQuotaItems", ex);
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
        QuotaSummary.Text = $"已选 {QuotaSelectionService.SelectedInOrder(providers).Count} 项";

        if (providers.Count == 0)
        {
            if (QuotaEmptyText is not null) QuotaEmptyText.Visibility = Visibility.Visible;
            return;
        }
        if (QuotaEmptyText is not null) QuotaEmptyText.Visibility = Visibility.Collapsed;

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
            ToolTipService.SetToolTip(up, "上移一位（悬浮条/屏保同时生效）");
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
            ToolTipService.SetToolTip(down, "下移一位（悬浮条/屏保同时生效）");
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
    }

    private void UpdateQuotaAvailability()
    {
        if (QuotaItemHost is null) return;
        QuotaButton.IsEnabled = QuotaToggle.IsOn;
        if (!QuotaToggle.IsOn)
        {
            QuotaDetails.Visibility = Visibility.Collapsed;
            QuotaChevron.Glyph = "\uE76C";
        }
    }

    /// <summary>勾选/取消和悬浮条共用；屏保运行实例立即重读。</summary>
    private void ToggleQuota(string providerId, bool isSelected)
    {
        if (_syncing) return;
        QuotaSelectionService.SetSelected(providerId, isSelected, _quotaProviders);
        // 勾选会改变已显示顺序/上下移按钮状态，必须同步重建列表。
        RenderQuotaItems(_quotaProviders);
        TaskbarBarWindow.Repaint();
        SystemSaverService.ApplyToRunningSaver();
    }

    /// <summary>把「系统里到底注册了什么」显示出来，避免只看到应用内开关。</summary>
    private void RefreshRegistrationText()
    {
        if (RegistrationText is null) return;
        if (App.UiSmokeProfile is not null)
        {
            RegistrationText.Text = "预览会话不会更改系统屏保设置。";
            return;
        }
        try
        {
            var registered = SystemSaverService.IsOurSaverRegistered;
            var active = SystemSaverService.IsActive;
            var current = SystemSaverService.CurrentScr;
            var path = string.IsNullOrWhiteSpace(current) ? "（未设置）" : System.IO.Path.GetFileName(current);
            var timeoutMinutes = Math.Max(1, (int)Math.Round(SystemSaverService.TimeoutSeconds / 60.0));

            RegistrationText.Text = registered
                ? $"系统已注册：{path} · {(active ? "已启用" : "已停用")} · 空闲 {timeoutMinutes} 分钟"
                : $"系统未注册：当前为 {path}（点上方开关即可写入）";
            RegistrationText.Foreground = registered
                ? (TryBrush("SuccessBrush") ?? RegistrationText.Foreground)
                : (TryBrush("WarningBrush") ?? RegistrationText.Foreground);
        }
        catch (Exception ex)
        {
            Program.Log("SaverPage.RefreshRegistrationText", ex);
        }
    }

    private void OnContentToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var settings = UiSettings.Current;
        var previous = (settings.SaverShowClock, settings.SaverShowMetrics, settings.SaverShowQuota);
        settings.SaverShowClock = ClockToggle.IsOn;
        settings.SaverShowMetrics = MetricsToggle.IsOn;
        settings.SaverShowQuota = QuotaToggle.IsOn;
        if (!settings.TrySave())
        {
            (settings.SaverShowClock, settings.SaverShowMetrics, settings.SaverShowQuota) = previous;
            SyncSettings();
            SetStatus("保存失败，已保留原有屏保显示内容。");
            return;
        }
        UpdateQuotaAvailability();
        // 已运行的屏保进程不会自己监听 JSON，必须发消息让它重读；
        // 否则开关“时钟/指标/额度”后要等下一次屏保启动才生效。
        SystemSaverService.ApplyToRunningSaver();
    }

    // The preview strip mirrors the native saver's layout: drop the column that
    // has nothing to show instead of leaving an empty gutter.
    private void OnIdleToggle(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var settings = UiSettings.Current;
        var previous = settings.SaverEnabled;
        settings.SaverEnabled = IdleToggle.IsOn;
        SaveIdleSettings(() => settings.SaverEnabled = previous);
    }

    private void OnIdleMinutesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || IdleMinutesBox.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Tag?.ToString(), out var minutes) || minutes is not (2 or 5 or 10 or 20)) return;
        var settings = UiSettings.Current;
        var previous = settings.SaverIdleMinutes;
        settings.SaverIdleMinutes = minutes;
        SaveIdleSettings(() => settings.SaverIdleMinutes = previous);
    }

    private void SaveIdleSettings(Action rollback)
    {
        if (!UiSettings.Current.TrySave())
        {
            rollback();
            SyncSettings();
            RegistrationText.Text = "保存失败，已保留原有屏保设置。";
            return;
        }
        bool applied = App.UiSmokeProfile is not null || SystemSaverService.ApplyCurrentSettings();
        RefreshRegistrationText();
        if (!applied) RegistrationText.Text = "应用设置已保存，但 Windows 未能应用，请检查屏保文件或系统策略。";
    }

    private void OnRefreshDisplaysClick(object sender, RoutedEventArgs e) => BuildDisplays();

    /// <summary>
    /// 「全部屏幕」：清空选择集，回到「每块屏都显示完整屏保」（2026-12-04）。
    ///
    /// 为什么需要这个按钮：选择集为空 = 全部屏，是 C 版的原始语义；但用户
    /// 一旦取消勾选其中一块，配置就变成显式列表，那块屏在屏保时只剩纯黑 ——
    /// 而界面上没有任何地方说明这一点，很容易误以为是「屏保坏了」。
    /// 实测用户就是这样把第二块屏变成全黑的（见 docs\PROGRESS.md）。
    /// </summary>
    private void OnSelectAllDisplaysClick(object sender, RoutedEventArgs e)
    {
        var settings = UiSettings.Current;
        var previous = settings.SaverDisplayIndexes;
        settings.SaverDisplayIndexes = Array.Empty<int>();
        if (!settings.TrySave())
        {
            settings.SaverDisplayIndexes = previous;
            SetStatus("屏幕选择未保存，已保留原设置。");
            return;
        }

        BuildDisplays();

        // 屏保进程每次启动都会重读这份配置，这里也让已运行的实例立刻知道
        SystemSaverService.ApplyToRunningSaver();
    }

    /// <summary>刷新「已连接 N 台 · 全部显示 / 选中 N 台」文案。</summary>
    private void RefreshDisplayCount()
    {
        if (DisplayCountText is null) return;
        var total = DisplayArea.FindAll().Count;
        var selected = UiSettings.Current.SaverDisplayIndexes ?? Array.Empty<int>();
        DisplaysSummary.Text = selected.Length == 0 ? "全部屏幕" : $"已选 {selected.Length} 台";
        DisplayCountText.Text = selected.Length == 0
            ? $"已连接 {total} 台 · 全部显示"
            : $"已连接 {total} 台 · 选中 {selected.Length} 台（其余纯黑）";
    }

    private void BuildDisplays()
    {
        DisplayHost.Children.Clear();
        var displays = DisplayArea.FindAll();

        // 选择集：空集合表示「所有屏幕」，与 C 版一致
        var settings = UiSettings.Current;
        var selected = settings.SaverDisplayIndexes ?? Array.Empty<int>();

        for (int i = 0; i < displays.Count; i++)
        {
            var display = displays[i];
            var bounds = display.OuterBounds;
            bool primary = display.IsPrimary;
            int index = i;

            var icon = new FontIcon
            {
                Glyph = "\uE7F4",
                FontSize = 14,
                Foreground = TryBrush(primary ? "AccentBrush" : "TextTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var name = new TextBlock
            {
                Text = $"显示器 {i + 1}{(primary ? " · 主屏" : string.Empty)}",
                Style = TryStyle("Body"),
            };
            var size = new TextBlock
            {
                Text = $"{bounds.Width} × {bounds.Height}",
                Style = TryStyle("Tiny"),
            };

            var info = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 0, 0) };
            info.Children.Add(name);
            info.Children.Add(size);

            // 勾选 = 该屏参与屏保；未勾选则在屏保时保持黑屏/不动
            var check = new CheckBox
            {
                IsChecked = selected.Length == 0 || Array.IndexOf(selected, index) >= 0,
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 0,
            };
            check.Checked += (_, _) => ToggleDisplay(index, true);
            check.Unchecked += (_, _) => ToggleDisplay(index, false);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(icon);
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);
            Grid.SetColumn(check, 2);
            grid.Children.Add(check);

            var row = new Controls.GlassCard
            {
                Style = TryStyle("GlassCard"),
                Padding = new Thickness(12, 10, 12, 10),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = grid,
            };
            DisplayHost.Children.Add(row);
        }
        RefreshDisplayCount();
    }

    /// <summary>
    /// 记录单块屏的选择。空集合语义是「全部屏幕」，所以首次取消勾选时
    /// 要先把当前全部屏展开成显式列表，再移除这一块。
    /// </summary>
    private void ToggleDisplay(int index, bool isSelected)
    {
        var settings = UiSettings.Current;
        var current = settings.SaverDisplayIndexes ?? Array.Empty<int>();
        var total = DisplayArea.FindAll().Count;

        HashSet<int> set = current.Length == 0
            ? new HashSet<int>(Enumerable.Range(0, total))
            : new HashSet<int>(current.Where(i => i >= 0 && i < total));

        if (isSelected) set.Add(index); else set.Remove(index);
        if (set.Count == 0)
        {
            // An empty saved array means all displays. Keep the last box checked.
            BuildDisplays();
            DisplayCountText.Text = "请至少选择一块屏幕。";
            return;
        }

        // 全选等价于「空集合」，避免保存一个恰好等于全集的冗余列表
        settings.SaverDisplayIndexes = set.Count == total
            ? Array.Empty<int>()
            : set.OrderBy(v => v).ToArray();

        if (!settings.TrySave())
        {
            settings.SaverDisplayIndexes = current;
            BuildDisplays();
            SetStatus("屏幕选择未保存，已保留原设置。");
            return;
        }

        RefreshDisplayCount();

        // 正在运行的屏保立即跟随（2026-12-04）：否则要等下次启动才生效，
        // 用户会以为「勾选没反应」。
        SystemSaverService.ApplyToRunningSaver();
    }

    private static Style? TryStyle(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var value) && value is Style style) return style;
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private static Brush? TryBrush(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush) return brush;
        }
        catch
        {
            // ignore
        }
        return null;
    }
}

