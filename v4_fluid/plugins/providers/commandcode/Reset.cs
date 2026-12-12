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

using System.Threading;
using static CCMonitor.V4.Prototype.Services.Providers.ProviderPluginEngine;
public sealed partial class ProviderAdapter
{
    private static readonly HttpClient Http=new(new HttpClientHandler{UseCookies=false,AllowAutoRedirect=false});
    private static readonly object CcSubscriptionGate = new();
    private static string CcSubscriptionFingerprint = string.Empty;
    private static long CcMonthlyResetMs;
    private static DateTime CcSubscriptionAt = DateTime.MinValue;

    /// <summary>
    /// CommandCode 的 monthly 额度只在 credits 里给剩余金额，没有 reset 字段；
    /// 月度周期结束时间来自 GET /alpha/billing/subscriptions 的
    /// data.currentPeriodEnd。该接口变化很慢，按 token 缓存 10 分钟，
    /// 失败时静默保留原来的无倒计时状态，不影响主额度查询。
    /// </summary>
    private static async Task ApplyCommandCodeMonthlyResetAsync(
        List<WindowSnapshot> windows, IReadOnlyDictionary<string, string> credentials, CancellationToken ct)
    {
        int index = windows.FindIndex(w =>
            w.Level.Equals("monthly", StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;

        string token = credentials.GetValueOrDefault("apiKey") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token))
            token = TryReadCommandCodeKey() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(token)) return;

        long resetMs = await ReadCommandCodeMonthlyResetAsync(token.Trim(), ct).ConfigureAwait(false);
        if (resetMs <= 0) return;

        var current = windows[index];
        if (current.ResetMs == resetMs) return;
        windows[index] = new WindowSnapshot
        {
            Level = current.Level,
            UsedPercent = current.UsedPercent,
            ShowUsed = current.ShowUsed,
            ResetMs = resetMs,
            Extra = current.Extra,
        };
    }

    private static async Task<long> ReadCommandCodeMonthlyResetAsync(string token, CancellationToken ct)
    {
        string fingerprint=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        lock (CcSubscriptionGate)
        {
            if (CcSubscriptionFingerprint == fingerprint
                && (DateTime.UtcNow - CcSubscriptionAt).TotalMinutes < 10)
            {
                return CcMonthlyResetMs;
            }
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://api.commandcode.ai/alpha/billing/subscriptions");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await Http.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return 0;

            string body = await response.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            long resetMs = ExtractCommandCodePeriodEnd(doc.RootElement);
            if (resetMs <= 0) return 0;

            lock (CcSubscriptionGate)
            {
                CcSubscriptionFingerprint = fingerprint;
                CcMonthlyResetMs = resetMs;
                CcSubscriptionAt = DateTime.UtcNow;
            }
            return resetMs;
        }
        catch
        {
            return 0;
        }
    }

    private static long ExtractCommandCodePeriodEnd(JsonElement root)
    {
        if (TryGet(root, "data.currentPeriodEnd", out var endNode))
            return ParseReset(endNode);

        // 兼容 subscriptions 返回数组的形态，取活动订阅里最晚的周期结束时间。
        if (!TryGet(root, "data", out var data) || data.ValueKind != JsonValueKind.Array)
            return 0;

        long best = 0;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (TryGet(item, "status", out var status)
                && status.ValueKind == JsonValueKind.String
                && !string.Equals(status.GetString(), "active", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (TryGet(item, "currentPeriodEnd", out var end))
            {
                long value = ParseReset(end);
                if (value > best) best = value;
            }
        }
        return best;
    }


    /// <summary>CommandCode CLI key locations, used when the account has no explicit key.</summary>
    private static string? TryReadCommandCodeKey()
    {

        string? env = Environment.GetEnvironmentVariable("COMMAND_CODE_API_KEY");
        if (string.IsNullOrWhiteSpace(env)) env = Environment.GetEnvironmentVariable("COMMANDCODE_API_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".commandcode", "auth.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (TryGet(doc.RootElement, "apiKey", out var node) && node.ValueKind == JsonValueKind.String)
            {
                return node.GetString();
            }
        }
        catch (Exception) {return null;}
        return null;
    }
}
