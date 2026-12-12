namespace CCMonitor.V4.Prototype.Models;

public sealed class OverviewSnapshot
{
    public DateTime RefreshedAt { get; init; } = DateTime.Now;
    public IReadOnlyList<ProviderCardSnapshot> Providers { get; init; } = Array.Empty<ProviderCardSnapshot>();
    public string? Error { get; init; }
}

public sealed class ProviderCardSnapshot
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Kind { get; init; }
    public string KindSlug { get; init; } = string.Empty;
    public string KindName { get; init; } = string.Empty;

    /// <summary>windows / balance / percent；决定卡片用哪种额度排版。</summary>
    public string DisplayType { get; init; } = "windows";

    /// <summary>
    /// True for host-side plugin providers. Their id is "host:&lt;account&gt;"
    /// and every action goes through HostProviderService instead of ccm_core.
    /// </summary>
    public bool IsHostProvider { get; init; }
    public string HostAccountId { get; init; } = string.Empty;

    public bool Enabled { get; init; }
    public bool HasCredentials { get; init; }
    public int Status { get; init; }
    public string Error { get; init; } = string.Empty;
    public IReadOnlyList<WindowSnapshot> Windows { get; init; } = Array.Empty<WindowSnapshot>();

    /// <summary>
    /// status 对应 ccm_status：-1 无数据、0 正常、1 查询失败、2 凭据失效、3 未验证。
    /// 首轮查询返回前 core 会给出 status=1 + error="无数据"，那属于查询中，
    /// 不能当成失败展示。
    /// </summary>
    public bool IsPending => Enabled && HasCredentials && Windows.Count == 0
        && (Status < 0 || string.Equals(Error, "无数据", StringComparison.Ordinal));

    public bool IsError => !IsPending && (Status > 0 || !string.IsNullOrWhiteSpace(Error));

    public string StateText => !Enabled
        ? "未启用"
        : !HasCredentials
            ? "未配置"
            : IsPending
                ? "查询中"
                : Status < 0
                    ? "查询中"
                    : string.IsNullOrWhiteSpace(Error) && Status == 0
                        ? (Windows.Count == 0
                            ? "无数据"
                            : Windows.Max(w => w.UsedPercent) >= 90 ? "告警"
                            : Windows.Max(w => w.UsedPercent) >= 70 ? "预警"
                            : "正常")
                        : Status == 2 ? "凭据失效"
                        : Status == 3 ? "未验证"
                        : "查询失败";
}

public sealed class WindowSnapshot
{
    public string Level { get; init; } = string.Empty;

    /// <summary>core 的 used_percent（0..100，**已用**口径）。</summary>
    public double UsedPercent { get; init; }

    /// <summary>true = 卡片直接显示 vendor 的“已用”百分比；false = 显示剩余。</summary>
    public bool ShowUsed { get; init; }

    public long ResetMs { get; init; }
    public string Extra { get; init; } = string.Empty;

    /// <summary>
    /// 卡片实际展示的百分比：默认“剩余”，插件可声明 showUsed 保持与厂商页面一致。
    /// </summary>
    public double DisplayPercent => ShowUsed
        ? (double.IsFinite(UsedPercent) ? Math.Clamp(UsedPercent, 0, 100) : double.NaN)
        : RemainingPercent;

    /// <summary>
    /// 剩余百分比（0..100）。UI 默认展示"剩余额度"，
    /// 因为"还剩多少"才是用户能据以行动的数字。
    /// </summary>
    public double RemainingPercent => double.IsFinite(UsedPercent)
        ? Math.Clamp(100 - UsedPercent, 0, 100)
        : double.NaN;

    /// <summary>展示口径的文本；无数据时给「—」。</summary>
    public string PercentText => double.IsFinite(DisplayPercent)
        ? $"{DisplayPercent:0}%"
        : "—";

    /// <summary>已用口径的文本，用于提示类文案。</summary>
    public string UsedText => double.IsFinite(UsedPercent)
        ? $"{Math.Clamp(UsedPercent, 0, 100):0}%"
        : "—";
}
