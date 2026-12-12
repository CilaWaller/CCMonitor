using System.Net;
using System.Net.Http;
using System.Text.Json;
using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services.Net;

/// <summary>一次 IP 归属查询的结果。字段为空表示这一项没查到。</summary>
public sealed record IpGeoInfo
{
    public string Ip { get; init; } = string.Empty;
    public string CountryCode { get; init; } = string.Empty;
    public string CountryName { get; init; } = string.Empty;
    public string City { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public DateTimeOffset UpdatedUtc { get; init; }
    public string LastError { get; init; } = string.Empty;

    public bool HasData => Ip.Length > 0 || CountryCode.Length > 0;
}

/// <summary>
/// 当前出口 IP 的国家/地区识别。
///
/// 设计约束（任务栏每 2 s 重绘一次，绝不能被网络拖住）：
/// 1. <see cref="Current"/> 只读内存缓存，永不发起网络请求；
/// 2. <see cref="KickIfStale"/> 命中过期时间才在后台开一次查询，用 CAS 去重，
///    多个线程同时调用也只会有一个请求在飞；
/// 3. 成功结果落盘到 %APPDATA%\CCMonitor\ip-geo.json，下次启动先显示上次的
///    国旗，断网/换网络时不会闪成空白；
/// 4. 多家接口顺序回退（ip.sb → ipapi.co → ipinfo.io → Cloudflare trace），
///    国内网络下任意一家可达就能出结果。
/// </summary>
public static class IpGeoService
{
    // 这几家接口都会按 UA 拦「非浏览器」请求（ip.sb / ipapi.co 直接 403），
    // 用常见浏览器 UA 只是为了让公开查询接口正常工作，不涉及任何伪造登录态。
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    /// <summary>拿到国内出口后再等境外结果的宽限期；超时就先用国内的。</summary>
    private static readonly TimeSpan ForeignGrace = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(2);

    public static TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(10);

    private static readonly object Sync = new();
    private static readonly HttpClient Http = CreateClient();
    private static IpGeoInfo _current = new();
    private static bool _loaded;
    private static int _busy;
    private static DateTimeOffset _nextAttemptUtc = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastAttemptUtc = DateTimeOffset.MinValue;

    /// <summary>结果更新（成功或失败）时触发；可能在后台线程，调用方自己切 UI 线程。</summary>
    public static event Action<IpGeoInfo>? Updated;

    public static string CachePath => Path.Combine(UiSettings.ConfigDir, "ip-geo.json");

    /// <summary>
    /// 受限令牌（安装器提权、受管沙箱、低完整性进程）写不了 Roaming，
    /// 与 UiSettings 一样退回 LocalAppData，保证国旗下次启动还在，
    /// 而不是每次开机都从地球图标重新查一遍。
    /// </summary>
    private static string LocalCachePath => Path.Combine(UiSettings.LocalConfigDir, "ip-geo.json");

    private static IEnumerable<string> CacheCandidates()
    {
        yield return CachePath;
        yield return LocalCachePath;
    }

    /// <summary>内存缓存，不做任何网络 IO。</summary>
    public static IpGeoInfo Current
    {
        get
        {
            EnsureLoaded();
            lock (Sync) return _current;
        }
    }

    /// <summary>距离上次成功更新多久。</summary>
    public static TimeSpan Age
    {
        get
        {
            var info = Current;
            return info.UpdatedUtc == default ? TimeSpan.MaxValue : DateTimeOffset.UtcNow - info.UpdatedUtc;
        }
    }

