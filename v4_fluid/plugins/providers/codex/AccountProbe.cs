using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using CCMonitor.V4.Prototype.Services;
using static CCMonitor.V4.Prototype.Services.CodexAutoProbe;

public sealed class AccountProbe : IAccountProbe
{
    private const int SourceAuthJson=1,SourceEnv=2;
    private const long MaxFileBytes = 1024 * 1024;   // C 版 PROBE_MAX_FILE

    /// <summary>默认 auth.json 路径：%USERPROFILE%\.codex\auth.json</summary>
    public string DefaultAuthPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex",
            "auth.json");

    /// <summary>
    /// 执行一次自动探测。<paramref name="authPath"/> 为空时用默认路径；
    /// <paramref name="useEnv"/> 表示 auth.json 无果时是否回退到环境变量。
    /// </summary>
    public ProbeResult Probe(string? authPath = null, bool useEnv = true)
    {
        var checkedSources = new List<string>();
        var path = string.IsNullOrWhiteSpace(authPath) ? DefaultAuthPath : authPath!;
        checkedSources.Add(path);

        var hit = TryFromAuthJson(path);
        if (hit is not null) return new ProbeResult(true, hit, checkedSources);

        if (useEnv)
        {
            checkedSources.Add("环境变量 OPENAI_API_KEY");
            var envHit = TryFromEnvironment();
            if (envHit is not null) return new ProbeResult(true, envHit, checkedSources);
        }

        return new ProbeResult(false, null, checkedSources);
    }

    private static Hit? TryFromAuthJson(string path)
    {
        string text;
        try
        {
            if (!File.Exists(path)) return null;
            // 三个共享标志全开：CLI 可能正在重写该文件
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > MaxFileBytes) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(text)) return null;

        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch { return null; }
        if (root is not JsonObject obj) return null;

        var mode = (obj["auth_mode"] as JsonValue)?.TryGetValue<string>(out var m) == true ? m : null;
        var tokens = obj["tokens"] as JsonObject;

        // 老版本文件没有 auth_mode，`tokens` 的存在才是真实信号
        var isChatGpt = string.Equals(mode, "chatgpt", StringComparison.OrdinalIgnoreCase)
                        || (mode is null && tokens is not null);

        if (isChatGpt)
        {
            var access = Str(tokens, "access_token");
            if (string.IsNullOrEmpty(access)) return null;

            var accountId = Str(tokens, "account_id");
            var idToken = Str(tokens, "id_token");

            var (plan, expiry, account) = ReadTokenMeta(idToken, access);

            return new Hit(
                Name: "ChatGPT（Codex CLI）",
                Url: "https://chatgpt.com/backend-api",
                Key: access!,
                Hint: "Codex CLI 登录态（auth_mode=chatgpt）",
                Source: SourceAuthJson,
                SourcePath: path,
                Plan: plan,
                Expiry: expiry,
                // tokens.account_id 比 JWT claim 更适合展示
                Account: string.IsNullOrEmpty(accountId) ? account : accountId!);
        }

        // auth_mode=apikey：凭据是顶层 OPENAI_API_KEY
        var apiKey = Str(obj, "OPENAI_API_KEY");
        if (string.IsNullOrEmpty(apiKey))
        {
            // 有些版本把 key 放在 tokens 之外但在其它键名下，保持严格：找不到就交给环境变量
            return null;
        }

        return new Hit(
            Name: "OpenAI API",
            Url: "https://api.openai.com/v1",
            Key: apiKey!,
            Hint: "auth.json 中的 API Key（auth_mode=apikey）",
            Source: SourceAuthJson,
            SourcePath: path,
            Plan: string.Empty,
            Expiry: string.Empty,
            Account: string.Empty);
    }

    private static Hit? TryFromEnvironment()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) return null;

        var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";

        return new Hit(
            Name: "OpenAI API",
            Url: baseUrl!,
            Key: key!,
            Hint: "环境变量 OPENAI_API_KEY",
            Source: SourceEnv,
            SourcePath: string.Empty,
            Plan: string.Empty,
            Expiry: string.Empty,
            Account: string.Empty);
    }

    /// <summary>
    /// 从 JWT 提取 plan / exp / account。
    ///
    /// access_token 优先用于取 exp：它才是被保存、被用于鉴权的值，其过期时间决定保存的 key 是否还有效；
    /// id_token 只活约一小时，用户看到时通常已过期，用它标注会让每次探测都显示「已过期」。
    /// 但 plan 与展示用邮箱只在 id_token 里，所以两者分开取。
    /// </summary>
    private static (string Plan, string Expiry, string Account) ReadTokenMeta(string? idToken, string? accessToken)
    {
        var plan = string.Empty;
        var expiry = string.Empty;
        var account = string.Empty;

        foreach (var (token, isIdToken) in new[] { (accessToken, false), (idToken, true) })
        {
            if (string.IsNullOrEmpty(token)) continue;
            var payload = DecodeJwtPayload(token!);
            if (payload is null) continue;

            if (expiry.Length == 0)
            {
                if (payload["exp"] is JsonValue ev && ev.TryGetValue<long>(out var exp) && exp > 0)
                {
                    expiry = DateTimeOffset.FromUnixTimeSeconds(exp).ToString("yyyy-MM-dd");
                }
            }

            if (isIdToken)
            {
                if (payload["https://api.openai.com/auth"] is JsonObject auth)
                {
                    plan = Str(auth, "chatgpt_plan_type") ?? plan;
                }
                account = Str(payload, "email") ?? account;
            }
        }

        return (plan, expiry, account);
    }

    /// <summary>
    /// 把 chatgpt_plan_type 归一成可读档位。
    ///
    /// Codex 的额度窗口随订阅档位不同：Plus 只有 5 小时 + 周两个窗口，
    /// Pro 还有额外的月度/更高额度窗口。UI 需要知道档位才能解释
    /// "为什么只有 2 个数字"或"为什么有 3 个数字"。
    /// </summary>
    public static string PlanLabel(string? planType)
    {
        if (string.IsNullOrWhiteSpace(planType)) return string.Empty;
        return planType.Trim().ToLowerInvariant() switch
        {
            "plus" => "Plus",
            "pro" => "Pro",
            "team" => "Team",
            "enterprise" => "Enterprise",
            "free" => "Free",
            _ => planType.Trim(),   // 未知档位原样透出，别瞎猜
        };
    }

    /// <summary>该档位预期有几个额度窗口（用于判断"数据是否齐"）。</summary>
    public static int ExpectedWindowCount(string? planType)
    {
        if (string.IsNullOrWhiteSpace(planType)) return 0;
        return planType.Trim().ToLowerInvariant() switch
        {
            "plus" => 2,
            "pro" => 3,
            "team" => 2,
            "enterprise" => 2,
            "free" => 1,
            _ => 0,
        };
    }

    /// <summary>解出 JWT 的 payload（中间段）。base64url，去 padding。</summary>
    private static JsonObject? DecodeJwtPayload(string token)
    {
        var first = token.IndexOf('.');
        if (first < 0) return null;
        var second = token.IndexOf('.', first + 1);
        if (second < 0) return null;

        var segment = token.Substring(first + 1, second - first - 1);
        if (segment.Length == 0) return null;

        var b64 = segment.Replace('-', '+').Replace('_', '/');
        switch (b64.Length % 4)
        {
            case 2: b64 += "=="; break;
            case 3: b64 += "="; break;
            case 1: return null;   // 非法长度
        }

        try
        {
            var bytes = Convert.FromBase64String(b64);
            var json = Encoding.UTF8.GetString(bytes);
            return JsonNode.Parse(json) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static string? Str(JsonObject? obj, string key)
    {
        if (obj is null) return null;
        if (obj[key] is not JsonValue v) return null;
        return v.TryGetValue<string>(out var s) ? s : null;
    }
}
