#include "query.h"
#include "log.h"
#include "ccm_util.h"

#include <windows.h>
#include <process.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* The default TTL lives in query.h (CCM_QUERY_TTL_MS); the effective TTL is
 * derived from the configured refresh intervals (query_effective_ttl_ms). */

static ccm_config *g_cfg;
static HWND g_notify;
static CRITICAL_SECTION g_lock;
static bool g_inited;

/* Cache slots are keyed by instance id, not by array index.
 *
 * Indices are unstable in this schema: adding or deleting a subscription
 * shifts every later instance down one slot, so an index-keyed cache would
 * hand provider B the numbers provider A had just fetched. Each slot carries
 * the id it belongs to (the type lives in query.h) and an empty id means
 * "free". */
static ccm_cache_entry g_cache[CCM_PROVIDER_MAX];
/* Per-slot low-quota alert latch and in-flight guard, keyed the same way. */
static bool g_alerted[CCM_PROVIDER_MAX];
static bool g_inflight[CCM_PROVIDER_MAX];
/* Monotonic request generation (B26). A cache slot can be freed by
 * query_forget() and re-claimed for a different (or the same) id while an old
 * worker is still running. Matching only the id is not enough: an old request
 * for id X could return after a new request for id X and overwrite it. Each
 * accepted request gets a unique generation; a worker commits only while its
 * slot still carries that generation. */
static unsigned long g_gen_seq;
static unsigned long g_slot_gen[CCM_PROVIDER_MAX];

/* Worker argument: the cache slot to fill plus a deep copy of the instance's
 * config, taken on the UI thread at spawn time so UI-side mutations (settings
 * apply, add, delete) can never race with an in-flight query. The global
 * proxy setting is snapshotted the same way (strdup'd): workers only ever
 * touch their own clone, never the live ccm_config. */
typedef struct {
    int slot;
    unsigned long gen;         /* request generation; must match at commit */
    ccm_provider_cfg *cfg;
    char *proxy;               /* strdup'd global proxy; NULL = unset */
} query_arg;

static unsigned __stdcall worker_provider(void *argp);

void query_init(ccm_config *cfg, HWND notify_hwnd)
{
    g_cfg = cfg;
    g_notify = notify_hwnd;
    if (!g_inited) {
        InitializeCriticalSection(&g_lock);
        g_inited = true;
    }
}

void query_start(void)
{
    /* Initial refresh shortly after start: the cache is empty, so every
     * provider is stale and gets queried; using the soft path keeps the
     * start-up semantics identical to a timer tick. */
    query_refresh_all_soft();
}

void query_stop(void)
{
    /* Workers are detached background threads; the process exit tears them
     * down. Clear the notify target so no messages are posted after the
     * UI windows are gone. Workers hold provider-config clones, so this
     * shutdown order is safe with respect to config_free. */
    g_notify = NULL;
}

/* Find the cache slot owned by `id`, or -1. Call with g_lock held. */
static int slot_find(const char *id)
{
    int i;
    if (!id || !*id) return -1;
    for (i = 0; i < CCM_PROVIDER_MAX; ++i)
        if (g_cache[i].id[0] && strcmp(g_cache[i].id, id) == 0) return i;
    return -1;
}

/* Claim a free slot for `id`, resetting it. Call with g_lock held. */
static int slot_claim(const char *id)
{
    int i;
    for (i = 0; i < CCM_PROVIDER_MAX; ++i) {
        if (g_cache[i].id[0]) continue;
        memset(&g_cache[i], 0, sizeof(g_cache[i]));
        strncpy(g_cache[i].id, id, CCM_ID_LEN - 1);
        g_cache[i].id[CCM_ID_LEN - 1] = '\0';
        return i;
    }
    return -1;
}

void query_forget(const char *id)
{
    int i;
    if (!id || !*id || !g_inited) return;
    EnterCriticalSection(&g_lock);
    i = slot_find(id);
    if (i >= 0) {
        memset(&g_cache[i], 0, sizeof(g_cache[i]));
        g_alerted[i] = false;
        g_inflight[i] = false;
        /* Invalidate any in-flight worker for this slot: when it returns its
         * generation no longer matches, so it drops the stale result instead
         * of writing into a slot that has since been freed/re-claimed. */
        g_slot_gen[i] = ++g_gen_seq;
    }
    LeaveCriticalSection(&g_lock);
}