    /// <summary>过期就在后台刷新；已经有请求在飞时直接返回。</summary>
    public static void KickIfStale(bool force = false)
    {
        if (App.UiSmokeProfile is not null) return;
        EnsureLoaded();
        if (!force && Age < RefreshInterval) return;
        if (!force && DateTimeOffset.UtcNow < _nextAttemptUtc) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Program.Log("IpGeoService.Kick", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }

    /// <summary>设置页「刷新」按钮：等结果返回，失败也能拿到上一次的有效值。</summary>
    public static async Task<IpGeoInfo> RefreshAsync(bool force = true)
    {
        if (App.UiSmokeProfile is not null) return Current;
        EnsureLoaded();
        if (Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            try
            {
                await RefreshCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Program.Log("IpGeoService.Refresh", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }
        else
        {
            // 已经有一个请求在飞：等它收尾，最多 8 s，别把按钮卡死。
            for (int i = 0; i < 80 && Volatile.Read(ref _busy) == 1; i++)
                await Task.Delay(100).ConfigureAwait(false);
        }
        return Current;
    }

    private static async Task RefreshCoreAsync()
    {
        _lastAttemptUtc = DateTimeOffset.UtcNow;

        try
        {
            // 国内结果先发一版让旗子立刻有内容；境外结果回来会再覆盖一次。
            var result = await QueryAsync(info =>
            {
                lock (Sync) _current = info;
                Raise(info);
            }).ConfigureAwait(false);
            if (result is null)
            {
                MarkFailure("所有 IP 归属接口都不可达");
                return;
            }

            lock (Sync) _current = result;
            _nextAttemptUtc = DateTimeOffset.MinValue;
            Save(result);
            Raise(result);
            // 一行诊断：出问题时（比如只拿到机构机房 IP）能直接在日志里看是谁答的。
            Program.Log($"IpGeoService: {result.Source} ip={result.Ip} code={result.CountryCode} city={result.City}");
        }
        catch (Exception ex)
        {
            MarkFailure(ex.Message);
            Program.Log("IpGeoService.Query", ex);
        }
    }

    private static void MarkFailure(string message)
    {
        _nextAttemptUtc = DateTimeOffset.UtcNow + RetryAfterFailure;
        IpGeoInfo snapshot;
        lock (Sync)
        {
            // 失败不清空上一次的成功结果：国旗宁可是「上次的国家」，
            // 也不要每 2 分钟在全球旗和空图之间闪。
            snapshot = _current with { LastError = message };
            _current = snapshot;
        }
        Raise(snapshot);
    }

    private static void Raise(IpGeoInfo info)
    {
        try { Updated?.Invoke(info); } catch { /* 订阅方异常不能影响网络线程 */ }
    }

    /// <summary>
    /// 多家接口**并发**查询。取用顺序：**境外/代理出口优先**，全都只有国内出口时
    /// 才用国内那条（本机常常是「境外 HTTPS 走代理、国内站点直连」，两条出口的
    /// 归属国家不一样，用户要的是代理那条）。
    /// 国内结果先一步发出去，界面立刻有旗，再最多等 <see cref="ForeignGrace"/>
    /// 看有没有境外结果顶上来。
    /// </summary>
    private static async Task<IpGeoInfo?> QueryAsync(Action<IpGeoInfo>? interim = null)
    {
        using var cts = new CancellationTokenSource(RequestTimeout);
        var pending = Endpoints
            .Select(endpoint => FetchAsync(endpoint, cts.Token))
            .ToList();

        IpGeoInfo? fallback = null;   // 有 IP 但没有国家码
        IpGeoInfo? domestic = null;   // 国内出口（CN）
        bool published = false;
        var started = DateTimeOffset.UtcNow;

        while (pending.Count > 0)
        {
            var next = Task.WhenAny(pending);
            if (published)
            {
                var remaining = ForeignGrace - (DateTimeOffset.UtcNow - started);
                if (remaining <= TimeSpan.Zero) break;
                // 宽限期内等下一个结果；等不到就收工用国内的。
                if (await Task.WhenAny(next, Task.Delay(remaining)).ConfigureAwait(false) != next)
                    break;
            }

            var finished = await next.ConfigureAwait(false);
            pending.Remove(finished);
            var info = await finished.ConfigureAwait(false);
            if (info is null) continue;

            if (string.IsNullOrWhiteSpace(info.CountryCode))
            {
                fallback ??= info;
                continue;
            }

            if (IsOverseas(info.CountryCode))
            {
                cts.Cancel();
                return info;
            }

            domestic ??= info;
            if (!published)
            {
                published = true;
                interim?.Invoke(info);
            }
        }

        cts.Cancel();
        return domestic ?? fallback;
    }

    /// <summary>除中国（CN）以外的国家/地区都算「境外出口」。</summary>
    private static bool IsOverseas(string? code) =>
        !string.IsNullOrWhiteSpace(code)
        && !string.Equals(code, "CN", StringComparison.OrdinalIgnoreCase);

    private static async Task<IpGeoInfo?> FetchAsync(Endpoint endpoint, CancellationToken token)
    {
        try
        {
            using var response = await Http.GetAsync(endpoint.Url, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var info = endpoint.Parse(body);
            if (info is null || !info.HasData) return null;

            return Normalize(info) with
            {
                Source = endpoint.Name,
                UpdatedUtc = DateTimeOffset.UtcNow,
                LastError = string.Empty,
            };
        }
        catch (Exception ex)
        {
            // 并发查询里「慢」是常态，取消不算错误，只有真正的失败才记日志。
            if (ex is not OperationCanceledException) Program.Log($"IpGeoService.{endpoint.Name}", ex);
            return null;
        }
    }

    private static IpGeoInfo Normalize(IpGeoInfo info)
    {
        var code = FlagKit.Normalize(info.CountryCode);
        // 只给中文国名的接口（myip.ipip.net）没有国家码，用中文名反查一次。
        if (code.Length == 0 && !string.IsNullOrWhiteSpace(info.CountryName))
            code = CountryNames.CodeFromName(info.CountryName);
        // 中文界面优先用内置中文名（United States → 美国），
        // 未收录的国家才退回接口给的英文名。
        var name = CountryNames.Lookup(code)
                   ?? (string.IsNullOrWhiteSpace(info.CountryName) ? code : info.CountryName.Trim());
        return info with
        {
            Ip = info.Ip.Trim(),
            CountryCode = code,
            CountryName = name,
            City = info.City.Trim(),
        };
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        return client;
    }

    private sealed record Endpoint(string Name, string Url, Func<string, IpGeoInfo?> Parse);

    private static readonly Endpoint[] Endpoints =
    {
        new("ip.sb", "https://api.ip.sb/geoip", body => ParseJson(body, "ip", "country_code", "country", "city")),
        new("ipapi.co", "https://ipapi.co/json/", body => ParseJson(body, "ip", "country_code", "country_name", "city")),
        new("ipinfo.io", "https://ipinfo.io/json", body => ParseJson(body, "ip", "country", "country", "city")),
        new("cloudflare", "https://www.cloudflare.com/cdn-cgi/trace", ParseTrace),
        // 国内可达性最好的两家放最后，但仍然并发：谁先回谁赢。
        new("ip-api", "http://ip-api.com/json/?lang=zh-CN", body => ParseJson(body, "query", "countryCode", "country", "city")),
        new("ipip", "https://myip.ipip.net", ParseIpip),
    };

    private static IpGeoInfo? ParseJson(string body, string ipKey, string codeKey, string nameKey, string cityKey)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        return new IpGeoInfo
        {
            Ip = Str(root, ipKey),
            CountryCode = Str(root, codeKey),
            CountryName = Str(root, nameKey),
            City = Str(root, cityKey),
        };
    }

    private static string Str(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            return property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Number => property.Value.ToString(),
                _ => string.Empty,
            };
        }
        return string.Empty;
    }

    /// <summary>Cloudflare trace 是 key=value 纯文本：ip= / loc= / colo=。</summary>
    private static IpGeoInfo? ParseTrace(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in body.Split('\n'))
        {
            int index = line.IndexOf('=');
            if (index <= 0) continue;
            map[line[..index].Trim()] = line[(index + 1)..].Trim();
        }
        if (!map.TryGetValue("ip", out var ip) || string.IsNullOrWhiteSpace(ip)) return null;
        map.TryGetValue("loc", out var loc);
        return new IpGeoInfo { Ip = ip, CountryCode = loc ?? string.Empty };
    }

