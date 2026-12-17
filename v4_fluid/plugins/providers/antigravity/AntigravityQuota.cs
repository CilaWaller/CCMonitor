using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Models;
using CCMonitor.V4.Prototype.Services.Providers;

/// <summary>
/// Shared Google Antigravity language_server client, used by both cards
/// (Gemini and Claude/GPT). Discovery and transport live here; each
/// ProviderAdapter only picks its quota group.
///
/// The daemon publishes its loopback port and CSRF token in
///   %USERPROFILE%\.gemini\antigravity\daemon\hub_&lt;httpPort&gt;.json
/// and answers the official Connect JSON endpoints
///   POST http://127.0.0.1:&lt;port&gt;/exa.language_server_pb.LanguageServerService/GetUserStatus
///   POST .../RetrieveUserQuotaSummary
/// with header x-codeium-csrf-token. Nothing leaves the machine.
/// </summary>
internal static class AntigravityQuota
{
    private const string Service = "exa.language_server_pb.LanguageServerService";
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseCookies = false,
        UseProxy = false,          // loopback only: a proxy would break 127.0.0.1
        AllowAutoRedirect = false,
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private sealed record Hub(int Port, string Token, DateTime WriteTime);

    private static string DaemonDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity", "daemon");

    /// <summary>
    /// Query both official RPCs and keep only the quota group selected by the
    /// account's `group` field ("gemini" by default, "claude" for the
    /// Claude/GPT pool). One add may create both accounts (manifest "cards").
    /// </summary>
    public static async Task<PluginQueryOutcome> QueryAsync(
        IReadOnlyDictionary<string, string> fields,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string group = (fields.GetValueOrDefault("group") ?? string.Empty).Trim();
        Func<string, bool> groupFilter = group.Equals("claude", StringComparison.OrdinalIgnoreCase)
            ? name => name.Contains("Claude", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("GPT", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("Codex", StringComparison.OrdinalIgnoreCase)
            : name => name.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
        string address = (fields.GetValueOrDefault("address") ?? string.Empty).Trim();
        string tokenOverride = (fields.GetValueOrDefault("token") ?? string.Empty).Trim();
        var hubs = CollectHubs();

        foreach (var hub in hubs)
        {
            ct.ThrowIfCancellationRequested();
            string baseUrl = $"http://127.0.0.1:{hub.Port}";
            if (address.Length > 0)
            {
                baseUrl = NormalizeAddress(address);
                if (!string.Equals(baseUrl, $"http://127.0.0.1:{hub.Port}",
                        StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            string token = tokenOverride.Length > 0 ? tokenOverride : hub.Token;
            if (token.Length == 0) continue;
            var outcome = await TryQueryAsync(baseUrl, token, groupFilter, ct).ConfigureAwait(false);
            if (outcome != null) return outcome;
        }

        if (hubs.Count == 0 && address.Length > 0 && tokenOverride.Length > 0)
        {
            var outcome = await TryQueryAsync(NormalizeAddress(address), tokenOverride, groupFilter, ct)
                .ConfigureAwait(false);
            if (outcome != null) return outcome;
        }

        return new() { Error = "未找到运行中的 Antigravity language server" };
    }

    private static string NormalizeAddress(string address)
    {
        if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return address.TrimEnd('/');
        return int.TryParse(address, out int port) && port > 0
            ? $"http://127.0.0.1:{port}"
            : $"http://{address}";
    }

    private static List<Hub> CollectHubs()
    {
        var list = new List<Hub>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(DaemonDir, "hub_*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    int pid = root.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number
                        ? p.GetInt32() : 0;
                    int port = root.TryGetProperty("httpPort", out var q) && q.ValueKind == JsonValueKind.Number
                        ? q.GetInt32() : 0;
                    string token = root.TryGetProperty("csrfToken", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString() ?? string.Empty : string.Empty;
                    if (port <= 0 || port > 65535 || !Alive(pid)) continue;
                    list.Add(new Hub(port, token, File.GetLastWriteTimeUtc(file)));
                }
                catch { /* skip unreadable/corrupt hub file */ }
            }
        }
        catch { /* daemon dir missing: no hubs */ }
        return list.OrderByDescending(h => h.WriteTime).ToList();
    }

    private static bool Alive(int pid)
    {
        if (pid <= 0) return false;
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    private static async Task<PluginQueryOutcome?> TryQueryAsync(
        string baseUrl, string token, Func<string, bool> groupFilter, CancellationToken ct)
    {
        try
        {
            using var user = await PostAsync(baseUrl, token, "GetUserStatus", "{}", ct)
                .ConfigureAwait(false);
            if (user == null) return null;
            using var quota = await PostAsync(baseUrl, token, "RetrieveUserQuotaSummary",
                "{\"forceRefresh\":false}", ct).ConfigureAwait(false);
            if (quota == null) return null;
            return Parse(user.RootElement, quota.RootElement, groupFilter);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static async Task<JsonDocument?> PostAsync(
        string baseUrl, string token, string method, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"{baseUrl}/{Service}/{method}");
        request.Headers.TryAddWithoutValidation("x-codeium-csrf-token", token);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));
        using var response = await Http.SendAsync(request, cts.Token).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        return JsonDocument.Parse(text);
    }

    private static PluginQueryOutcome Parse(
        JsonElement user, JsonElement quota, Func<string, bool> groupFilter)
    {
        string tier = string.Empty;
        if (user.TryGetProperty("userStatus", out var us) &&
            us.TryGetProperty("planStatus", out var ps) &&
            ps.TryGetProperty("planInfo", out var pi))
        {
            if (pi.TryGetProperty("planName", out var pn) && pn.ValueKind == JsonValueKind.String)
                tier = pn.GetString() ?? string.Empty;
            if (tier.Length == 0 && pi.TryGetProperty("teamsTier", out var tt) &&
                tt.ValueKind == JsonValueKind.String)
                tier = tt.GetString() ?? string.Empty;
        }

        var root = quota;
        if (root.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.Object)
            root = resp;
        if (!root.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return new() { Error = "额度响应中没有可用窗口" };

        var acc = new Dictionary<string, (double Min, long Reset)>();
        int matched = 0;
        foreach (var group in groups.EnumerateArray())
        {
            string groupName = group.TryGetProperty("displayName", out var dn) &&
                               dn.ValueKind == JsonValueKind.String
                ? dn.GetString() ?? string.Empty : string.Empty;
            if (!groupFilter(groupName)) continue;
            matched++;
            if (!group.TryGetProperty("buckets", out var buckets) ||
                buckets.ValueKind != JsonValueKind.Array) continue;
            foreach (var bucket in buckets.EnumerateArray())
            {
                string? window = bucket.TryGetProperty("window", out var w) &&
                                 w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                if (window is not ("5h" or "weekly")) continue;
                double frac = bucket.TryGetProperty("remainingFraction", out var fr) &&
                              fr.ValueKind == JsonValueKind.Number ? fr.GetDouble() : -1;
                if (frac < 0 || frac > 1) continue;
                long reset = 0;
                if (bucket.TryGetProperty("resetTime", out var rt) &&
                    rt.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(rt.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal, out var dto))
                    reset = dto.ToUnixTimeMilliseconds();
                if (!acc.TryGetValue(window, out var entry))
                    entry = (2.0, 0);
                // Reset time must belong to the bucket that owns the minimum:
                // pairing the worst percentage with another pool's reset date
                // would claim "50% left, resets in 21h" for a pool that
                // actually resets in 5 days.
                if (frac < entry.Min - 1e-12)
                {
                    entry.Min = frac;
                    entry.Reset = reset;
                }
                else if (Math.Abs(frac - entry.Min) <= 1e-12 && reset > 0 &&
                         (entry.Reset <= 0 || reset < entry.Reset))
                {
                    entry.Reset = reset;
                }
                acc[window] = entry;
            }
        }
        if (matched == 0) return new() { Error = "没有该配额分组（Antigravity 版本可能已更新）" };

        var windows = new List<WindowSnapshot>();
        foreach (var key in new[] { "5h", "weekly" })
        {
            if (!acc.TryGetValue(key, out var entry) || entry.Min > 1) continue;
            string extra = tier;
            windows.Add(new WindowSnapshot
            {
                Level = key,
                UsedPercent = (1 - entry.Min) * 100,
                ResetMs = entry.Reset,
                Extra = extra,
            });
        }
        return windows.Count == 0
            ? new() { Error = "额度响应中没有可用窗口" }
            : new() { Status = 0, Windows = windows };
    }
}
