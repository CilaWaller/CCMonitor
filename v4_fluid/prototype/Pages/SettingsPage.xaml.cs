using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Net;
using CCMonitor.V4.Prototype.Services.Providers;

namespace CCMonitor.V4.Prototype.Pages;

public sealed partial class SettingsPage : Page
{
    private bool _loaded;
    private bool _syncing;
    private string _backgroundKey = "";
    private bool _compactLayout;
    private bool _layoutApplied;
    private bool _archiveBusy;
    private bool _syncingConnectivity;

    public SettingsPage()
    {
        InitializeComponent();
        PluginDirectoryMonitor.Attach(this, RenderPluginGroup);
        NavigationCacheMode = NavigationCacheMode.Required;
        // 空状态不占一行，写入提示时保留原有的朗读及换行。
        PortableConfigStatus.RegisterPropertyChangedCallback(TextBlock.TextProperty, (sender, _) =>
        {
            var label = (TextBlock)sender;
            label.Visibility = string.IsNullOrWhiteSpace(label.Text) ? Visibility.Collapsed : Visibility.Visible;
        });
        Loaded += (_, _) =>
        {
            LoadSettings();
            BuildBackgroundOptions();
            LoadProviderPlugins();
            LocalizationService.Apply(this);
            SelectCategory(0);
            UpdateResponsiveLayout();
            ConnectivityService.Changed += OnConnectivityChanged;
            ConnectivityService.Updated += OnConnectivityChanged;
            RenderConnectivityTargets();
        };
        SettingsLayout.SizeChanged += (_, _) => UpdateResponsiveLayout();
        SettingsContentScroll.SizeChanged += (_, e) =>
            GeneralAppearancePane.MinHeight = Math.Max(0, e.NewSize.Height - SettingsCategoryContent.Padding.Bottom);
        BackgroundPresetHost.SizeChanged += (_, _) => BuildBackgroundOptions();
        Unloaded += (_, _) =>
        {
            BackupPassphraseBox.Password = string.Empty;
            ConnectivityService.Changed -= OnConnectivityChanged;
            ConnectivityService.Updated -= OnConnectivityChanged;
        };
    }

    private void LoadSettings()
    {
        if (_loaded)
        {
            RefreshEnvironmentInfo();
            return;
        }
        _loaded = true;
        _syncing = true;
        try
        {
            var settings = UiSettings.Current;

            var backupDir = string.IsNullOrWhiteSpace(settings.PortableExportDir)
                ? UiSettings.DefaultPortableExportDir
                : settings.PortableExportDir;
            BackupFolderPath.Text = backupDir;
            if (UiSettings.LoadFailed) SetStatus(UiSettings.LoadFailureMessage);

            SelectRefresh(settings.AutoRefreshMinutes);
            StartupToggle.IsOn = StartupRegistration.IsEnabled();
            TrayToggle.IsOn = settings.CloseToTray;
            GlassLevelCombo.SelectedIndex = (int)GlassEffectSettings.Current;

            RefreshEnvironmentInfo();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SelectRefresh(int minutes)
    {
        var index = minutes <= 5 ? 0 : minutes <= 20 ? 1 : 2;
        foreach (var item in RefreshCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag?.ToString() == (index == 0 ? "5" : index == 1 ? "20" : "60"))
            {
                RefreshCombo.SelectedItem = item;
                return;
            }
        }
        RefreshCombo.SelectedIndex = 1;
    }

    private void RefreshEnvironmentInfo()
    {
        var (_, coreVersion) = CoreConfigService.CoreVersion();
        var appVersion = typeof(SettingsPage).Assembly.GetName().Version;
        VersionText.Text = appVersion is null
            ? "v4"
            : $"v{appVersion.Major}.{appVersion.Minor}.{appVersion.Build}";

        FooterVersion.Text = $"CCMonitor  {VersionText.Text}";
        bool available = CoreRuntime.IsAvailable;
        CoreStatusLabel.Text = available ? "核心已接入" : "核心未就绪";
        CoreStatusLabel.Foreground = CoreStatusDot.Background = TryBrush(available ? "SuccessBrush" : "WarningBrush");

        uint abi = 0;
        try { abi = NativeCore.ccm_abi_version(); } catch { /* keep zero */ }
        var abiText = abi == 0
            ? "ABI 不可用"
            : $"{(abi >> 24) & 0xFF}.{(abi >> 16) & 0xFF}.{abi & 0xFFFF}";
        CoreAbiText.Text = string.IsNullOrWhiteSpace(coreVersion)
            ? $"core 不可用 · {abiText}"
            : $"core {coreVersion} · {abiText}";

        RuntimeText.Text = $"{RuntimeInformation.FrameworkDescription} · WinUI 3";

    }

    private void OnGlassLevelChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = GlassLevelCombo.SelectedIndex;
        if (_syncing || !Enum.IsDefined(typeof(GlassEffectLevel), index)) return;

        if (!GlassEffectSettings.TrySet((GlassEffectLevel)index))
        {
            _syncing = true;
            try { GlassLevelCombo.SelectedIndex = (int)GlassEffectSettings.Current; }
            finally { _syncing = false; }
            SetStatus(LocalizationService.T("玻璃效果设置写入失败。"));
            return;
        }
        if (XamlRoot?.Content is UIElement root)
        {
            GlassEffectSettings.ApplyTo(root);
        }

        SetStatus(LocalizationService.T("玻璃效果已更新。"));
    }

