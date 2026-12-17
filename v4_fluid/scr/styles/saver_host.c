/*
 * saver_host.c — CCMonitor 4.3.5 screensaver host, shared by four styles.
 *
 * Keeps the 4.3.5 contract: /s /p /c /a, multi-monitor windows, per-monitor
 * display mask, core ABI via ccm_core.dll, ui-settings.json, double buffering,
 * /dump offscreen frames.  The paint body is delegated to `g_style`.
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <stdarg.h>
#include "style_api.h"

#define SAVER_MOUSE_GUARD 90.0   /* pixels from the first cursor sample */

/* ---- core ABI subset (same as 4.3.5) ---- */
typedef struct ccm_core_t ccm_core_t;
typedef int ccm_result_t;

typedef struct ccm_create_options_v1 {
    unsigned int struct_size;
    unsigned int abi_version;
    const char *config_dir_utf8;
    const char *log_dir_utf8;
    unsigned int flags;
} ccm_create_options_v1;

typedef struct ccm_config_load_status_v1 {
    unsigned int struct_size;
    int status;
} ccm_config_load_status_v1;

typedef struct ccm_window_v1 {
    char level[24];
    double used_percent;
    long long reset_ms;
    char extra[96];
} ccm_window_v1;

typedef struct ccm_provider_snapshot_v1 {
    unsigned int struct_size;
    char id[24];
    char name[128];
    int kind;
    unsigned char enabled;
    unsigned char reserved[3];
    int status;
    int window_count;
    ccm_window_v1 windows[8];
    char error[160];
} ccm_provider_snapshot_v1;

typedef struct ccm_event_v1 {
    unsigned int struct_size;
    unsigned int type;
    unsigned long long seq;
    char id_utf8[24];
    int code;
    char message_utf8[160];
} ccm_event_v1;

typedef void (*ccm_post_cb)(void *user);
typedef struct ccm_event_sink_v1 {
    unsigned int struct_size;
    ccm_post_cb post_cb;
    void *user_data;
} ccm_event_sink_v1;

typedef struct core_api {
    HMODULE dll;
    int (*create)(const ccm_create_options_v1 *, ccm_core_t **);
    int (*destroy)(ccm_core_t *);
    int (*load_config)(ccm_core_t *, ccm_config_load_status_v1 *);
    int (*refresh_all)(ccm_core_t *, unsigned char);
    int (*overview)(ccm_core_t *, ccm_provider_snapshot_v1 *, size_t, size_t *);
    int (*sysmon)(ccm_sysmon_sample_v1 *);
    int (*query_start)(ccm_core_t *, ccm_event_sink_v1, void *);
    int (*poll_event)(ccm_core_t *, ccm_event_v1 *, int);
    int (*query_stop)(ccm_core_t *);
} core_api;

typedef struct saver_slot {
    HWND hwnd;
    int monitor_index;
    int live;
    int w;
    int h;
    HDC dc;
    HBITMAP bmp;
    void *bits;
    HGDIOBJ old_bmp;
    saver_canvas *cv;
} saver_slot;

static struct {
    HWND hwnd;
    int preview;
    core_api api;
    ccm_core_t *core;
    saver_provider providers[8];
    int provider_count;
    /* WinUI「显示内容」勾选的套餐 id 与全局顺序；空 = 全部/原始顺序。 */
    char quota_ids[128][256];
    int quota_count;
    char order_ids[128][256];
    unsigned long long last_refresh;
    DWORD refresh_ms;
    int order_count;
    ccm_sysmon_sample_v1 sys;
    int sampled;
    int show_clock;
    int show_quota;
    int show_metrics;
    unsigned int display_mask;
    saver_slot slots[32];
    int slot_count;
    unsigned long long start_tick;
    POINT base_cursor;
    POINT last_cursor;
    int have_cursor;
    unsigned accent;
    char theme[32];        /* SaverTheme: see theme_link.c */
} H;

static saver_state g_state;
static ID2D1Factory *g_d2d;
static IDWriteFactory *g_dw;

static void dbg_log(const char *fmt, ...);

/* ---- multi-theme dispatch -------------------------------------------------
 * build-themes.ps1 compiles with -DCCM_MULTI_THEME and links theme_link.c,
 * which lists only the theme styles actually present.  A single-theme build
 * (`build-themes.ps1 -Themes editorial`) therefore still produces a working
 * .scr even while the other three authors are mid-edit.
 * Legacy per-style binaries (build-styles.ps1) keep compiling unchanged:
 * without the define every call site just talks to `g_style`. */

#ifdef CCM_MULTI_THEME
#include "theme_api.h"

static void fb_init(const saver_state *st) { (void)st; }
static void fb_release(void) { }
static void fb_render(saver_canvas *c, const saver_state *st, int W, int H)
{
    (void)st;
    cvs_clear(c, rgba(0.02f, 0.02f, 0.03f, 1.0f));
    cvs_text(c, L"CCMonitor: missing or incompatible screen saver plugin", W * 0.1f, H * 0.5f, H * 0.02f,
             SF_UI, 400, SA_LEFT, rgba(1.0f, 1.0f, 1.0f, 1.0f));
}
static const saver_style g_fallback = { L"fallback", L"fallback", fb_init, fb_release, fb_render, 0 };

static const saver_style *cur_style(void)
{
    const saver_style *s = ccm_theme_pick(H.theme);
    return s ? s : &g_fallback;
}
#define CCM_STYLE (*cur_style())
#else
#define CCM_STYLE g_style
#endif

/* ---- options (same JSON keys as the WinUI settings page) ---- */

static int json_bool(const char *text, const char *key, int def)
{
    char pat[96];
    const char *p;
    lstrcpynA(pat, "\"", sizeof(pat));
    lstrcatA(pat, key);
    lstrcatA(pat, "\":");
    p = strstr(text, pat);
    if (!p) return def;
    p += lstrlenA(pat);
    while (*p == ' ' || *p == '\t') p++;
    if (!strncmp(p, "true", 4)) return 1;
    if (!strncmp(p, "false", 5)) return 0;
    return def;
}

static int json_int_array(const char *text, const char *key, int *out, int max)
{
    const char *p;
    int n = 0;
    if (!text || !key || !out || max <= 0) return 0;
    p = strstr(text, key);
    if (!p) return 0;
    p = strchr(p, '[');
    if (!p) return 0;
    ++p;
    while (*p && *p != ']' && n < max) {
        int v = 0;
        int got = 0;
        while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n' || *p == ',') ++p;
        if (*p == ']') break;
        while (*p >= '0' && *p <= '9') {
            v = v * 10 + (*p - '0');
            got = 1;
            ++p;
        }
        if (got) out[n++] = v;
        else ++p;
    }
    return n;
}

/* 读取 ui-settings.json 里的字符串数组（BarQuotaIds / ProviderOrderIds）。
 * 只做本项目使用的简单格式：["id","id"]，不引入 JSON 库。 */
