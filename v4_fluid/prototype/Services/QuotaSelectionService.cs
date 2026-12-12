using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Core;
using CCMonitor.V4.Prototype.Services.Providers;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// 悬浮条和屏保共用的「套餐余量」选择逻辑。
///
/// 以前 BarPage / SaverPage 各自拿 CoreQueryService 的 core overview，
/// 看不到 HostProviderService 里的插件供应商（CommandCode 等），所以新加的
/// 套餐既不出现在显示内容列表，也不会进任务栏。这里统一 merge，并记住
/// 已经出现过的供应商：新供应商第一次出现自动勾上，用户之后取消的不会被重加。
/// </summary>
public static class QuotaSelectionService
{
    /// <summary>用户取消全部供应商时写进 BarQuotaIds 的哨兵；空数组仍表示「全部」。</summary>
    public const string NoneId = "__none__";

    public static IReadOnlyList<ProviderCardSnapshot> EnabledProviders()
    {
        try
        {
            var core = new CoreQueryService().GetOverview();
            return AppServices.HostProviders.Merge(core).Providers
                .Where(p => p.Enabled)
                .ToList();
        }
        catch (Exception ex)
        {
            Program.Log("QuotaSelectionService.EnabledProviders", ex);
            return Array.Empty<ProviderCardSnapshot>();
        }
    }

    /// <summary>设置页专用：把 core/宿主查询放到后台，避免打开页面时 UI 线程卡 2~4 秒。</summary>
    public static Task<IReadOnlyList<ProviderCardSnapshot>> EnabledProvidersAsync()
    {
        // Let the active page validate its load generation before applying preferences.
        return Task.Run(EnabledProviders);
    }

    public static bool IsSelected(string id)
    {
        var selected = UiSettings.Current.BarQuotaIds ?? Array.Empty<string>();
        return IsSelected(id, selected);
    }

    public static bool IsSelected(string id, string[] selected)
    {
        if (selected.Length == 0) return true;                 // 空 = 全部
        if (selected.Contains(NoneId, StringComparer.OrdinalIgnoreCase)) return false; // 显式「全不显示」
        return selected.Contains(id, StringComparer.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // 统一顺序：ProviderOrderIds 是跨越 core / host 的一份全局顺序。
    // 总览卡片、悬浮条、任务栏、屏保都经过这里，任何一处上移/下移都会
    // 立刻反映到其他位置，不再出现“总览排了、悬浮条不跟着变”。
    // ------------------------------------------------------------------

    public static IReadOnlyList<ProviderCardSnapshot> OrderProviders(
        IReadOnlyList<ProviderCardSnapshot> providers)
    {
        var order = UiSettings.Current.ProviderOrderIds ?? Array.Empty<string>();
        if (order.Length == 0 || providers.Count <= 1) return providers.ToList();

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < order.Length; i++)
        {
            var id = (order[i] ?? string.Empty).Trim();
            if (id.Length > 0 && !rank.ContainsKey(id)) rank[id] = i;
        }

        return providers
            .Select((p, index) => (Provider: p, Index: index, Rank: rank.TryGetValue(p.Id ?? string.Empty, out var r) ? r : int.MaxValue))
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Index)
            .Select(x => x.Provider)
            .ToList();
    }

    /// <summary>当前勾选、已启用、且按统一顺序排列的供应商（任务栏/屏保消费）。</summary>
    public static IReadOnlyList<ProviderCardSnapshot> SelectedInOrder(
        IReadOnlyList<ProviderCardSnapshot> providers)
    {
        return OrderProviders(providers
            .Where(p => p.Enabled && IsSelected(p.Id))
            .ToList());
    }