/* Effective cache TTL from the configured refresh intervals (B14). Pure so
 * the policy is unit-tested; the default CCM_QUERY_TTL_MS is only a fallback
 * when no positive interval is configured. */
unsigned long query_effective_ttl_ms(int refresh_minutes,
                                     int saver_refresh_seconds)
{
    unsigned long best = 0;
    if (refresh_minutes > 0) best = (unsigned long)refresh_minutes * 60000UL;
    if (saver_refresh_seconds > 0) {
        unsigned long sv = (unsigned long)saver_refresh_seconds * 1000UL;
        if (best == 0 || sv < best) best = sv;
    }
    return best ? best : CCM_QUERY_TTL_MS;
}

/* Cache decision, kept pure so it can be unit-tested without windows or
 * threads: a request is needed when the caller forces it, when nothing is
 * cached, or when the cached entry is at least `ttl` old.
 *
 * Unsigned arithmetic on purpose: `tick` is a 32-bit GetTickCount value, so
 * `now - tick` stays correct across the 49.7-day rollover. */
bool query_cache_is_stale(bool present, unsigned long tick, unsigned long now,
                          unsigned long ttl, bool force)
{
    unsigned long age;
    if (force) return true;
    if (!present) return true;
    age = now - tick;
    return age >= ttl;
}

bool query_request_is_current(unsigned long slot_gen, unsigned long req_gen,
                              const char *slot_id, const char *req_id)
{
    if (slot_gen != req_gen) return false;
    if (!slot_id || !slot_id[0]) return false;
    return req_id && strcmp(slot_id, req_id) == 0;
}

/* Kick a single provider query on a background thread.
 *
 * `force` distinguishes a user-requested refresh from a background one:
 *   force = true   ignore the cache age and always hit the platform
 *   force = false  skip when the cached result is younger than the TTL */
static void spawn_query(int idx, bool force)
{
    query_arg *arg;
    unsigned long age, gen;
    const char *id;
    ccm_provider_cfg *inst;
    int slot;

    if (!g_cfg || idx < 0 || idx >= g_cfg->provider_count) return;
    inst = &g_cfg->providers[idx];
    id = inst->id;
    if (!id || !*id) return;

    EnterCriticalSection(&g_lock);
    slot = slot_find(id);
    if (slot < 0) slot = slot_claim(id);
    if (slot < 0) {
        /* Every slot is owned. add/load both cap the list at
         * CCM_PROVIDER_MAX, so this is unreachable; bail out quietly rather
         * than overwriting another instance's cache. */
        LeaveCriticalSection(&g_lock);
        return;
    }
    /* One request per provider at a time: a timer tick must not stack on top
     * of a still-running request. */
    if (g_inflight[slot]) {
        LeaveCriticalSection(&g_lock);
        return;
    }
    /* Honour the cache unless the caller explicitly forces. The TTL follows
     * the configured refresh intervals (B14), so a 1-minute setting really
     * re-queries after a minute instead of being held by a fixed 5-minute
     * cache. */
    {
        unsigned long ttl = query_effective_ttl_ms(g_cfg->refresh_minutes,
                                                   g_cfg->saver.refresh_seconds);
        age = GetTickCount() - g_cache[slot].tick;
        if (!query_cache_is_stale(g_cache[slot].present, g_cache[slot].tick,
                                  GetTickCount(), ttl, force)) {
            LeaveCriticalSection(&g_lock);
            log_line("query: %s cache hit (age %lu ms, ttl %lu ms)",
                     id, (unsigned long)age, ttl);
            return;
        }
    }
    g_inflight[slot] = true;
    /* Stamp this request with a unique generation while the slot is locked.
     * Any older worker for the same slot now has a stale generation. */
    gen = ++g_gen_seq;
    g_slot_gen[slot] = gen;
    LeaveCriticalSection(&g_lock);
    if (!inst->enabled) {
        /* disabled: clear cache to a disabled marker */
        EnterCriticalSection(&g_lock);
        g_cache[slot].present = true;
        ZeroMemory(&g_cache[slot].result, sizeof(ccm_result));
        ccm_result_set_error(&g_cache[slot].result, CCM_STATUS_ERROR,
            "disabled");
        g_cache[slot].tick = GetTickCount();
        g_inflight[slot] = false;
        LeaveCriticalSection(&g_lock);
        return;
    }
    arg = (query_arg *)malloc(sizeof(*arg));
    if (!arg) goto spawn_failed;
    arg->slot = slot;
    arg->gen = gen;
    arg->cfg = config_provider_clone(inst);
    if (!arg->cfg) { free(arg); goto spawn_failed; }
    /* Snapshot cfg->proxy for the worker (NULL when unset/empty; each
     * provider maps that to its own default). Read on the spawning thread,
     * like the config clone above. */
    arg->proxy = (g_cfg->proxy && g_cfg->proxy[0])
                     ? ccm_strdup(g_cfg->proxy) : NULL;
    log_line("query: %s -> request (%s, cached %lu ms ago)",
             id, force ? "forced" : "expired", (unsigned long)age);
    {
        uintptr_t thread = _beginthreadex(NULL, 0, worker_provider, arg, 0, NULL);
        if (thread != 0) {
            /* Workers are intentionally detached; close the creator's
             * handle immediately or every refresh leaks an OS handle. */
            CloseHandle((HANDLE)thread);
            return;
        }
        free(arg->proxy);
        config_provider_free(arg->cfg);
        free(arg);
    }
spawn_failed:
    log_line("query: %s spawn failed", id);
    EnterCriticalSection(&g_lock);
    g_inflight[slot] = false;
    LeaveCriticalSection(&g_lock);
}

