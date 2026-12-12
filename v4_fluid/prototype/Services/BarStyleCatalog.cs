using System;
using System.Linq;
using System.Text;

namespace CCMonitor.V4.Prototype.Services;

public enum BarLayout
{
    Inline,
    LabelAbove,
}

public enum BarGraph
{
    None,
    Spark,
    Line,
    Bars,
    Dots,
    Meter,
    Segments,
    Heat,
    HeatStrip,
    Area,
    Cores,
    CoreTypes,
    MirrorBars,
    Uptime,
    Combined,
    Tint,
    Bubble,
    DotMatrixNative,
    Bullet,
    Ring,
    Range,
}

/// <summary>
/// 悬浮条版式表。真实任务栏绘制和设置页预览都从这里取字体 / 分隔符 /
/// 圆点 / 柱状图开关，避免“预览一套、实际另一套”。
/// Pulsar 主题只参考其任务栏模式的视觉语义；Pulsar 本身是 GPL-3.0，
/// 这里不复制它的代码，只把文本布局和图形语言映射成 CCMonitor 的
/// 纯文字 / 字形实现。
/// </summary>
public sealed record BarStyleSpec(
    string Id,
    string Name,
    string Desc,
    string FontFace,
    bool Dots,
    string Separator,
    bool Uppercase,
    bool GlyphBars,
    double SizeScale,
    bool Plate = true,
    BarLayout Layout = BarLayout.Inline,
    BarGraph Graph = BarGraph.None,
    bool ShortLabel = false,
    string Group = "原生",
    bool SingleRow = false,
    bool HideNames = false,
    bool Tiles = false,
    int Number = 0)
{
    public bool IsStacked => Layout == BarLayout.LabelAbove;

    public bool NativeDots => Graph == BarGraph.DotMatrixNative;

    public string Renderer { get; init; } = Id;
    public int CellWidth {get;init;}=112;
    public int CellGap {get;init;}=6;
    public int Accent { get; init; }
    public bool HasGauge => Renderer is "glass" or "prism" or "luna" or "tide";

    public string FormatName(string name)
    {
        string text = name ?? string.Empty;
        if (ShortLabel)
        {
            string trimmed = text.Trim();
            if (trimmed.Length == 0) return "?";
            return char.ToUpperInvariant(trimmed[0]).ToString();
        }
        if (Uppercase) text = text.ToUpperInvariant();
        return Id == "mono" ? "[" + text + "]" : text;
    }

    /// <summary>百分比前面的方块柱：宽度固定 5 格，低分辨率下也能读出趋势。</summary>
    public string Bar(double percent, int cells = 5)
    {
        if (!GlyphBars) return string.Empty;
        int filled = (int)Math.Round(Math.Clamp(percent, 0, 100) / 100.0 * cells);
        return new string('█', filled) + new string('░', Math.Max(0, cells - filled)) + " ";
    }

    /// <summary>Pulsar 任务栏模式的图形式样，全部用字形实现，保持透明裸文字。</summary>
    public string ValueText(double percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        string pct = $"{percent:0}%";
        if (Graph == BarGraph.None)
            return GlyphBars ? Bar(percent) + pct : pct;

        string prefix = GraphPrefix(percent);
        return prefix.Length == 0 ? pct : prefix + " " + pct;
    }

    public string Sample()
    {
        string value = ValueText(62);
        return IsStacked
            ? FormatName("CCM") + "\n" + value
            : FormatName("CCM") + "  " + value;
    }

    private string GraphPrefix(double percent)
    {
        const int cells = 5;
        int filled = (int)Math.Round(percent / 100.0 * cells);
        switch (Graph)
        {
            case BarGraph.Spark:
            case BarGraph.Line:
                return Spark(percent);
            case BarGraph.Area:
                return Area(percent);
            case BarGraph.Bars:
                return new string('█', filled) + new string('░', cells - filled);
            case BarGraph.Dots:
                return new string('●', filled) + new string('○', cells - filled);
            case BarGraph.Meter:
                return new string('▰', filled) + new string('▱', cells - filled);
            case BarGraph.Segments:
                return new string('▮', filled) + new string('▯', cells - filled);
            case BarGraph.Heat:
                return new string('▓', filled) + new string('░', cells - filled);
            case BarGraph.HeatStrip:
                return new string('█', filled) + new string('▒', cells - filled);
            case BarGraph.Cores:
                return new string('■', filled) + new string('□', cells - filled);
            case BarGraph.CoreTypes:
                return new string('▣', filled) + new string('▢', cells - filled);
            case BarGraph.MirrorBars:
                {
                    int left = Math.Max(0, filled / 2);
                    int right = Math.Max(0, filled - left);
                    return new string('▌', left) + new string('█', right)
                         + new string('░', Math.Max(0, cells - left - right)) + "▐";
                }
            case BarGraph.Uptime:
                return "◷" + new string('▬', filled) + new string('─', cells - filled);
            case BarGraph.Combined:
                return new string('▮', filled) + new string('▯', cells - filled) + "◔";
            case BarGraph.Tint:
                return new string('▒', filled) + new string('░', cells - filled);
            case BarGraph.Bubble:
                return new string('●', filled) + new string('◌', cells - filled);
            case BarGraph.Bullet:
                return new string('▬', filled) + "┃" + new string('─', cells - filled);
            case BarGraph.Ring:
                return percent switch
                {
                    < 12 => "○",
                    < 37 => "◔",
                    < 62 => "◑",
                    < 87 => "◕",
                    _ => "◉",
                };
            case BarGraph.Range:
                {
                    int pos = Math.Clamp((int)Math.Round(percent / 100.0 * (cells - 1)), 0, cells - 1);
                    char[] rail = "─────".ToCharArray();
                    rail[pos] = '●';
                    return "├" + new string(rail) + "┤";
                }
            default:
                return string.Empty;
        }
    }

    private static string Spark(double percent)
    {
        const string levels = "▁▂▃▄▅▆▇█";
        var sb = new StringBuilder(5);
        for (int i = 0; i < 5; i++)
        {
            double level = percent * (0.35 + i * 0.16);
            int index = Math.Clamp((int)Math.Round(level / 100.0 * 7), 0, 7);
            sb.Append(levels[index]);
        }
        return sb.ToString();
    }

    private static string Area(double percent)
    {
        const string levels = "▂▃▄▅▆▇█";
        var sb = new StringBuilder(5);
        for (int i = 0; i < 5; i++)
        {
            double level = percent * (0.45 + i * 0.12);
            int index = Math.Clamp((int)Math.Round(level / 100.0 * 6), 0, 6);
            sb.Append(levels[index]);
        }
        return sb.ToString();
    }
}

