using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace CCMonitor.V4.Prototype.Services.Core;

/// <summary>
/// One credential slot of a provider kind, as declared by core's kind table
/// (v2 `registry.c` FIELDS_VOLC / FIELDS_KEY / FIELDS_CODEX / FIELDS_DEEPSEEK).
/// Labels are read from `ccm_provider_kind_info`, so the UI cannot drift from
/// the baseline field list again.
/// </summary>
public sealed record ProviderFieldSpec(int Field, string Label, bool Secret, bool Required, string Hint)
{
    public string Header => Required ? Label + " *" : Label;
}

/// <summary>
/// A provider kind: default name, slug and its credential fields. `required`
/// mirrors the baseline "is it configured?" rules:
/// 火山 needs AK+SK (Project is not a credential), OpenCode / DeepSeek need the
/// bearer key, Codex always counts as configured (the query reports a missing
/// auth.json itself).
/// </summary>
public sealed class ProviderKindSpec
{
    public int Kind { get; init; }
    public string Slug { get; init; } = string.Empty;
    public string DefaultName { get; init; } = string.Empty;
    public string ShortName { get; init; } = string.Empty;
    public IReadOnlyList<ProviderFieldSpec> Fields { get; init; } = Array.Empty<ProviderFieldSpec>();

    public static readonly ProviderKindSpec Volcengine = new()
    {
        Kind = NativeCore.CCM_PROVIDER_KIND_VOLCENGINE,
        Slug = "volcengine",
        DefaultName = "火山方舟 Coding Plan",
        ShortName = "火山方舟",
        Fields = new ProviderFieldSpec[]
        {
            new(0, "Access Key", true, true, "火山方舟控制台的 Access Key"),
            new(1, "Secret Key", true, true, "与 Access Key 配对"),
            new(2, "Project", false, false, "可留空"),
        },
    };

    public static readonly ProviderKindSpec OpenCode = new()
    {
        Kind = NativeCore.CCM_PROVIDER_KIND_OPENCODE,
        Slug = "opencode",
        DefaultName = "OpenCode Go",
        ShortName = "OpenCode",
        Fields = new ProviderFieldSpec[]
        {
            new(3, "API Key", true, true, "OpenCode Go 的 bearer key"),
        },
    };

    public static readonly ProviderKindSpec Codex = new()
    {
        Kind = NativeCore.CCM_PROVIDER_KIND_CODEX,
        Slug = "codex",
        DefaultName = "OpenAI Codex (ChatGPT Plan)",
        ShortName = "Codex",
        Fields = new ProviderFieldSpec[]
        {
            new(4, "auth.json 路径", false, false, "留空 = 默认 ~/.codex/auth.json"),
            new(5, "Account ID", false, false, "留空 = 自动识别"),
        },
    };

    public static readonly ProviderKindSpec DeepSeek = new()
    {
        Kind = NativeCore.CCM_PROVIDER_KIND_DEEPSEEK,
        Slug = "deepseek",
        DefaultName = "DeepSeek 开放平台",
        ShortName = "DeepSeek",
        Fields = new ProviderFieldSpec[]
        {
            new(3, "API Key", true, true, "sk- 开头"),
        },
    };

    private static readonly ProviderKindSpec[] Adapters = new[]
    {
        Volcengine, OpenCode, Codex, DeepSeek,
    };

    public static IReadOnlyList<ProviderKindSpec> All => PluginCatalog.Providers.Where(p=>PluginCatalog.Enabled("native",p.Id) && Adapters.Any(a=>a.Slug==p.Engine)).Select(p=>{
        var adapter=Adapters.First(x=>x.Slug==p.Engine);
        return new ProviderKindSpec { Kind=adapter.Kind, Slug=adapter.Slug, Fields=adapter.Fields,
            DefaultName=p.Name, ShortName=adapter.ShortName };
    }).ToArray();
    public static bool IsVisible(int kind) => !Adapters.Any(x=>x.Kind==kind) || All.Any(x=>x.Kind==kind);

    public static ProviderKindSpec Get(int kind) => kind switch
    {
        NativeCore.CCM_PROVIDER_KIND_OPENCODE => OpenCode,
        NativeCore.CCM_PROVIDER_KIND_CODEX => Codex,
        NativeCore.CCM_PROVIDER_KIND_DEEPSEEK => DeepSeek,
        _ => Volcengine,
    };