/* User-initiated refresh: ignore the cache entirely. */
void query_refresh_all(void)
{
    int i, n;
    n = g_cfg ? g_cfg->provider_count : 0;
    for (i = 0; i < n; ++i)
        spawn_query(i, true);
}

/* Background refresh (timer / start-up): re-query only stale entries, so a
 * periodic tick does not spend platform quota on data we already hold. */
void query_refresh_all_soft(void)
{
    int i, n;
    n = g_cfg ? g_cfg->provider_count : 0;
    for (i = 0; i < n; ++i)
        spawn_query(i, false);
}

void query_refresh_one(const char *id)
{
    spawn_query(config_provider_index(g_cfg, id), true);
}

static unsigned __stdcall worker_provider(void *argp)
{
    query_arg *qa = (query_arg *)argp;
    int slot = qa->slot;
    unsigned long gen = qa->gen;
    ccm_provider_cfg *pcfg = qa->cfg;
    char *proxy = qa->proxy;   /* strdup'd at spawn; freed below */
    ccm_result res;
    const ccm_provider_kind *kind;
    char id[CCM_ID_LEN];
    bool alert;
    free(qa);

    memset(&res, 0, sizeof(res));
    res.status = CCM_STATUS_ERROR;
    kind = provider_kind(pcfg->kind);
    if (kind && kind->query)
        res = kind->query(pcfg, proxy);
    else
        ccm_result_set_error(&res, CCM_STATUS_ERROR, "unknown provider kind");
    /* Query results used to be completely silent, so a failing provider
     * looked identical to one that simply had not refreshed yet. */
    if (res.status == CCM_STATUS_OK)
        log_line("query: %s ok (%d window(s))",
                 kind ? kind->slug : "?", res.window_count);
    else
        log_line("query: %s FAILED status=%d err=%s",
                 kind ? kind->slug : "?", (int)res.status,
                 res.error[0] ? res.error : "(none)");
    {
        char queried_id[CCM_ID_LEN];
        memset(queried_id, 0, sizeof(queried_id));
        strncpy(queried_id, pcfg->id, CCM_ID_LEN - 1);
        config_provider_free(pcfg);
        free(proxy);

        EnterCriticalSection(&g_lock);
        if (!query_request_is_current(g_slot_gen[slot], gen,
                                      g_cache[slot].id, queried_id)) {
            /* The request generation changed (query_forget ran) or the slot
             * moved on while the query ran (instance deleted / re-claimed):
             * drop this stale result. Its generation is no longer the slot's
             * current one, so it must not write data or clear g_inflight --
             * that flag now belongs to a newer request (B26). */
            LeaveCriticalSection(&g_lock);
            return 0;
        }
        memcpy(id, g_cache[slot].id, sizeof(id));
        g_cache[slot].result = res;
        g_cache[slot].present = true;
        g_cache[slot].tick = GetTickCount();
        g_inflight[slot] = false;

        alert = false;
        if (res.status == CCM_STATUS_OK) {
            int w;
            for (w = 0; w < res.window_count; ++w) {
                if (res.windows[w].used_percent >= CCM_ALERT_USED_PCT) {
                    alert = true;
                    break;
                }
            }
        }
        if (alert && !g_alerted[slot]) {
            g_alerted[slot] = true;
            if (g_notify) {
                char *heap_id = ccm_strdup(id);
                if (heap_id &&
                    !PostMessageW(g_notify, CCM_WM_APP_ALERT, 0, (LPARAM)heap_id))
                    free(heap_id);
            }
        } else if (res.status == CCM_STATUS_OK && !alert) {
            /* Reset the latch only on a CONFIRMED ok result back below the
             * threshold. A failed query says nothing about the quota level:
             * resetting here would re-fire the alert on every later failure
             * cycle (alert -> fail -> latch cleared -> alert again). */
            g_alerted[slot] = false;
        }
        LeaveCriticalSection(&g_lock);

        if (g_notify)
            PostMessageW(g_notify, CCM_WM_APP_QUERY_DONE, 0, 0);
    }
    return 0;
}