    private void SaveSettingsWithStatus(string successMessage)
    {
        if (UiSettings.Current.TrySave())
        {
            SetStatus(successMessage);
            return;
        }
        SetStatus(LocalizationService.T(
            "设置已在本次运行生效，但写盘失败；请检查配置目录权限（Roaming / LocalAppData）。"));
    }

    private void OnRefreshChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || RefreshCombo.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Tag?.ToString(), out var minutes) || minutes <= 0) return;

        var settings = UiSettings.Current;
        settings.AutoRefreshMinutes = minutes;
        SaveSettingsWithStatus($"自动刷新间隔已设为 {minutes} 分钟");
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var (ok, message) = StartupRegistration.Set(StartupToggle.IsOn);
        if (!ok)
        {
            _syncing = true;
            try { StartupToggle.IsOn = StartupRegistration.IsEnabled(); }
            finally { _syncing = false; }
        }
        SetStatus(ok ? message : $"开机启动未生效：{message}");
    }

    private void OnTrayToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var settings = UiSettings.Current;
        settings.CloseToTray = TrayToggle.IsOn;
        SaveSettingsWithStatus(TrayToggle.IsOn
            ? "关闭主窗后隐藏到托盘；托盘右键可退出"
            : "关闭主窗将正常退出程序");
    }

    private void OnOpenSaverClicked(object sender, RoutedEventArgs e)
    {
        MainWindow.Instance?.ShowPage("saver");
    }

    private void UpdateResponsiveLayout()
    {
        if (SettingsLayout is null || ActualWidth <= 0) return;

        var available = SettingsLayout.ActualWidth > 0
            ? SettingsLayout.ActualWidth
            : Math.Max(0, ActualWidth - 48);
        var compact = available < 750;

        var layoutChanged = !_layoutApplied || compact != _compactLayout;
        _compactLayout = compact;
        _layoutApplied = true;

        if (layoutChanged)
        {
            SettingsLayout.ColumnDefinitions[0].Width = new GridLength(compact ? 1 : .42, GridUnitType.Star);
            SettingsLayout.ColumnDefinitions[0].MinWidth = compact ? 0 : 236;
            SettingsLayout.ColumnSpacing = compact ? 0 : 20;
            CategoryFooter.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            SettingsCategoryList.RowSpacing = compact ? 5 : 15;
            SettingsLayout.RowSpacing = compact ? 12 : 0;
            SettingsLayout.RowDefinitions[0].Height = compact
                ? GridLength.Auto
                : new GridLength(1, GridUnitType.Star);
            SettingsLayout.RowDefinitions[1].Height = compact
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            Grid.SetRow(SettingsCategoryCard, 0);
            Grid.SetColumn(SettingsCategoryCard, 0);
            Grid.SetColumnSpan(SettingsCategoryCard, compact ? 2 : 1);
            Grid.SetRow(SettingsContentScroll, compact ? 1 : 0);
            Grid.SetColumn(SettingsContentScroll, compact ? 0 : 1);
            Grid.SetColumnSpan(SettingsContentScroll, compact ? 2 : 1);

            SettingsCategoryList.ColumnDefinitions.Clear();
            SettingsCategoryList.RowDefinitions.Clear();
            if (compact)
            {
                for (var i = 0; i < 2; i++)
                {
                    SettingsCategoryList.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                }
                for (var i = 0; i < 3; i++)
                    SettingsCategoryList.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            else
            {
                SettingsCategoryList.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (var i = 0; i < 5; i++) SettingsCategoryList.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            var categories = new[] { CategoryGeneral, CategoryConnectivity, CategoryBackup, CategoryPlugins, CategoryDiagnostics };
            for (var i = 0; i < categories.Length; i++)
            {
                categories[i].MinHeight = compact ? 42 : 60;
                categories[i].FontSize = compact ? 14 : 16;
                categories[i].Padding = compact ? new Thickness(8, 4, 8, 4) : new Thickness(16, 4, 16, 4);
                Grid.SetRow(categories[i], compact ? i / 2 : i);
                Grid.SetColumn(categories[i], compact ? i % 2 : 0);
            }
        }
        SettingsCategoryCard.Padding = compact ? new Thickness(8) : new Thickness(16, 24, 16, 24);
    }

    private void OnCategoryClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var category))
            SelectCategory(category);
    }

    private void SelectCategory(int category)
    {
        GeneralAppearancePane.Visibility = category == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConnectivityPane.Visibility = category == 1 ? Visibility.Visible : Visibility.Collapsed;
        BackupPane.Visibility = category == 2 ? Visibility.Visible : Visibility.Collapsed;
        if(category==3)RenderPluginGroup();
        PluginsPane.Visibility = category == 3 ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsPane.Visibility = category == 4 ? Visibility.Visible : Visibility.Collapsed;
        var buttons = new[] { CategoryGeneral, CategoryConnectivity, CategoryBackup, CategoryPlugins, CategoryDiagnostics };
        for (var i = 0; i < buttons.Length; i++)
        {
            var selected = i == category;
            buttons[i].Background = selected ? TryBrush("AccentSoftBrush") : null;
            buttons[i].Foreground = TryBrush(selected ? "AccentBrush" : "TextPrimaryBrush");
            buttons[i].FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            if (buttons[i].Content is Grid contents)
            {
                foreach (var icon in contents.Children.OfType<FontIcon>())
                {
                    icon.Foreground = TryBrush(selected ? "AccentBrush" : "TextSecondaryBrush");
                    if (Grid.GetColumn(icon) == 2)
                        icon.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }
        SettingsContentScroll?.ChangeView(null, 0, null, true);
    }

    private void OnResetClicked(object sender, RoutedEventArgs e)
    {
        _syncing = true;
        try
        {
            var settings = UiSettings.Current;
            settings.AutoRefreshMinutes = 20;
            settings.CloseToTray = true;
            SelectRefresh(20);
            TrayToggle.IsOn = true;
            var (startupReset, startupMessage) = StartupRegistration.Set(false);
            StartupToggle.IsOn = StartupRegistration.IsEnabled();
            var glassReset = GlassEffectSettings.TrySet(GlassEffectLevel.Medium);
            GlassLevelCombo.SelectedIndex = (int)GlassEffectSettings.Current;
            if (XamlRoot?.Content is UIElement root)
                GlassEffectSettings.ApplyTo(root);
            var failures = new List<string>();
            if (!startupReset) failures.Add($"开机启动：{startupMessage}");
            if (!glassReset) failures.Add("玻璃效果写入失败");
            SaveSettingsWithStatus(failures.Count == 0
                ? "已恢复常规设置的默认值。"
                : $"部分设置未能恢复：{string.Join("；", failures)}");
        }
        finally
        {
            _syncing = false;
        }
    }

    private void BuildBackgroundOptions()
    {
        if (BackgroundPresetHost is null) return;

        var settings = UiSettings.Current;
        var selected = BackdropService.IsCustom ? "custom" : BackdropService.Resolve(settings.BackgroundPreset).Id;
        int columns = BackgroundPresetHost.ActualWidth >= 480 ? BackdropService.Presets.Count : 3;
        // 预设磁贴是纯静态内容，切回设置页时重建只会拖慢切换；只有选择变化才重建。
        string key = BackdropService.IsCustom
            ? "custom:" + (BackdropService.CustomImagePath ?? string.Empty)
            : selected;
        key = $"{columns}/{key}";
        if (key == _backgroundKey) return;
        _backgroundKey = key;

        BackgroundPresetHost.Children.Clear();

        BackgroundPresetHost.ColumnDefinitions.Clear();
        BackgroundPresetHost.RowDefinitions.Clear();
        for (var c = 0; c < columns; c++)
        {
            BackgroundPresetHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var presets = BackdropService.Presets;
        for (var i = 0; i < presets.Count; i++)
        {
            var row = i / columns;
            if (BackgroundPresetHost.RowDefinitions.Count <= row)
            {
                BackgroundPresetHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            var tile = BuildPresetTile(presets[i], string.Equals(presets[i].Id, selected, StringComparison.OrdinalIgnoreCase));
            Grid.SetRow(tile, row);
            Grid.SetColumn(tile, i % columns);
            BackgroundPresetHost.Children.Add(tile);
        }

        if (BackgroundHintText is not null)
        {
            BackgroundHintText.Text = BackdropService.IsCustom
                ? LocalizationService.T("自定义图片（白雾 72%）")
                : $"{LocalizationService.T("预设")} · {LocalizationService.T(BackdropService.Resolve(settings.BackgroundPreset).Name)}";
        }
    }

    private FrameworkElement BuildPresetTile(BackgroundPreset preset, bool isSelected)
    {
        var swatch = new Border
        {
            Height = 48, CornerRadius = new CornerRadius(12),
            Background = BackdropService.BuildBrush(preset),
        };
        if (isSelected)
        {
            swatch.Child = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Background = TryBrush("AccentBrush"),
                Child = new FontIcon
                {
                    Glyph = "\uE73E", FontSize = 12,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                },
            };
        }
        var tile = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(2), MinWidth = 0,
            CornerRadius = new CornerRadius(16),
            Background = null, BorderBrush = isSelected ? TryBrush("AccentBrush") : null,
            BorderThickness = new Thickness(2), Content = swatch,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, preset.Name);
        ToolTipService.SetToolTip(tile, LocalizationService.T(preset.Name));
        tile.PointerEntered += (_, _) => tile.BorderBrush = TryBrush("AccentBrush");
        tile.PointerExited += (_, _) => tile.BorderBrush = isSelected ? TryBrush("AccentBrush") : null;
        tile.Click += (_, _) =>
        {
            BackdropService.SetPreset(preset.Id);
            MainWindow.Instance?.ApplyBackground();
            BuildBackgroundOptions();
        };
        return tile;
    }

    private async void OnPickBackgroundClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            BackdropService.SetCustom(file.Path);
            MainWindow.Instance?.ApplyBackground();
            BuildBackgroundOptions();
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnPickBackgroundClicked", ex);
            SetStatus("未能载入背景图片，请检查文件和读取权限。");
        }
    }

    private void OnResetBackgroundClicked(object sender, RoutedEventArgs e)
    {
        BackdropService.ResetToDefault();
        MainWindow.Instance?.ApplyBackground();
        BuildBackgroundOptions();
    }

    private static Microsoft.UI.Xaml.Media.Brush? TryBrush(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var value) && value is Microsoft.UI.Xaml.Media.Brush brush)
        {
            return brush;
        }
        return null;
    }


    private void OnOpenConfigClicked(object sender, RoutedEventArgs e) => OpenFolder(UiSettings.ConfigDir);

    /// <summary>插件规范随安装包放在 docs/，设置页直接打开，不再靠大段说明。</summary>
    private void OnOpenPluginSpecClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "docs", "provider-plugin-spec.md");
            if (!File.Exists(path))
            {
                SetStatus(LocalizationService.T("插件规范文件缺失：") + path);
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnOpenPluginSpecClicked", ex);
            SetStatus(LocalizationService.T("打开插件规范失败：") + ex.Message);
        }
    }

    /// <summary>选择备份文件夹；按钮和只读路径框都调用资源管理器原生“选择文件夹”对话框。</summary>
    private async Task PickBackupFolderAsync()
    {
        if (_archiveBusy) return;
        SetArchiveBusy(true);
        try
        {
            if (MainWindow.Instance is null) return;
            var folderPath = await ExplorerPicker.PickFolderAsync(
                MainWindow.Instance, LocalizationService.T("选择备份文件夹"));
            if (string.IsNullOrWhiteSpace(folderPath)) return;

            UiSettings.Current.PortableExportDir = folderPath;
            BackupFolderPath.Text = folderPath;
            PortableConfigStatus.Text = UiSettings.Current.TrySave()
                ? LocalizationService.T("已更新备份位置。")
                : LocalizationService.T("备份位置仅在本次运行中生效，写入设置失败。");
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.PickBackupFolderAsync", ex);
            PortableConfigStatus.Text = LocalizationService.T("选择文件夹失败：") + ex.Message;
        }
        finally
        {
            SetArchiveBusy(false);
        }
    }

    private async void OnPickBackupFolderClicked(object sender, RoutedEventArgs e)
    {
        await PickBackupFolderAsync();
    }

    private void SetArchiveBusy(bool busy)
    {
        _archiveBusy = busy;
        SaveArchiveButton.IsEnabled = !busy;
        LoadArchiveButton.IsEnabled = !busy;
        BackupFolderButton.IsEnabled = !busy;
        PlainSaveToggle.IsEnabled = !busy;
        BackupPassphraseBox.IsEnabled = !busy && PlainSaveToggle.IsChecked != true;
    }

    private void OnBackupEncryptionChanged(object sender, RoutedEventArgs e)
    {
        if (BackupPassphraseBox is null) return;
        var plain = PlainSaveToggle.IsChecked == true;
        BackupPassphraseBox.IsEnabled = !_archiveBusy && !plain;
        if (plain) BackupPassphraseBox.Password = string.Empty;
    }

    // ------------------------------------------------------------------
    // 统一配置备份：一个入口保存全部参数（可口令加密），一个入口载入
    // ------------------------------------------------------------------
    private async void OnSaveArchiveClicked(object sender, RoutedEventArgs e)
    {
        if (_archiveBusy) return;
        var dir = BackupFolderPath.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            PortableConfigStatus.Text = LocalizationService.T("请先选择保存位置。");
            return;
        }
        var passphrase = ConfigArchiveCrypto.Normalize(BackupPassphraseBox.Password);
        bool encrypt = PlainSaveToggle.IsChecked != true;
        if (encrypt && passphrase.Length < ConfigArchiveCrypto.MinPassphraseLength)
        {
            PortableConfigStatus.Text = string.Format(
                LocalizationService.T("口令至少需要 {0} 个字符。"), ConfigArchiveCrypto.MinPassphraseLength);
            BackupPassphraseBox.Focus(FocusState.Programmatic);
            return;
        }

        SetArchiveBusy(true);
        PortableConfigStatus.Text = LocalizationService.T("正在保存配置…");
        try
        {
            var body = PortableConfigService.Build();
            var path = Path.Combine(dir, $"CCMonitor-{DateTime.Now:yyyyMMdd-HHmmss-fff}.conf");
            var size = await Task.Run(() =>
            {
                Directory.CreateDirectory(dir);
                PortableConfigService.ExportTo(path, encrypt ? passphrase : null, body);
                return new FileInfo(path).Length;
            });
            BackupPassphraseBox.Password = string.Empty;
            PortableConfigStatus.Text = string.Format(
                LocalizationService.T("已保存全部配置（{0}，{1:0.0} KB）：{2}"),
                encrypt ? LocalizationService.T("已加密") : LocalizationService.T("明文"),
                size / 1024.0,
                path);
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnSaveArchiveClicked", ex);
            PortableConfigStatus.Text = LocalizationService.T("保存失败：") + ex.Message;
        }
        finally
        {
            SetArchiveBusy(false);
        }
    }

    private async void OnLoadArchiveClicked(object sender, RoutedEventArgs e)
    {
        if (_archiveBusy || MainWindow.Instance is not { } window) return;
        SetArchiveBusy(true);
        bool applying = false;
        try
        {
            var path = await ExplorerPicker.PickBackupFileAsync(
                window, LocalizationService.T("选择要载入的配置文件"));
            if (string.IsNullOrWhiteSpace(path)) return;

            var raw = await PortableConfigService.ReadArchivePayloadAsync(path);
            bool encrypted = ConfigArchiveCrypto.IsEncrypted(raw);
            string passphrase = string.Empty;
            if (encrypted)
            {
                var (ok, phrase) = await AskLoadPassphraseAsync(path);
                if (!ok) return;
                passphrase = phrase;
            }

            string preview;
            IReadOnlyList<string> sections;
            try
            {
                (preview, sections) = await Task.Run(() =>
                {
                    var text = PortableConfigService.DecodeArchiveText(raw, passphrase);
                    return (text, PortableConfigService.GetImportSections(text));
                });
            }
            catch (Exception ex)
            {
                PortableConfigStatus.Text = LocalizationService.T("无法打开这份配置：") + ex.Message;
                return;
            }

            var confirm = new ContentDialog
            {
                Title = LocalizationService.T("载入全部配置"),
                Content = new TextBlock
                {
                    Text = string.Format(
                        LocalizationService.T("下列配置项将应用到本机。开始前会保存当前配置，载入失败时尝试恢复。\n\n文件：{0}\n加密：{1}\n配置项：{2}"),
                        path,
                        encrypted ? LocalizationService.T("是（AES-256-GCM）") : LocalizationService.T("否（明文）"),
                        string.Join(" ", sections)),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = LocalizationService.T("载入"),
                CloseButtonText = LocalizationService.T("取消"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            if (UiSettings.LoadFailed)
            {
                UiSettings.Reload();
                if (UiSettings.LoadFailed) throw new InvalidDataException(UiSettings.LoadFailureMessage);
            }
            if (!CoreRuntime.IsAvailable && !CoreRuntime.RecheckConfiguration())
                throw new InvalidDataException(CoreRuntime.InitError ?? "核心服务当前不可用。");
            applying = true;
            var message = PortableConfigService.Apply(preview);
            applying = false;
            PortableConfigStatus.Text = message;
            SetStatus(LocalizationService.T("配置已载入。"));
            try { RefreshAfterConfigSnapshot(); }
            catch (Exception refreshEx)
            {
                Program.Log("SettingsPage.OnImportRefresh", refreshEx);
                SetStatus(LocalizationService.T("配置已载入，部分界面未能同步。"));
            }
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnLoadArchiveClicked", ex);
            if (applying)
            {
                try { RefreshAfterConfigSnapshot(); }
                catch (Exception refreshEx) { Program.Log("SettingsPage.OnImportRollbackRefresh", refreshEx); }
            }
            PortableConfigStatus.Text = LocalizationService.T("载入失败：") + ex.Message;
        }
        finally
        {
            SetArchiveBusy(false);
        }
    }

    /// <summary>载入时的口令对话框（只问口令，不提供明文选项）。</summary>
    private async Task<(bool ok, string passphrase)> AskLoadPassphraseAsync(string path)
    {
        var box = new PasswordBox
        {
            PlaceholderText = LocalizationService.T("保存这份备份时用的那句话"),
            Height = 34,
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(path),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.T("这份配置已加密，输入当时的口令。"),
            Style = (Style)Application.Current.Resources["Tiny"],
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);

        var dialog = new ContentDialog
        {
            Title = LocalizationService.T("输入备份口令"),
            Content = panel,
            PrimaryButtonText = LocalizationService.T("继续"),
            CloseButtonText = LocalizationService.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return (false, string.Empty);
        return (true, ConfigArchiveCrypto.Normalize(box.Password));
    }

    private void RefreshAfterConfigSnapshot()
    {
        _loaded = false;
        _backgroundKey = "";
        LoadSettings();
        BuildBackgroundOptions();
        LoadProviderPlugins();
        LocalizationService.Apply(this);
        MainWindow.Instance?.ApplyBackground();
        MainWindow.Instance?.RefreshNavLanguage();
        if (MainWindow.Instance?.ApplyRestoredSettings() == false)
            SetStatus("配置已写入，悬浮条或系统屏保未能同步，请在对应页面检查状态。");
        if (XamlRoot?.Content is UIElement root)
            GlassEffectSettings.ApplyTo(root);
        RefreshEnvironmentInfo();
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true });
            SetStatus(LocalizationService.T("已打开：") + path);
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OpenFolder", ex);
            SetStatus(LocalizationService.T("打开目录失败：") + ex.Message);
        }
    }

    private void OnCopyDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var (_, coreVersion) = CoreConfigService.CoreVersion();
            var text = string.Join(Environment.NewLine, new[]
            {
                $"CCMonitor {VersionText.Text} · core={(CoreRuntime.IsAvailable ? "ok" : "fail")}",
                $"core version={coreVersion}",
                $"abi={NativeCore.ccm_abi_version():X8}",
                $"runtime={RuntimeInformation.FrameworkDescription}",
                $"os={Environment.OSVersion}",
                $"config_file={PortableConfigService.FilePath}",
                $"provider_accounts={AppServices.HostProviders.Accounts.Count}",
                $"glass={GlassEffectSettings.Current}",
                $"language={LocalizationService.CurrentLanguage}",
                string.IsNullOrEmpty(CoreRuntime.InitError) ? "init_error=(none)" : "init_error=" + CoreRuntime.InitError,
            });

            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            SetStatus(LocalizationService.T("诊断信息已复制到剪贴板"));
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnCopyDiagnosticsClicked", ex);
            SetStatus(LocalizationService.T("复制失败：") + ex.Message);
        }
    }

    private string SelectedGroup = "bars";
    private void OnPluginFolder(object sender, RoutedEventArgs e) => OpenFolder(Path.Combine(PluginCatalog.Root, SelectedGroup));
    private void OnPluginTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string group }) SelectedGroup = group;
        RenderPluginGroup();
    }

    private void LoadProviderPlugins() => RenderPluginGroup();

    private void RenderPluginGroup()
    {
        var group = SelectedGroup;
        var providers = group == "providers";
        ProviderActions.Visibility = providers ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tab in new[] { BarsTab, SaversTab, ProvidersTab })
        {
            var selected = (string)tab.Tag == group;
            tab.Background = selected ? TryBrush("AccentSoftBrush") : null;
            tab.Foreground = TryBrush(selected ? "AccentBrush" : "TextSecondaryBrush");
            tab.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
        var items = group switch { "savers" => PluginCatalog.Savers, "providers" => PluginCatalog.Providers, _ => PluginCatalog.Bars };
        var host = AppServices.HostProviders;
        var rows = items.Select(p => (Plugin:p, Http:false)).ToList();
        if (providers)
            rows.AddRange(host.Plugins.Select(p => (new SurfacePlugin(p.Id, p.Name ?? p.Id, Enabled:PluginCatalog.Enabled("http",p.Id)), true)));
        rows.Sort((a,b) => string.Compare(a.Plugin.Name,b.Plugin.Name,StringComparison.CurrentCultureIgnoreCase));
        PluginCount.Text = $"共 {rows.Count} 项  ·  自动刷新";
        SurfaceHint.Text = (providers ? "停用后停止采集并保留账号。替换已加载的 DLL 后请重启。" : "使用中的主题需先切换再停用。") +
            (PluginCatalog.Errors.Count > 0 ? " 异常文件：" + string.Join("、",PluginCatalog.Errors.Take(3)) : "");
        SurfacePluginList.Children.Clear();
        Grid Row(string number, string name, string status, bool header)
        {
            var grid = new Grid { MinHeight = header ? 35 : 48, ColumnSpacing = 4, Padding = new Thickness(8,0,4,0) };
            foreach (int width in new[] { 38, 0, 61, 62 })
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1,GridUnitType.Star) : new GridLength(width) });
            if (header) grid.Background = TryBrush("CardBackgroundBrush");
            var values = new[] { number, name, status, "启用" };
            for (int i=0; i<(header ? 4 : 3); i++)
            {
                var label = new TextBlock { Text = values[i], FontSize = !header && i==1 ? 14 : 12,
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = TryBrush(!header && i==1 ? "TextPrimaryBrush" : "TextSecondaryBrush") };
                Grid.SetColumn(label,i);
                grid.Children.Add(label);
            }
            SurfacePluginList.Children.Add(grid);
            return grid;
        }
        Row("序号","插件名称","状态",true);
        int index = 0;
        foreach (var (item,http) in rows)
        {
            bool active = (group=="bars" && item.Id==BarStyleCatalog.Normalize(UiSettings.Current.BarStyle))
                || (group=="savers" && item.Id==UiSettings.NormalizeSaverTheme(UiSettings.Current.SaverTheme));
            var row = Row((++index).ToString("00"),item.Name,active ? "使用中" : item.Enabled ? "已启用" : "已停用",false);
            ToolTipService.SetToolTip(row,item.Name+" · "+item.Id);
            var toggle = new ToggleSwitch { IsOn=item.Enabled, OnContent="", OffContent="", MinWidth=0, IsEnabled=!active && item.Id!="missing" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle,item.Name);
            bool reverting=false;
            toggle.Toggled += (_,_) =>
            {
                if (reverting) return;
                try
                {
                    if (http) host.EnablePlugin(item.Id,toggle.IsOn);
                    else PluginCatalog.Write(group,item with {Enabled=toggle.IsOn});
                    PluginCatalog.Reload();
                    DispatcherQueue.TryEnqueue(RenderPluginGroup);
                }
                catch (Exception ex)
                {
                    reverting=true;
                    toggle.IsOn=item.Enabled;
                    reverting=false;
                    SurfaceHint.Text=ex.Message;
                }
            };
            Grid.SetColumn(toggle,3);
            row.Children.Add(toggle);
            SurfacePluginList.Children.Add(new Border { Height=1, Background=TryBrush("DividerBrush") });
        }
    }

    private async void OnImportProviderPluginClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            string json = await File.ReadAllTextAsync(file.Path);
            var def = AppServices.HostProviders.ImportPlugin(json, out var error);
            if (def is null)
            {
                ProviderPluginStatus.Text = LocalizationService.T("导入失败：") + error;
                return;
            }
            LoadProviderPlugins();
            ProviderPluginStatus.Text =
                $"{LocalizationService.T("已导入")} {def.Name} ({ProviderDisplayTypeCatalog.Get(def.DisplayType).Name})";
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnImportProviderPluginClicked", ex);
            ProviderPluginStatus.Text = LocalizationService.T("导入失败：") + ex.Message;
        }
    }

    private void OnOpenProviderDirClicked(object sender, RoutedEventArgs e) =>
        OpenFolder(HostProviderService.PluginsDir);

    // ------------------------------------------------------- 连通性测试

    private void OnConnectivityChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            RenderConnectivityTargets();
        });

    private void RenderConnectivityTargets()
    {
        if (ConnectivityListHost is null) return;
        var state = ConnectivityService.State;

        _syncingConnectivity = true;
        try
        {
            ConnectivityAutoToggle.IsOn = state.AutoEnabled;
            foreach (var item in ConnectivityIntervalCombo.Items.OfType<ComboBoxItem>())
            {
                if (int.TryParse(item.Tag?.ToString(), out var minutes) && minutes == state.IntervalMinutes)
                {
                    ConnectivityIntervalCombo.SelectedItem = item;
                    break;
                }
            }
        }
        finally
        {
            _syncingConnectivity = false;
        }

        ConnectivityListHost.Children.Clear();
        foreach (var target in state.Targets)
        {
            ConnectivityListHost.Children.Add(BuildConnectivityRow(target));
            ConnectivityListHost.Children.Add(new Border { Height = 1, Background = TryBrush("DividerBrush") });
        }
        ConnectivityTestButton.IsEnabled = state.Targets.Count > 0 && !ConnectivityService.IsTesting;
    }

    private FrameworkElement BuildConnectivityRow(ConnectivityTarget target)
    {
        var row = new Grid { MinHeight = 44, ColumnSpacing = 8, Padding = new Thickness(8, 0, 4, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });

        var name = new TextBlock
        {
            Text = target.Name,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = TryBrush("TextPrimaryBrush"),
        };
        ToolTipService.SetToolTip(name, target.Name);
        row.Children.Add(name);

        var urlCell = new Grid();
        urlCell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var url = new TextBlock
        {
            Text = target.Url,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = TryBrush("TextSecondaryBrush"),
        };
        ToolTipService.SetToolTip(url, target.Url);
        var id = target.Id;
        var remove = new Button
        {
            Style = TryStyle("IconButton"),
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Foreground = TryBrush("TextTertiaryBrush"),
        };
        ToolTipService.SetToolTip(remove, "删除此测试目标");
        remove.Click += (_, _) => ConnectivityService.RemoveTarget(id);
        urlCell.Children.Add(url);
        Grid.SetColumn(remove, 1);
        urlCell.Children.Add(remove);
        Grid.SetColumn(urlCell, 1);
        row.Children.Add(urlCell);

        string latency;
        Brush color;
        if (ConnectivityService.TryGetResult(target.Id, out var result))
        {
            latency = result.Text;
            color = TryBrush(result.Ok ? "SuccessBrush" : "DangerBrush")
                ?? new SolidColorBrush(UiPalette.TextSecondary);
            ToolTipService.SetToolTip(row, result.Ok
                ? $"{target.Name}：{result.LatencyMs:0} ms · {result.At:HH:mm:ss}"
                : $"{target.Name}：{result.Error} · {result.At:HH:mm:ss}");
        }
        else
        {
            latency = "未测试";
            color = TryBrush("TextTertiaryBrush")
                ?? new SolidColorBrush(UiPalette.TextSecondary);
        }
        var latencyText = new TextBlock
        {
            Text = latency,
            FontSize = 12,
            FontFamily = TryFontFamily("MonoFont") ?? new FontFamily("Consolas"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = color,
        };
        Grid.SetColumn(latencyText, 2);
        row.Children.Add(latencyText);
        return row;
    }

    private void OnConnectivityAutoToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingConnectivity) return;
        ConnectivityService.SetAuto(ConnectivityAutoToggle.IsOn);
    }

    private void OnConnectivityIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingConnectivity) return;
        if (ConnectivityIntervalCombo.SelectedItem is ComboBoxItem item
            && int.TryParse(item.Tag?.ToString(), out var minutes))
            ConnectivityService.SetInterval(minutes);
    }

    private async void OnConnectivityTestClicked(object sender, RoutedEventArgs e)
    {
        ConnectivityTestButton.IsEnabled = false;
        SetConnectivityStatus("正在测试…", false);
        try
        {
            await ConnectivityService.TestAllAsync();
        }
        catch (Exception ex)
        {
            Program.Log("SettingsPage.OnConnectivityTestClicked", ex);
            SetConnectivityStatus("测试失败：" + ex.Message, true);
            return;
        }
        finally
        {
            ConnectivityTestButton.IsEnabled = true;
        }
        SetConnectivityStatus($"测试完成 · {DateTime.Now:HH:mm:ss}", false);
    }

    private void OnConnectivityAddClicked(object sender, RoutedEventArgs e)
    {
        var error = ConnectivityService.AddTarget(ConnectivityNameBox.Text, ConnectivityUrlBox.Text);
        if (error.Length > 0)
        {
            SetConnectivityStatus(error, true);
            return;
        }
        ConnectivityNameBox.Text = string.Empty;
        ConnectivityUrlBox.Text = string.Empty;
        SetConnectivityStatus("已添加。", false);
    }

    private void SetConnectivityStatus(string text, bool error)
    {
        if (ConnectivityStatusText is null) return;
        ConnectivityStatusText.Text = text;
        ConnectivityStatusText.Foreground = TryBrush(error ? "DangerBrush" : "TextSecondaryBrush");
        ConnectivityStatusText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Microsoft.UI.Xaml.Media.FontFamily? TryFontFamily(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var value) &&
            value is Microsoft.UI.Xaml.Media.FontFamily font)
            return font;
        return null;
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
        StatusBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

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
