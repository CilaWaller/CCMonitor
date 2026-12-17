using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Controls;

/// <summary>每张显卡单独展示。各项以细条标示利用率，温度按 100 °C 归一。</summary>
public sealed class GpuCardsPanel : Grid
{
    private const int MaxColumns = 2;
    private int _columns = MaxColumns;

    /// <summary>一轮采样忽然没有显卡时，先沿用上一帧，连续这么多轮才认帐。</summary>
    private const int EmptyTolerance = 3;

    private readonly Dictionary<string, GpuCard> _byKey = new(StringComparer.Ordinal);
    private int _emptyRounds;
    private bool _emptyShown;
    private GlassCard? _emptyCard;

    /// <summary>这些显卡已被用户删除（核显通常是删掉的那张），按「名字#类型#序号」记。</summary>
    public HashSet<string> HiddenKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>点卡片右上角 × 删除时回调，便于页面把隐藏记录写进设备台账。</summary>
    public event Action<string>? CardHidden;

    public GpuCardsPanel()
    {
        ColumnSpacing = 16;
        RowSpacing = 16;
        SizeChanged += (_, e) =>
        {
            var columns = e.NewSize.Width < MetricCardLayout.TwoColumnWidth ? 1 : MaxColumns;
            if (columns == _columns) return;
            _columns = columns;
            if (_byKey.Count == 0) return;
            var cards = _byKey.Values.Select(card => card.Root)
                .OrderBy(GetRow).ThenBy(GetColumn).ToList();
            LayoutCards(cards);
        };
    }

    public void Update(IReadOnlyList<GpuMetric> gpus)
    {
        var all = gpus?.Where(g => g is { HasGpu: true }).ToList() ?? new List<GpuMetric>();

        // 隐藏判断用「名字 + 类型 + 同名序位」的稳定键：不掺全局 Index，
        // 否则某轮采样少一张卡时，后面所有卡的 Index 都会前移，隐藏记录跟着错位。
        var allKeys = StableKeys(all);
        var visible = new List<GpuMetric>(all.Count);
        var keys = new List<string>(all.Count);
        for (var i = 0; i < all.Count; i++)
        {
            if (HiddenKeys.Contains(allKeys[i])) continue;
            visible.Add(all[i]);
            keys.Add(allKeys[i]);
        }

        // 采样抖动：SSH 偶发超时、脚本某段被截断时这一轮可能一张卡都没有。
        // 先沿用上一帧，连续几轮都空才换成「未检测到显卡」，避免整块卡片忽隐忽现。
        if (visible.Count == 0 && _byKey.Count > 0 && ++_emptyRounds < EmptyTolerance) return;
        if (visible.Count > 0) _emptyRounds = 0;

        if (visible.Count == 0)
        {
            if (!_emptyShown) ShowEmpty();
            if (_emptyCard?.Content is TextBlock notice)
                notice.Text = all.Count > 0 ? "已隐藏全部显卡，可在上方恢复。" : "暂未读到显卡信息，稍后会自动重试。";
            return;
        }

        _emptyShown = false;
        if (_emptyCard is not null) Children.Remove(_emptyCard);

        // 差量：这一轮消失的卡摘掉，其余原地复用（不整块重建，才不闪）
        foreach (var stale in _byKey.Keys.Where(k => !keys.Contains(k)).ToList())
        {
            Children.Remove(_byKey[stale].Root);
            _byKey.Remove(stale);
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var gpu = visible[i];
            var key = keys[i];
            if (!_byKey.TryGetValue(key, out var card))
            {
                var suffix = visible.Count(x => x.Name == gpu.Name) > 1 ? $" · #{gpu.Index + 1}" : string.Empty;
                card = new GpuCard(gpu, key, Hide, suffix);
                _byKey[key] = card;
                Children.Add(card.Root);
            }

            var sameName = visible.Count(x => x.Name == gpu.Name);
            card.Update(gpu, sameName > 1 ? $" · #{gpu.Index + 1}" : string.Empty);
        }
        LayoutCards(keys.Select(key => _byKey[key].Root).ToList());
    }

    private void LayoutCards(IReadOnlyList<FrameworkElement> cards)
    {
        var columns = cards.Count == 1 ? 1 : _columns;
        var rows = (cards.Count + columns - 1) / columns;
        EnsureGrid(columns, rows);
        for (var i = 0; i < cards.Count; i++)
        {
            SetRow(cards[i], i / columns);
            SetColumn(cards[i], i % columns);
        }
    }

    /// <summary>「名字#类型#同名第几张」，同型号两张卡也各自稳定。</summary>
    public GpuMetric? PreferredVisibleGpu(IReadOnlyList<GpuMetric> graphics)
    {
        var all = graphics.Where(g => g.HasGpu).ToList();
        var keys = StableKeys(all);
        var visible = all.Where((_, index) => !HiddenKeys.Contains(keys[index])).ToList();
        return visible.FirstOrDefault(g => g.Kind == GpuKind.Discrete) ?? visible.FirstOrDefault();
    }

