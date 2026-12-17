using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using CCMonitor.V4.Prototype.Services.Config;
using CCMonitor.V4.Prototype.Services.Core;

namespace CCMonitor.V4.Prototype.Services.Net;

/// <summary>一个连通性测试目标：用户可改的名称、地址，以及是否显示到悬浮条。</summary>
public sealed class ConnectivityTarget
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public bool ShowInBar { get; set; } = true;
}

/// <summary>一次测试的结果：是否连通、往返毫秒、失败原因。</summary>
public sealed class ConnectivityResult
{
    public bool Ok { get; set; }
    public double LatencyMs { get; set; }
    public string Error { get; set; } = string.Empty;
    public DateTime At { get; set; }

    public string Text => Ok ? $"{LatencyMs:0} ms" : "不通";
}

/// <summary>connectivity.json 的形状：目标列表 + 自动测试开关与间隔。</summary>
public sealed class ConnectivityState
{
    public List<ConnectivityTarget> Targets { get; set; } = new();
    public bool AutoEnabled { get; set; }
    public int IntervalMinutes { get; set; } = 10;
}

/// <summary>
/// 本机到自定义目标地址的连通性 / 延迟测试。
/// 结果只保存在内存里，自动测试由主窗口每秒的调度泵驱动（<see cref="Tick"/>），
/// 配置写入 %APPDATA%\CCMonitor\connectivity.json。
/// </summary>
public static class ConnectivityService
{
    /// <summary>目标列表或开关变化（增删目标、显示到悬浮条、自动测试设置）。</summary>
    public static event EventHandler? Changed;

    /// <summary>有新的延迟结果。</summary>
    public static event EventHandler? Updated;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, ConnectivityResult> Results = new(StringComparer.Ordinal);
    private static ConnectivityState? _state;
    private static long _lastRunTick;
    private static int _running;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(6),
        AutomaticDecompression = DecompressionMethods.All,
        // 与主程序其它请求一致：走系统代理（境外目标依赖它）。
        Proxy = HttpClient.DefaultProxy,
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static readonly int[] Intervals = { 1, 5, 10, 30, 60 };

    public static string FilePath => Path.Combine(UiSettings.ConfigDir, "connectivity.json");

    public static bool IsTesting => Volatile.Read(ref _running) != 0;

    /// <summary>当前配置的只读副本；列表内容由 UI 线程修改。</summary>
    public static ConnectivityState State
    {
        get
        {
            lock (Sync)
            {
                EnsureLoadedLocked();
                return _state!;
            }
        }
    }

    /// <summary>给绘制线程用的目标快照，避免持有内部列表。</summary>
    public static IReadOnlyList<ConnectivityTarget> TargetsSnapshot()
    {
        lock (Sync)
        {
            EnsureLoadedLocked();
            return _state!.Targets
                .Select(t => new ConnectivityTarget { Id = t.Id, Name = t.Name, Url = t.Url, ShowInBar = t.ShowInBar })
                .ToList();
        }
    }

    public static bool TryGetResult(string id, out ConnectivityResult result)
    {
        lock (Sync)
        {
            if (Results.TryGetValue(id, out var value))
            {
                result = value;
                return true;
            }
        }
        result = null!;
        return false;
    }

    public static int NormalizeInterval(int minutes) => Intervals.Contains(minutes) ? minutes : 10;

    /// <summary>添加目标；返回空串表示成功，否则是给用户看的错误。</summary>
    public static string AddTarget(string name, string url)
    {
        name = (name ?? string.Empty).Trim();
        url = (url ?? string.Empty).Trim();
        if (name.Length == 0) return "请填写名称。";
        if (name.Length > 40) return "名称最多 40 个字符。";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "地址需要是 http:// 或 https:// 开头的完整 URL。";

        lock (Sync)
        {
            EnsureLoadedLocked();
            if (_state!.Targets.Any(t => string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase)))
                return "该地址已在列表中。";
            _state.Targets.Add(new ConnectivityTarget { Id = NewId(), Name = name, Url = url, ShowInBar = true });
            PersistLocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
        return string.Empty;
    }

