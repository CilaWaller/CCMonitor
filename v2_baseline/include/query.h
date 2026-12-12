/**
 * @file query.h
 * @brief Query orchestration: worker thread pool, TTL cache, auto/manual
 *        refresh, low-quota alert tracking, and bar-text segment building.
 *
 * Single UI-thread model: workers run queries and PostMessage results; the
 * UI calls the snapshot/segment accessors on demand.
 */
#ifndef CCM_QUERY_H
#define CCM_QUERY_H

#include <stdbool.h>
#include <windows.h>
#include "config.h"
#include "providers/provider.h"
#include "resource.h"

#define CCM_BAR_NAME_LEN 24
#define CCM_BAR_TEXT_LEN 32
#define CCM_BAR_VALS     4   /* per-window values in one segment */

typedef enum {
    CCM_SEG_MUTED = 0,
    CCM_SEG_GREEN,
    CCM_SEG_ORANGE,
    CCM_SEG_RED,
    CCM_SEG_BLUE
} ccm_seg_color;

typedef struct {
    char name[CCM_BAR_NAME_LEN];
    char text[CCM_BAR_TEXT_LEN];  /* combined text (used alone when nvals==0) */
    ccm_seg_color color;          /* overall color (used when nvals==0) */
    /* TrafficMonitor-style per-value coloring: when nvals > 0 the bar
     * draws each val[] run with its own vcolor[] instead of one run. */
    int nvals;
    char val[CCM_BAR_VALS][12];
    ccm_seg_color vcolor[CCM_BAR_VALS];
} ccm_bar_seg;

/* Cache entry for one provider instance. The id travels with the entry
 * because instance indices are unstable: adding or deleting a subscription
 * shifts every later slot. */
typedef struct {
    char id[CCM_ID_LEN];
    bool present;
    ccm_result result;
    unsigned long tick;   /* GetTickCount of last successful/attempted */
} ccm_cache_entry;

void query_init(ccm_config *cfg, HWND notify_hwnd);
void query_start(void);
void query_stop(void);

/* Force a refresh (all instances, or one by id). Safe to call from the UI
 * thread. These ignore the cache: an explicit user action must show fresh
 * numbers. */
void query_refresh_all(void);
void query_refresh_one(const char *id);

/* Background refresh: re-query only entries older than the cache TTL, so the
 * periodic timer does not spend platform quota on data already held. Use this
 * for timers and start-up; query_refresh_all() is for explicit user action. */
void query_refresh_all_soft(void);

/* Drop the cached result (and the alert latch) of a deleted instance, so a
 * later instance that reuses the id cannot inherit stale numbers. */
void query_forget(const char *id);

/* Cache decision (pure, unit-tested). Returns true when a request is needed:
 * the caller forced it, nothing is cached, or the entry is at least `ttl`
 * old. Unsigned arithmetic keeps it correct across the GetTickCount rollover.
 * The default TTL used by the query thread is 5 minutes. */
#define CCM_QUERY_TTL_MS (5 * 60 * 1000)

/* B14: the cache TTL must follow the CONFIGURED refresh intervals, not a fixed
 * 5 minutes. Otherwise a 1-minute setting fires its timer but the data is
 * judged fresh and no real request happens. The effective TTL is the smallest
 * positive configured interval (main refresh_minutes and the screensaver's
 * refresh_seconds), so whichever timer fires first sees stale data. A non-
 * positive / unset configuration falls back to CCM_QUERY_TTL_MS. Pure and
 * unit-tested. */
unsigned long query_effective_ttl_ms(int refresh_minutes,
                                     int saver_refresh_seconds);

/* Low-quota alert threshold (percent used). Fired once per slot when any
 * window reaches it; the latch resets only when a later OK result confirms
 * every window is back below it (a failed query must not clear the latch).
 * cards.c reads the same constant for its badge tier, so the two stay in
 * sync by construction. */
#define CCM_ALERT_USED_PCT 90
bool query_cache_is_stale(bool present, unsigned long tick, unsigned long now,
                          unsigned long ttl, bool force);

/* B26: whether a completing worker may commit its result to a cache slot.
 * Both the monotonic request generation AND the instance id must still match;
 * checking only the id lets an old request overwrite a newer one after a
 * forget/re-add cycle reuses the same id. Pure, so the guard is unit-tested. */