    private static List<string> StableKeys(IReadOnlyList<GpuMetric> gpus)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var keys = new List<string>(gpus.Count);
        foreach (var gpu in gpus)
        {
            var name = gpu.Name ?? string.Empty;
            var ordinal = seen.TryGetValue(name, out var n) ? n : 0;
            seen[name] = ordinal + 1;
            keys.Add($"{name}#{(int)gpu.Kind}#{ordinal}");
        }
        return keys;
    }

    private void EnsureGrid(int columns, int rows)
    {
        while (ColumnDefinitions.Count < columns)
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        while (ColumnDefinitions.Count > columns)
            ColumnDefinitions.RemoveAt(ColumnDefinitions.Count - 1);
        while (RowDefinitions.Count < rows)
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        while (RowDefinitions.Count > rows)
            RowDefinitions.RemoveAt(RowDefinitions.Count - 1);
    }

    private void ShowEmpty()
    {
        _emptyShown = true;
        Children.Clear();
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        _byKey.Clear();
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _emptyCard ??= new GlassCard
        {
            Style = Look("GlassCard"),
            Content = new TextBlock
            {
                Text = "没有读到显卡信息：设备可能没有 nvidia-smi，或本轮采集超时。稍后会自动重试。",
                Style = Look("Caption"),
                Foreground = Paint("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            },
        };
        SetColumnSpan(_emptyCard, 1);
        Children.Add(_emptyCard);
    }

    /// <summary>清空并让下一次 Update 重画（恢复隐藏卡、换设备时用）。</summary>
    public void Reset()
    {
        _emptyRounds = 0;
        _emptyShown = false;
        Children.Clear();
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        _byKey.Clear();
    }

    private void Hide(string key)
    {
        HiddenKeys.Add(key);
        _emptyShown = false;
        _emptyRounds = 0;
        if (_byKey.Remove(key, out var card)) Children.Remove(card.Root);
        CardHidden?.Invoke(key);
    }

    internal static Style Look(string key) => (Style)Application.Current.Resources[key];

    internal static Brush Paint(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>一张显卡卡片：标题行 + 2 / 4 格电池。</summary>
    private sealed class GpuCard
    {
        public FrameworkElement Root { get; }
        private readonly GpuMetricCell[] _cells;
        private readonly bool _integrated;
        private readonly string _key;
        private readonly TextBlock _title;
        private readonly string _name;
        private readonly Brush _powerBrush;
        private double _powerMax = 300;

        public GpuCard(GpuMetric gpu, string key, Action<string> hide, string suffix = "")
        {
            _integrated = gpu.Kind == GpuKind.Integrated;
            _key = key;
            _name = ShortName(gpu.Name);
            _powerBrush = Paint("BrandPurpleBrush");

            // 标题保持固定高度，各项读数和细条在下方独立排列。
            var body = new Grid();

            var header = new Grid
            {
                ColumnSpacing = 8,
                Margin = new Thickness(12, 8, 8, 0),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            // 名称占可用宽度。保留型号徽标、驱动信息与关闭入口，长名称通过悬停查看。
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleRow = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                ColumnSpacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _title = new TextBlock
            {
                Text = _name + suffix,
                Style = Look("CardTitle"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Paint("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(_title, gpu.Name);
            titleRow.Children.Add(_title);
            var badge = new Border
            {
                Style = Look("Pill"),
                Background = Paint(_integrated ? "SuccessSoftBrush" : "AccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = _integrated ? "核显" : gpu.Kind == GpuKind.Discrete ? "独显" : "显卡",
                    Style = Look("PillText"),
                    Foreground = Paint(_integrated ? "SuccessBrush" : "AccentBrush"),
                },
            };
            Grid.SetColumn(badge, 1);
            titleRow.Children.Add(badge);
            header.Children.Add(titleRow);

            var meta = new TextBlock
            {
                Text = MetaText(gpu),
                MaxWidth = 86,
                Style = Look("Tiny"),
                Foreground = Paint("TextTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (meta.Text.Length > 0) ToolTipService.SetToolTip(meta, meta.Text);
            Grid.SetColumn(meta, 1);
            header.Children.Add(meta);

            // 右上角删除：删掉这张卡（核显常用），隐藏记录由页面写进设备台账
            var close = new Button
            {
                Style = Look("IconButton"),
                Width = 28,
                Height = 28,
                Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Paint("TextTertiaryBrush"),
            };
            ToolTipService.SetToolTip(close, "隐藏这张显卡（可在本页恢复）");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, "隐藏显卡");
            close.Click += (_, _) => hide(_key);
            Grid.SetColumn(close, 2);
            header.Children.Add(close);

            var labels = _integrated
                ? new[] { "3D 占用", "虚拟显存" }
                : new[] { "3D", "CUDA", "显存", "温度", "功率" };

            var cells = new Grid { ColumnSpacing = 1, Margin = new Thickness(8, 0, 8, 8) };
            _cells = new GpuMetricCell[labels.Length];
            for (var i = 0; i < labels.Length; i++)
            {
                cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cell = new GpuMetricCell(labels[i], topInset: 45, separator: false,
                    memory: _integrated ? i == 1 : i == 2, trend: !_integrated);
                Grid.SetColumn(cell, i);
                cells.Children.Add(cell);
                _cells[i] = cell;
            }
            body.Children.Add(cells);
            body.Children.Add(header); // 标题行浮在柱子上

            Root = MetricCardLayout.CreateGpuMetricCard(body, cells, minHeight: _integrated ? 133 : 152);

            Update(gpu);
        }

        public void Update(GpuMetric gpu, string suffix = "")
        {
            // 同名卡删到只剩一张时，标题上的 #2 也要去掉
            if (_title.Text != _name + suffix) _title.Text = _name + suffix;

            if (_integrated)
            {
                _cells[0].Set(gpu.GpuPercent, Pct(gpu.GpuPercent));
                var free = !double.IsNaN(gpu.SharedUsedMb) && !double.IsNaN(gpu.SharedTotalMb)
                    ? Math.Max(0, gpu.SharedTotalMb - gpu.SharedUsedMb)
                    : double.NaN;
                _cells[1].Set(gpu.SharedPercent, Pct(gpu.SharedPercent),
                    double.IsNaN(free) ? string.Empty : $"余 {FormatMb(free)}");
                return;
            }

            _cells[0].Set(gpu.GpuPercent, Pct(gpu.GpuPercent));
            _cells[0].SetTrend(gpu.GpuPercent, 100, Paint("AccentBrush"));
            _cells[1].Set(gpu.CudaPercent, Pct(gpu.CudaPercent));
            _cells[1].SetTrend(gpu.CudaPercent, 100, Paint("BrandPurpleBrush"));
            var vramFree = !double.IsNaN(gpu.MemUsedMb) && !double.IsNaN(gpu.MemTotalMb)
                ? Math.Max(0, gpu.MemTotalMb - gpu.MemUsedMb)
                : double.NaN;
            _cells[2].Set(gpu.MemPercent, Pct(gpu.MemPercent),
                double.IsNaN(vramFree) ? string.Empty : $"余 {FormatMb(vramFree)}");
            _cells[2].SetTrend(gpu.MemPercent, 100, Paint("SuccessBrush"));

            // 温度：数字显示摄氏，曲线仍按 100 °C 归一
            _cells[3].Set(gpu.TempPercent, double.IsNaN(gpu.TempC) || gpu.TempC <= 0 ? "--" : $"{gpu.TempC:0} °C");
            _cells[3].SetTrend(gpu.TempC, 100, Paint("WarningBrush"));

            // 功率：没有固定上限，超过当前刻度时扩一格。
            if (double.IsFinite(gpu.PowerW) && gpu.PowerW >= 0)
            {
                if (gpu.PowerW > _powerMax) _powerMax = Math.Ceiling((gpu.PowerW + 20) / 50) * 50;
                _cells[4].Set(gpu.PowerW / _powerMax * 100, $"{gpu.PowerW:0} W");
                _cells[4].SetTrend(gpu.PowerW, _powerMax, _powerBrush);
            }
            else
            {
                _cells[4].Set(double.NaN, "--");
            }
        }

        private static string ShortName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "显卡";
            var text = name.Trim();
            // "CoffeeLake-S GT2 [UHD Graphics 630]" 这种平台名太长，只留方括号里的型号
            var open = text.IndexOf('[');
            var close = text.LastIndexOf(']');
            if (open > 0 && close > open + 2)
            {
                var inner = text[(open + 1)..close].Trim();
                if (inner.Length > 2) return inner;
            }
            return text;
        }

        private static string Pct(double value) => double.IsNaN(value) || value < 0 ? "--" : $"{value:0}%";

        private static string FormatMb(double mb) => mb >= 1024 ? $"{mb / 1024d:0.#} GB" : $"{mb:0} MB";

        private static string MetaText(GpuMetric gpu)
        {
            // 核显没有 CUDA 版本，Index 之类也不值得占标题右侧的带宽，干脆不显示
            if (gpu.Kind == GpuKind.Integrated) return string.Empty;
            // 标题右侧空间有限（同名卡还会带 #1），只报 CUDA，不报驱动全串
            if (!string.IsNullOrWhiteSpace(gpu.CudaVersion)) return $"CUDA {gpu.CudaVersion}";
            if (!string.IsNullOrWhiteSpace(gpu.Driver)) return $"驱动 {gpu.Driver}";
            return string.Empty;
        }
    }
}