    /// <summary>
    /// myip.ipip.net 返回一行中文：
    /// <c>当前 IP：1.2.3.4  来自于：中国 北京 联通</c>
    /// 只有国家名没有国家码，用内置反向表映射回 alpha-2。
    /// </summary>
    private static IpGeoInfo? ParseIpip(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var text = body.Trim();

        string ip = string.Empty;
        int ipAt = text.IndexOf("IP", StringComparison.OrdinalIgnoreCase);
        if (ipAt >= 0)
        {
            int i = ipAt + 2;
            while (i < text.Length && (text[i] == '：' || text[i] == ':' || text[i] == ' ')) i++;
            int start = i;
            while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.' || text[i] == ':')) i++;
            ip = text[start..i];
        }
        if (ip.Length == 0) return null;

        string country = string.Empty;
        string city = string.Empty;
        int fromAt = text.IndexOf("来自于", StringComparison.Ordinal);
        if (fromAt >= 0)
        {
            int i = fromAt + 3;
            while (i < text.Length && (text[i] == '：' || text[i] == ':' || text[i] == ' ')) i++;
            var tail = text[i..].Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (tail.Length > 0) country = tail[0];
            if (tail.Length > 1) city = string.Join(" ", tail.Skip(1));
        }

        var code = CountryNames.CodeFromName(country);
        return new IpGeoInfo
        {
            Ip = ip,
            CountryCode = code,
            CountryName = country,
            City = city,
        };
    }