    /// <summary>
    /// Fields as core reports them (single source of truth). Falls back to the
    /// hard-coded table when the DLL is not loaded. Required flags and hints are
    /// host-side, since the baseline kind table only carries (slot, label, secret).
    /// </summary>
    public IReadOnlyList<ProviderFieldSpec> LoadFields()
    {
        try
        {
            if (!CoreRuntime.IsAvailable || CoreRuntime.Core == IntPtr.Zero) return Fields;
            var info = NativeCore.ccm_provider_kind_v1.Create();
            if (NativeCore.ccm_provider_kind_info(Kind, ref info) != NativeCore.CCM_OK) return Fields;
            int count = Math.Clamp(info.field_count, 0, 6);
            if (count == 0) return Fields;

            var result = new List<ProviderFieldSpec>(count);
            var handle = GCHandle.Alloc(info.fields_blob, GCHandleType.Pinned);
            try
            {
                IntPtr basePtr = handle.AddrOfPinnedObject();
                int stride = Marshal.SizeOf<NativeCore.ccm_provider_kind_field_v1>();
                for (int i = 0; i < count; i++)
                {
                    var f = Marshal.PtrToStructure<NativeCore.ccm_provider_kind_field_v1>(basePtr + i * stride);
                    string coreLabel = NativeCore.BytesToUtf8(f.label_utf8);
                    var fallback = Fields.FirstOrDefault(x => x.Field == f.field);
                    string label = SplitLabel(coreLabel, out string paren);
                    if (label.Length == 0) label = fallback?.Label ?? $"字段 {f.field}";
                    result.Add(new ProviderFieldSpec(
                        f.field,
                        label,
                        f.secret != 0,
                        fallback?.Required ?? false,
                        paren.Length > 0 ? paren : fallback?.Hint ?? string.Empty));
                }
            }
            finally
            {
                handle.Free();
            }
            return result;
        }
        catch
        {
            return Fields;
        }
    }

    /// <summary>"API Key（sk- 开头）" -> header "API Key", hint "sk- 开头".</summary>
    private static string SplitLabel(string label, out string paren)
    {
        paren = string.Empty;
        if (string.IsNullOrWhiteSpace(label)) return string.Empty;
        int open = label.IndexOf('（');
        if (open < 0) return label.Trim();
        int close = label.IndexOf('）', open);
        paren = (close > open ? label.Substring(open + 1, close - open - 1) : label.Substring(open + 1)).Trim();
        return label.Substring(0, open).Trim();
    }
}

/// <summary>
/// Window-level labels, copied verbatim from v2 `src/query_text.c`
/// `query_level_label`. 火山 reports session/weekly/monthly, OpenCode
/// rolling/weekly/monthly, Codex primary_window/secondary_window/code_review and
/// DeepSeek a single balance window.
/// </summary>
public static class QuotaLevels
{
    public const string BalanceLevel = "balance";

    public static bool IsBalance(string level) =>
        string.Equals(level, BalanceLevel, StringComparison.OrdinalIgnoreCase);

    public static string Label(string level)
    {
        if (string.IsNullOrWhiteSpace(level)) return "窗口";
        return level.Trim().ToLowerInvariant() switch
        {
            "session" => "会话",
            "weekly" => "周",
            "monthly" => "月",
            "rolling" => "5小时",
            "primary_window" => "5小时",
            "secondary_window" => "周",
            "code_review" => "Code Review",
            "balance" => "余额",
            "5h" or "5hour" or "5-hour" or "five_hour" => "5小时",
            "1h" or "hour" => "1小时",
            "day" or "daily" or "1d" => "今日",
            "week" or "7d" => "周",
            "month" or "30d" => "月",
            _ => level.Length <= 10 ? level : level[..10],
        };
    }

    /// <summary>v2 card order: 5小时 -> 周 -> 月, everything else keeps API order.</summary>
    public static int Rank(string level)
    {
        string label = Label(level);
        if (label.StartsWith("5", StringComparison.Ordinal)) return 0;
        if (label == "周") return 1;
        if (label == "月") return 2;
        return 3;
    }
}
