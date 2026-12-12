using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Models;

namespace CCMonitor.V4.Prototype.Services.Providers;

public sealed class PluginQueryOutcome
{
    public int Status { get; init; } = 1;
    public string Error { get; init; } = string.Empty;
    public IReadOnlyList<WindowSnapshot> Windows { get; init; } = Array.Empty<WindowSnapshot>();
    public string RawSnippet { get; init; } = string.Empty;
    public DateTime At { get; init; } = DateTime.Now;
}

/// <summary>
/// Executes a declarative plugin: one HTTP request, then map JSON fields onto
/// balance / rolling-window rows. No plugin code runs in-process.
/// </summary>
public static class ProviderPluginEngine
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseCookies = false,
        UseProxy = App.UiSmokeProfile is null,
        AllowAutoRedirect = false,
    }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    public static Task<PluginQueryOutcome> QueryAsync(ProviderPluginDefinition def,
        IReadOnlyDictionary<string,string> credentials,CancellationToken cancellationToken=default) =>
        def.AdapterVersion==1
        ? ProviderAdapters.Run(def.Id,credentials,cancellationToken) : QueryHttpAsync(def,credentials,cancellationToken);

    public static async Task<PluginQueryOutcome> QueryHttpAsync(
        ProviderPluginDefinition def, IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if(!PluginCatalog.Enabled("http",def.Id))return Fail("插件已停用");
            var request = def.Request;
            if (string.IsNullOrWhiteSpace(request.Url))
            {
                return Fail("插件没有配置 request.url");
            }

            string url = Expand(request.Url, credentials);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("https" or "http"))
                return Fail("插件查询地址无效");
            if (App.UiSmokeProfile is not null && !endpoint.IsLoopback)
                return Fail("预览会话仅允许本机测试数据");
            string method = string.IsNullOrWhiteSpace(request.Method) ? "GET" : request.Method;
            using var message = new HttpRequestMessage(new HttpMethod(method), url);
            foreach (var header in request.Headers)
            {
                message.Headers.TryAddWithoutValidation(header.Key, Expand(header.Value, credentials));
            }
            if (!string.IsNullOrWhiteSpace(request.Body))
            {
                message.Content = new StringContent(Expand(request.Body, credentials), Encoding.UTF8, "application/json");
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 3, 60)));
            using var response = await Http.SendAsync(message, cts.Token).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode is 401 or 403 ? 2 : 1;
                string reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                return new PluginQueryOutcome
                {
                    Status = status,
                    Error = $"HTTP {(int)response.StatusCode} {reason}",
                    RawSnippet = Trim(body, 260),
                };
            }

            using var doc = JsonDocument.Parse(body);
            var windows = MapWindows(def.Mapping, doc.RootElement);
            if (windows.Count == 0)
            {
                return new PluginQueryOutcome
                {
                    Status = 1,
                    Error = "响应中没有匹配到额度字段（检查插件 mapping）",
                    RawSnippet = Trim(body, 260),
                };
            }

            return new PluginQueryOutcome { Status = 0, Windows = windows };
        }
        catch (TaskCanceledException)
        {
            return Fail("请求超时");
        }
        catch (HttpRequestException ex)
        {
            // A plugin can place a credential in the URL. Never echo it in a notice.
            return Fail($"网络错误：{ex.HttpRequestError}");
        }
        catch (JsonException ex)
        {
            return Fail($"JSON 解析失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            Program.Log("ProviderPluginEngine.Query", ex);
            return Fail(ex.Message);
        }
    }

    private static PluginQueryOutcome Fail(string error) =>
        new() { Status = 1, Error = error };

    private static List<WindowSnapshot> MapWindows(ProviderPluginMapping mapping, JsonElement root)
    {
        var result = new List<WindowSnapshot>();
        foreach (var w in mapping.Windows)
        {
            if (string.IsNullOrWhiteSpace(w.Level)) continue;

            if (!string.IsNullOrWhiteSpace(w.BalancePath))
            {
                if (!TryGet(root, w.BalancePath, out var node)) continue;
                string text = FormatBalance(node, w);
                if (text.Length == 0) continue;
                result.Add(new WindowSnapshot
                {
                    Level = w.Level,
                    UsedPercent = double.NaN,
                    Extra = text,
                });
                continue;
            }

            double used = double.NaN;
            double? cap = null;
            if (!string.IsNullOrWhiteSpace(w.PercentPath) && TryNumber(root, w.PercentPath, out var percent))
            {
                used = NormalizePercent(percent, w.Scale);
            }
            else if (!string.IsNullOrWhiteSpace(w.UsedPath) && TryNumber(root, w.UsedPath, out var usedValue))
            {
                if (!string.IsNullOrWhiteSpace(w.CapPath) || w.Cap > 0)
                {
                    double limit = TryNumber(root, w.CapPath, out var capValue) && capValue > 0 ? capValue : w.Cap;
                    if (limit <= 0 || !double.IsFinite(limit)) continue;
                    cap = limit;
                    used = usedValue / limit * 100;
                }
                else used = string.Equals(w.Scale, "ratio", StringComparison.OrdinalIgnoreCase)
                    ? usedValue * 100 : usedValue;
            }
            else if (!string.IsNullOrWhiteSpace(w.RemainingPath) && TryNumber(root, w.RemainingPath, out var remaining))
            {
                double remCap = 0;
                if (!string.IsNullOrWhiteSpace(w.CapPath) && TryNumber(root, w.CapPath, out var capValue) && capValue > 0)
                    remCap = capValue;
                else if (w.Cap > 0)
                    remCap = w.Cap;
                if (remCap > 0)
                {
                    cap = remCap;
                    used = (remCap - remaining) / remCap * 100;
                }
            }

            if (!double.IsFinite(used)) continue;
            used = Math.Clamp(used, 0, 100);

            long resetMs = 0;
            if (!string.IsNullOrWhiteSpace(w.ResetPath) && TryGet(root, w.ResetPath, out var resetNode))
            {
                resetMs = ParseReset(resetNode);
            }

            string extra = string.Empty;
            if (cap.HasValue && !string.IsNullOrWhiteSpace(w.Prefix))
            {
                extra = $"{w.Prefix}{FormatNumber(cap.Value, w.Format)}";
            }
            if (!string.IsNullOrWhiteSpace(w.ExtraPath) && TryGet(root, w.ExtraPath, out var extraNode))
            {
                string s = ScalarText(extraNode);
                if (s.Length > 0) extra = extra.Length > 0 ? extra + " · " + s : s;
            }

            result.Add(new WindowSnapshot
            {
                Level = w.Level,
                UsedPercent = used,
                ResetMs = resetMs,
                Extra = extra,
                ShowUsed = w.ShowUsed,
            });
        }
        return result;
    }

    private static string FormatBalance(JsonElement node, ProviderPluginWindow w)
    {
        string value = node.ValueKind == JsonValueKind.Number
            ? FormatNumber(node.GetDouble(), w.Format)
            : ScalarText(node);
        if (value.Length == 0) return string.Empty;
        return (w.Prefix ?? string.Empty) + value + (w.Suffix ?? string.Empty);
    }

    private static string FormatNumber(double value, string format)
    {
        try
        {
            return value.ToString(string.IsNullOrWhiteSpace(format) ? "0.##" : format, CultureInfo.InvariantCulture);
        }
        catch
        {
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }
    }

    private static string ScalarText(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.String => node.GetString()?.Trim() ?? string.Empty,
        JsonValueKind.Number => node.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => string.Empty,
    };

    private static double NormalizePercent(double value, string scale)
    {
        string s = (scale ?? "auto").Trim().ToLowerInvariant();
        if (s == "ratio") return value * 100;
        if (s == "percent") return value;
        return value > 0 && value <= 1.5 ? value * 100 : value;
    }

    public static long ParseReset(JsonElement node)
    {
        if (Number(node, out var n))
        {
            if (n > 1e15) n /= 1000;      // microseconds
            else if (n > 1e12) { }         // milliseconds
            else if (n > 1e9) n *= 1000;   // seconds
            else return 0;
            return n <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() ? (long)n : 0;
        }
        if (node.ValueKind == JsonValueKind.String)
        {
            string s = node.GetString() ?? string.Empty;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed.ToUnixTimeMilliseconds();
            }
        }
        return 0;
    }

    private static bool TryNumber(JsonElement root, string path, out double value)
    {
        value = double.NaN;
        return TryGet(root, path, out var node) && Number(node, out value);
    }

    private static bool Number(JsonElement node, out double value)
    {
        value = double.NaN;
        return (node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out value)
            || node.ValueKind == JsonValueKind.String && double.TryParse(node.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value)) && double.IsFinite(value);
    }

    /// <summary>Dot path with optional [index], case-insensitive property names.</summary>
    public static bool TryGet(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        if (string.IsNullOrWhiteSpace(path)) return false;

        foreach (var rawSegment in path.Split('.'))
        {
            string segment = rawSegment.Trim();
            if (segment.Length == 0) return false;

            int bracket = segment.IndexOf('[');
            string name = bracket >= 0 ? segment[..bracket] : segment;
            int index = -1;
            if (bracket >= 0)
            {
                if (!segment.EndsWith("]", StringComparison.Ordinal)) return false;
                string idx = segment[(bracket + 1)..^1];
                if (!int.TryParse(idx, out index) || index < 0) return false;
            }

            if (name.Length > 0)
            {
                if (value.ValueKind != JsonValueKind.Object) return false;
                JsonElement found = default;
                bool hit = false;
                foreach (var prop in value.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        found = prop.Value;
                        hit = true;
                        break;
                    }
                }
                if (!hit) return false;
                value = found;
            }

            if (index >= 0)
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() <= index) return false;
                value = value[index];
            }
        }
        return true;
    }

    private static string Expand(string template, IReadOnlyDictionary<string, string> credentials)
    {
        if (string.IsNullOrEmpty(template)) return template;
        string result = template;
        foreach (var kv in credentials)
        {
            result = result.Replace("{" + kv.Key + "}", kv.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    private static string Trim(string text, int max) =>
        string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max] + "…");

}