bool query_get(const char *id, ccm_result *out)
{
    int slot;
    bool ok = false;
    if (!g_inited) return false;
    EnterCriticalSection(&g_lock);
    slot = slot_find(id);
    if (slot >= 0 && g_cache[slot].present) {
        *out = g_cache[slot].result;
        ok = true;
    }
    LeaveCriticalSection(&g_lock);
    return ok;
}

/* ---- bar segments ------------------------------------------------------ */

/* Build a single percent/balance string for a result.
 * Mirrors Python _bar_make_text: status text for non-ok, "¥balance" for
 * balance windows, "remaining%" joined with "/" otherwise.
 * When seg is non-NULL also emits per-value runs (TrafficMonitor-style:
 * each window value gets its own status color). */
static void result_bar_text(const ccm_result *r, char *out, size_t out_len,
                            ccm_seg_color *color, ccm_bar_seg *seg)
{
    char vals[CCM_MAX_WINDOWS][24];
    ccm_seg_color vcol[CCM_MAX_WINDOWS];
    int nvals = 0;
    double worst = 0.0;
    bool balance_only = true;
    int w;
    out[0] = '\0';
    if (seg) seg->nvals = 0;
    if (r->status != CCM_STATUS_OK) {
        const char *t;
        if (r->status == CCM_STATUS_EXPIRED)
            t = "\xe5\x87\xad\xe6\x8d\xae\xe5\xa4\xb1\xe6\x95\x88"; /* 凭据失效 */
        else if (r->status == CCM_STATUS_UNVERIFIED)
            t = "\xe7\xab\xaf\xe7\x82\xb9\xe5\xbe\x85\xe9\xaa\x8c\xe8\xaf\x81"; /* 端点待验证 */
        else
            t = r->error[0] ? r->error : "\xe5\xbc\x82\xe5\xb8\xb8"; /* 异常 */
        /* Python: len(text) > 14 -> text[:12] + "…" (code points). */
        if (ccm_utf8_len(t) > 14) {
            ccm_utf8_clip(t, 12, out, out_len);
            if (strlen(out) + 3 < out_len)
                strcat(out, "\xe2\x80\xa6"); /* … */
        } else {
            strncpy(out, t, out_len - 1);
            out[out_len - 1] = '\0';
        }
        *color = CCM_SEG_MUTED;
        return;
    }
    for (w = 0; w < r->window_count; ++w) {
        const ccm_window *win = &r->windows[w];
        if (win->used_percent <= 0.0 && win->extra[0]) {
            /* Balance window (deepseek): amount carried in extra. */
            query_balance_text(win->extra, vals[nvals], sizeof(vals[nvals]));
            vcol[nvals] = CCM_SEG_BLUE;
            nvals++;
        } else {
            double remaining = 100.0 - win->used_percent;
            if (remaining < 0) remaining = 0;
            if (win->used_percent > worst) worst = win->used_percent;
            snprintf(vals[nvals], sizeof(vals[nvals]), "%.0f%%",
                     remaining);
            vcol[nvals] = win->used_percent >= CCM_ALERT_USED_PCT ? CCM_SEG_RED
                        : win->used_percent >= 70 ? CCM_SEG_ORANGE
                        : CCM_SEG_GREEN;
            nvals++;
            balance_only = false;
        }
        if (nvals >= CCM_MAX_WINDOWS) break;
    }
    if (nvals == 0) {
        strncpy(out, "\xe6\x97\xa0\xe6\x95\xb0\xe6\x8d\xae", out_len - 1); /* 无数据 */
        out[out_len - 1] = '\0';
        *color = CCM_SEG_MUTED;
        return;
    }
    {
        size_t off = 0;
        int i;
        for (i = 0; i < nvals; ++i) {
            size_t l = strlen(vals[i]);
            if (off + l + 1 < out_len) {
                memcpy(out + off, vals[i], l);
                off += l;
                if (i + 1 < nvals && off + 1 < out_len)
                    out[off++] = '/';
            }
        }
        out[off] = '\0';
    }
    if (seg && nvals <= CCM_BAR_VALS) {
        seg->nvals = nvals;
        for (w = 0; w < nvals; ++w) {
            strncpy(seg->val[w], vals[w], sizeof(seg->val[w]) - 1);
            seg->val[w][sizeof(seg->val[w]) - 1] = '\0';
            seg->vcolor[w] = vcol[w];
        }
    }
    *color = balance_only ? CCM_SEG_BLUE
           : (worst >= CCM_ALERT_USED_PCT ? CCM_SEG_RED : worst >= 70 ? CCM_SEG_ORANGE
                                                     : CCM_SEG_GREEN);
}

