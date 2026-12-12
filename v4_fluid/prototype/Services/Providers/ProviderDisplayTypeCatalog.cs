using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services.Providers;

/// <summary>
/// 「显示类型」不是供应商类型：它决定同一份额度数据在总览卡片里怎么排版。
/// 供应商（内置四家 / 插件）决定请求和字段；显示类型决定卡片视觉。
/// </summary>
public sealed record ProviderDisplayTypeSpec(string Id, string Name, string Desc);

public static class ProviderDisplayTypeCatalog
{
    public static readonly ProviderDisplayTypeSpec[] All =
    {
        new("windows", "时段 / 周 / 总额度", "多窗口配额环与周期列表；展示所有返回窗口，前三个按 5 小时、周、月排序"),
        new("balance", "余额金额", "单行金额，适合 DeepSeek 这类按量扣费的供应商"),
        new("percent", "配额百分比", "按窗口展示已用或剩余百分比；Codex 可同时显示 5 小时、周与代码审查"),
    };

    public static ProviderDisplayTypeSpec Get(string? id)
    {
        var value = (id ?? string.Empty).Trim().ToLowerInvariant();
        return All.FirstOrDefault(x => x.Id == value) ?? All[0];
    }

    public static string Normalize(string? id) => Get(id).Id;

    /// <summary>内置供应商的默认显示类型（由它的数据形状决定）。</summary>
    public static string ForKind(int kind) => kind switch
    {
        NativeCore.CCM_PROVIDER_KIND_DEEPSEEK => "balance",
        NativeCore.CCM_PROVIDER_KIND_CODEX => "percent",
        NativeCore.CCM_PROVIDER_KIND_OPENCODE => "windows",
        NativeCore.CCM_PROVIDER_KIND_VOLCENGINE => "windows",
        _ => "windows",
    };
}
