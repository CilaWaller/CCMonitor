using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.UI;

using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Net;

namespace CCMonitor.V4.Prototype;

public sealed partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    private double _stripeOpacity = 0.06;
    private double _stripeStep = 13;
    private bool _updatingNavSelection;

    private readonly Dictionary<RadioButton, string> _navLabels = new();
    private readonly Dictionary<RadioButton, string> _navKeys = new();
    private readonly Dictionary<string, Type> _pages = new()
    {
        ["overview"] = typeof(Pages.OverviewPage),
        ["devices"] = typeof(Pages.DevicePage),
        ["device-detail"] = typeof(Pages.DeviceDetailPage),
        ["performance"] = typeof(Pages.PerformancePage),
        ["router"] = typeof(Pages.RouterPage),
        ["vault"] = typeof(Pages.VaultPage),
        ["bar"] = typeof(Pages.BarPage),
        ["saver"] = typeof(Pages.SaverPage),
        ["settings"] = typeof(Pages.SettingsPage),
    };

    public MainWindow()
    {
        try
        {
            Program.Log("MainWindow: InitializeComponent");
            InitializeComponent();
            Instance = this;

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            _navLabels[NavOverview] = "总览";
            _navLabels[NavDevices] = "设备";
            _navLabels[NavVault] = "密码本";
            _navLabels[NavBar] = "悬浮条";
            _navLabels[NavSaver] = "屏保";
            _navLabels[NavSettings] = "设置";

            Services.LocalizationService.SetLanguage(Services.Core.UiSettings.Current.Language, notify: false);
            Services.LocalizationService.Changed += (_, _) =>
            {
                RefreshNavLanguage();
                ApplyStatusUi();
            };
            RefreshNavLanguage();
            ApplyStatusUi();

            // Tag carries the outline icon for the template, so the page key lives here.
            _navKeys[NavOverview] = "overview";
            _navKeys[NavDevices] = "devices";
            _navKeys[NavVault] = "vault";
            _navKeys[NavBar] = "bar";
            _navKeys[NavSaver] = "saver";
            _navKeys[NavSettings] = "settings";

            Program.Log("MainWindow: ConfigureWindow");
            ConfigureWindow();
            Program.Log("MainWindow: SetupBackdrop");
            SetupBackdrop();
            ApplyBackground();
            Services.GlassEffectSettings.Initialize();
            if (App.UiSmokeProfile is null) Services.IdleSaverService.Start();
            AppServices.HostProviders.Updated += OnQuotaChanged;
            CoreEventService.Updated += OnQuotaChanged;
            StartCoreEventPump();

            RootGrid.RequestedTheme = ElementTheme.Light;

            var startupKey = App.StartupPage;
            string initialKey = !string.IsNullOrEmpty(startupKey) && _pages.ContainsKey(startupKey)
                ? startupKey
                : "overview";

            Program.Log($"MainWindow: show initial {initialKey}");
            ShowPageInternal(initialKey);

            SizeChanged += (_, _) => UpdateCompactLayout();
            RootGrid.SizeChanged += (_, _) =>
            {
                UpdateCompactLayout();
                RebuildBackdropTexture();
            };

            Closed += (_, _) =>
            {
                App.IsExiting = true;
                try { _coreEventTimer?.Stop(); } catch { /* dispatcher already gone */ }
                _coreEventTimer = null;
                _winStateTimer?.Stop();
                _winStateTimer = null;
                AppServices.HostProviders.Updated -= OnQuotaChanged;
                CoreEventService.Updated -= OnQuotaChanged;
                App.StopServices();
                Instance = null;
            };
            // v2 behaviour: closing the main window hides it to the tray; the
            // tray menu's 退出 is the only real exit.
            AppWindow.Closing += OnAppWindowClosing;
            AppWindow.Changed += OnAppWindowChanged;
            UpdateCoreStatusUi(null);
            Program.Log("MainWindow: ctor done");

            // 首次点击往往要现解析整页 XAML（屏保/设置最贵）。启动 1.5 s 后按低优先级
            // 逐页预热，把这段成本从"点击等待"挪到用户还没操作的空闲时间。
            _ = WarmUpPagesAsync();
        }
        catch (Exception ex)
        {
            Program.Log("MainWindow.ctor", ex);
            throw;
        }
    }

    private bool _winMinimized;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _winStateTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _coreEventTimer;

    /// <summary>
    /// App-wide pump for ccm_query_poll_event (#29). The overview page used to
    /// be the only consumer, so events stopped draining whenever the user was on
    /// another page. One 1 s timer on the UI thread keeps the queue moving and
    /// lets pages react through <see cref="Services.Core.CoreEventService.Updated"/>.
    /// </summary>
    private void StartCoreEventPump()
    {
        _coreEventTimer ??= DispatcherQueue.CreateTimer();
        _coreEventTimer.Interval = TimeSpan.FromSeconds(1);
        _coreEventTimer.Tick -= OnCoreEventTick;
        _coreEventTimer.Tick += OnCoreEventTick;
        _coreEventTimer.Start();
    }

    private static void OnCoreEventTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (App.IsExiting) return;
            Services.Core.CoreEventService.Poll();
            CoreRuntime.RefreshIfDue();
            _ = AppServices.HostProviders.RefreshBackgroundAsync();
            ConnectivityService.Tick();
        }
        catch (Exception ex)
        {
            Program.Log("MainWindow.CoreEventTick", ex);
        }
    }

    /// <summary>
    /// Minimizing counts as "page not visible": stop the router session too.
    /// Debounced because AppWindow.Changed also fires while the state is settling.
    /// </summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (App.IsExiting) return;
        _winStateTimer ??= DispatcherQueue.CreateTimer();
        _winStateTimer.Interval = TimeSpan.FromMilliseconds(350);
        _winStateTimer.Tick -= OnWinStateTick;
        _winStateTimer.Tick += OnWinStateTick;
        _winStateTimer.Stop();
        _winStateTimer.Start();
    }

    private void OnWinStateTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;

        var minimized = !AppWindow.IsVisible || presenter.State == OverlappedPresenterState.Minimized;
        if (minimized == _winMinimized) return;
        _winMinimized = minimized;

        if (minimized)
        {
            Services.Router.RouterRuntime.Deactivate();
        }
        else if (_currentPageKey == "router")
        {
            Services.Router.RouterRuntime.Activate();
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsExiting || App.UiSmokeProfile is not null) return;

        if (!UiSettings.Current.CloseToTray || !TrayService.IsAvailable)
        {
            // "后台驻留" off: closing the window really exits the app.
            // Do not call Environment.Exit here: it skips Closed/Tray cleanup
            // and kills the process before the native taskbar child is detached.
            App.IsExiting = true;
            Program.Log("MainWindow: closing (tray disabled)");
            return;   // allow the normal close path
        }

        args.Cancel = true;
        sender.Hide();
        _winMinimized = true;
        Services.Router.RouterRuntime.Deactivate();
        Services.TrayService.NotifyHiddenToTray();
        Program.Log("MainWindow: closed -> hidden to tray");
    }

    /// <summary>Navigate from the tray menu / other services without a UI click.</summary>
    public void ShowPage(string key)
    {
        try
        {
            if (!_pages.ContainsKey(key)) return;
            RestoreMainWindow();
            ShowPageInternal(key);
            Program.Log($"MainWindow.ShowPage: {key}");
        }
        catch (Exception ex)
        {
            Program.Log("MainWindow.ShowPage", ex);
        }
    }

    internal void RestoreMainWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        Activate();
    }

    private readonly DispatcherQueue _statusQueue = DispatcherQueue.GetForCurrentThread();
    private bool _statusPending;
    private bool _statusAgain;

    private void OnQuotaChanged(object? sender, EventArgs e)
    {
        if (!App.IsExiting) _statusQueue.TryEnqueue(QueueStatusUpdate);
    }

    // Overview owns the title and footer while loaded. On every other page
    // use the same merged snapshot, including host accounts, even in the tray.
    private async void QueueStatusUpdate()
    {
        if (App.IsExiting || _currentPageKey == "overview") return;
        if (_statusPending) { _statusAgain = true; return; }
        _statusPending = true;
        try
        {
            do
            {
                _statusAgain = false;
                var snap = await Task.Run(() => AppServices.HostProviders.Merge(AppServices.Query.GetOverview()));
                if (App.IsExiting || _currentPageKey == "overview") return;
                if (!_statusAgain) UpdateOverviewStatus(snap);
            } while (_statusAgain);
        }
        catch (Exception ex) { Program.Log("MainWindow.QuotaStatus", ex); }
        finally { _statusPending = false; }
    }

    internal bool ApplyRestoredSettings()
    {
        Services.Devices.DeviceProbeService.ForgetAll();
        CoreEventService.Clear();
        _lastRefresh = null;
        _ = AppServices.Query.RefreshAll(force: true);
        _ = AppServices.HostProviders.RefreshBackgroundAsync();
        QueueStatusUpdate();
        if (App.UiSmokeProfile is not null) return true;
        var settings = UiSettings.Current;
        if (!settings.BarEnabled) TaskbarBarWindow.Close();
        else if (!TaskbarBarWindow.IsOpen) TaskbarBarWindow.Open();
        else TaskbarBarWindow.Repaint();
        var applied = SystemSaverService.ApplyCurrentSettings();
        SystemSaverService.ApplyToRunningSaver();
        return applied && (!settings.BarEnabled || TaskbarBarWindow.IsOpen);
    }

    private readonly Dictionary<string, Page> _pageCache = new();
    private string _currentPageKey = "";

    /// <summary>
    /// 页面实例只创建一次（导航不再走 Frame，切页只是换 Content）。
    /// 实例缓存后，返回已看过的页面只需重新触发 Loaded，不再重复解析 XAML。
    /// </summary>
    private void ShowPageInternal(string key)
    {
        if (string.IsNullOrEmpty(key) || !_pages.TryGetValue(key, out var pageType)) return;
        if (key == _currentPageKey) return;

        _navTarget = key;
        _navWatch.Restart();

        Page page;
        if (_pageCache.TryGetValue(key, out var cached))
        {
            page = cached;
        }
        else
        {
            page = (Page)Activator.CreateInstance(pageType)!;
            _pageCache[key] = page;
            // 页面自身的 Loaded 处理先注册（构造函数里），这里后注册，
            // 因此 Attach 时卡片已经建好，悬停效果不会漏。
            page.Loaded += (_, _) => Services.GlowEffectService.Attach(page);
        }

        _currentPageKey = key;
        PageHost.Content = page;

        var navKey = key is "performance" or "device-detail" or "router" ? "devices" : key;
        _updatingNavSelection = true;
        try
        {
            // Settings is pinned outside the scrollable group. Sync both groups on direct navigation.
            foreach (var (button, k) in _navKeys)
            {
                button.IsChecked = k == navKey;
                if (button.Tag is Microsoft.UI.Xaml.Shapes.Path outline)
                    outline.Stroke = new SolidColorBrush(k == navKey
                        ? UiPalette.Accent
                        : UiPalette.NavIcon);
            }
        }
        finally { _updatingNavSelection = false; }

        UpdateCoreStatusUi(pageType);
        if (key != "overview" && _lastRefresh is null) QueueStatusUpdate();
        Program.Log($"nav: attach {key} {_navWatch.ElapsedMilliseconds}ms");
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            Program.Log($"nav: idle {key} {_navWatch.ElapsedMilliseconds}ms"));
    }

    /// <summary>启动后空闲预热：每页之间让出一帧，避免预热本身造成卡顿。</summary>
    private async System.Threading.Tasks.Task WarmUpPagesAsync()
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(1500);
            foreach (var key in new[] { "devices", "vault", "bar", "saver", "settings" })
            {
                if (App.IsExiting) return;
                if (_pageCache.ContainsKey(key) || key == _currentPageKey) continue;
                try
                {
                    var page = (Page)Activator.CreateInstance(_pages[key])!;
                    _pageCache[key] = page;
                    page.Loaded += (_, _) => Services.GlowEffectService.Attach(page);
                }
                catch (Exception ex)
                {
                    Program.Log($"MainWindow.WarmUpPages:{key}", ex);
                }
                await System.Threading.Tasks.Task.Delay(180);
            }
            Program.Log("nav: warmup done");
        }
        catch (Exception ex)
        {
            Program.Log("MainWindow.WarmUpPages", ex);
        }
    }

    private int _providerCount;
    private int _providerNormal;
    private int _providerWarn;
    private int _providerAlert;
    private int _providerNotReady;
    private DateTime? _lastRefresh;
    private bool _refreshing;

    private void UpdateCoreStatusUi(Type? pageType)
    {
        ApplyStatusUi();
    }

    /// <summary>OverviewPage 触发查询时点亮「查询中」状态，结束后回到上次快照状态。</summary>
    public void SetRefreshing(bool refreshing)
    {
        _refreshing = refreshing;
        ApplyStatusUi();
    }

    /// <summary>总览快照回写：供应商计数、最近刷新时间与标题栏数据徽标。</summary>
    public void UpdateOverviewStatus(Models.OverviewSnapshot snap)
    {
        int normal = 0, warn = 0, alert = 0, notReady = 0;
        foreach (var p in snap.Providers)
        {
            switch (p.StateText)
            {
                case "正常": normal++; break;
                case "预警" or "未验证": warn++; break;
                case "告警" or "查询失败" or "凭据失效": alert++; break;
                default: notReady++; break;
            }
        }

        _providerCount = snap.Providers.Count;
        _providerNormal = normal;
        _providerWarn = warn;
        _providerAlert = alert;
        _providerNotReady = notReady;
        if (string.IsNullOrWhiteSpace(snap.Error)) _lastRefresh = snap.RefreshedAt;
        ApplyStatusUi();
    }

    private void ApplyStatusUi()
    {
        try
        {
            bool coreOk = Services.Core.CoreRuntime.IsAvailable;
            if (coreOk)
            {
                if (FooterCoreDot is not null)
                {
                    SetDot(FooterCoreDot, "SuccessBrush");
                    FooterStatus.Text = "核心已接入";
                }
            }
            else
            {
                if (FooterCoreDot is not null)
                {
                    SetDot(FooterCoreDot, "DangerBrush");
                    FooterStatus.Text = "核心异常";
                }
            }

            var providerParts = new List<string> { $"{_providerCount} 个供应商" };
            if (_providerAlert > 0) providerParts.Add($"{_providerAlert} 告警");
            if (_providerWarn > 0) providerParts.Add($"{_providerWarn} 预警");
            if (_providerNotReady > 0) providerParts.Add($"{_providerNotReady} 未就绪");
            if (_providerCount == 0) providerParts[0] = "尚无供应商";
            else if (providerParts.Count == 1) providerParts.Add("全部正常");
            var refreshed = _lastRefresh is DateTime t ? $"{t:HH:mm:ss}" : "尚未读取";
            ToolTipService.SetToolTip(NavFooter, $"{string.Join(" · ", providerParts)}\n最近读取：{refreshed}");

            if (!coreOk)
            {
                SetBadge("DangerSoftBrush", "DangerBrush", "CORE 异常");
                return;
            }

            if (_refreshing)
            {
                SetBadge("AccentSoftBrush", "AccentBrush", "查询中…");
            }
            else if (_providerAlert > 0)
            {
                SetBadge("DangerSoftBrush", "DangerBrush", $"{_providerAlert} 项告警");
            }
            else if (_providerWarn > 0)
            {
                SetBadge("WarningSoftBrush", "WarningBrush", $"{_providerWarn} 项预警");
            }
            else
            {
                SetBadge("SuccessSoftBrush", "SuccessBrush", "CORE 已接入");
            }
        }
        catch (Exception ex)
        {
            Program.Log("MainWindow.ApplyStatusUi", ex);
        }
    }

    private void SetDot(Microsoft.UI.Xaml.Shapes.Ellipse? dot, string key)
    {
        if (dot is null) return;
        var railKey = key switch
        {
            "SuccessBrush" => "RailOkBrush",
            "WarningBrush" => "RailWarnBrush",
            "DangerBrush" => "RailAlertBrush",
            _ => "RailMutedBrush",
        };
        if (TryGetBrush(railKey, out var brush)) dot.Fill = brush;
    }

    private void SetBadge(string bgKey, string fgKey, string text)
    {
        if (TryGetBrush(bgKey, out var bg)) DataBadge.Background = bg;
        if (TryGetBrush(fgKey, out var fg))
        {
            DataBadgeDot.Fill = fg;
            DataBadgeText.Foreground = fg;
        }
        DataBadgeText.Text = text;
    }

    private static bool TryGetBrush(string key, out Brush brush)
    {
        brush = null!;
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b)
            {
                brush = b;
                return true;
            }
        }
        catch
        {
            // Ignore resource lookup failures.
        }
        return false;
    }

    private void ConfigureWindow()
    {
        AppWindow.Title = Program.WindowTitle;

        // 页脚版本号不再硬编码：从程序集版本读，改 csproj 就全站同步
        try
        {
            var v = typeof(MainWindow).Assembly.GetName().Version;
            if (v is not null && FooterVersion is not null)
            {
                FooterVersion.Text = $"v{v.Major}.{v.Minor}.{v.Build}";
            }
        }
        catch
        {
            // 读不到就保留 XAML 里的兜底文案
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        if (dpi == 0)
        {
            dpi = 96;
        }

        var scale = dpi / 96.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = (int)Math.Min(Math.Round(1400 * scale), work.Width * .94);
        int height = (int)Math.Min(Math.Round(900 * scale), work.Height * .92);
        AppWindow.ResizeClient(new SizeInt32(width, height));
        AppWindow.Move(new PointInt32(
            (int)Math.Round(work.X + Math.Max(0, (work.Width - width) / 2.0)),
            (int)Math.Round(work.Y + Math.Max(0, (work.Height - height) / 2.0))));

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        try
        {
            titleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }
        catch
        {
            // Older Windows builds keep the default caption height.
        }
    }

    private void SetupBackdrop()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            try
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            catch
            {
                RootGrid.Background = new SolidColorBrush(UiPalette.AppSurface);
            }
        }
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (_updatingNavSelection || sender is not RadioButton button) return;
        if (!_navKeys.TryGetValue(button, out var key)) return;
        ShowPageInternal(key);
    }

    private void OnDevicesNavClick(object sender, RoutedEventArgs e) => ShowPageInternal("devices");

    private readonly Stopwatch _navWatch = new();
    private string _navTarget = "";

    private void UpdateCompactLayout()
    {
        double view = RootGrid.ActualWidth;
        bool compact = view < 860;
        bool full = view >= 1230;
        double width = compact ? 68 : full ? 220 : 192;
        NavColumn.Width = BrandColumn.Width = new GridLength(width);
        RailBackground.Width = width;
        double inset = Math.Clamp((view - 1120) * .1, 0, 28);
        PageHost.Margin = new Thickness(inset, 40, inset, 0);
        NavPane.Padding = compact ? new Thickness(8,0,8,16) : new Thickness(16,0,16,16);
        BrandLockup.Margin = new Thickness(compact ? 8 : full ? 14 : 4,0,0,0);
        BrandTitle.FontSize = full ? 21 : 18;
        NavFooter.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BrandTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BrandSub.Visibility = compact && view >= 460 ? Visibility.Visible : Visibility.Collapsed;
        DataBadge.Visibility = compact && view >= 440 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (button, label) in _navLabels)
        {
            button.Content = compact ? string.Empty : label;
            button.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, compact ? label : null);
        }
    }

    public void RefreshNavLanguage()
    {
        _navLabels[NavOverview] = Services.LocalizationService.T("总览");
        _navLabels[NavDevices] = Services.LocalizationService.T("设备");
        _navLabels[NavVault] = Services.LocalizationService.T("密码本");
        _navLabels[NavBar] = Services.LocalizationService.T("悬浮条");
        _navLabels[NavSaver] = Services.LocalizationService.T("屏保");
        _navLabels[NavSettings] = Services.LocalizationService.T("设置");
        UpdateCompactLayout();
    }

    /// <summary>Applies the configured preset gradient or the user image plus white wash.</summary>
    public void ApplyBackground()
    {
        try
        {
            PrismLandscape.Visibility = Visibility.Collapsed;
            RailBackground.Opacity = 1;
            UpdateCompactLayout();
            var custom = BackdropService.CustomImagePath;
            if (BackdropService.IsCustom && custom is not null)
            {
                BackdropFill.Fill = new ImageBrush
                {
                    ImageSource = new BitmapImage(new Uri(custom)),
                    Stretch = Stretch.UniformToFill,
                };
                BackdropWash.Visibility = Visibility.Visible;
                _stripeOpacity = 0.03;
                _stripeStep = 18;
            }
            else
            {
                var preset = BackdropService.Resolve(UiSettings.Current.BackgroundPreset);
                BackdropFill.Fill = BackdropService.BuildBrush(preset);
                BackdropWash.Visibility = Visibility.Collapsed;
                _stripeOpacity = preset.StripeOpacity;
                _stripeStep = preset.StripeStep;
            }

            RebuildBackdropTexture();
            // 主题切换并不触发 SizeChanged。先重新排布底图，再让所有卡片取同一帧。
            if (RootGrid.IsLoaded)
            {
                GlassEffectSettings.ApplyTo(RootGrid);

            }
        }
        catch (Exception ex)
        {
            Program.Log("MainWindow.ApplyBackground", ex);
        }
    }

    /// <summary>
    /// Fine diagonal hairlines behind the content: they give the glass edge something
    /// high-frequency to refract, otherwise the lens effect disappears into the blobs.
    /// </summary>
    private void RebuildBackdropTexture()
    {
        if (BackdropTexture is null)
        {
            return;
        }

        BackdropTexture.Children.Clear();
        if (_stripeOpacity <= 0) return;

        var width = RootGrid.ActualWidth;
        var height = RootGrid.ActualHeight;
        if (width < 1 || height < 1)
        {
            return;
        }

        var brush = TryGetBrush("TextPrimaryBrush", out var lineBrush)
            ? lineBrush
            : new SolidColorBrush(UiPalette.TextPrimary);

        var slope = Math.Tan(0.32); // ~18°
        var offset = height * slope;

        for (var x = -offset; x < width + offset; x += _stripeStep)
        {
            BackdropTexture.Children.Add(new Line
            {
                X1 = x,
                Y1 = 0,
                X2 = x + offset,
                Y2 = height,
                Stroke = brush,
                StrokeThickness = 1,
                Opacity = _stripeOpacity * 0.26,
                IsHitTestVisible = false,
            });
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}