int query_bar_segments(ccm_bar_seg *out, int max)
{
    int n = 0, i;
    if (!g_cfg) return 0;   /* query_init not run yet (early preview paint) */
    EnterCriticalSection(&g_lock);
    for (i = 0; i < g_cfg->bar.item_count && n < max; ++i) {
        const char *id = g_cfg->bar.items[i];
        int idx = config_provider_index(g_cfg, id);
        int slot;
        ccm_result res;
        ccm_bar_seg *seg;
        if (idx < 0) continue;
        if (!g_cfg->providers[idx].enabled) continue;
        slot = slot_find(id);
        seg = &out[n++];
        memset(seg, 0, sizeof(*seg));
        query_short_name(g_cfg->providers[idx].name,
                         g_cfg->providers[idx].kind,
                         seg->name, sizeof(seg->name));
        /* Unconfigured / not-yet-queried providers stay visible as N/A. */
        if (slot < 0 || !g_cache[slot].present) {
            strcpy(seg->text, "N/A");
            seg->color = CCM_SEG_MUTED;
            continue;
        }
        res = g_cache[slot].result;
        if (res.status == CCM_STATUS_ERROR &&
            strcmp(res.error, "disabled") == 0) {
            strcpy(seg->text, "N/A");
            seg->color = CCM_SEG_MUTED;
            continue;
        }
        result_bar_text(&res, seg->text, sizeof(seg->text), &seg->color, seg);
    }
    LeaveCriticalSection(&g_lock);
    return n;
}

/* ---- screensaver / overview view --------------------------------------- */

/* Epoch milliseconds for the current wall clock (same unit as reset_ms). */
static long long epoch_ms_now(void)
{
    FILETIME ft;
    ULARGE_INTEGER u;
    GetSystemTimeAsFileTime(&ft);
    u.LowPart = ft.dwLowDateTime;
    u.HighPart = ft.dwHighDateTime;
    /* 100ns ticks between 1601-01-01 and 1970-01-01. */
    return (long long)((u.QuadPart - 116444736000000000ULL) / 10000ULL);
}

static ccm_seg_color saver_tier_color(double used)
{
    return used >= CCM_ALERT_USED_PCT ? CCM_SEG_RED
         : used >= 70 ? CCM_SEG_ORANGE : CCM_SEG_GREEN;
}

/* Shape one instance into a view row. Called with g_lock held.
 *
 * `id` identifies both the instance and its cache slot; an id with no slot
 * yet reads as "querying" (status -1). */