public static class BarStyleCatalog
{
    private static readonly object Gate = new();
    private static List<SurfacePlugin>? _source;
    private static BarStyleSpec[] _styles = Array.Empty<BarStyleSpec>();
    public static BarStyleSpec[] All
    {
        get
        {
            lock (Gate)
            {
                var source = PluginCatalog.Bars;
                if (!ReferenceEquals(source, _source))
                {
                    _styles = Build(source);
                    _source = source;
                }
                return _styles;
            }
        }
    }
    private static BarStyleSpec[] Build(List<SurfacePlugin> source) => source.Where(p=>p.Enabled).Select(p=>
        new BarStyleSpec(p.Id,p.Name,p.Description,"Segoe UI",false,"",true,false,1,Plate:false,SingleRow:true,Tiles:true)
        { Renderer=p.Engine, Accent=p.Color,CellWidth=p.Width,CellGap=p.Gap }).ToArray();

    public static BarStyleSpec Get(string? id)
    {
        string value = (id ?? string.Empty).Trim().ToLowerInvariant();
        return All.FirstOrDefault(s => s.Id == value) ?? All[0];
    }

    public static string Normalize(string? id) => Get(id).Id;

    public static BarStyleSpec[] Group(string group) =>
        All.Where(s => s.Group == group).ToArray();
}

/// <summary>
/// 低注意力点阵的色板。点阵本身是原生 GDI 圆点，颜色只影响点阵和百分比，
/// 不改变任务栏底色，也不引入胶囊。
/// </summary>
public sealed record BarPaletteSpec(string Id, string Name, string Desc, int Color);

public static class BarPaletteCatalog
{
    public static readonly BarPaletteSpec[] All =
    {
        new("auto", "自动", "按余量分档（绿 / 琥珀 / 红）", 0),
        new("emerald", "翠绿", "低饱和绿，最接近系统状态色", unchecked((int)0xFF5EEA76)),
        new("ice", "冰蓝", "冷色低存在感", unchecked((int)0xFF63D9FF)),
        new("violet", "紫罗兰", "低亮度紫，夜间不刺眼", unchecked((int)0xFFB79CFF)),
        new("amber", "琥珀", "暖色但不过分抢眼", unchecked((int)0xFFFFC65C)),
        new("coral", "珊瑚", "柔和红橙，适合低余量提醒", unchecked((int)0xFFFF8B7B)),
        new("graphite", "石墨", "纯灰阶，最克制", unchecked((int)0xFFA8AFBB)),
        new("multi", "多色", "每个供应商一组色，仍保持低饱和", 0),
    };

    private static readonly int[] MultiColors =
    {
        unchecked((int)0xFF5EEA76),
        unchecked((int)0xFF63D9FF),
        unchecked((int)0xFFB79CFF),
        unchecked((int)0xFFFFC65C),
        unchecked((int)0xFFFF8B7B),
        unchecked((int)0xFF7DE2D1),
    };

    public static BarPaletteSpec Get(string? id)
    {
        string value = (id ?? string.Empty).Trim().ToLowerInvariant();
        return All.FirstOrDefault(p => p.Id == value) ?? All[0];
    }

    public static string Normalize(string? id) => Get(id).Id;

    public static int Multi(int index) =>
        MultiColors[(index % MultiColors.Length + MultiColors.Length) % MultiColors.Length];
}