static int json_str_array(const char *text, const char *key, char out[][256], int max)
{
    char pat[96];
    const char *p;
    int n = 0;

    if (!text || !key || !out || max <= 0) return 0;
    lstrcpynA(pat, "\"", sizeof(pat));
    lstrcatA(pat, key);
    lstrcatA(pat, "\"");
    p = strstr(text, pat);
    if (!p) return 0;
    p = strchr(p, '[');
    if (!p) return 0;
    ++p;

    while (*p && *p != ']' && n < max) {
        while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n' || *p == ',') ++p;
        if (*p == ']') break;
        if (*p == '"') {
            int len = 0;
            ++p;
            while (*p && *p != '"') {
                if (p[0] == '\\' && p[1] == 'u' && strspn(p+2, "0123456789ABCDEFabcdef") >= 4) {
                    char hex[5];
                    WCHAR wc;
                    int bytes;
                    memcpy(hex,p+2,4); hex[4]=0;
                    wc = (WCHAR)strtoul(hex,NULL,16);
                    p += 6;
                    if (len >= 253 || wc == 0) { len = 256; continue; }
                    bytes = WideCharToMultiByte(CP_UTF8,0,&wc,1,&out[n][len],255-len,NULL,NULL);
                    len += bytes;
                } else {
                    if (len < 255) out[n][len++] = *p;
                    else len = 256;
                    ++p;
                }
            }
            /* Reject oversized ids instead of matching a truncated prefix. */
            if (len > 0) {
                out[n][len < 256 ? len : 0] = 0;
                ++n;
            }
            if (*p == '"') ++p;
        } else {
            ++p;
        }
    }
    return n;
}

static int json_str(const char *text, const char *key, char *out, int cap)
{
    char pat[96];
    const char *p;
    int n = 0;

    if (!out || cap <= 0) return 0;
    out[0] = 0;
    if (!text || !key) return 0;
    lstrcpynA(pat, "\"", sizeof(pat));
    lstrcatA(pat, key);
    lstrcatA(pat, "\":");
    p = strstr(text, pat);
    if (!p) return 0;
    p += lstrlenA(pat);
    while (*p == ' ' || *p == '\t') ++p;
    if (*p != '"') return 0;
    ++p;
    while (*p && *p != '"' && n < cap - 1) out[n++] = *p++;
    out[n] = 0;
    return n > 0;
}

static void theme_env_override(void)
{
    char env[64];
    if (GetEnvironmentVariableA("CCMONITOR_SAVER_THEME", env, sizeof(env)) > 0 && env[0])
        lstrcpynA(H.theme, env, sizeof(H.theme));
}

static HANDLE open_profile_file(const wchar_t *relative)
{
    wchar_t path[MAX_PATH * 2];
    DWORD n = GetEnvironmentVariableW(L"APPDATA", path, ARRAYSIZE(path));
    if (!n || n + wcslen(relative) >= ARRAYSIZE(path)) return INVALID_HANDLE_VALUE;
    lstrcatW(path, relative);
    return CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                       NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
}

static void load_ui_options(void)
{
    char *data;
    HANDLE f;
    DWORD sz = 0, read = 0;

    H.refresh_ms = 20u * 60000u;
    H.show_clock = 1;
    H.show_quota = 1;
    H.show_metrics = 1;
    H.display_mask = 0;
    H.quota_count = 0;
    H.order_count = 0;
    lstrcpynA(H.theme, "dusk", sizeof(H.theme));
    theme_env_override();

    f = open_profile_file(L"\\CCMonitor\\ui-settings.json");
    if (f == INVALID_HANDLE_VALUE) return;
    sz = GetFileSize(f, NULL);
    if (sz == 0 || sz > (1u << 20)) { CloseHandle(f); return; }
    data = (char *)HeapAlloc(GetProcessHeap(), 0, sz + 1);
    if (!data) { CloseHandle(f); return; }
    if (ReadFile(f, data, sz, &read, NULL) && read == sz) {
        data[sz] = 0;
        H.show_clock = json_bool(data, "SaverShowClock", 1);
        H.show_quota = json_bool(data, "SaverShowQuota", 1);
        H.show_metrics = json_bool(data, "SaverShowMetrics", 1);
        H.display_mask = 0;
        if(!json_str(data,"SaverEngine",H.theme,sizeof(H.theme)))
            json_str(data, "SaverTheme", H.theme, sizeof(H.theme));
        char hex[12];
        H.accent=json_str(data,"SaverAccent",hex,sizeof(hex)) && hex[0]=='#' ?
            (unsigned)strtoul(hex+1,NULL,16)&0xffffffu : 0;
        theme_env_override();
        H.quota_count = json_str_array(data, "BarQuotaIds", H.quota_ids, ARRAYSIZE(H.quota_ids));
        H.order_count = json_str_array(data, "ProviderOrderIds", H.order_ids, ARRAYSIZE(H.order_ids));
        {
            const char *key = "\"AutoRefreshMinutes\":";
            const char *p = strstr(data, key);
            int minutes = p ? atoi(p + strlen(key)) : 20;
            if (minutes == 5 || minutes == 20 || minutes == 60)
                H.refresh_ms = (DWORD)minutes * 60000u;
        }
        {
            int idx[16];
            int n = json_int_array(data, "SaverDisplayIndexes", idx, 16);
            int k;
            for (k = 0; k < n; ++k)
                if (idx[k] >= 0 && idx[k] < 32) H.display_mask |= (1u << idx[k]);
        }
    }
    HeapFree(GetProcessHeap(), 0, data);
    CloseHandle(f);
}

/* ---- core plumbing ---- */

static void *sym(const char *name)
{
    return (void *)GetProcAddress(H.api.dll, name);
}

static int core_open(void)
{
    wchar_t path[MAX_PATH * 2];
    wchar_t *slash;

    lstrcpyW(path, L"ccm_core.dll");
    if (GetModuleFileNameW(NULL, path, MAX_PATH) > 0) {
        slash = wcsrchr(path, L'\\');
        if (slash) {
            lstrcpyW(slash + 1, L"ccm_core.dll");
            H.api.dll = LoadLibraryW(path);
        }
    }
    if (!H.api.dll) H.api.dll = LoadLibraryW(L"ccm_core.dll");
    if (!H.api.dll) return 0;

    H.api.create = (int (*)(const ccm_create_options_v1 *, ccm_core_t **))sym("ccm_core_create");
    H.api.destroy = (int (*)(ccm_core_t *))sym("ccm_core_destroy");
    H.api.load_config = (int (*)(ccm_core_t *, ccm_config_load_status_v1 *))sym("ccm_core_load_config");
    H.api.refresh_all = (int (*)(ccm_core_t *, unsigned char))sym("ccm_query_refresh_all");
    H.api.overview = (int (*)(ccm_core_t *, ccm_provider_snapshot_v1 *, size_t, size_t *))sym("ccm_query_get_overview");
    H.api.sysmon = (int (*)(ccm_sysmon_sample_v1 *))sym("ccm_sysmon_sample");
    H.api.query_start = (int (*)(ccm_core_t *, ccm_event_sink_v1, void *))sym("ccm_query_start");
    H.api.poll_event = (int (*)(ccm_core_t *, ccm_event_v1 *, int))sym("ccm_query_poll_event");
    H.api.query_stop = (int (*)(ccm_core_t *))sym("ccm_query_stop");

    if (!H.api.create || !H.api.destroy || !H.api.load_config || !H.api.overview || !H.api.sysmon)
        return 0;

    {
        ccm_create_options_v1 opt;
        ccm_config_load_status_v1 st;
        ccm_core_t *core = NULL;
        memset(&opt, 0, sizeof(opt));
        opt.struct_size = sizeof(opt);
        opt.abi_version = 0x01000000u;
        /* NULL keeps the core's own %APPDATA%\CCMonitor default (4.3.5 parity). */
        if (H.api.create(&opt, &core) != 0 || !core) return 0;
        memset(&st, 0, sizeof(st));
        st.struct_size = sizeof(st);
        H.api.load_config(core, &st);
        H.core = core;
        if (H.api.query_start) {
            ccm_event_sink_v1 sink;
            memset(&sink, 0, sizeof(sink));
            sink.struct_size = sizeof(sink);
            H.api.query_start(core, sink, NULL);
        }
    }
    return 1;
}