bool query_request_is_current(unsigned long slot_gen, unsigned long req_gen,
                              const char *slot_id, const char *req_id);

/* Snapshot copy of an instance's cached result (false if absent). */
bool query_get(const char *id, ccm_result *out);

/* Build bar segments in configured bar.items order. Returns count. */
int query_bar_segments(ccm_bar_seg *out, int max);

/* ---- screensaver view -------------------------------------------------- */

#define CCM_SAVER_NAME_LEN  64   /* provider display name (bytes; a CJK name
                                    needs 3 bytes per character) */
#define CCM_SAVER_WIN_MAX   4    /* windows shown per provider */
#define CCM_SAVER_LABEL_LEN 16   /* per-window short label */
#define CCM_SAVER_LINE_LEN  96   /* status / reset / extra text line */

/* One provider *instance* rendered as one screensaver row group. Fixed-size
 * POD so the same struct can travel through a shared-memory snapshot
 * unchanged. */
typedef struct {
    char id[CCM_ID_LEN];          /* instance id: the overview cards, the bar
                                     segments and the saver rows all match the
                                     cache against this */
    char name[CCM_SAVER_NAME_LEN];
    /* nwin > 0: quota windows. Each window carries its own label, the
     * remaining percentage to show big and the used percentage that drives
     * the colour tier and the segmented bar. */
    int  nwin;
    char label[CCM_SAVER_WIN_MAX][CCM_SAVER_LABEL_LEN];
    int  remaining[CCM_SAVER_WIN_MAX];
    int  used[CCM_SAVER_WIN_MAX];
    ccm_seg_color color[CCM_SAVER_WIN_MAX];
    long long earliest_reset_ms;   /* 0 = unknown */
    char reset_line[CCM_SAVER_LINE_LEN];  /* "重置 3d 12h" / status label */
    /* Per-window countdown ("2天11小时"), one per quota window; empty when
     * the provider did not report a reset for that window. The screensaver
     * draws each sub-row's own countdown; reset_line stays the provider-level
     * fallback for the first row. */
    char win_reset[CCM_SAVER_WIN_MAX][CCM_SAVER_LINE_LEN];
    char status_line[CCM_SAVER_LINE_LEN]; /* error text when not ok */
    int  status;                   /* ccm_status, or -1 = no data yet */
    bool disabled;
    bool has_balance;              /* DeepSeek-style amount line */
    char balance_amount[32];       /* "¥38.42" (has_balance only) */
    int  worst_used;               /* max used over windows, -1 none */
} ccm_saver_provider;

/* Build the screensaver view, following saver.items; capped at
 * CCM_SAVER_PLANN_MAX because the composition is a fixed-height canvas.
 * Returns count. Safe to call from the UI thread. */
int query_saver_view(ccm_saver_provider *out, int max);

/* Build the main-window overview view in providers[] order, including
 * disabled instances (they render as a "未启用" card rather than vanishing).
 * The overview and the screensaver are configured independently - the
 * overview must not read saver.items, or an instance absent from it appears
 * as an anonymous card. Returns count. Safe to call from the UI thread. */
int query_overview_view(ccm_saver_provider *out, int max);

/* Short CJK label for a provider window level ("weekly" -> "周"). */
void query_level_label(const char *level, char *out, size_t out_len);

/* Format a countdown to reset_ms ("3d 12h" / "14h 05m" / "5m"). Returns
 * false when reset_ms is 0/absent. */
bool query_format_reset_countdown(long long reset_ms, long long now_ms,
                                  char *out, size_t out_len);

/* Bar text helpers shared with cards (short display name). `kind` is the
 * instance's CCM_KIND_*, used to recognise a kind's default name so the bar
 * shows its short label; instance-specific suffixes ("OpenCode Go 2" ->
 * "OpenCode 2") survive so two subscriptions stay distinguishable. */
void query_short_name(const char *full, int kind, char *out, size_t out_len);

/* UTF-8 helpers shared by the bar / cards / saver text paths
 * (query_text.c). */
void   ccm_utf8_clip(const char *src, size_t keep_cp, char *dst, size_t cap);
size_t ccm_utf8_len(const char *s);
/* "账户余额(CNY): 38.42" -> "¥38.42" for balance-style windows. */
void   query_balance_text(const char *extra, char *out, size_t out_len);

#endif /* CCM_QUERY_H */
