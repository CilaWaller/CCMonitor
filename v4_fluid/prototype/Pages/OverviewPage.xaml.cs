using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Providers;

namespace CCMonitor.V4.Prototype.Pages;

public sealed partial class OverviewPage : Page
{
    private const double TwoProviderColumnsMinWidth = 650;
    private readonly CoreQueryService _queryService = AppServices.Query;
    private readonly HostProviderService _hostProviders = AppServices.HostProviders;
    private readonly DispatcherQueue _viewQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private readonly SemaphoreSlim _hostRefreshGate = new(1);
    private bool _refreshInFlight;
    private bool _overviewRefreshInFlight;
    private bool _overviewRefreshRequested;
    private bool _loaded;
    private int _providerColumns;
    private Grid? _providerGrid;
    private OverviewSnapshot? _lastSnapshot;
    private string _cardSignature = "";
    private string _eventsSignature = "";

    public OverviewPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        CoreEventService.Updated += OnCoreEventsUpdated;
        _hostProviders.Updated += OnHostUpdated;
        UpdateEventsUi();
        // Do not miss configuration changes or query events while this page was hidden.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_loaded) RefreshOverview();
        });
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _loaded = false;
        CoreEventService.Updated -= OnCoreEventsUpdated;
        _hostProviders.Updated -= OnHostUpdated;
    }

    private void OnHostUpdated(object? sender, EventArgs e) =>
        _viewQueue.TryEnqueue(() => { if (_loaded) RefreshOverview(); });

    private void OnOverviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        bool stackHeader = width < 505;
        HomeIdentity.Orientation = width >= 505 && width < 580 ? Orientation.Vertical : Orientation.Horizontal;
        HomeIdentity.Spacing = HomeIdentity.Orientation == Orientation.Horizontal ? 26 : 0;
        Grid.SetRow(HeaderActions, stackHeader ? 1 : 0);
        Grid.SetColumn(HeaderActions, stackHeader ? 0 : 1);
        HeaderActions.HorizontalAlignment = stackHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeaderActions.Margin = stackHeader ? new Thickness(0, 12, 0, 0) : new Thickness(0);

        bool stackStatus = width < 615;
        MetricGroups.RowSpacing = stackStatus ? 14 : 0;
        MetricGroups.ColumnSpacing = 0;
        MetricDivider.Visibility = stackStatus ? Visibility.Collapsed : Visibility.Visible;
        MetricGroups.Margin = width >= 945 ? new Thickness(0, 40, 0, 28) : new Thickness(0, 16, 0, 16);
        Grid.SetColumnSpan(StatusFirstGroup, stackStatus ? 2 : 1);
        Grid.SetRow(StatusSecondGroup, stackStatus ? 1 : 0);
        Grid.SetColumn(StatusSecondGroup, stackStatus ? 0 : 1);
        Grid.SetColumnSpan(StatusSecondGroup, stackStatus ? 2 : 1);

        UpdateProviderLayout(width);
    }

    /// <summary>
    /// Raised on the UI thread by the app-wide pump after a batch of core events
    /// was drained. A finished query only lands in the event queue, so without
    /// this the cards would keep showing the pre-query snapshot.
    /// </summary>
    private void OnCoreEventsUpdated(object? sender, EventArgs e)
    {
        if (!_loaded) return;
        UpdateEventsUi();
        RefreshOverview();
    }

    private void UpdateEventsUi()
    {
        if (EventsHost is null) return;

        var entries = CoreEventService.Entries;
        var shown = entries.Take(5).ToList();
        string sig = string.Join("|", shown.Select(x => $"{x.At.Ticks}:{x.Type}:{x.Summary}"));
        if (sig == _eventsSignature) return;
        _eventsSignature = sig;

        if (shown.Count == 0)
        {
            EventsPlaceholderText.Visibility = Visibility.Visible;
            EventsHost.Visibility = Visibility.Collapsed;
            return;
        }

        EventsPlaceholderText.Visibility = Visibility.Collapsed;
        EventsHost.Visibility = Visibility.Visible;
        EventsHost.Children.Clear();

        foreach (var entry in shown)
        {
            var row = new Grid { ColumnSpacing = 16, MinHeight = 33, Padding = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            row.Children.Add(new TextBlock
            {
                Text = entry.At.ToString("HH:mm:ss"),
                FontFamily = TryFontFamily("MonoFont"),
                FontSize = 12,
                Foreground = Res("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var pill = new Border
            {
                Style = ResStyle("Pill"),
                Background = Res(entry.Type == NativeCore.CCM_EVENT_ALERT ? "WarningSoftBrush" : "AccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            pill.Child = new TextBlock
            {
                Text = entry.TypeName,
                Style = ResStyle("PillText"),
                Foreground = Res(entry.Type == NativeCore.CCM_EVENT_ALERT ? "WarningBrush" : "AccentBrush"),
            };
            Grid.SetColumn(pill, 1);
            row.Children.Add(pill);

            var message = new TextBlock
            {
                Text = entry.Summary,
                Style = ResStyle("Caption"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(message, 2);
            row.Children.Add(message);

            EventsHost.Children.Add(new Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0),
                BorderBrush = Res("DividerBrush"),
                Child = row,
            });
        }
    }

    private static Brush? Res(string key)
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

    private static Style? ResStyle(string key)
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

    private static FontFamily? TryFontFamily(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is FontFamily f) return f;
        }
        catch
        {
            // ignore
        }
        return null;
    }

    /// <summary>
    /// Codex 类型的表单：不给手填框，直接跑自动探测并按结果预填。
    /// 对齐 C 版「自动查找」——读 ~/.codex/auth.json，缺失时退环境变量 OPENAI_API_KEY。
    /// </summary>
    private void BuildCodexAutoPanel(
        TextBox nameBox,
        StackPanel fieldHost,
        Dictionary<int, TextBox> inputs)
    {
        var statusText = new TextBlock
        {
            Text = "正在读取本机 Codex 登录态…",
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextTertiaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        // AUTH_PATH 字段保留为用户可覆盖项：探测失败时允许指定别的 auth.json
        var pathBox = new TextBox
        {
            Header = "auth.json 路径",
            PlaceholderText = "留空 = 默认 " + CodexAutoProbe.DefaultAuthPath,
            TextWrapping = TextWrapping.Wrap,
        };
        var keyBox = new TextBox
        {
            Header = "Access Token / API Key",
            PlaceholderText = "自动探测填充；也可手动粘贴",
            TextWrapping = TextWrapping.Wrap,
        };
        var urlBox = new TextBox
        {
            Header = "检测到的接口地址",
            PlaceholderText = "探测后显示",
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
        };

        inputs[NativeCore.CCM_PROVIDER_FIELD_AUTH_PATH] = pathBox;
        inputs[NativeCore.CCM_PROVIDER_FIELD_API_KEY] = keyBox;

        void ApplyProbe()
        {
            var overridePath = (pathBox.Text ?? string.Empty).Trim();
            var result = CodexAutoProbe.Probe(
                overridePath.Length > 0 ? overridePath : null, useEnv: true);

            if (result.Found && result.Hit is not null)
            {
                var hit = result.Hit;
                if (string.IsNullOrWhiteSpace(nameBox.Text)) nameBox.Text = hit.Name;
                if (string.IsNullOrWhiteSpace(keyBox.Text)) keyBox.Text = hit.Key;
                if (string.IsNullOrWhiteSpace(urlBox.Text)) urlBox.Text = hit.Url;
                if (string.IsNullOrWhiteSpace(pathBox.Text) && hit.SourcePath.Length > 0)
                {
                    pathBox.Text = hit.SourcePath;
                }

                var extra = new List<string>();
                if (!string.IsNullOrEmpty(hit.Plan)) extra.Add($"套餐 {hit.Plan}");
                if (!string.IsNullOrEmpty(hit.Account)) extra.Add(hit.Account);
                if (!string.IsNullOrEmpty(hit.Expiry)) extra.Add($"有效期至 {hit.Expiry}");

                statusText.Text = "✓ 已自动探测：" + hit.Hint
                    + (extra.Count > 0 ? "（" + string.Join(" · ", extra) + "）" : string.Empty);
                statusText.Foreground = GetBrush("SuccessBrush");
            }
            else
            {
                statusText.Text = "未找到可用的 Codex 登录态。已检查：\n· "
                    + string.Join("\n· ", result.CheckedSources)
                    + "\n请先在终端运行 codex 完成登录，或在上方手动粘贴凭据。";
                statusText.Foreground = GetBrush("WarningBrush");
            }
        }

        var recheckButton = new Button
        {
            Content = "重新探测",
            Style = GetStyle("SecondaryButton"),
            MinHeight = 32,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        recheckButton.Click += (_, _) => ApplyProbe();

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(recheckButton);

        fieldHost.Children.Add(head);
        fieldHost.Children.Add(statusText);
        fieldHost.Children.Add(urlBox);
        fieldHost.Children.Add(keyBox);
        fieldHost.Children.Add(pathBox);

        ApplyProbe();
    }

    private async void OnAddProviderClick(object sender, RoutedEventArgs e)
    {
        if (!CoreRuntime.IsAvailable)
        {
            ShowOverviewNotice(InfoBarSeverity.Error, "无法添加供应商", "监控核心尚未就绪。");
            return;
        }

        var nameBox = new TextBox { Header = "名称", PlaceholderText = ProviderKindSpec.Volcengine.DefaultName };
        var fieldHost = new StackPanel { Spacing = 12 };
        var inputs = new Dictionary<int, TextBox>();
        var pluginInputs = new Dictionary<string, TextBox>();

        // 供应商只有一个入口：内置四家 + 已导入的插件都在这里。
        // 「类型」不再列供应商，而是这家供应商的余额展示方式。
        var supplierBox = new ComboBox { Header = "供应商", MinWidth = 300, SelectedIndex = 0 };
        foreach (var spec in ProviderKindSpec.All)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(CCMonitor.V4.Prototype.Controls.ProviderIcon.Create(spec.Kind, spec.DefaultName, 22, spec.Slug));
            row.Children.Add(new TextBlock { Text = spec.DefaultName, VerticalAlignment = VerticalAlignment.Center });
            supplierBox.Items.Add(new ComboBoxItem { Content = row, Tag = spec });
        }
        try
        {
            foreach (var plugin in _hostProviders.Plugins.Where(p=>PluginCatalog.Enabled("http",p.Id)))
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(CCMonitor.V4.Prototype.Controls.ProviderIcon.Create(-2, plugin.Name, 22, plugin.Id));
                row.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.Id : plugin.Name,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                row.Children.Add(new TextBlock
                {
                    Text = "插件",
                    Style = GetStyle("Tiny"),
                    Foreground = GetBrush("TextTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                supplierBox.Items.Add(new ComboBoxItem { Content = row, Tag = plugin });
            }
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.AddProvider.plugins", ex);
        }

        var typeBox = new ComboBox { Header = "显示类型", MinWidth = 300, IsEnabled = false };
        foreach (var spec in ProviderDisplayTypeCatalog.All)
        {
            typeBox.Items.Add(new ComboBoxItem { Content = spec.Name, Tag = spec.Id });
        }
        var typeHint = new TextBlock
        {
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextTertiaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        void SelectType(string id)
        {
            var index = ProviderDisplayTypeCatalog.All.ToList().FindIndex(x => x.Id == id);
            typeBox.SelectedIndex = Math.Max(0, index);
            typeHint.Text = ProviderDisplayTypeCatalog.Get(id).Desc;
        }

        void RebuildFields()
        {
            fieldHost.Children.Clear();
            inputs.Clear();
            pluginInputs.Clear();

            var supplier = (supplierBox.SelectedItem as ComboBoxItem)?.Tag;
            var plugin = supplier as ProviderPluginDefinition;
            if (plugin is not null)
            {
                SelectType(ProviderDisplayTypeCatalog.Normalize(plugin.DisplayType));
                nameBox.PlaceholderText = plugin.Name;
                fieldHost.Children.Add(new TextBlock
                {
                    Text = $"{plugin.Name} · {plugin.Description}",
                    Style = GetStyle("Tiny"),
                    Foreground = GetBrush("TextTertiaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
                foreach (var f in plugin.Fields)
                {
                    var box = new TextBox
                    {
                        Header = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        PlaceholderText = f.Hint,
                        TextWrapping = TextWrapping.Wrap,
                    };
                    pluginInputs[f.Key] = box;
                    fieldHost.Children.Add(box);
                }
                if(plugin.AdapterVersion==1 && !string.IsNullOrWhiteSpace(plugin.Description))
                    fieldHost.Children.Add(new TextBlock {Text=plugin.Description,Style=GetStyle("Tiny"),TextWrapping=TextWrapping.Wrap});
                return;
            }

            var active = supplier as ProviderKindSpec ?? ProviderKindSpec.All.FirstOrDefault();
            if(active is null)return;
            SelectType(ProviderDisplayTypeCatalog.ForKind(active.Kind));
            nameBox.PlaceholderText = active.DefaultName;

            // ---- Codex：走自动探测，不要求用户手填 ----
            // 对齐 C 版 vault_probe.c 的「自动查找」：读 ~/.codex/auth.json，
            // 失败再退环境变量 OPENAI_API_KEY。探测结果直接预填到对应字段。
            if (active.Kind == NativeCore.CCM_PROVIDER_KIND_CODEX)
            {
                BuildCodexAutoPanel(nameBox, fieldHost, inputs);
                return;
            }

            var fields = active.LoadFields();
            if (fields.Count == 0)
            {
                fieldHost.Children.Add(new TextBlock
                {
                    Text = "该供应商无需填写凭据",
                    Style = GetStyle("Tiny"),
                    Foreground = GetBrush("TextTertiaryBrush"),
                });
                return;
            }
            foreach (var f in fields)
            {
                var box = new TextBox
                {
                    Header = f.Header,
                    PlaceholderText = f.Hint,
                    TextWrapping = TextWrapping.Wrap,
                };
                inputs[f.Field] = box;
                fieldHost.Children.Add(box);
            }
        }

        if(supplierBox.Items.Count==0){ProviderCountLabel.Text="请先在设置中启用供应商插件";return;}
        supplierBox.SelectedIndex = 0;
        supplierBox.SelectionChanged += (_, _) => RebuildFields();
        RebuildFields();

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = "供应商决定数据来源，显示类型决定卡片排版；插件导入后会自动出现在供应商列表。",
            Style = GetStyle("Tiny"),
            Foreground = GetBrush("TextTertiaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(supplierBox);
        panel.Children.Add(typeBox);
        panel.Children.Add(typeHint);
        panel.Children.Add(nameBox);
        panel.Children.Add(fieldHost);

        var dialog = new ContentDialog
        {
            Title = "添加供应商",
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        OverviewNotice.IsOpen = false;

        var pluginChoice = (supplierBox.SelectedItem as ComboBoxItem)?.Tag as ProviderPluginDefinition;
        if (pluginChoice is not null)
        {
            try
            {
                var typedName = (nameBox.Text ?? string.Empty).Trim();
                var accountName = typedName.Length > 0 ? typedName : pluginChoice.Name;
                var values = new Dictionary<string, string>();
                foreach (var pair in pluginInputs)
                {
                    var value = (pair.Value.Text ?? string.Empty).Trim();
                    if (value.Length > 0) values[pair.Key] = value;
                }
                if (pluginChoice.Cards.Count == 0)
                {
                    _hostProviders.AddAccount(pluginChoice.Id, accountName, values);
                }
                else
                {
                    // 一个插件声明多张卡片时，一次添加建多个账号：
                    // 名称为「卡片名-用户填写的名字」（未填则只用卡片名），
                    // 注入的字段值让适配器知道每个账号负责哪个配额池。
                    foreach (var card in pluginChoice.Cards)
                    {
                        var cardValues = new Dictionary<string, string>(values);
                        foreach (var pair in card.Fields) cardValues[pair.Key] = pair.Value;
                        string cardName = typedName.Length > 0 && card.Name.Length > 0
                            ? $"{card.Name}-{typedName}"
                            : (card.Name.Length > 0 ? card.Name : accountName);
                        _hostProviders.AddAccount(pluginChoice.Id, cardName, cardValues);
                    }
                }

                RefreshOverview();
                NotifyBarAndSaver();
            }
            catch (Exception ex)
            {
                Program.Log("OverviewPage.AddPluginProvider", ex);
                ShowOverviewNotice(InfoBarSeverity.Error, "无法添加供应商", "请检查配置目录后重试。");
            }
            return;
        }

        var selected = (supplierBox.SelectedItem as ComboBoxItem)?.Tag as ProviderKindSpec ?? ProviderKindSpec.All[0];
        var name = (nameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0) name = selected.DefaultName;

        try
        {
            var idBuffer = new byte[24];
            int rc = NativeCore.ccm_provider_add(
                CoreRuntime.Core, selected.Kind, name, idBuffer, (nuint)idBuffer.Length, out _);
            if (rc != NativeCore.CCM_OK)
            {
                Program.Log("OverviewPage.OnAddProviderClick",
                    new InvalidOperationException(NativeCore.ResultName(rc)));
                ShowOverviewNotice(InfoBarSeverity.Error, "无法添加供应商", "请检查名称和配置目录后重试。");
                return;
            }

            var id = NativeCore.BytesToUtf8(idBuffer);
            // Core output length includes the trailing NUL. Validate each write
            // and remove the provisional entry if persistence fails.
            bool configured = false;
            foreach (var pair in inputs)
            {
                var value = (pair.Value.Text ?? string.Empty).Trim();
                if (value.Length == 0) continue;
                rc = NativeCore.ccm_provider_set_field(CoreRuntime.Core, id, pair.Key, value);
                if (rc != NativeCore.CCM_OK) break;
                configured = true;
            }
            if (rc == NativeCore.CCM_OK) rc = NativeCore.ccm_core_save_config(CoreRuntime.Core);
            if (rc != NativeCore.CCM_OK)
            {
                int rollback = NativeCore.ccm_provider_remove(CoreRuntime.Core, id);
                var detail = rollback == NativeCore.CCM_OK ? "已撤销本次添加。" : "请检查列表并重新加载配置。";
                ShowOverviewNotice(InfoBarSeverity.Error, "无法保存供应商", $"{NativeCore.ResultName(rc)}。{detail}");
            }
            else if (configured) RequestNativeRefresh(id, name);
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.OnAddProviderClick", ex);
            ShowOverviewNotice(InfoBarSeverity.Error, "无法添加供应商", "请检查名称和配置目录后重试。");
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_refreshInFlight) return;

        _refreshInFlight = true;
        OverviewNotice.IsOpen = false;
        RefreshButton.IsEnabled = false;
        RefreshButtonText.Text = "刷新中…";
        MainWindow.Instance?.SetRefreshing(true);
        try
        {
            // Native refresh queues work. The app-wide event pump retrieves each result.
            int rc = _queryService.RefreshAll(force: true);
            if (rc != NativeCore.CCM_OK)
            {
                Program.Log("OverviewPage.OnRefreshClick", new InvalidOperationException(NativeCore.ResultName(rc)));
                ShowOverviewNotice(InfoBarSeverity.Error, "内置供应商刷新请求失败", "稍后可使用「立即刷新」重试。");
            }
            await RefreshHostProvidersAsync(force: true);
            RefreshOverview();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.OnRefreshClick", ex);
            ShowOverviewNotice(InfoBarSeverity.Error, "刷新未完成", "稍后可使用「立即刷新」重试。");
        }
        finally
        {
            _refreshInFlight = false;
            RefreshButton.IsEnabled = true;
            RefreshButtonText.Text = "立即刷新";
            MainWindow.Instance?.SetRefreshing(false);
        }
    }

    private void ShowOverviewNotice(InfoBarSeverity severity, string title, string message)
    {
        OverviewNotice.Severity = severity;
        OverviewNotice.Title = title;
        OverviewNotice.Message = message;
        OverviewNotice.IsOpen = true;
    }

    private void RefreshOverview()
    {
        // core 查询和宿主插件合并都可能走网络/子进程；以前直接在 UI 线程里
        // 调 GetOverview()，启动和每次刷新都会把窗口卡住 2~4 秒。现在只
        // 在后台取样，回 UI 后一次性套用快照。
        if (!_loaded) return;
        if (_overviewRefreshInFlight)
        {
            _overviewRefreshRequested = true;
            return;
        }
        _overviewRefreshInFlight = true;
        _ = RefreshOverviewAsync();
    }

    private async Task RefreshOverviewAsync()
    {
        try
        {
            do
            {
                _overviewRefreshRequested = false;
                var snap = await Task.Run(() => _hostProviders.Merge(_queryService.GetOverview()));
                if (!_loaded) return;
                if (!_overviewRefreshRequested) ApplyOverview(snap);
            } while (_overviewRefreshRequested);
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.RefreshOverview", ex);
        }
        finally
        {
            _overviewRefreshInFlight = false;
        }
        if (_loaded && !_refreshInFlight) _ = RefreshHostProvidersAsync(force: false);
    }

    private async Task RefreshHostProvidersAsync(bool force)
    {
        if (!_hostProviders.HasEnabledAccounts) return;
        if (force) await _hostRefreshGate.WaitAsync();
        else if (!_hostRefreshGate.Wait(0)) return;
        try
        {
            bool changed = await _hostProviders.RefreshAllAsync(force);
            if (changed && !force) RefreshOverview();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.RefreshHostProviders", ex);
            if (force)
                ShowOverviewNotice(InfoBarSeverity.Error, "插件供应商刷新失败", "稍后可使用「立即刷新」重试。");
        }
        finally
        {
            _hostRefreshGate.Release();
        }
    }

    private void ApplyOverview(OverviewSnapshot snap)
    {
        _lastSnapshot = snap;
        // 新加的宿主插件供应商要自动进入悬浮条/屏保的“显示内容”，
        // 不能等用户先打开设置页才补选；这里拿到合并后的完整列表，
        // 直接按账号 id 增量补选，用户手动取消过的旧账号不会被重选。
        // 返回 true 时说明选择集合发生变化，必须立刻通知两个消费方重绘，
        // 否则总览已经出现新卡、任务栏/屏保却还是旧列表。
        if (QuotaSelectionService.EnsureNewProvidersSelected(snap.Providers))
            NotifyBarAndSaver();
        LastRefreshText.Text = string.IsNullOrWhiteSpace(snap.Error) ? $"更新于 {snap.RefreshedAt:HH:mm:ss}" : "读取失败";
        ProviderCountLabel.Text = $"{snap.Providers.Count} 个供应商";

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
        StatusNormalText.Text = normal.ToString();
        StatusWarnText.Text = warn.ToString();
        StatusAlertText.Text = alert.ToString();
        StatusDisabledText.Text = notReady.ToString();

        MainWindow.Instance?.UpdateOverviewStatus(snap);

        // 卡片是整块重建的：只有数据真的变了才重排，切页回来不再闪一下。
        string sig = CardSignature(snap);
        if (sig != _cardSignature)
        {
            _cardSignature = sig;
            RenderProviderCards(snap);
        }
    }

    private static string CardSignature(OverviewSnapshot snap)
    {
        var sb = new System.Text.StringBuilder();
        void AppendText(string? value) => sb.Append(value?.Length ?? -1).Append(':').Append(value);

        // 顺序也属于卡片状态：只改了顺序而未刷新额度时，必须重新排版。
        sb.Append("O:").Append(string.Join(",", UiSettings.Current.ProviderOrderIds ?? Array.Empty<string>())).Append('/');
        foreach (var p in snap.Providers)
        {
            AppendText(p.Id);
            AppendText(p.Name);
            AppendText(p.KindName);
            AppendText(p.KindSlug);
            AppendText(p.DisplayType);
            AppendText(p.Error);
            sb.Append('|').Append(p.Kind).Append('|').Append(p.Enabled).Append('|')
              .Append(p.HasCredentials).Append('|').Append(p.Status).Append('|');
            foreach (var w in p.Windows)
            {
                AppendText(w.Level);
                AppendText(w.Extra);
                sb.Append('|').Append(w.UsedPercent).Append('|').Append(w.ShowUsed).Append('|').Append(w.ResetMs).Append(';');
            }
            sb.Append('/');
        }
        sb.Append("E:").Append(snap.Error);
        return sb.ToString();
    }

    private void RenderProviderCards(OverviewSnapshot snap)
    {
        ProviderCardsHost.Children.Clear();
        _providerGrid = null;
        _providerColumns = 0;

        if (snap.Providers.Count == 0)
        {
            ProviderCardsHost.Children.Add(BuildEmptyState(snap.Error));
            return;
        }

        // 跟悬浮条/屏保/任务栏共用同一份全局顺序，不再受 core/host 分组限制。
        var providers = QuotaSelectionService.OrderProviders(snap.Providers);
        _providerGrid = new Grid { ColumnSpacing = 20, RowSpacing = 20 };
        foreach (var provider in providers)
            _providerGrid.Children.Add(BuildProviderCard(provider));

        UpdateProviderLayout(PageHeader.ActualWidth);
        ProviderCardsHost.Children.Add(_providerGrid);
    }

    private void UpdateProviderLayout(double width)
    {
        if (_providerGrid is not { } grid) return;
        int columns = width >= TwoProviderColumnsMinWidth && grid.Children.Count > 1 ? 2 : 1;
        if (columns == _providerColumns) return;
        _providerColumns = columns;
        grid.ColumnDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Clear();
        for (int i = 0; i < grid.Children.Count; i++)
        {
            if (i % columns == 0)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var card = (FrameworkElement)grid.Children[i];
            Grid.SetRow(card, i / columns);
            Grid.SetColumn(card, i % columns);
        }
    }

    private FrameworkElement BuildEmptyState(string? error)
    {
        bool failed = !string.IsNullOrWhiteSpace(error);
        var border = new Controls.GlassCard { Style = GetStyle("GlassCard"), CornerRadius = new CornerRadius(12) };
        var sp = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(0, 16, 0, 16) };
        sp.Children.Add(new FontIcon
        {
            Glyph = failed ? "\uE7BA" : "\uE8A5",
            Foreground = GetBrush(failed ? "DangerBrush" : "AccentBrush"),
            FontSize = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        sp.Children.Add(new TextBlock
        {
            Text = failed ? "无法读取供应商" : "还没有供应商",
            Style = GetStyle("SectionTitle"),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        sp.Children.Add(new TextBlock
        {
            Text = failed ? TrimError(error!) : "添加供应商后，可在这里查看配额、余额和查询状态。",
            Style = GetStyle("Caption"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        });
        border.Content = sp;
        return border;
    }

    private FrameworkElement BuildProviderCard(ProviderCardSnapshot p)
    {
        var menu = BuildCardMenu(p);
        var root = new Grid { RowSpacing = 16 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = p.Name, Style = GetStyle("CardTitle"), FontSize = 20,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(title, string.IsNullOrWhiteSpace(p.KindName) ? p.Name : $"{p.Name} · {p.KindName}");
        header.Children.Add(title);
        string state = p.StateText;
        Brush tone = GetBrush(state switch
        {
            "正常" => "SuccessBrush", "预警" or "未验证" => "WarningBrush",
            "告警" or "查询失败" or "凭据失效" => "DangerBrush", _ => "TextSecondaryBrush",
        });
        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 8 };
        status.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = tone });
        status.Children.Add(new TextBlock { Text = state, FontSize = 14, Foreground = tone });
        if (!string.IsNullOrWhiteSpace(p.Error)) ToolTipService.SetToolTip(status, TrimError(p.Error));
        Grid.SetColumn(status, 1);
        header.Children.Add(status);
        Button ActionIcon(string glyph, string name)
        {
            var button = new Button
            {
                Style = GetStyle("IconButton"), MinWidth = 28, MinHeight = 28,
                Width = 30, Height = 30, Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            return button;
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var refresh = ActionIcon("\uE72C", $"刷新 {p.Name}");
        refresh.IsEnabled = p.Enabled && p.HasCredentials;
        refresh.Click += async (_, _) => await RefreshOneAsync(p);
        actions.Children.Add(refresh);
        var more = ActionIcon("\uE712", $"{p.Name} 的更多操作");
        more.Flyout = menu;
        actions.Children.Add(more);
        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);
        root.Children.Add(header);
        FrameworkElement body;
        if (!p.Enabled)
        {
            body = HintLine("在卡片菜单中可重新启用。");
        }
        else if (!p.HasCredentials)
        {
            body = HintLine("在卡片菜单中补全凭据。");
        }
        else if (p.Windows.Count > 0)
        {
            body = Controls.QuotaDial.Create(p);
        }
        else if (p.IsPending)
        {
            body = HintLine("等待首次查询结果。");
        }
        else if (p.IsError)
        {
            body = BuildErrorBody(p);
        }
        else
        {
            body = HintLine("供应商暂未返回配额数据。");
        }
        body.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        return new Controls.GlassCard
        {
            Style = GetStyle("GlassCard"),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(24, 16, 24, 16),
            Content = root,
            ContextFlyout = menu,
        };
    }

    private TextBlock HintLine(string text) => new()
    {
        Text = text,
        Style = GetStyle("Caption"),
        Foreground = GetBrush("TextSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
    };

    private MenuFlyout BuildCardMenu(ProviderCardSnapshot p)
    {
        var menu = new MenuFlyout();
        var refresh = new MenuFlyoutItem { Text = "刷新此卡", IsEnabled = p.Enabled && p.HasCredentials };
        refresh.Click += async (_, _) => await RefreshOneAsync(p);
        menu.Items.Add(refresh);

        var up = new MenuFlyoutItem { Text = "上移" };
        up.Click += (_, _) => MoveProvider(p, -1);
        menu.Items.Add(up);

        var top = new MenuFlyoutItem { Text = "置顶" };
        top.Click += (_, _) => MoveProviderToTop(p);
        menu.Items.Add(top);

        var down = new MenuFlyoutItem { Text = "下移" };
        down.Click += (_, _) => MoveProvider(p, 1);
        menu.Items.Add(down);

        var bottom = new MenuFlyoutItem { Text = "置底" };
        bottom.Click += (_, _) => MoveProviderToBottom(p);
        menu.Items.Add(bottom);

        var toggle = new MenuFlyoutItem { Text = p.Enabled ? "停用" : "启用" };
        toggle.Click += (_, _) => SetProviderEnabled(p, !p.Enabled);
        menu.Items.Add(toggle);

        var credentials = new MenuFlyoutItem { Text = "编辑凭据" };
        credentials.Click += async (_, _) => await EditCredentialsAsync(p);
        menu.Items.Add(credentials);

        menu.Items.Add(new MenuFlyoutSeparator());

        var remove = new MenuFlyoutItem { Text = "删除" };
        remove.Click += async (_, _) => await RemoveProviderAsync(p);
        menu.Items.Add(remove);
        return menu;
    }

    private async Task EditCredentialsAsync(ProviderCardSnapshot p)
    {
        if (p.IsHostProvider)
        {
            await EditHostCredentialsAsync(p);
            return;
        }

        try
        {
            var spec = ProviderKindSpec.Get(p.Kind);
            var fields = spec.LoadFields();
            var inputs = new Dictionary<int, TextBox>();
            var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
            panel.Children.Add(new TextBlock
            {
                Text = $"{p.Name} · {spec.DefaultName}",
                Style = GetStyle("Tiny"),
                Foreground = GetBrush("TextTertiaryBrush"),
            });

            foreach (var f in fields)
            {
                string current = ReadField(p.Id, f.Field, f.Secret);
                var box = new TextBox
                {
                    Header = f.Header,
                    PlaceholderText = current.Length > 0 ? $"已保存（{current}），留空保持不变" : f.Hint,
                    Text = f.Secret ? string.Empty : current,
                    TextWrapping = TextWrapping.Wrap,
                };
                inputs[f.Field] = box;
                panel.Children.Add(box);
            }

            var dialog = new ContentDialog
            {
                Title = "编辑凭据",
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                Content = new ScrollViewer { Content = panel, MaxHeight = 480 },
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            foreach (var f in fields)
            {
                var value = (inputs[f.Field].Text ?? string.Empty).Trim();
                // Secret slots: an empty box (or the mask) means "keep the stored
                // secret" — same rule as v2 prov_field_apply_text.
                if (f.Secret && value.Length == 0) continue;
                int fieldRc = NativeCore.ccm_provider_set_field(CoreRuntime.Core, p.Id, f.Field, value);
                if (fieldRc != NativeCore.CCM_OK)
                {
                    ShowOverviewNotice(InfoBarSeverity.Error, "凭据修改未完成",
                        $"部分字段可能只在本次会话中生效，请重新编辑。{NativeCore.ResultName(fieldRc)}");
                    RefreshOverview();
                    return;
                }
            }
            int saveRc = NativeCore.ccm_core_save_config(CoreRuntime.Core);
            if (saveRc != NativeCore.CCM_OK)
                ShowOverviewNotice(InfoBarSeverity.Error, "凭据未保存到磁盘",
                    $"本次会话已修改，请检查配置目录后重试。{NativeCore.ResultName(saveRc)}");
            else if (p.Enabled) RequestNativeRefresh(p.Id, p.Name);
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.EditCredentials", ex);
            ShowOverviewNotice(InfoBarSeverity.Error, "凭据修改未完成", "请检查配置目录后重试。");
        }
    }

    /// <summary>Masked value of a credential slot ("" when unset).</summary>
    private static string ReadField(string id, int field, bool secret)
    {
        try
        {
            var buffer = new byte[256];
            uint reveal = secret ? 0u : 1u; // non-secret slots are shown verbatim
            int rc = NativeCore.ccm_provider_get_field(
                CoreRuntime.Core, id, field, (byte)reveal, buffer, (nuint)buffer.Length, out nuint len);
            if (rc != NativeCore.CCM_OK) return string.Empty;
            int n = Math.Min((int)len, buffer.Length);
            int zero = Array.IndexOf(buffer, (byte)0, 0, n);
            if (zero >= 0) n = zero;
            return System.Text.Encoding.UTF8.GetString(buffer, 0, n);
        }
        catch
        {
            return string.Empty;
        }
    }

    private void RequestNativeRefresh(string id, string name)
    {
        // This queues work and returns immediately. Completion is delivered by CoreEventService.
        int rc = NativeCore.ccm_query_refresh_one(CoreRuntime.Core, id);
        if (rc == NativeCore.CCM_OK) return;
        Program.Log("OverviewPage.RefreshOne", new InvalidOperationException(NativeCore.ResultName(rc)));
        ShowOverviewNotice(InfoBarSeverity.Error, "刷新请求失败", $"稍后可重新刷新「{name}」。");
    }

    private async Task RefreshOneAsync(ProviderCardSnapshot p)
    {
        if (!p.Enabled || !p.HasCredentials) return;
        OverviewNotice.IsOpen = false;
        try
        {
            if (p.IsHostProvider)
            {
                await _hostRefreshGate.WaitAsync();
                try
                {
                    await _hostProviders.RefreshOneAsync(p.HostAccountId, force: true);
                }
                finally
                {
                    _hostRefreshGate.Release();
                }
                RefreshOverview();
                return;
            }

            RequestNativeRefresh(p.Id, p.Name);
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.RefreshOne", ex);
            ShowOverviewNotice(InfoBarSeverity.Error, "刷新请求失败", $"稍后可重新刷新「{p.Name}」。");
        }
    }

    private IReadOnlyList<ProviderCardSnapshot> KnownProviders()
    {
        if (_lastSnapshot is not null) return _lastSnapshot.Providers;
        return _hostProviders.Merge(_queryService.GetOverview()).Providers;
    }

    private void MoveProvider(ProviderCardSnapshot p, int delta)
    {
        try
        {
            if (!QuotaSelectionService.MoveProviderInOrder(p.Id, delta, KnownProviders())) return;
            _cardSignature = string.Empty;
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.MoveProvider", ex);
        }
    }

    private void MoveProviderToTop(ProviderCardSnapshot p)
    {
        try
        {
            if (!QuotaSelectionService.MoveProviderInOrder(p.Id, -999, KnownProviders())) return;
            _cardSignature = string.Empty;
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.MoveProviderToTop", ex);
        }
    }

    private void MoveProviderToBottom(ProviderCardSnapshot p)
    {
        try
        {
            if (!QuotaSelectionService.MoveProviderInOrder(p.Id, 999, KnownProviders())) return;
            _cardSignature = string.Empty;
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.MoveProviderToBottom", ex);
        }
    }

    /// <summary>
    /// 总览页修改了供应商顺序/启用状态/增删后，任务栏和正在运行的屏保
    /// 必须立即重读；只刷新总览会让另外两个消费方停留在旧快照。
    /// </summary>
    private static void NotifyBarAndSaver()
    {
        try { TaskbarBarWindow.Repaint(); }
        catch (Exception ex) { Program.Log("OverviewPage.NotifyBarAndSaver.Repaint", ex); }
        try { SystemSaverService.ApplyToRunningSaver(); }
        catch (Exception ex) { Program.Log("OverviewPage.NotifyBarAndSaver.Saver", ex); }
    }

    private void SetProviderEnabled(ProviderCardSnapshot p, bool enabled)
    {
        try
        {
            if (p.IsHostProvider)
            {
                _hostProviders.SetEnabled(p.HostAccountId, enabled);
                RefreshOverview();
                NotifyBarAndSaver();
                return;
            }
            int rc = NativeCore.ccm_provider_set_enabled(CoreRuntime.Core, p.Id, enabled ? (byte)1 : (byte)0);
            if (rc == NativeCore.CCM_OK)
            {
                rc = NativeCore.ccm_core_save_config(CoreRuntime.Core);
                if (rc != NativeCore.CCM_OK)
                    NativeCore.ccm_provider_set_enabled(CoreRuntime.Core, p.Id, p.Enabled ? (byte)1 : (byte)0);
                else if (enabled && p.HasCredentials) RequestNativeRefresh(p.Id, p.Name);
            }
            if (rc != NativeCore.CCM_OK)
                ShowOverviewNotice(InfoBarSeverity.Error, "无法保存启用状态", NativeCore.ResultName(rc));
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.SetProviderEnabled", ex);
            ShowOverviewNotice(InfoBarSeverity.Error, "无法保存启用状态", "请检查配置目录后重试。");
        }
    }

    /// <summary>Credential editor for declarative plugin providers. Secret slots
    /// behave like the core cards: leaving the box empty keeps the stored value.</summary>
    private async Task EditHostCredentialsAsync(ProviderCardSnapshot p)
    {
        try
        {
            var plugin = _hostProviders.GetPlugin(p.KindSlug);
            var account = _hostProviders.GetAccount(p.HostAccountId);
            if (plugin is null || account is null) return;

            var inputs = new Dictionary<string, TextBox>(StringComparer.OrdinalIgnoreCase);
            var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
            panel.Children.Add(new TextBlock
            {
                Text = $"{plugin.Name} · 插件供应商（凭据保存在本机 providers/accounts.json）",
                Style = GetStyle("Tiny"),
                Foreground = GetBrush("TextTertiaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            foreach (var f in plugin.Fields)
            {
                string current = _hostProviders.GetCredential(account.Id, f.Key, reveal: !f.Secret);
                bool hasStored = account.Credentials.TryGetValue(f.Key, out var raw)
                                 && !string.IsNullOrWhiteSpace(raw);
                var box = new TextBox
                {
                    Header = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                    PlaceholderText = hasStored
                        ? (f.Secret ? $"已保存（{_hostProviders.GetCredential(account.Id, f.Key, false)}），留空保持不变" : f.Hint)
                        : f.Hint,
                    Text = f.Secret ? string.Empty : current,
                    TextWrapping = TextWrapping.Wrap,
                };
                inputs[f.Key] = box;
                panel.Children.Add(box);
            }

            if(plugin.AdapterVersion==1)
            {
                bool ready=ProviderAdapters.Ready(plugin.Id,new Dictionary<string,string>());
                panel.Children.Add(new TextBlock {Text=ready?"插件可以使用本机登录状态。":plugin.Description,
                    Style=GetStyle("Tiny"),TextWrapping=TextWrapping.Wrap});
            }

            var dialog = new ContentDialog
            {
                Title = "编辑凭据",
                PrimaryButtonText = "保存并刷新",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                Content = new ScrollViewer { Content = panel, MaxHeight = 480 },
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in plugin.Fields)
            {
                string text = (inputs[f.Key].Text ?? string.Empty).Trim();
                if (f.Secret && text.Length == 0) continue; // keep stored secret
                values[f.Key] = text;
            }
            _hostProviders.SetCredentials(account.Id, values);
            await _hostProviders.RefreshOneAsync(account.Id, force: true);
            RefreshOverview();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.EditHostCredentials", ex);
            ShowOverviewNotice(InfoBarSeverity.Error, "插件凭据修改未完成", "请检查配置目录后重试。");
        }
    }

    private async Task RemoveProviderAsync(ProviderCardSnapshot p)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = "删除供应商",
                Content = $"确定删除「{p.Name}」？",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            if (p.IsHostProvider)
            {
                _hostProviders.RemoveAccount(p.HostAccountId);
                QuotaSelectionService.ForgetProvider(p.Id);
                RefreshOverview();
                NotifyBarAndSaver();
                return;
            }

            int rc = NativeCore.ccm_provider_remove(CoreRuntime.Core, p.Id);
            Program.Log($"OverviewPage.RemoveProvider: id='{p.Id}' rc={rc} ({NativeCore.ResultName(rc)})");
            if (rc != NativeCore.CCM_OK)
            {
                await ShowMessageAsync("删除失败",
                    $"供应商「{p.Name}」未删除：{NativeCore.ResultName(rc)}（rc={rc}, id={p.Id}）");
                RefreshOverview();
                return;
            }
            int saveRc = NativeCore.ccm_core_save_config(CoreRuntime.Core);
            Program.Log($"OverviewPage.RemoveProvider: save rc={saveRc} ({NativeCore.ResultName(saveRc)})");
            if (saveRc == NativeCore.CCM_OK) QuotaSelectionService.ForgetProvider(p.Id);
            if (saveRc != NativeCore.CCM_OK)
            {
                var recovered = CoreRuntime.RecoverSavedProviders();
                await ShowMessageAsync("删除未保存", recovered
                    ? "写入失败，已重新载入磁盘中原有的供应商。"
                    : "写入和重新载入失败。请检查配置目录，重启后再编辑供应商。");
            }
            RefreshOverview();
            NotifyBarAndSaver();
        }
        catch (Exception ex)
        {
            Program.Log("OverviewPage.RemoveProvider", ex);
            await ShowMessageAsync("删除失败", $"调用未完成：{ex.Message}");
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        try { await dialog.ShowAsync(); }
        catch (Exception ex) { Program.Log("OverviewPage.ShowMessage", ex); }
    }

    private FrameworkElement BuildErrorBody(ProviderCardSnapshot p)
    {
        var sp = new StackPanel { Spacing = 8 };
        sp.Children.Add(new TextBlock
        {
            Text = p.Status == 2 ? "凭据失效" : "查询失败",
            Style = GetStyle("Body"),
            Foreground = p.Status == 2 ? GetBrush("WarningBrush") : GetBrush("DangerBrush"),
        });
        var err = string.IsNullOrWhiteSpace(p.Error) ? $"status={p.Status}" : TrimError(p.Error);
        sp.Children.Add(new TextBlock
        {
            Text = err,
            Style = GetStyle("Caption"),
            Foreground = GetBrush("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        return sp;
    }

    private static Style GetStyle(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var v) && v is Style s) return s;
        if (Application.Current.Resources.ContainsKey(key)) return (Style)Application.Current.Resources[key];
        throw new KeyNotFoundException($"Style '{key}' not found.");
    }

    private static Brush GetBrush(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b) return b;
        return new SolidColorBrush(UiPalette.TextSecondary);
    }

    private static string TrimError(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        s = s.Trim();
        return s.Length <= 120 ? s : s[..117] + "...";
    }
}