    /// <summary>
    /// 设置页显示用：已勾选的排前面（按统一顺序），未勾选的排后面。
    /// 这样用户点 ↑↓ 时，看到的就是即将上任务栏/屏保的先后。
    /// </summary>
    public static IReadOnlyList<ProviderCardSnapshot> OrderedForDisplay(
        IReadOnlyList<ProviderCardSnapshot> providers)
    {
        var ordered = OrderProviders(providers.Where(p => p.Enabled).ToList());
        var selected = ordered.Where(p => IsSelected(p.Id)).ToList();
        var rest = ordered.Where(p => !IsSelected(p.Id)).ToList();
        return selected.Concat(rest).ToList();
    }

    /// <summary>
    /// 在全局顺序里移动某个供应商（用于总览卡片的右键菜单）。
    /// 会先把当前列表里出现、但尚未登记过的 id 追加到尾部，保证新供应商
    /// 也不会因为顺序表缺失而排到随机位置。
    /// </summary>
    public static bool MoveProviderInOrder(
        string id,
        int delta,
        IReadOnlyList<ProviderCardSnapshot> providers)
    {
        if (string.IsNullOrWhiteSpace(id) || delta == 0) return false;

        var settings = UiSettings.Current;
        // A deleted id must not consume an up/down step.
        var list = OrderProviders(providers).Select(p => p.Id)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int index = list.FindIndex(v => string.Equals(v, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        int target = Math.Clamp(index + delta, 0, list.Count - 1);
        if (target == index) return false;

        list.RemoveAt(index);
        list.Insert(target, id);
        settings.ProviderOrderIds = list.ToArray();
        Save(settings);
        return true;
    }

    /// <summary>
    /// 只在“已勾选”的供应商之间换位（用于悬浮条/屏保的 ↑↓）。
    /// 未勾选的条目在全局顺序里的位置保持不动，但会被跳过，所以用户看到的
    /// 已显示列表严格前移/后移一位，不会出现点了没反应。
    /// </summary>
    public static bool MoveSelectedInOrder(
        string id,
        int delta,
        IReadOnlyList<ProviderCardSnapshot> providers)
    {
        if (string.IsNullOrWhiteSpace(id) || delta == 0) return false;

        var settings = UiSettings.Current;
        var list = (settings.ProviderOrderIds ?? Array.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var known = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers.Where(p => p.Enabled))
        {
            var pid = (p.Id ?? string.Empty).Trim();
            if (pid.Length > 0 && known.Add(pid)) list.Add(pid);
        }

        var visible = new HashSet<string>(providers.Where(p => p.Enabled).Select(p => p.Id),
            StringComparer.OrdinalIgnoreCase);
        var selected = list.Where(v => visible.Contains(v) && IsSelected(v)).ToList();
        int index = selected.FindIndex(v => string.Equals(v, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        int target = Math.Clamp(index + delta, 0, selected.Count - 1);
        if (target == index) return false;

        // 交换两个已勾选 id 的全局位置；中间未勾选的条目位置不动。
        string other = selected[target];
        int posA = list.FindIndex(v => string.Equals(v, id, StringComparison.OrdinalIgnoreCase));
        int posB = list.FindIndex(v => string.Equals(v, other, StringComparison.OrdinalIgnoreCase));
        if (posA < 0 || posB < 0) return false;
        list[posA] = other;
        list[posB] = id;

        settings.ProviderOrderIds = list.ToArray();
        Save(settings);
        return true;
    }

    private static void Save(UiSettings settings)
    {
        try { settings.Save(); }
        catch (Exception ex) { Program.Log("QuotaSelectionService.SaveOrder", ex); }
    }

    /// <summary>
    /// 第一次看到某个供应商时自动加入显示内容；已经见过的取消勾选保持不动。
    /// 空 BarQuotaIds（全部）或 __none__（全不显示）不额外写显式 id。
    /// 返回 true 表示设置发生变化，调用方应通知任务栏/屏保重绘。
    /// </summary>
    public static bool EnsureNewProvidersSelected()
    {
        return EnsureNewProvidersSelected(EnabledProviders());
    }

    /// <summary>
    /// 用调用方已经拿到的快照做自动补选，避免在 UI 启动路径里再触发一次
    /// CoreQueryService 的网络查询（那会把主窗口卡到不响应）。
    /// </summary>
    public static bool EnsureNewProvidersSelected(IReadOnlyList<ProviderCardSnapshot> sourceProviders)
    {
        var providers = sourceProviders.Where(p => p.Enabled).ToList();
        if (providers.Count == 0) return false;

        var settings = UiSettings.Current;
        var all = providers.Select(p => p.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (all.Length == 0) return false;

        var known = settings.BarQuotaKnownIds ?? Array.Empty<string>();
        // A disabled provider or a transient read failure must not erase user preferences.
        var unseen = all.Except(known, StringComparer.OrdinalIgnoreCase).ToArray();
        bool knownChanged = unseen.Length > 0;

        bool selectionChanged = false;
        var selected = settings.BarQuotaIds ?? Array.Empty<string>();
        if (unseen.Length > 0 && selected.Length > 0 && !selected.Contains(NoneId, StringComparer.OrdinalIgnoreCase))
        {
            var set = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
            foreach (var id in unseen) set.Add(id);
            settings.BarQuotaIds = set.ToArray();
            selectionChanged = true;
        }

        if (knownChanged) settings.BarQuotaKnownIds = known.Concat(unseen).ToArray();
        if (knownChanged || selectionChanged)
        {
            try { settings.Save(); }
            catch (Exception ex) { Program.Log("QuotaSelectionService.EnsureNewProvidersSelected", ex); }
        }
        return knownChanged || selectionChanged;
    }

    public static void ForgetProvider(string id)
    {
        var settings = UiSettings.Current;
        string[] Without(string[] ids) =>
            ids.Where(v => !string.Equals(v, id, StringComparison.OrdinalIgnoreCase)).ToArray();
        settings.ProviderOrderIds = Without(settings.ProviderOrderIds);
        settings.BarQuotaKnownIds = Without(settings.BarQuotaKnownIds);
        if (settings.BarQuotaIds.Length != 0)
        {
            var rest = Without(settings.BarQuotaIds);
            settings.BarQuotaIds = rest.Length == 0 ? new[] { NoneId } : rest;
        }
        Save(settings);
    }

    /// <summary>UI 勾选/取消；全选回到空数组，全不选写 __none__，其余写显式列表。</summary>
    public static void SetSelected(string id, bool selected, IReadOnlyList<ProviderCardSnapshot>? knownProviders = null)
    {
        var settings = UiSettings.Current;
        // 页面构建列表时已经把供应商拿到手，勾选动作不要再为了“全部 id”
        // 重新打一次 core/宿主查询；没有传入时才回退到同步查询。
        var providers = knownProviders ?? EnabledProviders();
        var enabled = providers.Where(p => p.Enabled).ToList();
        var all = enabled.Select(p => p.Id)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!all.Contains(id, StringComparer.OrdinalIgnoreCase)) return;
        // Keep disabled accounts' preferences, but never turn a partial selection
        // into “all” merely because a deleted/disabled id inflated its count.
        var known = (settings.BarQuotaKnownIds ?? Array.Empty<string>())
            .Union(all, StringComparer.OrdinalIgnoreCase).ToArray();
        settings.BarQuotaKnownIds = known;

        var current = settings.BarQuotaIds ?? Array.Empty<string>();
        HashSet<string> set;
        if (current.Length == 0)
            set = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        else if (current.Contains(NoneId, StringComparer.OrdinalIgnoreCase))
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        else
            set = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);

        if (selected) set.Add(id); else set.Remove(id);

        settings.BarQuotaIds = set.IsSupersetOf(known)
            ? Array.Empty<string>()
            : (set.Count == 0 ? new[] { NoneId } : set.ToArray());

        try { settings.Save(); }
        catch (Exception ex) { Program.Log("QuotaSelectionService.SetSelected", ex); }
    }
}
