using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

using CCMonitor.V4.Prototype.Services;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Pages;

/// <summary>
/// 密码本，按 C 版（v2_baseline/src/ui/settings_vault.c）的两段式重绘：
///
///   1. 概览 = 四张类型卡片（API / Clash 订阅 / 通用账号 / 提示词），带条目数；
///   2. 点卡片钻进去 = 该类型的条目列表，每条按 kind 声明的字段逐行
///      「标签 + 值 + 单字段复制」，右侧编辑与删除两个独立入口。
///
/// 与 C 版一致的三条硬规则：
///   · 字段值只在「显式复制 / 编辑」时解密（reveal=true），列表用 core 给的
///     masked 文本；
///   · 增删改立即 ccm_vault_save()，不做「改完忘了保存」；
///   · 任何路径都不把字段值写进日志或窗口标题。
/// </summary>
public sealed partial class VaultPage : Page
{
    private readonly CoreVaultService _vault = AppServices.Vault;
    private IReadOnlyList<VaultEntry> _all = Array.Empty<VaultEntry>();
    private VaultEntry? _selectedEntry;

    /// <summary>null = 概览（类型卡片）；否则 = 该类型的钻取列表。</summary>
    private VaultKind? _view;

    private readonly record struct FieldSpec(VaultField Field, string Label, bool Mask, bool Multiline = false);

    // 照抄 C 版 vault.c 的 api_fields / clash_fields / account_fields / prompt_fields
    private static readonly FieldSpec[] ApiFields =
    {
        new(VaultField.Url, "URL", false),
        new(VaultField.Key, "API Key", true),
    };

    private static readonly FieldSpec[] ClashFields =
    {
        new(VaultField.Sub, "订阅", true),
    };

    private static readonly FieldSpec[] AccountFields =
    {
        new(VaultField.User, "账号", true),
        new(VaultField.Pass, "密码", true),
        new(VaultField.Note, "备注", false),
    };

    // 提示词明文存储但列表不打码：一串圆点会让多条提示词无法区分。
    private static readonly FieldSpec[] PromptFields =
    {
        new(VaultField.Prompt, "提示词", false, true),
    };

    private static readonly VaultKind[] AllKinds =
    {
        VaultKind.Api, VaultKind.Clash, VaultKind.Account, VaultKind.Prompt,
    };

    private static FieldSpec[] FieldsOf(VaultKind kind) => kind switch
    {
        VaultKind.Api => ApiFields,
        VaultKind.Clash => ClashFields,
        VaultKind.Account => AccountFields,
        _ => PromptFields,
    };

    /// <summary>必填字段（C 版 field_meta.required 的等价物）。</summary>
    private static FieldSpec[] RequiredOf(VaultKind kind) => kind switch
    {
        VaultKind.Api => new[] { ApiFields[1] },
        VaultKind.Clash => new[] { ClashFields[0] },
        VaultKind.Account => new[] { AccountFields[0], AccountFields[1] },
        _ => Array.Empty<FieldSpec>(),
    };

    private static string KindTitle(VaultKind kind) => kind switch
    {
        VaultKind.Api => "API",
        VaultKind.Clash => "Clash 订阅",
        VaultKind.Account => "通用账号",
        _ => "提示词",
    };

    private static string KindDescription(VaultKind kind) => kind switch
    {
        VaultKind.Api => "接口地址与 API Key",
        VaultKind.Clash => "订阅地址，可复制到客户端",
        VaultKind.Account => "账号、密码和备注",
        _ => "常用指令和长文本",
    };

    private static string KindGlyph(VaultKind kind) => kind switch
    {
        VaultKind.Api => "\uE8D7",
        VaultKind.Account => "\uE77B",
        _ => "\uE8BD",
    };

    private static string KindAccent(VaultKind kind) => kind switch
    {
        VaultKind.Api => "BrandBlueBrush",
        VaultKind.Clash => "BrandTealBrush",
        VaultKind.Account => "BrandPurpleBrush",
        _ => "BrandCoralBrush",
    };