static void build_one(const char *id, ccm_saver_provider *sp, long long now)
{
    int idx = config_provider_index(g_cfg, id);
    int slot = slot_find(id);
    const ccm_result *res;
    int w, shown = 0;

    memset(sp, 0, sizeof(*sp));
    strncpy(sp->id, id, sizeof(sp->id) - 1);
    sp->status = -1;
    sp->worst_used = -1;
    if (idx < 0) { sp->disabled = true; return; }
    sp->disabled = !g_cfg->providers[idx].enabled;
    /* Set the name BEFORE the disabled early-return: a disabled provider
     * still has to be identifiable on the screensaver. The clip is by
     * code points so a CJK name is never split mid-sequence, and
     * ccm_utf8_clip bounds by the buffer size as well. */
    ccm_utf8_clip(g_cfg->providers[idx].name ? g_cfg->providers[idx].name : id,
                  40, sp->name, sizeof(sp->name));
    if (sp->disabled) return;

    if (slot < 0 || !g_cache[slot].present) return;     /* 查询中… */
    res = &g_cache[slot].result;
    sp->status = (int)res->status;
    if (res->status != CCM_STATUS_OK) {
        const char *t = res->error[0] ? res->error : "error";
        strncpy(sp->status_line, t, sizeof(sp->status_line) - 1);
        sp->status_line[sizeof(sp->status_line) - 1] = '\0';
        return;
    }
    for (w = 0; w < res->window_count && shown < CCM_SAVER_WIN_MAX; ++w) {
        const ccm_window *win = &res->windows[w];
        int used = (int)(win->used_percent + 0.5);
        if (used < 0) used = 0;
        if (used > 100) used = 100;
        query_level_label(win->level, sp->label[shown],
                          sizeof(sp->label[shown]));
        sp->used[shown] = used;
        sp->remaining[shown] = 100 - used;
        if (win->used_percent <= 0.0 && win->extra[0]) {
            /* Balance-style window (DeepSeek): the amount is the value.
             * Reuse the bar's "账户余额(CNY): 38.42" -> "¥38.42"
             * extraction so both surfaces read identically. */
            sp->has_balance = true;
            query_balance_text(win->extra, sp->balance_amount,
                               sizeof(sp->balance_amount));
            sp->color[shown] = CCM_SEG_BLUE;
        } else {
            sp->color[shown] = saver_tier_color(win->used_percent);
            if (win->reset_ms > 0) {
                /* Per-window countdown: the screensaver shows each
                 * sub-row's own reset, not just the earliest one. */
                char cd[32];
                if (query_format_reset_countdown(win->reset_ms, now,
                                                 cd, sizeof(cd)))
                    snprintf(sp->win_reset[shown],
                             sizeof(sp->win_reset[shown]), "%s", cd);
                if (sp->earliest_reset_ms == 0 ||
                    win->reset_ms < sp->earliest_reset_ms)
                    sp->earliest_reset_ms = win->reset_ms;
            }
            if (used > sp->worst_used) sp->worst_used = used;
        }
        shown++;
    }
    sp->nwin = shown;
    if (sp->earliest_reset_ms > 0) {
        char cd[32];
        if (query_format_reset_countdown(sp->earliest_reset_ms, now,
                                         cd, sizeof(cd))) {
            snprintf(sp->reset_line, sizeof(sp->reset_line),
                     "\xe9\x87\x8d\xe7\xbd\xae %s", cd);  /* 重置 … */
        }
    }
}

int query_saver_view(ccm_saver_provider *out, int max)
{
    int n = 0, i;
    long long now;
    if (!out || max <= 0 || !g_cfg) return 0;   /* not initialised yet */
    now = epoch_ms_now();
    EnterCriticalSection(&g_lock);
    for (i = 0; i < g_cfg->saver.item_count && n < max; ++i) {
        const char *id = g_cfg->saver.items[i];
        if (config_provider_index(g_cfg, id) < 0) continue;
        build_one(id, &out[n], now);
        n++;
    }
    LeaveCriticalSection(&g_lock);
    return n;
}

/* Overview view: every instance in providers[] order (enabled or not),
 * regardless of which ones the screensaver happens to list. The main window
 * used to read the saver view, so an instance missing from saver.items
 * rendered as an anonymous "查询中" card even though its data was cached -
 * the two lists are configured independently and must not share a source.
 * Disabled instances are included so their cards can say "未启用" instead of
 * vanishing. */
int query_overview_view(ccm_saver_provider *out, int max)
{
    int n = 0, i;
    long long now;
    if (!out || max <= 0 || !g_cfg) return 0;
    now = epoch_ms_now();
    EnterCriticalSection(&g_lock);
    for (i = 0; i < g_cfg->provider_count && n < max; ++i) {
        build_one(g_cfg->providers[i].id, &out[n], now);
        n++;
    }
    LeaveCriticalSection(&g_lock);
    return n;
}