    public static void RemoveTarget(string id)
    {
        lock (Sync)
        {
            EnsureLoadedLocked();
            if (_state!.Targets.RemoveAll(t => t.Id == id) == 0) return;
            Results.Remove(id);
            PersistLocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void SetShowInBar(string id, bool show)
    {
        lock (Sync)
        {
            EnsureLoadedLocked();
            var target = _state!.Targets.FirstOrDefault(t => t.Id == id);
            if (target is null || target.ShowInBar == show) return;
            target.ShowInBar = show;
            PersistLocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void SetAuto(bool enabled)
    {
        lock (Sync)
        {
            EnsureLoadedLocked();
            if (_state!.AutoEnabled == enabled) return;
            _state.AutoEnabled = enabled;
            PersistLocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void SetInterval(int minutes)
    {
        minutes = NormalizeInterval(minutes);
        lock (Sync)
        {
            EnsureLoadedLocked();
            if (_state!.IntervalMinutes == minutes) return;
            _state.IntervalMinutes = minutes;
            PersistLocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>主窗口每秒调用：到点且开启自动测试时，后台跑一轮。</summary>
    public static void Tick()
    {
        bool auto;
        int interval;
        lock (Sync)
        {
            EnsureLoadedLocked();
            auto = _state!.AutoEnabled;
            interval = _state.IntervalMinutes;
        }
        if (!auto || IsTesting) return;
        if (_lastRunTick != 0 && Environment.TickCount64 - _lastRunTick < interval * 60000L) return;
        _ = TestAllAsync();
    }

    /// <summary>测试全部目标；并发最多 4 个，结果逐个写入并通知订阅者。</summary>
    public static async Task TestAllAsync()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
        try
        {
            var targets = TargetsSnapshot();
            using var gate = new SemaphoreSlim(4);
            var jobs = targets.Select(async target =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var result = await TestAsync(target.Url).ConfigureAwait(false);
                    lock (Sync) Results[target.Id] = result;
                    Updated?.Invoke(null, EventArgs.Empty);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(jobs).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
            _lastRunTick = Environment.TickCount64;
        }
    }

    private static async Task<ConnectivityResult> TestAsync(string url)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("CCMonitor/4");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            watch.Stop();
            // 只要拿到 HTTP 响应就算连通：4xx/5xx 也说明链路和端口是通的。
            return new ConnectivityResult
            {
                Ok = true,
                LatencyMs = watch.Elapsed.TotalMilliseconds,
                At = DateTime.Now,
            };
        }
        catch (Exception ex)
        {
            watch.Stop();
            return new ConnectivityResult
            {
                Ok = false,
                LatencyMs = watch.Elapsed.TotalMilliseconds,
                Error = ex is TaskCanceledException or OperationCanceledException ? "超时" : ex.Message,
                At = DateTime.Now,
            };
        }
    }

    private static void EnsureLoadedLocked()
    {
        if (_state is not null) return;
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<ConnectivityState>(File.ReadAllText(FilePath));
                if (loaded is not null)
                {
                    loaded.Targets ??= new List<ConnectivityTarget>();
                    loaded.Targets.RemoveAll(t => t is null);
                    foreach (var target in loaded.Targets)
                    {
                        target.Name ??= string.Empty;
                        target.Url ??= string.Empty;
                        if (string.IsNullOrEmpty(target.Id)) target.Id = NewId();
                    }
                    loaded.IntervalMinutes = NormalizeInterval(loaded.IntervalMinutes);
                    _state = loaded;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Program.Log("ConnectivityService.Load", ex);
        }
        _state = Defaults();
        PersistLocked();
    }

    private static ConnectivityState Defaults() => new()
    {
        Targets = new List<ConnectivityTarget>
        {
            new() { Id = "google", Name = "谷歌", Url = "https://www.google.com", ShowInBar = true },
            new() { Id = "chatgpt", Name = "ChatGPT", Url = "https://chatgpt.com", ShowInBar = true },
        },
    };

    private static void PersistLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true });
            AtomicConfigFile.WriteAllText(FilePath, json);
        }
        catch (Exception ex)
        {
            Program.Log("ConnectivityService.Save", ex);
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];
}