    private static string KindBackground(VaultKind kind) => kind switch
    {
        VaultKind.Clash => "SuccessSoftBrush",
        VaultKind.Account => "AccentSoftBrush",
        VaultKind.Prompt => "WarningSoftBrush",
        _ => "AccentSoftBrush",
    };

    public VaultPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        OverviewHost.SizeChanged += (_, e) => ArrangeKinds(e.NewSize.Width);
        DetailLayout.SizeChanged += (_, e) => ArrangeDetailLayout(e.NewSize.Width);
        VaultHeader.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 700;
            VaultHeading.Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal;
            VaultHeading.Spacing = stacked ? 3 : 22;
            DetailCommands.Spacing = stacked ? 6 : 12;
            OverviewCommands.Spacing = stacked ? 6 : 12;
        };
        Loaded += (_, _) =>
        {
            // 条目读取要遍历本地密码本，放到首帧之后再读，切页即时响应。
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ReloadEntries);
        };
    }

    // ------------------------------------------------------------------ data

    private void ReloadEntries()
    {
        ReloadEntriesFromSource(false);
    }

    private void ReloadEntriesFromSource(bool reopen, int? savedIndex = null, string? savedName = null)
    {
        // Vault indices are positional and can change after a reload or deletion.
        // Clear the selected object before replacing the source snapshot.
        _selectedEntry = null;
        var (ok, error) = reopen ? _vault.Reload() : _vault.Open();
        _all = Array.Empty<VaultEntry>();
        if (ok)
        {
            _all = _vault.LoadAll(out var loadError);
            ok = string.IsNullOrEmpty(loadError);
            error = loadError ?? string.Empty;
            if (ok && savedIndex.HasValue && _view is { } kind)
            {
                // Rebind only a freshly saved record to a new object from this snapshot.
                // Never carry a positional ID over an import, reload or deletion.
                _selectedEntry = _all.FirstOrDefault(e =>
                    e.Index == savedIndex.Value && e.Kind == kind && e.Name == savedName);
                if (_selectedEntry is { } saved && !Matches(saved, SearchBox.Text.Trim()))
                    SearchBox.Text = string.Empty;
            }
        }
        SaveButton.IsEnabled = DetailAddButton.IsEnabled = AutoDetectButton.IsEnabled = ok;
        if (!ok) SetStatus("读取密码本失败：" + error);
        else if (reopen) SetStatus("已重新载入密码本");
        Render();
    }

    private void Render()
    {
        if (_view is null) BuildOverview();
        else BuildDetail(_view.Value);
    }

    // -------------------------------------------------------- 1. 类型卡片

    private void BuildOverview()
    {
        if (OverviewHost is null) return;

        OverviewScroll.Visibility = OverviewCommands.Visibility = Visibility.Visible;
        DetailLayout.Visibility = DetailCommands.Visibility = BackButton.Visibility = Visibility.Collapsed;
        VaultTitle.Text = "密码本";
        SubtitleText.Text = SaveButton.IsEnabled ? $"{AllKinds.Length} 个分类  ·  {_all.Count} 条记录" : "暂时无法读取";

        OverviewHost.Children.Clear();
        for (int i = 0; i < AllKinds.Length; i++)
        {
            var card = BuildKindCard(AllKinds[i]);
            OverviewHost.Children.Add(card);
        }
        ArrangeKinds(OverviewHost.ActualWidth);
    }

    private void ArrangeKinds(double width)
    {
        bool stacked = width > 0 && width < 530;
        int rows = stacked ? AllKinds.Length : (AllKinds.Length + 1) / 2;
        while (OverviewHost.RowDefinitions.Count < rows)
            OverviewHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (OverviewHost.RowDefinitions.Count > rows)
            OverviewHost.RowDefinitions.RemoveAt(OverviewHost.RowDefinitions.Count - 1);
        for (int i = 0; i < OverviewHost.Children.Count; i++)
        {
            if (OverviewHost.Children[i] is not FrameworkElement card) continue;
            Grid.SetRow(card, stacked ? i : i / 2);
            Grid.SetColumn(card, stacked ? 0 : i % 2);
            Grid.SetColumnSpan(card, stacked ? 2 : 1);
            if (card is Button { Content: Controls.GlassCard { Content: StackPanel layout } surface })
            {
                surface.Padding = stacked ? new Thickness(22) : new Thickness(32, 32, 32, 30);
                layout.Spacing = stacked ? 16 : 32;
            }
        }
    }

    private FrameworkElement CreateKindIcon(VaultKind kind, double size)
    {
        if (kind == VaultKind.Clash)
        {
            var icon = (FrameworkElement)((DataTemplate)Resources["VaultSubscriptionGlyph"]).LoadContent();
            icon.Width = icon.Height = size;
            return icon;
        }
        return new FontIcon
        {
            Glyph = KindGlyph(kind),
            FontSize = size,
            Foreground = TryBrush(KindAccent(kind)) ?? TryBrush("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private FrameworkElement BuildKindCard(VaultKind kind)
    {
        int count = _all.Count(e => e.Kind == kind);
        // 05A · 分类图标和入口、名称与说明、条目数量分层排列。
        var iconBorder = new Border
        {
            Width = 62,
            Height = 62,
            CornerRadius = new CornerRadius(16),
            Background = TryBrush(KindBackground(kind)),
            VerticalAlignment = VerticalAlignment.Top,
        };
        iconBorder.Child = CreateKindIcon(kind, 28);

        var title = new TextBlock
        {
            Text = KindTitle(kind),
            Style = TryStyle("SectionTitle"), FontSize = 22,
        };

        var desc = new TextBlock
        {
            Text = KindDescription(kind),
            Style = TryStyle("Caption"), FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
        };

        var top = new Grid();
        iconBorder.HorizontalAlignment = HorizontalAlignment.Left;
        top.Children.Add(iconBorder);
        top.Children.Add(new FontIcon
        {
            Glyph = "\uE76C", FontSize = 13,
            Foreground = TryBrush("TextTertiaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var heading = new StackPanel { Spacing = 10 };
        heading.Children.Add(title);
        heading.Children.Add(desc);
        var footer = new Grid { ColumnSpacing = 7 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(new TextBlock
        {
            Text = count.ToString(), FontSize = 34,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = TryBrush("TextPrimaryBrush"),
        });
        var units = new TextBlock
        {
            Text = "条记录", Style = TryStyle("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(units, 1);
        footer.Children.Add(units);
        var open = new TextBlock
        {
            Text = "查看条目", Style = TryStyle("Caption"),
            Foreground = TryBrush("AccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(open, 2);
        footer.Children.Add(open);

        var layout = new StackPanel { Spacing = 32 };
        layout.Children.Add(top);
        layout.Children.Add(heading);
        layout.Children.Add(footer);

        var card = new Controls.GlassCard
        {
            Style = TryStyle("GlassCard"),
            Content = layout,
            Padding = new Thickness(32, 32, 32, 30),
            IsTabStop = false,
        };
        // Native button activation makes the entire card accessible to keyboard and UI Automation.
        var action = new Button { Style = (Style)Resources["VaultCategoryAction"], Content = card };
        action.Click += (_, _) => OpenKind(kind);
        action.PointerEntered += (_, _) => card.BorderBrush = TryBrush("AccentBrush");
        action.PointerExited += (_, _) => card.ClearValue(Control.BorderBrushProperty);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(action, $"{KindTitle(kind)}，{count} 条");
        return action;
    }

    private void OpenKind(VaultKind kind)
    {
        _view = kind;
        SetStatus(string.Empty);
        if (SearchBox is not null) SearchBox.Text = string.Empty;
        Render();
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        _view = null;
        _selectedEntry = null;
        EntryListHost.Children.Clear();
        EntryPickerHost.Children.Clear();
        SetStatus(string.Empty);
        Render();
    }

    // -------------------------------------------------------- 2. 钻取列表

    private void BuildDetail(VaultKind kind)
    {
        if (DetailHost is null) return;

        OverviewScroll.Visibility = OverviewCommands.Visibility = Visibility.Collapsed;
        DetailLayout.Visibility = DetailCommands.Visibility = BackButton.Visibility = Visibility.Visible;
        int total = _all.Count(e => e.Kind == kind);
        VaultTitle.Text = KindTitle(kind);
        // 自动查找只对 API 类有意义（读 Codex CLI 登录态）
        if (AutoDetectButton is not null)
        {
            AutoDetectButton.Visibility = kind == VaultKind.Api ? Visibility.Visible : Visibility.Collapsed;
        }

        var query = (SearchBox?.Text ?? string.Empty).Trim();
        var items = _all
            .Where(e => e.Kind == kind)
            .Where(e => query.Length == 0 || Matches(e, query))
            .ToList();

        if (_selectedEntry is null || !items.Any(e => ReferenceEquals(e, _selectedEntry)))
            _selectedEntry = items.FirstOrDefault();
        BuildEntryPicker(items);

        SubtitleText.Text = query.Length == 0
            ? $"{total} 条记录  ·  明文保存在本机"
            : $"{items.Count} / {total} 条记录  ·  明文保存在本机";

        DetailScroll.ChangeView(null, 0, null, true);
        EntryListHost.Children.Clear();
        if (_selectedEntry is not null) EntryListHost.Children.Add(BuildEntryCard(_selectedEntry));

        bool empty = items.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            if (!DetailAddButton.IsEnabled)
            {
                EmptyTitle.Text = "暂时无法读取密码本";
                EmptyHint.Text = "请检查本机文件和读写权限，返回密码本后点「重新载入」。";
                return;
            }
            EmptyTitle.Text = total == 0 ? "这一类还没有条目" : "没有匹配的条目";
            EmptyHint.Text = total == 0
                ? "点「添加条目」新建，保存后会以明文写入磁盘。"
                : "换个关键词试试，搜索会匹配名称和可见的字段内容";
        }
    }

    private FrameworkElement EntryIcon(VaultEntry entry, double size)
    {
        if (entry.Kind == VaultKind.Api)
            return Controls.ProviderIcon.Create(-2, entry.Name, size);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28),
            Background = TryBrush(KindBackground(entry.Kind)),
            Child = CreateKindIcon(entry.Kind, size * .48),
        };
    }

    private static void HighlightEntry(Button button, bool selected)
    {
        button.Background = selected ? TryBrush("AccentSoftBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = TryBrush(selected ? "AccentBrush" : "TextPrimaryBrush");
    }

    private void BuildEntryPicker(IReadOnlyList<VaultEntry> items)
    {
        EntryPickerHost.Children.Clear();
        foreach (var entry in items)
        {
            bool selected = ReferenceEquals(entry, _selectedEntry);
            var itemGrid = new Grid { ColumnSpacing = 13 };
            itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            itemGrid.Children.Add(EntryIcon(entry, 33));
            var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.Name) ? "（未命名）" : entry.Name,
                FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            labels.Children.Add(new TextBlock
            {
                Text = PickerPreview(entry), Style = TryStyle("Caption"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(labels, 1);
            itemGrid.Children.Add(labels);
            var button = new Button
            {
                Tag = entry, Content = itemGrid, MinHeight = 74,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(13),
                Padding = new Thickness(13, 10, 13, 10),
            };
            HighlightEntry(button, selected);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"选择条目 {entry.Name}");
            button.Click += OnEntrySelected;
            EntryPickerHost.Children.Add(button);
            if (selected) button.Loaded += (_, _) =>
            {
                if (ReferenceEquals(entry, _selectedEntry)) button.StartBringIntoView();
            };
        }
    }

    private void ArrangeDetailLayout(double width)
    {
        if (width <= 0) return;
        var compact = width < 735;
        DetailLayout.ColumnDefinitions[0].Width = compact
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(Math.Clamp(width * .317, 255, 355));
        DetailLayout.ColumnSpacing = compact ? 0 : 20;
        DetailLayout.RowSpacing = compact ? 14 : 0;
        // Bound the list on short displays so the entry fields always remain accessible.
        DetailLayout.RowDefinitions[0].Height = new GridLength(compact ? .8 : 1, GridUnitType.Star);
        DetailLayout.RowDefinitions[0].MaxHeight = compact ? 258 : double.PositiveInfinity;
        DetailLayout.RowDefinitions[1].Height = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumnSpan(EntryPickerCard, compact ? 2 : 1);
        Grid.SetRow(DetailHost, compact ? 1 : 0);
        Grid.SetColumn(DetailHost, compact ? 0 : 1);
        Grid.SetColumnSpan(DetailHost, compact ? 2 : 1);
    }

    private void OnEntrySelected(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VaultEntry entry } || !TryResolveCurrentEntry(entry, out var current)) return;
        if (ReferenceEquals(_selectedEntry, current)) return;
        _selectedEntry = current;
        foreach (var item in EntryPickerHost.Children.OfType<Button>())
            HighlightEntry(item, ReferenceEquals(item.Tag, current));
        SetStatus(string.Empty);
        EntryListHost.Children.Clear();
        EntryListHost.Children.Add(BuildEntryCard(current));
        DetailScroll.ChangeView(null, 0, null, true);
    }

    private bool TryResolveCurrentEntry(VaultEntry candidate, out VaultEntry current)
    {
        current = _all.FirstOrDefault(entry => ReferenceEquals(entry, candidate))!;
        if (current is not null) return true;
        SetStatus("这条记录已刷新，请从左侧重新选择。");
        return false;
    }

    private static bool Matches(VaultEntry entry, string query)
    {
        if (entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var value in entry.Fields)
        {
            if (!string.IsNullOrEmpty(value) &&
                value.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // 06B · 操作绑定到当前快照，掩码字段仅在明确复制或编辑时读取原文。
    private UIElement BuildEntryCard(VaultEntry entry)
    {
        var body = new StackPanel { Spacing = 28 };
        var header = new Grid { ColumnSpacing = 12, RowSpacing = 8, MinHeight = 60 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.Children.Add(EntryIcon(entry, 47));
        var name = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Name) ? "（未命名）" : entry.Name,
            Style = TryStyle("SectionTitle"), FontSize = 22,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);
        header.Children.Add(name);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        Button ActionButton(string label, string glyph, string color, RoutedEventHandler handler)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15, Foreground = TryBrush(color) });
            content.Children.Add(new TextBlock { Text = label, FontSize = 14, Foreground = TryBrush(color) });
            var button = new Button
            {
                Content = content, Style = TryStyle("GhostButton"),
                Tag = entry, Padding = new Thickness(8, 6, 8, 6),
            };
            button.Click += handler;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"{label} {entry.Name}");
            return button;
        }
        commands.Children.Add(ActionButton("编辑", "\uE70F", "AccentBrush", OnEditClicked));
        commands.Children.Add(ActionButton("删除", "\uE74D", "TextSecondaryBrush", OnDeleteEntryClicked));
        Grid.SetColumn(commands, 2);
        header.Children.Add(commands);
        header.SizeChanged += (_, args) =>
        {
            bool wrap = args.NewSize.Width < 420;
            Grid.SetColumnSpan(name, wrap ? 2 : 1);
            Grid.SetColumn(commands, wrap ? 0 : 2);
            Grid.SetColumnSpan(commands, wrap ? 3 : 1);
            Grid.SetRow(commands, wrap ? 1 : 0);
        };
        body.Children.Add(header);
        body.Children.Add(new Border { Height = 1, Background = TryBrush("DividerBrush") });

        foreach (var spec in FieldsOf(entry.Kind))
        {
            string raw = entry.Fields[(int)spec.Field];
            bool has = !string.IsNullOrWhiteSpace(raw);
            var field = new StackPanel { Spacing = 12 };
            field.Children.Add(new TextBlock { Text = spec.Label, Style = TryStyle("Caption"), FontSize = 15 });
            var row = new Grid
            {
                ColumnSpacing = 9, Padding = new Thickness(18, 12, 12, 12), MinHeight = 64,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 244, 247, 251)),
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = has ? PreviewOf(raw, spec) : "未填写", FontSize = 17,
                Foreground = TryBrush(has ? "TextPrimaryBrush" : "TextTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = spec.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                MaxLines = spec.Multiline ? 6 : 1,
            });
            var copy = new Button
            {
                Content = new FontIcon { Glyph = "\uE8C8", FontSize = 17, Foreground = TryBrush("AccentBrush") },
                Style = TryStyle("IconButton"), Width = 36, Height = 36,
                Tag = (entry, spec), IsEnabled = has, Opacity = has ? 1 : 0.35,
            };
            copy.Click += OnCopyFieldClicked;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, $"复制 {spec.Label}");
            ToolTipService.SetToolTip(copy, $"复制 {spec.Label}");
            Grid.SetColumn(copy, 1);
            row.Children.Add(copy);
            field.Children.Add(row);
            body.Children.Add(field);
        }
        return body;
    }

    private const string SecretMask = "•••• •••• •••• ••••";

    private static string PickerPreview(VaultEntry entry)
    {
        var value = entry.Fields[(int)(entry.Kind switch
        {
            VaultKind.Api => VaultField.Url,
            VaultKind.Account => VaultField.User,
            VaultKind.Prompt => VaultField.Prompt,
            _ => VaultField.Sub,
        })];
        if (string.IsNullOrWhiteSpace(value)) return entry.HasSecret ? SecretMask : "未填写";
        if (entry.Kind == VaultKind.Clash) return SecretMask;
        if (entry.Kind == VaultKind.Api)
        {
            if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return value[8..];
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return value[7..];
        }
        return value.Replace("\r", " ").Replace("\n", " ");
    }

    /// <summary>密码、订阅地址和 API Key 仅显示固定长度掩码，账号使用核心提供的摘要。</summary>
    private static string PreviewOf(string value, FieldSpec spec)
    {
        if (spec.Mask) return spec.Field == VaultField.User ? value : SecretMask;
        var single = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= 120 ? single : single[..120] + "…";
    }

    // ------------------------------------------------------------- 字段复制

    private void OnCopyFieldClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not ValueTuple<VaultEntry, FieldSpec> tag) return;
        var (candidate, spec) = tag;
        if (!TryResolveCurrentEntry(candidate, out var entry)) return;

        var (rc, value) = _vault.GetField(entry.Index, spec.Field, reveal: true);
        if (rc != NativeCore.CCM_OK)
        {
            SetStatus($"读取 {spec.Label} 失败（{NativeCore.ResultName(rc)}）");
            return;
        }
        if (string.IsNullOrEmpty(value))
        {
            SetStatus($"「{entry.Name}」的 {spec.Label} 没有内容可复制");
            return;
        }

        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(value);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            // 只记字段名与长度，绝不记值（与 C 版同一纪律）
            SetStatus($"已复制「{entry.Name}」的 {spec.Label} · {value.Length} 字符");
            Program.Log($"Vault: copied #{entry.Index} field {spec.Field}");
        }
        catch (Exception ex)
        {
            Program.Log("VaultPage.Copy", ex);
            SetStatus("复制失败：" + ex.Message);
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_view is { } kind) BuildDetail(kind);
    }

    // ------------------------------------------------------------- 增 / 改 / 删

    /// <summary>
    /// 自动查找：读本机 Codex CLI 登录态（~/.codex/auth.json，失败退环境变量），
    /// 找到就预填成一条新的 API 条目。对齐 C 版 vault_probe.c 的「自动查找」。
    /// </summary>
    private async void OnAutoDetectClicked(object sender, RoutedEventArgs e)
    {
        var result = CodexAutoProbe.Probe();
        if (!result.Found || result.Hit is null)
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = "没有找到可用的 Codex 登录态。已检查：",
                TextWrapping = TextWrapping.Wrap,
            });
            foreach (var source in result.CheckedSources)
            {
                panel.Children.Add(new TextBlock { Text = "· " + source, TextWrapping = TextWrapping.Wrap });
            }
            panel.Children.Add(new TextBlock
            {
                Text = "请先在终端运行 codex 完成登录，或用「＋ 添加」手动填写。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            });

            var info = new ContentDialog
            {
                Title = "未找到 Codex 登录态",
                CloseButtonText = "知道了",
                Content = new ScrollViewer { Content = panel, MaxHeight = 320 },
                XamlRoot = XamlRoot,
            };
            await info.ShowAsync();
            return;
        }

        var hit = result.Hit;

        // 探测到的 URL / Key 直接建成条目；名称带上套餐信息便于区分
        var name = hit.Name;
        if (!string.IsNullOrEmpty(hit.Plan)) name += $" · {hit.Plan}";

        var confirm = new ContentDialog
        {
            Title = "发现 Codex 凭据",
            PrimaryButtonText = "保存到密码本",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "名称：" + name, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "地址：" + hit.Url, TextWrapping = TextWrapping.Wrap },
                    new TextBlock
                    {
                        Text = "凭据：" + (hit.Key.Length > 8
                            ? hit.Key[..4] + new string('•', 6) + hit.Key[^4..]
                            : new string('•', hit.Key.Length)),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock { Text = "来源：" + hit.Hint, TextWrapping = TextWrapping.Wrap },
                },
            },
            XamlRoot = XamlRoot,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var fields = new Dictionary<VaultField, string>
            {
                [VaultField.Url] = hit.Url,
                [VaultField.Key] = hit.Key,
            };
            var rc = _vault.SaveEntry(VaultKind.Api, name, fields);
            if (rc == NativeCore.CCM_OK) SearchBox.Text = string.Empty;
            SetStatus(rc == NativeCore.CCM_OK ? "自动查找：已保存 1 条（" + hit.Hint + "）" : SaveError(rc));
            ReloadEntriesFromSource(false, rc == NativeCore.CCM_OK ? _all.Count : null, name);
        }
        catch (Exception ex)
        {
            Program.Log("VaultPage.OnAutoDetectClicked", ex);
            SetStatus("自动查找失败：" + ex.Message);
        }
    }

    private async void OnAddInKindClicked(object sender, RoutedEventArgs e)
    {
        if (_view is { } kind) await ShowEntryDialogAsync(kind, null);
    }

    private async void OnEditClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: VaultEntry candidate } && TryResolveCurrentEntry(candidate, out var entry))
            await ShowEntryDialogAsync(entry.Kind, entry);
    }

    private static string SaveError(int rc) => rc switch
    {
        NativeCore.CCM_ERR_NO_MEM => $"无法新增条目，请检查密码本是否已达到 {CoreVaultService.MaxEntries} 条上限。",
        NativeCore.CCM_ERR_IO => "写盘失败，未保存本次修改。请检查文件权限和可用空间。",
        NativeCore.CCM_ERR_INVALID_ARG => "名称或内容超出密码本支持的范围，未保存本次修改。",
        _ => $"未能保存本次修改（{NativeCore.ResultName(rc)}），请重新载入后再试。",
    };

    private async Task ShowEntryDialogAsync(VaultKind kind, VaultEntry? entry)
    {
        if (entry is not null && !TryResolveCurrentEntry(entry, out _)) return;
        var specs = FieldsOf(kind);
        var required = RequiredOf(kind);
        var nameBox = new TextBox
        {
            Header = "名称 *",
            MinHeight = 34,
            Text = entry?.Name ?? string.Empty,
            PlaceholderText = $"例如：{KindTitle(kind)} 个人",
        };
        var inputs = new Dictionary<VaultField, Func<string>>();
        var panel = new StackPanel { Spacing = 10, Width = 400 };
        panel.Children.Add(nameBox);
        foreach (var spec in specs)
        {
            var current = string.Empty;
            if (entry is not null)
            {
                var read = _vault.GetField(entry.Index, spec.Field, reveal: true);
                if (read.rc != NativeCore.CCM_OK)
                {
                    SetStatus($"读取 {spec.Label} 失败，为保留原内容，本次未打开编辑。");
                    return;
                }
                current = read.value;
            }
            string header = required.Contains(spec) ? spec.Label + " *" : spec.Label;
            if (spec.Mask)
            {
                var box = new PasswordBox { Header = header, MinHeight = 34, Password = current };
                inputs[spec.Field] = () => box.Password;
                panel.Children.Add(box);
            }
            else
            {
                var box = new TextBox
                {
                    Header = header, MinHeight = 34, Text = current,
                    AcceptsReturn = spec.Multiline,
                    TextWrapping = spec.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    Height = spec.Multiline ? 140 : double.NaN,
                    PlaceholderText = spec.Multiline ? "可以粘贴多行文本" : string.Empty,
                };
                // TextBox normalizes line endings. Keep untouched prompt bytes.
                var initial = box.Text;
                inputs[spec.Field] = () => box.Text == initial ? current : box.Text;
                panel.Children.Add(box);
            }
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            Title = $"{(entry is null ? "新增" : "编辑")} · {KindTitle(kind)}",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = entry is null ? "创建" : "保存",
            SecondaryButtonText = entry is null ? string.Empty : "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        // Validate and commit before dismissing so a bad input or locked file
        // never discards the text the user just entered.
        dialog.PrimaryButtonClick += (_, args) =>
        {
            void Reject(string message)
            {
                args.Cancel = true;
                error.Text = message;
                error.Visibility = Visibility.Visible;
                error.StartBringIntoView();
            }
            var name = nameBox.Text.Trim();
            if (!CoreVaultService.IsValidName(name))
            {
                Reject("名称不能为空，且最多为 127 个 UTF-8 字节。");
                return;
            }
            var values = inputs.ToDictionary(pair => pair.Key, pair => pair.Value());
            if (entry is not null)
            {
                if (!TryResolveCurrentEntry(entry, out var currentEntry))
                {
                    Reject("记录已刷新，请关闭编辑窗口并重新选择后再试。");
                    return;
                }
                entry = currentEntry;
            }
            foreach (var spec in specs)
            {
                var value = values[spec.Field];
                if (required.Contains(spec) && string.IsNullOrWhiteSpace(value))
                {
                    Reject($"{spec.Label} 是必填项。");
                    return;
                }
                if (!CoreVaultService.IsValidValue(spec.Field, value))
                {
                    Reject($"{spec.Label} 超出长度限制或包含不可保存的内容。请检查空字符和旧版保留前缀 enc:。");
                    return;
                }
            }
            var rc = _vault.SaveEntry(kind, name, values, entry?.Index);
            if (rc != NativeCore.CCM_OK) Reject(SaveError(rc));
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary && entry is not null)
        {
            await ConfirmDeleteAsync(entry);
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        if (entry is null) SearchBox.Text = string.Empty;
        SetStatus(entry is null ? $"已新增「{nameBox.Text.Trim()}」" : "已保存到密码本");
        ReloadEntriesFromSource(false, entry?.Index ?? _all.Count, nameBox.Text.Trim());
    }

    private async void OnDeleteEntryClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: VaultEntry candidate } && TryResolveCurrentEntry(candidate, out var entry))
            await ConfirmDeleteAsync(entry);
    }

    private async Task ConfirmDeleteAsync(VaultEntry entry)
    {
        if (!TryResolveCurrentEntry(entry, out var current)) return;
        var confirm = new ContentDialog
        {
            Title = "删除条目",
            Content = $"确定删除「{entry.Name}」？删除后不可撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        if (!TryResolveCurrentEntry(current, out var stillCurrent)) return;
        var rc = _vault.DeleteEntry(stillCurrent.Index);
        SetStatus(rc == NativeCore.CCM_OK ? $"已删除「{stillCurrent.Name}」" : SaveError(rc));
        ReloadEntries();
    }

    // ----------------------------------------------------------------- 杂项

    private void OnReloadClicked(object sender, RoutedEventArgs e)
    {
        ReloadEntriesFromSource(true);
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        var rc = _vault.Save();
        SetStatus(rc == NativeCore.CCM_OK ? "已写入磁盘" : $"写入失败：{NativeCore.ResultName(rc)}");
    }

    private void SetStatus(string message)
    {
        if (StatusText is null) return;
        StatusText.Text = message;
        StatusText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Style? TryStyle(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var value) && value is Style style) return style;
        }
        catch
        {
            // Ignore missing styles.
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
            // Ignore missing brushes.
        }
        return null;
    }

    private static Style? TryGlassStyle(string key) => TryStyle(key);
}
