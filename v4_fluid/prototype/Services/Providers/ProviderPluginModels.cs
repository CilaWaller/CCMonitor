using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace CCMonitor.V4.Prototype.Services.Providers;

/// <summary>
/// A JSON-only provider runs no plugin
/// code. A plugin is a JSON description of one HTTP call plus a mapping from
/// JSON fields to the three window shapes the overview cards already draw.
/// That keeps import safe (no arbitrary DLL/script) while still letting a new
/// vendor be added without rebuilding ccm_core.dll.
/// </summary>
public sealed class ProviderPluginDefinition
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("adapterVersion")] public int AdapterVersion {get;set;}
    [JsonPropertyName("vendor")] public string Vendor { get; set; } = string.Empty;
    [JsonPropertyName("icon")] public string Icon { get; set; } = string.Empty;
    [JsonPropertyName("accent")] public string Accent { get; set; } = "#5B6B7A";
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;

    /// <summary>
    /// How this supplier's data is drawn on the overview card:
    /// windows (default), balance, percent. This is a presentation choice,
    /// not a provider kind; the plugin still only describes one HTTP request.
    /// </summary>
    [JsonPropertyName("displayType")] public string DisplayType { get; set; } = "windows";

    [JsonPropertyName("fields")] public List<ProviderPluginField> Fields { get; set; } = new();
    [JsonPropertyName("request")] public ProviderPluginRequest Request { get; set; } = new();
    [JsonPropertyName("mapping")] public ProviderPluginMapping Mapping { get; set; } = new();

    /// <summary>
    /// 一次添加生成多个账号（每账号一张卡片），例如 Google Antigravity 的
    /// Gemini 与 Claude/GPT 两个配额池。每项给出名称后缀和注入的字段值；
    /// 为空时一次添加仍只建一个账号。
    /// </summary>
    [JsonPropertyName("cards")] public List<ProviderPluginCard> Cards { get; set; } = new();
}

public sealed class ProviderPluginCard
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("fields")] public Dictionary<string, string> Fields { get; set; } = new();
}

public sealed class ProviderPluginField
{
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("hint")] public string Hint { get; set; } = string.Empty;
    [JsonPropertyName("secret")] public bool Secret { get; set; }
    [JsonPropertyName("required")] public bool Required { get; set; }
}

public sealed class ProviderPluginRequest
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("method")] public string Method { get; set; } = "GET";
    [JsonPropertyName("headers")] public Dictionary<string, string> Headers { get; set; } = new();
    [JsonPropertyName("body")] public string Body { get; set; } = string.Empty;
    [JsonPropertyName("timeoutSeconds")] public int TimeoutSeconds { get; set; } = 15;
}

public sealed class ProviderPluginMapping
{
    [JsonPropertyName("windows")] public List<ProviderPluginWindow> Windows { get; set; } = new();
}

public sealed class ProviderPluginWindow
{
    [JsonPropertyName("level")] public string Level { get; set; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;

    // Balance (money) shape.
    [JsonPropertyName("balancePath")] public string BalancePath { get; set; } = string.Empty;
    [JsonPropertyName("prefix")] public string Prefix { get; set; } = string.Empty;
    [JsonPropertyName("suffix")] public string Suffix { get; set; } = string.Empty;
    [JsonPropertyName("format")] public string Format { get; set; } = string.Empty;

    // Percentage shape. Any one of the three pairs may be used.
    [JsonPropertyName("percentPath")] public string PercentPath { get; set; } = string.Empty;
    [JsonPropertyName("usedPath")] public string UsedPath { get; set; } = string.Empty;
    [JsonPropertyName("capPath")] public string CapPath { get; set; } = string.Empty;
    [JsonPropertyName("remainingPath")] public string RemainingPath { get; set; } = string.Empty;
    [JsonPropertyName("resetPath")] public string ResetPath { get; set; } = string.Empty;
    [JsonPropertyName("extraPath")] public string ExtraPath { get; set; } = string.Empty;

    /// <summary>
    /// Some vendors (CommandCode) report the percentage as "used"; others
    /// (OpenCode) report it as "remaining". Keep the card honest to the vendor.
    /// </summary>
    [JsonPropertyName("showUsed")] public bool ShowUsed { get; set; }

    /// <summary>
    /// Constant denominator for remainingPath when the API does not return a
    /// cap field (for example CommandCode GOAT monthly credits use $70).
    /// </summary>
    [JsonPropertyName("cap")] public double Cap { get; set; }

    /// <summary>"ratio" when the source is 0..1, "percent" when it is 0..100, "auto" otherwise.</summary>
    [JsonPropertyName("scale")] public string Scale { get; set; } = "auto";
}

/// <summary>One configured account of a plugin (credentials live in the account, not the definition).</summary>
public sealed class HostProviderAccount
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("pluginId")] public string PluginId { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("order")] public int Order { get; set; }

    /// <summary>windows / balance / percent，见 ProviderDisplayTypeCatalog。</summary>
    [JsonPropertyName("displayType")] public string DisplayType { get; set; } = "windows";

    [JsonPropertyName("credentials")] public Dictionary<string, string> Credentials { get; set; } = new();
}