static void core_close(void)
{
    if (H.core) {
        if (H.api.query_stop) H.api.query_stop(H.core);
        if (H.api.destroy) H.api.destroy(H.core);
        H.core = NULL;
    }
    if (H.api.dll) { FreeLibrary(H.api.dll); H.api.dll = NULL; }
    memset(&H.api, 0, sizeof(H.api));
}

static int cmp_row(const void *a, const void *b)
{
    const saver_row *ra = (const saver_row *)a, *rb = (const saver_row *)b;
    return s_level_rank(ra->level) - s_level_rank(rb->level);
}

static int quota_selected(const char *id)
{
    int i, selected = H.quota_count == 0;
    for (i = 0; i < H.quota_count; ++i) {
        if (lstrcmpiA(H.quota_ids[i], "__none__") == 0) return 0;
        if (lstrcmpiA(H.quota_ids[i], id) == 0) selected = 1;
    }
    return selected;
}

static int provider_order_rank(const char *id)
{
    int i;
    for (i = 0; i < H.order_count; ++i)
        if (lstrcmpiA(id, H.order_ids[i]) == 0) return i;
    return 0x7fffffff;
}

/* Filter first. Stable insertion retains source order for unranked entries;
 * apply the eight-card style limit only after comparing both backends. */
static void offer_provider(const saver_provider *p)
{
    int i, rank, n = H.provider_count;
    if (!p->id[0] || !quota_selected(p->id)) return;
    rank = provider_order_rank(p->id);
    for (i = 0; i < n && provider_order_rank(H.providers[i].id) <= rank; ++i) {}
    if (i >= 8) return;
    if (n < 8) ++H.provider_count;
    if (i + 1 < H.provider_count)
        memmove(&H.providers[i+1], &H.providers[i], (H.provider_count-i-1) * sizeof(*p));
    H.providers[i] = *p;
}

/* Display-only records from SaverQuotaFeed.cs. Do not open accounts.json
 * or execute HTTP plugins in the independent saver. */
static void pull_host_quotas(void)
{
    HANDLE file = open_profile_file(L"\\CCMonitor\\providers\\saver-quotas.tsv");
    char *data, *line, *end;
    DWORD len, got;
    FILETIME ft;
    ULARGE_INTEGER ticks;
    long long now;
    saver_provider item = {0};
    if (file == INVALID_HANDLE_VALUE) return;
    len = GetFileSize(file, NULL);
    if (len <= 6 || len > 262144) { CloseHandle(file); return; }
    data = (char *)HeapAlloc(GetProcessHeap(), 0, len+1);
    if (!data || !ReadFile(file, data, len, &got, NULL) || got != len
        || memcmp(data, "CCMQ1\n", 6) != 0 || data[len-1] != '\n') {
        if (data) HeapFree(GetProcessHeap(), 0, data);
        CloseHandle(file);
        return;
    }
    CloseHandle(file);
    GetSystemTimeAsFileTime(&ft);
    ticks.LowPart = ft.dwLowDateTime;
    ticks.HighPart = ft.dwHighDateTime;
    now = (long long)(ticks.QuadPart / 10000u) - 11644473600000LL;
    data[len] = 0;
    for (line = data+6; (end = strchr(line, '\n')) != NULL; line = end+1) {
        char *fields[7], *s = line, *tail;
        int i;
        long used;
        long long sampled_at, reset;
        saver_row *row;
        *end = 0;
        for (i = 0; i < 7; ++i) {
            fields[i] = s;
            s = strchr(s, '\t');
            if (!s) break;
            *s++ = 0;
        }
        if (i != 6 || strncmp(fields[0], "host:", 5) || strlen(fields[0]) >= sizeof(item.id)
            || !fields[1][0] || strlen(fields[1]) >= sizeof(item.name)
            || !fields[3][0] || strlen(fields[3]) >= sizeof(item.rows[0].level)
            || strlen(fields[6]) >= sizeof(item.rows[0].extra)) continue;
        sampled_at = strtoll(fields[2], &tail, 10);
        if (*tail || sampled_at > now + 60000 || sampled_at < now - H.refresh_ms - 120000) continue;
        used = strtol(fields[4], &tail, 10);
        if (*tail || tail == fields[4] || used < -1 || used > 10000) continue;
        reset = strtoll(fields[5], &tail, 10);
        if (*tail || tail == fields[5] || reset < 0 || reset > 253402300799999LL) continue;
        if (strcmp(item.id, fields[0])) {
            if (item.count) offer_provider(&item);
            memset(&item, 0, sizeof(item));
            strcpy(item.id, fields[0]);
            strcpy(item.name, fields[1]);
        }
        if (item.count >= 8) continue;
        row = &item.rows[item.count++];
        strcpy(row->level, fields[3]);
        row->used = used < 0 ? -1000.0 : used / 100.0;
        row->reset_ms = reset;
        if (used < 0) strcpy(row->extra, fields[6]);
    }
    if (item.count) offer_provider(&item);
    HeapFree(GetProcessHeap(), 0, data);
}

static void pull_data(void)
{
    H.provider_count = 0;
    if (H.api.sysmon) {
        ccm_sysmon_sample_v1 s;
        memset(&s, 0, sizeof(s));
        s.struct_size = sizeof(s);
        if (H.api.sysmon(&s) == 0) {
            H.sys = s;
            H.sampled = 1;
        }
    }
    if (!H.show_quota || (H.quota_count > 0 && !lstrcmpiA(H.quota_ids[0], "__none__"))) return;
    if (!H.core || !H.api.overview) { pull_host_quotas(); return; }

    if (H.api.poll_event) {
        int i;
        for (i = 0; i < 32; i++) {
            ccm_event_v1 ev;
            memset(&ev, 0, sizeof(ev));
            ev.struct_size = sizeof(ev);
            if (H.api.poll_event(H.core, &ev, 0) != 0) break;
        }
    }

    {
        ccm_provider_snapshot_v1 snaps[32];
        size_t n = 0, i;
        memset(snaps, 0, sizeof(snaps));
        if (H.api.overview(H.core, snaps, ARRAYSIZE(snaps), &n) != 0) n = 0;
        for (i = 0; i < n && i < ARRAYSIZE(snaps); i++) {
            saver_provider item;
            saver_provider *p = &item;
            if (!snaps[i].enabled || !quota_selected(snaps[i].id)) continue;
            int wn, w;
            memset(p, 0, sizeof(*p));
            lstrcpynA(p->id, snaps[i].id, sizeof(p->id));
            lstrcpynA(p->name, snaps[i].name, sizeof(p->name));
            p->status = snaps[i].status;
            lstrcpynA(p->error, snaps[i].error, sizeof(p->error));
            wn = snaps[i].window_count;
            if (wn < 0) wn = 0;
            if (wn > 8) wn = 8;
            for (w = 0; w < wn; w++) {
                saver_row *r = &p->rows[w];
                const ccm_window_v1 *win = &snaps[i].windows[w];
                lstrcpynA(r->level, win->level, sizeof(r->level));
                r->used = win->used_percent;
                r->reset_ms = win->reset_ms;
                lstrcpynA(r->extra, win->extra, sizeof(r->extra));
            }
            p->count = wn;
            offer_provider(p);
        }
    }
    pull_host_quotas();
    for (int i = 0; i < H.provider_count; ++i) {
        saver_provider *p = &H.providers[i];
        if (p->count > 1) qsort(p->rows, (size_t)p->count, sizeof(saver_row), cmp_row);
    }
}