    // ----------------------------- 落盘 -----------------------------

    private static void EnsureLoaded()
    {
        if (Volatile.Read(ref _loaded)) return;
        lock (Sync)
        {
            if (_loaded) return;
            _loaded = true;
            foreach (var candidate in CacheCandidates())
            {
                try
                {
                    var text = AtomicConfigFile.ReadAllText(candidate);
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement;
                    _current = new IpGeoInfo
                    {
                        Ip = Str(root, "ip"),
                        CountryCode = Str(root, "countryCode"),
                        CountryName = Str(root, "countryName"),
                        City = Str(root, "city"),
                        Source = Str(root, "source"),
                        UpdatedUtc = DateTimeOffset.TryParse(Str(root, "updatedUtc"), out var at) ? at : default,
                    };
                    return;
                }
                catch (Exception ex)
                {
                    Program.Log("IpGeoService.Load", ex);
                }
            }
        }
    }

    private static void Save(IpGeoInfo info)
    {
        try
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["ip"] = info.Ip,
                ["countryCode"] = info.CountryCode,
                ["countryName"] = info.CountryName,
                ["city"] = info.City,
                ["source"] = info.Source,
                ["updatedUtc"] = info.UpdatedUtc.ToString("O"),
            }, new JsonSerializerOptions { WriteIndented = true });

            foreach (var candidate in CacheCandidates())
            {
                if (AtomicConfigFile.TryWriteAllText(candidate, json, out _))
                    return;
            }
            // 两处都写不了（极端受限环境）才算失败：本次显示不受影响。
            Program.Log("IpGeoService.Save",
                new IOException("ip-geo.json 写入失败：Roaming 与 LocalAppData 均不可写"));
        }
        catch (Exception ex)
        {
            Program.Log("IpGeoService.Save", ex);
        }
    }
}

