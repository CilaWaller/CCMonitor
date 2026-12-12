using System.Runtime.InteropServices;
using CCMonitor.V4.Prototype.Services.Providers;

namespace CCMonitor.V4.Prototype.Services.Core;

public sealed class CoreQueryService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string Slug, string DefaultName)> _kindCache = new();

    public Models.OverviewSnapshot GetOverview()
    {
        lock (CoreRuntime.Sync) return ReadOverview();
    }

    private Models.OverviewSnapshot ReadOverview()
    {
        var core = CoreRuntime.Core;
        if (core == IntPtr.Zero || !CoreRuntime.IsAvailable)
        {
            return new Models.OverviewSnapshot
            {
                RefreshedAt = DateTime.Now,
                Error = CoreRuntime.InitError ?? "core 未初始化",
                Providers = Array.Empty<Models.ProviderCardSnapshot>(),
            };
        }

        try
        {
            int rc = NativeCore.ccm_provider_count(core, out nuint count);
            if (rc != NativeCore.CCM_OK)
            {
                return new Models.OverviewSnapshot
                {
                    RefreshedAt = DateTime.Now,
                    Error = $"ccm_provider_count: {NativeCore.ResultName(rc)}",
                    Providers = Array.Empty<Models.ProviderCardSnapshot>(),
                };
            }

            if (count == 0)
            {
                return new Models.OverviewSnapshot
                {
                    RefreshedAt = DateTime.Now,
                    Providers = Array.Empty<Models.ProviderCardSnapshot>(),
                };
            }

            var snapshots = FetchOverviewSnapshots(core, count);
            var cards = new List<Models.ProviderCardSnapshot>((int)count);

            for (nuint i = 0; i < count; i++)
            {
                var info = NativeCore.ccm_provider_info_v1.Create();
                rc = NativeCore.ccm_provider_get(core, i, ref info);
                if (rc != NativeCore.CCM_OK)
                {
                    cards.Add(new Models.ProviderCardSnapshot
                    {
                        Id = $"?{i}",
                        Name = $"供应商 #{i + 1}",
                        Status = NativeCore.CCM_ERR_INTERNAL,
                        Error = $"ccm_provider_get: {NativeCore.ResultName(rc)}",
                    });
                    continue;
                }

                string id = NativeCore.BytesToUtf8(info.id);
                string name = NativeCore.BytesToUtf8(info.name);
                var kind = info.kind;
                if (!ProviderKindSpec.IsVisible(kind)) continue;
                bool enabled = info.enabled != 0;
                var kindInfo = GetKindInfo(kind);

                NativeCore.ccm_provider_snapshot_v1? snap = null;
                if (snapshots != null)
                {
                    for (int s = 0; s < snapshots.Length; s++)
                    {
                        var sid = NativeCore.BytesToUtf8(snapshots[s].id);
                        if (string.Equals(sid, id, StringComparison.OrdinalIgnoreCase))
                        {
                            snap = snapshots[s];
                            break;
                        }
                    }
                }

                var windows = new List<Models.WindowSnapshot>();
                int status = snapshots is null ? 1 : -1;
                string error = snapshots is null ? "额度快照读取失败" : string.Empty;
                if (snap.HasValue)
                {
                    var sv = snap.Value;
                    status = sv.status;
                    error = NativeCore.BytesToUtf8(sv.error);
                    int wc = Math.Clamp(sv.window_count, 0, 8);
                    for (int w = 0; w < wc; w++)
                    {
                        var win = sv.windows[w];
                        windows.Add(new Models.WindowSnapshot
                        {
                            Level = NativeCore.BytesToUtf8(win.level),
                            UsedPercent = win.used_percent,
                            ResetMs = win.reset_ms,
                            Extra = NativeCore.BytesToUtf8(win.extra),
                        });
                    }
                }

                cards.Add(new Models.ProviderCardSnapshot
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(name) ? (kindInfo.DefaultName.Length > 0 ? kindInfo.DefaultName : id) : name,
                    Kind = kind,
                    KindSlug = kindInfo.Slug,
                    KindName = kindInfo.DefaultName,
                    DisplayType = ProviderDisplayTypeCatalog.ForKind(kind),
                    Enabled = enabled,
                    HasCredentials = info.has_credentials != 0,
                    Status = status,
                    Error = error,
                    Windows = windows,
                });
            }

            return new Models.OverviewSnapshot
            {
                RefreshedAt = DateTime.Now,
                Error = snapshots is null ? "额度快照读取失败" : null,
                Providers = cards,
            };
        }
        catch (Exception ex)
        {
            Program.Log("CoreQueryService.GetOverview", ex);
            return new Models.OverviewSnapshot
            {
                RefreshedAt = DateTime.Now,
                Error = ex.Message,
                Providers = Array.Empty<Models.ProviderCardSnapshot>(),
            };
        }
    }

    public int RefreshAll(bool force)
    {
        var core = CoreRuntime.Core;
        if (core == IntPtr.Zero) return NativeCore.CCM_ERR_STATE;
        try
        {
            return CoreRuntime.RefreshAll(force);
        }
        catch (Exception ex)
        {
            Program.Log("CoreQueryService.RefreshAll", ex);
            return NativeCore.CCM_ERR_INTERNAL;
        }
    }

    public void PollEvents()
    {
        lock (CoreRuntime.Sync) DrainEvents();
    }

    private static void DrainEvents()
    {
        var core = CoreRuntime.Core;
        if (core == IntPtr.Zero) return;
        try
        {
            for (int i = 0; i < 32; i++)
            {
                var ev = NativeCore.ccm_event_v1.Create();
                int rc = NativeCore.ccm_query_poll_event(core, ref ev, 0);
                if (rc != NativeCore.CCM_OK || ev.type == NativeCore.CCM_EVENT_NONE)
                    break;
            }
        }
        catch (Exception ex)
        {
            Program.Log("CoreQueryService.PollEvents", ex);
        }
    }

    private NativeCore.ccm_provider_snapshot_v1[]? FetchOverviewSnapshots(IntPtr core, nuint expectedCount)
    {
        nuint cap = expectedCount;
        if (cap == 0) cap = 8;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var arr = new NativeCore.ccm_provider_snapshot_v1[(int)cap];
            for (int i = 0; i < arr.Length; i++) arr[i] = NativeCore.ccm_provider_snapshot_v1.Create();

            int rc = NativeCore.ccm_query_get_overview(core, arr, cap, out nuint outCount);
            if (rc == NativeCore.CCM_OK)
            {
                if (outCount == 0) return Array.Empty<NativeCore.ccm_provider_snapshot_v1>();
                nuint n = outCount < cap ? outCount : cap;
                if (n == (nuint)arr.Length) return arr;
                var trimmed = new NativeCore.ccm_provider_snapshot_v1[(int)n];
                Array.Copy(arr, trimmed, (int)n);
                return trimmed;
            }

            if (rc == NativeCore.CCM_ERR_BUFFER_TOO_SMALL && outCount > cap)
            {
                cap = outCount;
                continue;
            }

            Program.Log($"CoreQueryService.FetchOverviewSnapshots rc={NativeCore.ResultName(rc)} outCount={outCount}");
            return null;
        }
        return null;
    }

    private (string Slug, string DefaultName) GetKindInfo(int kind)
    {
        if (_kindCache.TryGetValue(kind, out var cached)) return cached;
        var core = CoreRuntime.Core;
        if (core == IntPtr.Zero) return ("", "");

        try
        {
            var info = NativeCore.ccm_provider_kind_v1.Create();
            int rc = NativeCore.ccm_provider_kind_info(kind, ref info);
            if (rc == NativeCore.CCM_OK)
            {
                var value = (NativeCore.BytesToUtf8(info.slug), NativeCore.BytesToUtf8(info.default_name));
                _kindCache[kind] = value;
                return value;
            }
        }
        catch (Exception ex)
        {
            Program.Log("CoreQueryService.GetKindInfo", ex);
        }

        var fallback = kind switch
        {
            NativeCore.CCM_PROVIDER_KIND_VOLCENGINE => ("volcengine", "火山方舟"),
            NativeCore.CCM_PROVIDER_KIND_OPENCODE => ("opencode", "OpenCode Go"),
            NativeCore.CCM_PROVIDER_KIND_CODEX => ("codex", "Codex"),
            NativeCore.CCM_PROVIDER_KIND_DEEPSEEK => ("deepseek", "DeepSeek"),
            _ => ("unknown", "未知"),
        };
        _kindCache[kind] = fallback;
        return fallback;
    }
}