/* The core call queues network work. Dispatch on the host timer so no
 * detached refresh thread can race core_close during an early exit. */
static void refresh_when_due(void)
{
    unsigned long long now = GetTickCount64();
    if (H.preview || !H.show_quota || !H.core || !H.api.refresh_all
        || (H.quota_count && !lstrcmpiA(H.quota_ids[0], "__none__"))) return;
    if (!H.last_refresh || now - H.last_refresh >= H.refresh_ms) {
        H.api.refresh_all(H.core, 1);
        H.last_refresh = now;
    }
}

/* ---- shared state snapshot ---- */

static void sync_state(void)
{
    int i;
    g_state.accent = H.accent;
    g_state.show_clock = H.show_clock;
    g_state.show_quota = H.show_quota;
    g_state.show_metrics = H.show_metrics;
    g_state.preview = H.preview;
    g_state.provider_count = H.provider_count;
    for (i = 0; i < H.provider_count && i < 8; ++i) g_state.providers[i] = H.providers[i];
    g_state.sys = H.sys;
    g_state.sampled = H.sampled;
    g_state.t = (double)(GetTickCount64() - H.start_tick) / 1000.0;
    GetLocalTime(&g_state.now);
    /* QA 定格：CCMONITOR_SAVER_CLOCK=23:47[:00] / CCMONITOR_SAVER_DATE=2026-12-08
     * 让每个主题的 /dump 与 design.png 逐像素可比（数字宽度会改变巨号字的排版）。 */
    {
        const char *clk = getenv("CCMONITOR_SAVER_CLOCK");
        const char *dt = getenv("CCMONITOR_SAVER_DATE");
        if (clk) {
            int hh = 0, mm = 0, ss = 0;
            const char *p = clk;
            while (*p >= '0' && *p <= '9') hh = hh * 10 + (*p++ - '0');
            if (*p == ':') {
                ++p;
                while (*p >= '0' && *p <= '9') mm = mm * 10 + (*p++ - '0');
                if (*p == ':') { ++p; while (*p >= '0' && *p <= '9') ss = ss * 10 + (*p++ - '0'); }
                g_state.now.wHour = (WORD)(hh % 24);
                g_state.now.wMinute = (WORD)(mm % 60);
                g_state.now.wSecond = (WORD)(ss % 60);
            }
        }
        if (dt) {
            int y = 0, mo = 0, d = 0;
            const char *p = dt;
            while (*p >= '0' && *p <= '9') y = y * 10 + (*p++ - '0');
            if (*p == '-') {
                ++p;
                while (*p >= '0' && *p <= '9') mo = mo * 10 + (*p++ - '0');
                if (*p == '-') {
                    ++p;
                    while (*p >= '0' && *p <= '9') d = d * 10 + (*p++ - '0');
                    if (y > 1970 && mo >= 1 && mo <= 12 && d >= 1 && d <= 31) {
                        SYSTEMTIME pose = g_state.now;
                        FILETIME time_value;
                        pose.wYear = (WORD)y;
                        pose.wMonth = (WORD)mo;
                        pose.wDay = (WORD)d;
                        /* The injected calendar date must also set the weekday. */
                        if (SystemTimeToFileTime(&pose, &time_value))
                            FileTimeToSystemTime(&time_value, &g_state.now);
                    }
                }
            }
        }
    }
}

/* ---- per-monitor slots ---- */

static int slot_index(HWND hwnd)
{
    int i;
    for (i = 0; i < H.slot_count; ++i)
        if (H.slots[i].hwnd == hwnd) return i;
    return -1;
}

static void slot_canvas_destroy(saver_slot *s)
{
    if (s->cv) { cvs_destroy(s->cv); s->cv = NULL; }
}

static int slot_canvas_create(saver_slot *s)
{
    BITMAPINFO bi;
    HDC screen;
    if (s->cv) return 1;
    if (!g_d2d || !g_dw) return 0;
    memset(&bi, 0, sizeof(bi));
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = s->w;
    bi.bmiHeader.biHeight = -s->h;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    bi.bmiHeader.biSizeImage = s->w * s->h * 4;

    screen = GetDC(NULL);
    if (!screen) return 0;
    s->dc = CreateCompatibleDC(screen);
    s->bmp = CreateDIBSection(screen, &bi, DIB_RGB_COLORS, &s->bits, NULL, 0);
    ReleaseDC(NULL, screen);
    if (!s->dc || !s->bmp || !s->bits) {
        if (s->bmp) DeleteObject(s->bmp);
        if (s->dc) DeleteDC(s->dc);
        s->bmp = NULL; s->dc = NULL; s->bits = NULL;
        return 0;
    }
    s->old_bmp = SelectObject(s->dc, s->bmp);
    s->cv = cvs_create(s->dc, s->w, s->h, g_d2d, g_dw);
    if (!s->cv) {
        SelectObject(s->dc, s->old_bmp);
        DeleteObject(s->bmp);
        DeleteDC(s->dc);
        s->bmp = NULL; s->dc = NULL; s->bits = NULL;
        return 0;
    }
    return 1;
}

static void slot_release(saver_slot *s)
{
    slot_canvas_destroy(s);
    if (s->dc && s->old_bmp) SelectObject(s->dc, s->old_bmp);
    if (s->bmp) DeleteObject(s->bmp);
    if (s->dc) DeleteDC(s->dc);
    memset(s, 0, sizeof(*s));
}

static void fill_gdi_fallback(HDC dc, int w, int h)
{
    RECT rc = {0, 0, w, h};
    HBRUSH bg = CreateSolidBrush(RGB(8, 9, 12));
    HBRUSH fg = CreateSolidBrush(RGB(70, 210, 190));
    HGDIOBJ o = SelectObject(dc, fg);
    FillRect(dc, &rc, bg);
    SetBkMode(dc, TRANSPARENT);
    SetTextColor(dc, RGB(230, 235, 240));
    {
        HFONT f = CreateFontW(-28, 0, 0, 0, 400, 0, 0, 0, DEFAULT_CHARSET, 0, 0,
                              CLEARTYPE_QUALITY, 0, L"Microsoft YaHei UI");
        HGDIOBJ of = SelectObject(dc, f);
        TextOutW(dc, w / 2 - 80, h / 2 - 20, L"CCMonitor", 9);
        SelectObject(dc, of);
        DeleteObject(f);
    }
    SelectObject(dc, o);
    DeleteObject(bg);
    DeleteObject(fg);
}

/* ---- window plumbing ---- */

static void close_all_windows(void)
{
    int i;
    for (i = 0; i < H.slot_count; ++i) {
        if (H.slots[i].hwnd) DestroyWindow(H.slots[i].hwnd);
    }
    for (i = 0; i < H.slot_count; ++i) slot_release(&H.slots[i]);
    H.slot_count = 0;
    H.hwnd = NULL;
    PostQuitMessage(0);
}