/// <summary>两位国家代码 → 中文名。只覆盖常用国家，其余回退英文名或代码本身。</summary>
public static class CountryNames
{
    private static readonly Dictionary<string, string> Zh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CN"] = "中国",
        ["HK"] = "中国香港",
        ["MO"] = "中国澳门",
        ["TW"] = "中国台湾",
        ["JP"] = "日本",
        ["KR"] = "韩国",
        ["SG"] = "新加坡",
        ["MY"] = "马来西亚",
        ["TH"] = "泰国",
        ["VN"] = "越南",
        ["PH"] = "菲律宾",
        ["ID"] = "印度尼西亚",
        ["IN"] = "印度",
        ["US"] = "美国",
        ["CA"] = "加拿大",
        ["GB"] = "英国",
        ["DE"] = "德国",
        ["FR"] = "法国",
        ["NL"] = "荷兰",
        ["IT"] = "意大利",
        ["ES"] = "西班牙",
        ["CH"] = "瑞士",
        ["AT"] = "奥地利",
        ["BE"] = "比利时",
        ["SE"] = "瑞典",
        ["NO"] = "挪威",
        ["DK"] = "丹麦",
        ["FI"] = "芬兰",
        ["PL"] = "波兰",
        ["RU"] = "俄罗斯",
        ["UA"] = "乌克兰",
        ["TR"] = "土耳其",
        ["AE"] = "阿联酋",
        ["SA"] = "沙特阿拉伯",
        ["AU"] = "澳大利亚",
        ["NZ"] = "新西兰",
        ["BR"] = "巴西",
        ["AR"] = "阿根廷",
        ["EU"] = "欧盟",
    };

    public static string Name(string? code)
    {
        var key = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (key.Length == 0) return "未知";
        return Zh.TryGetValue(key, out var name) ? name : key;
    }

    /// <summary>只查中文名，查不到返回 null（调用方决定回退到什么）。</summary>
    public static string? Lookup(string? code)
    {
        var key = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (key.Length == 0) return null;
        return Zh.TryGetValue(key, out var name) ? name : null;
    }

    /// <summary>国家名 → alpha-2。中文、英文都认（ip-api 中文、ip.sb 英文都会走到）。</summary>
    public static string CodeFromName(string? name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length == 0) return string.Empty;
        // 只有「两个 ASCII 字母」才当国家码。早先按 Length==2 判断，
        // "中国""日本" 这种两字中文会被当成码原样返回，国旗就退化成地球。
        if (value.Length == 2 && char.IsAsciiLetter(value[0]) && char.IsAsciiLetter(value[1]))
            return value.ToUpperInvariant();

        foreach (var pair in Zh)
            if (string.Equals(pair.Value, value, StringComparison.OrdinalIgnoreCase))
                return pair.Key;
        foreach (var pair in En)
            if (string.Equals(pair.Value, value, StringComparison.OrdinalIgnoreCase))
                return pair.Key;
        return string.Empty;
    }

    private static readonly Dictionary<string, string> En = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CN"] = "China",
        ["HK"] = "Hong Kong",
        ["MO"] = "Macau",
        ["TW"] = "Taiwan",
        ["JP"] = "Japan",
        ["KR"] = "South Korea",
        ["SG"] = "Singapore",
        ["MY"] = "Malaysia",
        ["TH"] = "Thailand",
        ["VN"] = "Vietnam",
        ["PH"] = "Philippines",
        ["ID"] = "Indonesia",
        ["IN"] = "India",
        ["US"] = "United States",
        ["CA"] = "Canada",
        ["GB"] = "United Kingdom",
        ["DE"] = "Germany",
        ["FR"] = "France",
        ["NL"] = "Netherlands",
        ["IT"] = "Italy",
        ["ES"] = "Spain",
        ["CH"] = "Switzerland",
        ["AT"] = "Austria",
        ["BE"] = "Belgium",
        ["SE"] = "Sweden",
        ["NO"] = "Norway",
        ["DK"] = "Denmark",
        ["FI"] = "Finland",
        ["PL"] = "Poland",
        ["RU"] = "Russia",
        ["UA"] = "Ukraine",
        ["TR"] = "Turkey",
        ["AE"] = "United Arab Emirates",
        ["SA"] = "Saudi Arabia",
        ["AU"] = "Australia",
        ["NZ"] = "New Zealand",
        ["BR"] = "Brazil",
        ["AR"] = "Argentina",
        ["EU"] = "European Union",
    };
}
