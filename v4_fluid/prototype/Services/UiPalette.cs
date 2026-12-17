using Windows.UI;

namespace CCMonitor.V4.Prototype;

/// <summary>
/// 代码里用到的界面颜色（浅色主题）。每个值都镜像 Theme/Styles.xaml 里的同名 Brush，
/// 改色时两边一起改；不要再在页面/控件里直接写 Color.FromArgb。
/// </summary>
internal static class UiPalette
{
    /// <summary>ChartBlueBrush #3677E8</summary>
    public static readonly Color ChartBlue = Color.FromArgb(255, 0x36, 0x77, 0xE8);
    /// <summary>ChartTealBrush #13AEA0</summary>
    public static readonly Color ChartTeal = Color.FromArgb(255, 0x13, 0xAE, 0xA0);
    /// <summary>ChartPurpleBrush #9074DD</summary>
    public static readonly Color ChartPurple = Color.FromArgb(255, 0x90, 0x74, 0xDD);
    /// <summary>ChartTrackBrush #EAF0F8</summary>
    public static readonly Color ChartTrack = Color.FromArgb(255, 0xEA, 0xF0, 0xF8);
    /// <summary>TextPrimaryBrush #17283F</summary>
    public static readonly Color TextPrimary = Color.FromArgb(255, 0x17, 0x28, 0x3F);
    /// <summary>TextSecondaryBrush #607085</summary>
    public static readonly Color TextSecondary = Color.FromArgb(255, 0x60, 0x70, 0x85);
    /// <summary>AccentBrush #2463CC</summary>
    public static readonly Color Accent = Color.FromArgb(255, 0x24, 0x63, 0xCC);
    /// <summary>AccentSoftBrush #EAF2FF</summary>
    public static readonly Color AccentSoft = Color.FromArgb(255, 0xEA, 0xF2, 0xFF);
    /// <summary>RailLabelBrush #536981</summary>
    public static readonly Color NavIcon = Color.FromArgb(255, 0x53, 0x69, 0x81);
    /// <summary>NavHoverBrush #F2F6FB</summary>
    public static readonly Color NavHover = Color.FromArgb(255, 0xF2, 0xF6, 0xFB);
    /// <summary>SuccessBrush #087C64</summary>
    public static readonly Color Success = Color.FromArgb(255, 0x08, 0x7C, 0x64);
    /// <summary>WarningBrush #A45B08</summary>
    public static readonly Color Warning = Color.FromArgb(255, 0xA4, 0x5B, 0x08);
    /// <summary>DangerBrush #C53851</summary>
    public static readonly Color Danger = Color.FromArgb(255, 0xC5, 0x38, 0x51);
    /// <summary>BrandBlueBrush #378ADD</summary>
    public static readonly Color BrandBlue = Color.FromArgb(255, 0x37, 0x8A, 0xDD);

    /// <summary>第四条图表序列 / NAT 连接数 #6598C9</summary>
    public static readonly Color ChartSlate = Color.FromArgb(255, 0x65, 0x98, 0xC9);
    /// <summary>指标柱 ≥90% 的高亮红 #EC5566（比 Danger 亮，用于大面积填充）</summary>
    public static readonly Color ChartAlert = Color.FromArgb(255, 0xEC, 0x55, 0x66);
    /// <summary>指标柱 ≥70% 的高亮橙 #F0A234（比 Warning 亮，用于大面积填充）</summary>
    public static readonly Color ChartWarn = Color.FromArgb(255, 0xF0, 0xA2, 0x34);
    /// <summary>AppSurfaceBrush #F4F7FB</summary>
    public static readonly Color AppSurface = Color.FromArgb(255, 0xF4, 0xF7, 0xFB);
    /// <summary>BrandCoralBrush #D85A30</summary>
    public static readonly Color BrandCoral = Color.FromArgb(255, 0xD8, 0x5A, 0x30);
    /// <summary>BrandPurpleBrush #7F77DD</summary>
    public static readonly Color BrandPurple = Color.FromArgb(255, 0x7F, 0x77, 0xDD);
    /// <summary>迷你折线默认色 #3C788C（Sparkline 未指定颜色时）</summary>
    public static readonly Color SparkDefault = Color.FromArgb(255, 0x3C, 0x78, 0x8C);

    // ---- 半透明叠层（Alpha 是值的一部分，不要再在调用处改透明度） ----
    /// <summary>玻璃卡片 Acrylic 回退色 #F9FBFE，不透明度 98%</summary>
    public static readonly Color GlassFallback = Color.FromArgb(250, 0xF9, 0xFB, 0xFE);
    /// <summary>密码本浮层磨砂底 #F4F7FB，90%</summary>
    public static readonly Color FrostedSurface = Color.FromArgb(230, 0xF4, 0xF7, 0xFB);
    /// <summary>中性灰叠层 #787878，19%</summary>
    public static readonly Color NeutralOverlay = Color.FromArgb(48, 0x78, 0x78, 0x78);
    /// <summary>细描边 #345378，9%</summary>
    public static readonly Color HairlineStroke = Color.FromArgb(24, 0x34, 0x53, 0x78);

    /// <summary>同色不同透明度（叠层、浅底）。</summary>
    public static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
}