static void apply_display_mask(void)
{
    int i;
    for (i = 0; i < H.slot_count; ++i) {
        saver_slot *s = &H.slots[i];
        int di = s->monitor_index;
        s->live = (H.display_mask == 0) || ((di >= 0) && ((H.display_mask & (1u << di)) != 0));
        if (s->hwnd) InvalidateRect(s->hwnd, NULL, FALSE);
    }
}

static void paint_slot(saver_slot *s, HDC target)
{
    if (!s->live) {
        RECT rc = {0, 0, s->w, s->h};
        HBRUSH black = (HBRUSH)GetStockObject(BLACK_BRUSH);
        FillRect(target, &rc, black);
        return;
    }
    if (!slot_canvas_create(s)) {
        fill_gdi_fallback(target, s->w, s->h);
        return;
    }
    if (!cvs_begin(s->cv)) {
        fill_gdi_fallback(target, s->w, s->h);
        return;
    }
    CCM_STYLE.render(s->cv, &g_state, s->w, s->h);
    if (!cvs_end(s->cv)) {
        /* device loss: rebuild the target next frame */
        slot_canvas_destroy(s);
    }
    BitBlt(target, 0, 0, s->w, s->h, s->dc, 0, 0, SRCCOPY);
}

/* ---- display power -------------------------------------------------------
 * 显示器断电会先于屏保超时发生（本机 2 分钟断电 / 5 分钟起屏保），
 * 且断电/唤醒会让 D2D 设备丢失。运行期间显式保持显示器点亮，
 * 唤醒后丢弃画布并重建主题资源。 */
static void keep_display_awake(void)
{
    SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED);
}

static void release_display(void)
{
    SetThreadExecutionState(ES_CONTINUOUS);
}

static void recover_after_resume(void)
{
    int i;
    keep_display_awake();
    for (i = 0; i < H.slot_count; ++i) {
        slot_canvas_destroy(&H.slots[i]);
        if (H.slots[i].hwnd) {
            SetWindowPos(H.slots[i].hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                         SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            InvalidateRect(H.slots[i].hwnd, NULL, FALSE);
        }
    }
    CCM_STYLE.release();
    sync_state();
    CCM_STYLE.init(&g_state);
    dbg_log("resume: canvases dropped, style re-initialised");
}

static LRESULT CALLBACK wnd_proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_TIMER: {
        int ti;
        if (wp == 3) {
            KillTimer(hwnd, 3);
            close_all_windows();
            return 0;
        }
        if (wp == 1) {
            if (H.slot_count > 0 && hwnd == H.slots[0].hwnd) {
                refresh_when_due();
                pull_data();
                sync_state();
                /* 数据定时器只更新状态，不在这里整面重绘：wp==2 的动效
                 * 定时器会在同一档期内重绘。两个定时器都 InvalidateRect
                 * 会让同一帧被排队两次，1fps 下等于白烧一遍整面光栅。 */
            }
        } else if (wp == 2) {
            /* 未选中的显示器只画一次黑底，不必每帧重复填充 2880x1620。 */
            ti = slot_index(hwnd);
            if (ti >= 0 && H.slots[ti].live)
                InvalidateRect(hwnd, NULL, FALSE);
        }
        return 0;
    }

    case WM_PAINT: {
        PAINTSTRUCT ps;
        int idx;
        saver_slot *s;
        BeginPaint(hwnd, &ps);
        idx = slot_index(hwnd);
        if (idx >= 0) {
            s = &H.slots[idx];
            sync_state();
            g_state.monitor_index = s->monitor_index;
            paint_slot(s, ps.hdc);
        }
        EndPaint(hwnd, &ps);
        return 0;
    }

    case WM_ERASEBKGND:
        return 1;

    case WM_SETCURSOR:
        if (LOWORD(lp) == HTCLIENT) {
            SetCursor(NULL);
            return TRUE;
        }
        break;

    case WM_SETTINGCHANGE:
        if (!H.preview && H.slot_count > 0 && hwnd == H.slots[0].hwnd) {
            const saver_style *previous=&CCM_STYLE;
            char prev[32];
            int changed;
            lstrcpynA(prev, H.theme, sizeof(prev));
            load_ui_options();
            pull_data();
            sync_state();
            apply_display_mask();
            changed = lstrcmpiA(prev, H.theme) != 0;
#ifdef CCM_MULTI_THEME
            if (changed) {
                int i;
                previous->release();
                sync_state();
                CCM_STYLE.init(&g_state);
                for (i = 0; i < H.slot_count; ++i)
                    if (H.slots[i].hwnd) InvalidateRect(H.slots[i].hwnd, NULL, FALSE);
            }
#else
            (void)changed;
#endif
            dbg_log("WM_SETTINGCHANGE: display_mask=%u theme=%s changed=%d",
                    H.display_mask, H.theme, changed);
        }
        return 0;

    case WM_MOUSEMOVE: {
        POINT pt;
        double dist;
        if (H.preview) return 0;
        GetCursorPos(&pt);
        if (!H.have_cursor) {
            H.base_cursor = pt;
            H.last_cursor = pt;
            H.have_cursor = 1;
            return 0;
        }
        if (GetTickCount64() - H.start_tick < 1500) {
            H.base_cursor = pt;
            H.last_cursor = pt;
            return 0;
        }
        H.last_cursor = pt;
        {
            double dx = (double)pt.x - (double)H.base_cursor.x;
            double dy = (double)pt.y - (double)H.base_cursor.y;
            dist = sqrt(dx * dx + dy * dy);
        }
        if (dist > SAVER_MOUSE_GUARD) {
            dbg_log("exit: mouse moved %.1f px", dist);
            close_all_windows();
        }
        return 0;
    }

    case WM_LBUTTONDOWN:
    case WM_RBUTTONDOWN:
    case WM_MBUTTONDOWN:
        if (!H.preview) {
            dbg_log("exit: mouse button 0x%04x", msg);
            close_all_windows();
        }
        return 0;

    case WM_KEYDOWN:
        if (!H.preview) {
            dbg_log("exit: key 0x%02x", (unsigned)wp);
            close_all_windows();
        }
        return 0;

    case WM_SYSCOMMAND:
        if (!H.preview) return 0;
        break;

    case WM_POWERBROADCAST:
        if (!H.preview && (wp == PBT_APMRESUMEAUTOMATIC || wp == PBT_APMRESUMESUSPEND))
            recover_after_resume();
        return TRUE;

    case WM_DISPLAYCHANGE:
        if (!H.preview) {
            int i;
            for (i = 0; i < H.slot_count; ++i) {
                slot_canvas_destroy(&H.slots[i]);
                if (H.slots[i].hwnd) InvalidateRect(H.slots[i].hwnd, NULL, FALSE);
            }
        }
        return 0;

    case WM_SIZE:
        if (!H.preview && wp != SIZE_MINIMIZED) {
            int ti = slot_index(hwnd);
            if (ti >= 0) {
                H.slots[ti].w = LOWORD(lp);
                H.slots[ti].h = HIWORD(lp);
                slot_canvas_destroy(&H.slots[ti]);
                InvalidateRect(hwnd, NULL, FALSE);
            }
        }
        return 0;

    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    default:
        break;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

static void open_config(void)
{
    wchar_t exe[MAX_PATH];
    if (GetModuleFileNameW(NULL, exe, MAX_PATH) > 0) {
        wchar_t *slash = wcsrchr(exe, L'\\');
        if (slash) {
            lstrcpyW(slash + 1, L"CCMonitor.V4.Prototype.exe");
            if (GetFileAttributesW(exe) != INVALID_FILE_ATTRIBUTES) {
                ShellExecuteW(NULL, L"open", exe, L"--page=saver", NULL, SW_SHOWNORMAL);
                return;
            }
        }
    }
    ShellExecuteW(NULL, L"open", L"control.exe", L"desk.cpl,,@screensaver", NULL, SW_SHOWNORMAL);
}

/* ---- dump (QA / preview images) ---- */

static int debug_log_enabled(void)
{
    static int enabled = -1;
    if (enabled < 0) {
        const char *v = getenv("CCMONITOR_SAVER_DEBUG");
        enabled = (v && (v[0] == '1' || lstrcmpiA(v, "true") == 0)) ? 1 : 0;
    }
    return enabled;
}

static void dbg_log(const char *fmt, ...)
{
    wchar_t path[MAX_PATH * 2];
    char buf[1024];
    DWORD n, wrote;
    HANDLE f;
    va_list ap;
    wchar_t *slash;
    int len;

    /* 发布版默认不写盘。旧版每帧 append 一次 scr-debug.log，跑几小时就是
     * 10 MB+，既是 I/O 抖动也会拖慢每帧渲染。需要 QA 时显式设
     * CCMONITOR_SAVER_DEBUG=1（/dump 同样适用）。 */
    if (!debug_log_enabled()) return;

    len = GetModuleFileNameW(NULL, path, MAX_PATH);
    if (len <= 0) return;
    slash = wcsrchr(path, L'\\');
    if (!slash) return;
    lstrcpynW(slash + 1, L"scr-debug.log", (int)(MAX_PATH - (slash + 1 - path)));
    f = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                    OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return;
    va_start(ap, fmt);
    n = (DWORD)wvsprintfA(buf, fmt, ap);
    va_end(ap);
    if (n < sizeof(buf) - 2) { buf[n++] = '\r'; buf[n++] = '\n'; }
    WriteFile(f, buf, n, &wrote, NULL);
    CloseHandle(f);
}

static int save_bmp32(const wchar_t *path, const void *bits, int w, int h)
{
    BITMAPFILEHEADER fh;
    BITMAPINFOHEADER ih;
    HANDLE f;
    DWORD wrote;
    int image_size = w * h * 4;
    if (!path || !bits) return 0;
    memset(&fh, 0, sizeof(fh));
    memset(&ih, 0, sizeof(ih));
    ih.biSize = sizeof(ih);
    ih.biWidth = w;
    ih.biHeight = -h;
    ih.biPlanes = 1;
    ih.biBitCount = 32;
    ih.biCompression = BI_RGB;
    ih.biSizeImage = image_size;
    fh.bfType = 0x4D42;
    fh.bfOffBits = sizeof(fh) + sizeof(ih);
    fh.bfSize = fh.bfOffBits + image_size;
    f = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return 0;
    WriteFile(f, &fh, sizeof(fh), &wrote, NULL);
    WriteFile(f, &ih, sizeof(ih), &wrote, NULL);
    WriteFile(f, bits, (DWORD)image_size, &wrote, NULL);
    CloseHandle(f);
    return wrote == (DWORD)image_size;
}

/* ---- preview fixture -------------------------------------------------
 * Some machines have no live quota endpoint (offline / expired proxy).
 * Setting CCMONITOR_SAVER_DEMO=1 before a /dump fills a realistic snapshot
 * so the four style previews can be judged on layout instead of "loading".
 * It never runs in /s, so the installed saver always shows real data. */
static int demo_enabled(void)
{
    wchar_t v[8];
    return GetEnvironmentVariableW(L"CCMONITOR_SAVER_DEMO", v, 8) > 0;
}

static void demo_row(saver_provider *p, int i, const char *level, double used,
                     long long reset_ms, const char *extra)
{
    saver_row *r = &p->rows[i];
    lstrcpynA(r->level, level, sizeof(r->level));
    r->used = used;
    r->reset_ms = reset_ms;
    lstrcpynA(r->extra, extra, sizeof(r->extra));
}

static void demo_seed(void)
{
    long long now = (long long)time(NULL) * 1000LL;
    saver_provider *p;

    memset(&H.providers, 0, sizeof(H.providers));
    H.provider_count = 2;
    H.sampled = 1;
    H.sys.cpu = 37.0;
    H.sys.mem = 62.0;
    H.sys.cuda = 12.0;
    H.sys.vram = 44.0;
    H.sys.has_gpu = 1;
    H.sys.has_cuda = 1;

    p = &H.providers[0];
    lstrcpynA(p->name, "Claude Code", sizeof(p->name));
    p->status = 2;
    p->count = 3;
    demo_row(p, 0, "rolling", 68.0, now + 2LL * 3600000LL + 14LL * 60000LL, "");
    demo_row(p, 1, "weekly", 41.0, now + 3LL * 86400000LL + 6LL * 3600000LL, "");
    demo_row(p, 2, "balance", -1000.0, 0, "$12.40");

    p = &H.providers[1];
    lstrcpynA(p->name, "Codex", sizeof(p->name));
    p->status = 2;
    p->count = 2;
    demo_row(p, 0, "rolling", 83.0, now + 1LL * 3600000LL + 5LL * 60000LL, "");
    demo_row(p, 1, "weekly", 57.0, now + 5LL * 86400000LL, "");

    sync_state();
}

static int dump_frame(const wchar_t *path, int w, int h, int warmup_ms)
{
    HDC screen, mem;
    HBITMAP bmp;
    BITMAPINFO bi;
    void *bits = NULL;
    saver_canvas *cv;
    int ok;

    if (!path || !*path) return 0;
    if (w <= 0) w = 1600;
    if (h <= 0) h = 900;

    /* A preview must not touch the real provider store or schedule network work. */
    if (demo_enabled()) {
        demo_seed();
    } else {
        int slept = 0;
        core_open();
        if (H.core && H.api.refresh_all) H.api.refresh_all(H.core, 1);
        pull_data();
        while (slept < warmup_ms) {
            Sleep(250);
            slept += 250;
            pull_data();
        }
        sync_state();
    }
    g_state.monitor_index = 0;
    /* deterministic mid-animation pose so captures are comparable */
    g_state.t = 12.0;
    CCM_STYLE.init(&g_state);

    memset(&bi, 0, sizeof(bi));
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = w;
    bi.bmiHeader.biHeight = -h;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    bi.bmiHeader.biSizeImage = w * h * 4;

    screen = GetDC(NULL);
    mem = CreateCompatibleDC(screen);
    bmp = CreateDIBSection(screen, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
    ReleaseDC(NULL, screen);
    if (!mem || !bmp || !bits) {
        if (bmp) DeleteObject(bmp);
        if (mem) DeleteDC(mem);
        CCM_STYLE.release();
        core_close();
        return 0;
    }
    SelectObject(mem, bmp);
    cv = cvs_create(mem, w, h, g_d2d, g_dw);
    ok = 0;
    if (cv && cvs_begin(cv)) {
        CCM_STYLE.render(cv, &g_state, w, h);
        ok = cvs_end(cv);
        if (!ok) ok = 1; /* the pixels are still valid for a capture */
    }
    if (cv) cvs_destroy(cv);
    if (ok) ok = save_bmp32(path, bits, w, h);
    DeleteObject(bmp);
    DeleteDC(mem);
    CCM_STYLE.release();
    core_close();
    dbg_log("dump: %ls %dx%d ok=%d", path, w, h, ok);
    return ok;
}

typedef struct mon_ctx {
    RECT r[32];
    int n;
} mon_ctx;

static BOOL CALLBACK enum_mon_cb(HMONITOR m, HDC d, LPRECT rc, LPARAM lp)
{
    mon_ctx *ctx = (mon_ctx *)lp;
    (void)m; (void)d;
    if (ctx->n < 32 && rc) {
        ctx->r[ctx->n] = *rc;
        ctx->n++;
    }
    return TRUE;
}

/* 动效帧率：默认 **1fps**（1000ms）。
 *
 * 依据（本机实测，双 1080p 屏、远程桌面无 GPU，D2D 走软件光栅）：
 *   1fps -> 21% 单核 / 2fps -> 32% / 4fps -> 50% / 25fps -> 94%
 * 也就是说瓶颈是「每帧整面光栅」而不是数据采集；台面上只允许 ≤2 处低频动效
 * （冒号 1Hz 呼吸、分钟淡入），1fps 正好够用。数据本身也是 1Hz 刷新。
 * 需要更顺滑可在有 GPU 的机器上设 CCMONITOR_SAVER_FPS=10..30。 */
static UINT anim_interval_ms(void)
{
    const char *fps = getenv("CCMONITOR_SAVER_FPS");
    int v = 0;
    if (fps) {
        const char *p = fps;
        while (*p >= '0' && *p <= '9') v = v * 10 + (*p++ - '0');
    }
    if (v < 1 || v > 30) v = !strcmp(H.theme,"axis") ? 8 : 1;
    return (UINT)(1000 / v);
}

static void start_timers(void)
{
    int i;
    UINT anim = anim_interval_ms();
    for (i = 0; i < H.slot_count; ++i) {
        if (!H.slots[i].hwnd) continue;
        SetTimer(H.slots[i].hwnd, 2, H.preview ? 40 : anim, NULL);
    }
    if (H.slot_count > 0 && H.slots[0].hwnd)
        SetTimer(H.slots[0].hwnd, 1, H.preview ? 5000 : 1000, NULL);
}

static void raise_windows(void)
{
    int i;
    HWND fg = GetForegroundWindow();
    DWORD fg_thread = fg ? GetWindowThreadProcessId(fg, NULL) : 0;
    DWORD my_thread = GetCurrentThreadId();
    BOOL attached = FALSE;

    if (fg_thread && fg_thread != my_thread) attached = AttachThreadInput(my_thread, fg_thread, TRUE);
    for (i = 0; i < H.slot_count; ++i) {
        if (!H.slots[i].hwnd) continue;
        SetWindowPos(H.slots[i].hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                     SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        BringWindowToTop(H.slots[i].hwnd);
    }
    if (H.hwnd) {
        SetForegroundWindow(H.hwnd);
        SetActiveWindow(H.hwnd);
        SetFocus(H.hwnd);
    }
    if (attached) AttachThreadInput(my_thread, fg_thread, FALSE);
}

static int create_preview_window(HINSTANCE inst, HWND parent)
{
    RECT pr;
    HWND hwnd;
    GetClientRect(parent, &pr);
    if (pr.right <= 0 || pr.bottom <= 0) { pr.right = 152; pr.bottom = 112; }
    hwnd = CreateWindowExW(0, L"CCMonitorSaver", L"CCMonitor",
                           WS_POPUP | WS_VISIBLE, 0, 0, pr.right, pr.bottom,
                           NULL, NULL, inst, NULL);
    if (!hwnd) return 0;
    SetParent(hwnd, parent);
    SetWindowPos(hwnd, NULL, 0, 0, pr.right, pr.bottom,
                 SWP_SHOWWINDOW | SWP_NOZORDER | SWP_NOACTIVATE);
    H.hwnd = hwnd;
    H.slots[0].hwnd = hwnd;
    H.slots[0].monitor_index = 0;
    H.slots[0].live = 1;
    GetClientRect(hwnd, &pr);
    H.slots[0].w = pr.right;
    H.slots[0].h = pr.bottom;
    H.slot_count = 1;
    return 1;
}

static int create_fullscreen_windows(HINSTANCE inst)
{
    mon_ctx ctx;
    int di;
    int created = 0;

    memset(&ctx, 0, sizeof(ctx));
    EnumDisplayMonitors(NULL, NULL, enum_mon_cb, (LPARAM)&ctx);
    dbg_log("monitors=%d mask=%u", ctx.n, H.display_mask);

    for (di = 0; di < ctx.n && H.slot_count < 32; ++di) {
        RECT mr = ctx.r[di];
        int mw = mr.right - mr.left;
        int mh = mr.bottom - mr.top;
        int live;
        HWND one;
        saver_slot *s;

        if (mw <= 0 || mh <= 0) continue;
        live = (H.display_mask == 0) || ((H.display_mask & (1u << di)) != 0);
        one = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, L"CCMonitorSaver",
                              L"CCMonitor", WS_POPUP, mr.left, mr.top, mw, mh,
                              NULL, NULL, inst, NULL);
        if (!one) continue;
        s = &H.slots[H.slot_count];
        s->hwnd = one;
        s->monitor_index = di;
        s->live = live;
        s->w = mw;
        s->h = mh;
        if (!H.hwnd) H.hwnd = one;
        H.slot_count++;
        created++;

        ShowWindow(one, SW_SHOW);
        SetWindowPos(one, HWND_TOPMOST, mr.left, mr.top, mw, mh, SWP_SHOWWINDOW);
    }

    if (created == 0) {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        HWND one = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, L"CCMonitorSaver",
                                   L"CCMonitor", WS_POPUP, x, y, w, h,
                                   NULL, NULL, inst, NULL);
        if (!one) return 0;
        H.hwnd = one;
        H.slots[0].hwnd = one;
        H.slots[0].monitor_index = 0;
        H.slots[0].live = 1;
        H.slots[0].w = w;
        H.slots[0].h = h;
        H.slot_count = 1;
        ShowWindow(one, SW_SHOW);
        SetWindowPos(one, HWND_TOPMOST, x, y, w, h, SWP_SHOWWINDOW);
        created = 1;
    }
    return created;
}

static void enable_dpi_awareness(void)
{
    /* 系统屏保也要按物理像素排版。优先 Per-Monitor V2（4K/多屏不同
     * 缩放比例下不会被 Windows 按系统 DPI 位图拉伸），旧系统再退回
     * SetProcessDPIAware；两者都必须在创建任何窗口前调用。 */
    typedef BOOL (WINAPI *set_pm_dpi_fn)(void *);
    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    if (user32) {
        FARPROC address = GetProcAddress(user32, "SetProcessDpiAwarenessContext");
        set_pm_dpi_fn fn = NULL;
        _Static_assert(sizeof(fn) == sizeof(address), "incompatible Win32 callback size");
        memcpy(&fn, &address, sizeof(fn));
        if (fn && fn((void *)-4)) return; /* DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 */
    }
    SetProcessDPIAware();
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE prev, LPWSTR cmdline, int show)
{
    (void)prev;
    (void)show;
    (void)cmdline;

    enable_dpi_awareness();
    CoInitializeEx(NULL, COINIT_APARTMENTTHREADED);
    H.start_tick = GetTickCount64();
    load_ui_options();

    /* QA / theme preview: /theme:<id> on the command line wins over settings,
     * e.g.  CCMonitor.scr /dump out.bmp 1920 1080 1000 /theme:poster
     * (CCMONITOR_SAVER_THEME=<id> does the same for /s). */
    {
        int targc = 0;
        LPWSTR *targv = CommandLineToArgvW(GetCommandLineW(), &targc);
        int ti;
        for (ti = 1; ti < targc; ++ti) {
            if (!wcsncmp(targv[ti], L"/theme:", 7) && targv[ti][7]) {
                char id[32];
                int m = 0;
                const wchar_t *q = targv[ti] + 7;
                while (*q && m < (int)sizeof(id) - 1) {
                    wchar_t ch = *q++;
                    if (ch >= L'A' && ch <= L'Z') ch = (wchar_t)(ch - L'A' + L'a');
                    id[m++] = (char)ch;
                }
                id[m] = 0;
                lstrcpynA(H.theme, id, sizeof(H.theme));
            }
        }
        if (targv) LocalFree(targv);
    }

    D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, &IID_ID2D1Factory, NULL, (void **)&g_d2d);
    {
        const IID iid = {0xb859ee5a, 0xd838, 0x4b5b, {0xa2, 0xe8, 0x1a, 0xdc, 0x7d, 0x93, 0xdb, 0x48}};
        DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, &iid, (IUnknown **)&g_dw);
    }

    {
        int argc = 0;
        LPWSTR *argv = CommandLineToArgvW(GetCommandLineW(), &argc);
        int preview = 0, preview_seconds = 0;
        HWND parent = NULL;
        HANDLE saver_mutex = NULL;
        int i;
        int style_inited = 0;

        for (i = 1; i + 1 < argc; i++) {
            if (!lstrcmpiW(argv[i], L"/dump")) {
                int dw = (i + 2 < argc) ? _wtoi(argv[i + 2]) : 0;
                int dh = (i + 3 < argc) ? _wtoi(argv[i + 3]) : 0;
                int warm = (i + 4 < argc) ? _wtoi(argv[i + 4]) : 1000;
                int ok = dump_frame(argv[i + 1], dw, dh, warm);
                if (argv) LocalFree(argv);
                if (g_dw) ((IUnknown *)g_dw)->lpVtbl->Release((IUnknown *)g_dw);
                if (g_d2d) ((IUnknown *)g_d2d)->lpVtbl->Release((IUnknown *)g_d2d);
                CoUninitialize();
                return ok ? 0 : 1;
            }
        }
        for (i = 1; i < argc; i++) {
            if (!lstrcmpiW(argv[i], L"/c") || !lstrcmpiW(argv[i], L"-c") ||
                !lstrcmpiW(argv[i], L"/c:") || !lstrcmpiW(argv[i], L"/configure")) {
                open_config();
                if (argv) LocalFree(argv);
                if (g_dw) ((IUnknown *)g_dw)->lpVtbl->Release((IUnknown *)g_dw);
                if (g_d2d) ((IUnknown *)g_d2d)->lpVtbl->Release((IUnknown *)g_d2d);
                CoUninitialize();
                return 0;
            }
        }
        for (i = 1; i + 1 < argc; i++) {
            if (!lstrcmpiW(argv[i], L"/p")) {
                preview = 1;
                parent = (HWND)(LONG_PTR)_wtoi64(argv[i + 1]);
            }
        }
        if (argc >= 2 && (!lstrcmpiW(argv[1], L"/s") || !lstrcmpiW(argv[1], L"-s") || !lstrcmpiW(argv[1], L"/S")))
            preview = 0;

        H.preview = preview;

        /* 单实例：Windows 的屏保触发与应用内空闲监控可能同时拉起 .scr，
         * 两个全屏实例会互相抢置顶和输入队列。只保留第一个。 */
        if (!preview) {
            saver_mutex = CreateMutexW(NULL, TRUE, L"Local\\CCMonitor.Saver.SingleInstance");
            if (saver_mutex && GetLastError() == ERROR_ALREADY_EXISTS) {
                CloseHandle(saver_mutex);
                if (argv) LocalFree(argv);
                if (g_dw) ((IUnknown *)g_dw)->lpVtbl->Release((IUnknown *)g_dw);
                if (g_d2d) ((IUnknown *)g_d2d)->lpVtbl->Release((IUnknown *)g_d2d);
                CoUninitialize();
                return 0;
            }
        }
        for (i = 1; i < argc; ++i) {
            if (!wcsncmp(argv[i], L"/preview:", 9)) {
                int seconds = _wtoi(argv[i] + 9);
                if (seconds >= 1 && seconds <= 60) preview_seconds = seconds;
            }
        }

        {
            WNDCLASSEXW wc;
            memset(&wc, 0, sizeof(wc));
            wc.cbSize = sizeof(wc);
            wc.lpfnWndProc = wnd_proc;
            wc.hInstance = inst;
            wc.hCursor = NULL;
            wc.lpszClassName = L"CCMonitorSaver";
            RegisterClassExW(&wc);
        }

        sync_state();
        CCM_STYLE.init(&g_state);
        style_inited = 1;

        if (preview && parent) {
            if (!create_preview_window(inst, parent)) {
                CCM_STYLE.release();
                if (argv) LocalFree(argv);
                return 0;
            }
            SetTimer(H.slots[0].hwnd, 1, 5000, NULL);
            SetTimer(H.slots[0].hwnd, 2, 40, NULL);
        } else {
            if (!create_fullscreen_windows(inst)) {
                CCM_STYLE.release();
                if (argv) LocalFree(argv);
                return 0;
            }
            start_timers();
            if (preview_seconds > 0 && H.slot_count > 0)
                SetTimer(H.slots[0].hwnd, 3, (UINT)preview_seconds * 1000u, NULL);
            raise_windows();
            ShowCursor(FALSE);
            keep_display_awake();
        }

        {
            int wi;
            for (wi = 0; wi < H.slot_count; ++wi)
                if (H.slots[wi].hwnd) UpdateWindow(H.slots[wi].hwnd);
        }

        core_open();
        pull_data();
        sync_state();
        {
            int wi;
            for (wi = 0; wi < H.slot_count; ++wi)
                if (H.slots[wi].hwnd) InvalidateRect(H.slots[wi].hwnd, NULL, FALSE);
        }
        refresh_when_due();

        {
            MSG msg;
            while (GetMessageW(&msg, NULL, 0, 0) > 0) {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        if (!preview) {
            release_display();
            ShowCursor(TRUE);
        }
        {
            int wi;
            for (wi = 0; wi < H.slot_count; ++wi) slot_release(&H.slots[wi]);
        }
        H.slot_count = 0;
        core_close();
        if (style_inited) CCM_STYLE.release();
        if (saver_mutex) { ReleaseMutex(saver_mutex); CloseHandle(saver_mutex); }
        if (argv) LocalFree(argv);
    }

    if (g_dw) ((IUnknown *)g_dw)->lpVtbl->Release((IUnknown *)g_dw);
    if (g_d2d) ((IUnknown *)g_d2d)->lpVtbl->Release((IUnknown *)g_d2d);
    CoUninitialize();
    return 0;
}
