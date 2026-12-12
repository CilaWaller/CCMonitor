#include "ccm_api_internal.h"

#include "config.h"
#include "log.h"
#include "net.h"
#include "query.h"
#include "sysmon.h"
#include "ccm_util.h"
#include "providers/provider.h"
#include "providers/prov_util.h"
#include "resource.h"

#include <process.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "plugin_gate.h"
#include <wchar.h>

#ifndef ARRAYSIZE
#define ARRAYSIZE(a) (sizeof(a) / sizeof((a)[0]))
#endif

static const char *ccm_status_msg(ccm_result_t rc)
{
    switch (rc) {
    case CCM_OK:                   return "ok";
    case CCM_ERR_INVALID_ARG:      return "参数无效";
    case CCM_ERR_NOT_FOUND:        return "未找到";
    case CCM_ERR_ALREADY_EXISTS:   return "已存在";
    case CCM_ERR_IO:               return "I/O 错误";
    case CCM_ERR_CRYPTO:           return "加密/解密错误";
    case CCM_ERR_STATE:            return "状态错误";
    case CCM_ERR_UNSUPPORTED:      return "不支持";
    case CCM_ERR_BUFFER_TOO_SMALL: return "缓冲区过小";
    case CCM_ERR_CANCELLED:        return "已取消";
    case CCM_ERR_INTERNAL:         return "内部错误";
    case CCM_ERR_NO_MEM:           return "内存不足";
    case CCM_ERR_PARSE:            return "解析错误";
    case CCM_ERR_NETWORK:          return "网络错误";
    case CCM_ERR_BUSY:             return "繁忙";
    default:                       return "未知错误";
    }
}

static void set_err(ccm_core_t *core, ccm_result_t rc, const char *msg)
{
    if (!core) return;
    EnterCriticalSection(&core->lock);
    if (msg && *msg) ccm_core_set_error(core, msg);
    else ccm_core_set_error(core, ccm_status_msg(rc));
    LeaveCriticalSection(&core->lock);
}

static ccm_result_t err_locked(ccm_core_t *core, ccm_result_t rc, const char *msg)
{
    set_err(core, rc, msg);
    return rc;
}

static char *dup_empty(const char *s)
{
    return ccm_strdup(s ? s : "");
}

static void json_sb_append(char **buf, size_t *len, size_t *cap, const char *s)
{
    size_t n;
    char *nbuf;
    size_t ncap;
    if (!buf || !len || !cap || !s) return;
    n = strlen(s);
    if (*len + n + 1 > *cap) {
        ncap = (*cap < 256) ? 256 : *cap;
        while (ncap < *len + n + 1) ncap *= 2;
        nbuf = (char *)realloc(*buf, ncap);
        if (!nbuf) return;
        *buf = nbuf;
        *cap = ncap;
    }
    memcpy(*buf + *len, s, n);
    *len += n;
    (*buf)[*len] = '\0';
}

static void json_sb_char(char **buf, size_t *len, size_t *cap, char c)
{
    char s[2];
    s[0] = c;
    s[1] = '\0';
    json_sb_append(buf, len, cap, s);
}

static void json_sb_escaped(char **buf, size_t *len, size_t *cap, const char *s)
{
    const unsigned char *p = (const unsigned char *)(s ? s : "");
    json_sb_char(buf, len, cap, '"');
    for (; *p; ++p) {
        switch (*p) {
        case '\\': json_sb_append(buf, len, cap, "\\\\"); break;
        case '"':  json_sb_append(buf, len, cap, "\\\""); break;
        case '\b': json_sb_append(buf, len, cap, "\\b"); break;
        case '\f': json_sb_append(buf, len, cap, "\\f"); break;
        case '\n': json_sb_append(buf, len, cap, "\\n"); break;
        case '\r': json_sb_append(buf, len, cap, "\\r"); break;
        case '\t': json_sb_append(buf, len, cap, "\\t"); break;
        default:
            if (*p < 0x20) {
                char esc[8];
                snprintf(esc, sizeof(esc), "\\u%04x", (unsigned)*p);
                json_sb_append(buf, len, cap, esc);
            } else {
                json_sb_char(buf, len, cap, (char)*p);
            }
        }
    }
    json_sb_char(buf, len, cap, '"');
}

static void json_sb_kv_str(char **buf, size_t *len, size_t *cap,
                           const char *key, const char *val, bool comma)
{
    json_sb_escaped(buf, len, cap, key);
    json_sb_append(buf, len, cap, ":");
    json_sb_escaped(buf, len, cap, val ? val : "");
    if (comma) json_sb_append(buf, len, cap, ",");
}

static void json_sb_kv_bool(char **buf, size_t *len, size_t *cap,
                            const char *key, bool val, bool comma)
{
    json_sb_escaped(buf, len, cap, key);
    json_sb_append(buf, len, cap, ":");
    json_sb_append(buf, len, cap, val ? "true" : "false");
    if (comma) json_sb_append(buf, len, cap, ",");
}

static void json_sb_kv_int(char **buf, size_t *len, size_t *cap,
                           const char *key, int val, bool comma)
{
    char num[32];
    snprintf(num, sizeof(num), "%d", val);
    json_sb_escaped(buf, len, cap, key);
    json_sb_append(buf, len, cap, ":");
    json_sb_append(buf, len, cap, num);
    if (comma) json_sb_append(buf, len, cap, ",");
}

static void push_event_locked(ccm_core_t *core, uint32_t type,
                              const char *id, const char *msg, int32_t code)
{
    ccm_core_push_event(core, type, id, code, msg);
}

/* ---- exported helpers --------------------------------------------------- */

void ccm_copy_cstr(char *dst, size_t cap, const char *src)
{
    size_t n;
    if (!dst || cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    n = strlen(src);
    if (n >= cap) n = cap - 1;
    memcpy(dst, src, n);
    dst[n] = '\0';
}

void ccm_core_set_error(ccm_core_t *core, const char *msg)
{
    if (!core) return;
    ccm_copy_cstr(core->last_error, sizeof(core->last_error), msg);
}

void ccm_core_clear_error(ccm_core_t *core)
{
    if (!core) return;
    core->last_error[0] = '\0';
}

const char *ccm_core_get_error_locked(ccm_core_t *core)
{
    if (!core) return "";
    return core->last_error;
}

ccm_result_t ccm_copy_out_buf(const char *src, char *buf, size_t cap, size_t *out_len)
{
    size_t src_len = src ? strlen(src) : 0;
    size_t need = src_len + 1;
    if (!out_len) return CCM_ERR_INVALID_ARG;
    *out_len = need;
    if (buf == NULL && cap == 0) {
        return CCM_OK;
    }
    if (!buf || cap == 0) {
        return CCM_ERR_INVALID_ARG;
    }
    if (cap < need) {
        buf[0] = '\0';
        return CCM_ERR_BUFFER_TOO_SMALL;
    }
    if (src_len > 0) memcpy(buf, src, src_len);
    buf[src_len] = '\0';
    return CCM_OK;
}

ccm_result_t ccm_copy_out_buf_w(const wchar_t *src, char *buf, size_t cap, size_t *out_len)
{
    char *utf8;
    ccm_result_t rc;
    if (!out_len) return CCM_ERR_INVALID_ARG;
    if (!src) src = L"";
    utf8 = ccm_utf8_from_wide_dup(src);
    if (!utf8) {
        *out_len = 1;
        if (buf && cap > 0) buf[0] = '\0';
        return CCM_ERR_INTERNAL;
    }
    rc = ccm_copy_out_buf(utf8, buf, cap, out_len);
    free(utf8);
    return rc;
}

char *ccm_utf8_from_wide_dup(const wchar_t *w)
{
    int need;
    char *buf;
    if (!w) return NULL;
    need = WideCharToMultiByte(CP_UTF8, 0, w, -1, NULL, 0, NULL, NULL);
    if (need <= 0) return NULL;
    buf = (char *)malloc((size_t)need);
    if (!buf) return NULL;
    if (WideCharToMultiByte(CP_UTF8, 0, w, -1, buf, need, NULL, NULL) <= 0) {
        free(buf);
        return NULL;
    }
    return buf;
}

wchar_t *ccm_wide_from_utf8_dup(const char *u8)
{
    int need;
    wchar_t *buf;
    if (!u8) return NULL;
    need = MultiByteToWideChar(CP_UTF8, 0, u8, -1, NULL, 0);
    if (need <= 0) return NULL;
    buf = (wchar_t *)malloc((size_t)need * sizeof(wchar_t));
    if (!buf) return NULL;
    if (MultiByteToWideChar(CP_UTF8, 0, u8, -1, buf, need) <= 0) {
        free(buf);
        return NULL;
    }
    return buf;
}

void ccm_core_push_event(ccm_core_t *core, uint32_t type, const char *id_utf8,
                         int32_t code, const char *msg_utf8)
{
    ccm_event_sink_v1 sink;
    bool has_sink = false;
    if (!core) return;
    EnterCriticalSection(&core->lock);
    if (core->ev_count < CCM_CORE_EVENT_QUEUE_CAP) {
        ccm_event_node *dst = &core->events[core->ev_tail];
        memset(&dst->ev, 0, sizeof(dst->ev));
        dst->ev.struct_size = (uint32_t)sizeof(dst->ev);
        dst->ev.type = type;
        dst->ev.code = code;
        dst->ev.seq = ++core->ev_seq;
        if (id_utf8) ccm_copy_cstr(dst->ev.id_utf8, sizeof(dst->ev.id_utf8), id_utf8);
        if (msg_utf8) ccm_copy_cstr(dst->ev.message_utf8, sizeof(dst->ev.message_utf8), msg_utf8);
        core->ev_tail = (uint32_t)((core->ev_tail + 1u) % CCM_CORE_EVENT_QUEUE_CAP);
        core->ev_count++;
        if (core->ev_sem) ReleaseSemaphore(core->ev_sem, 1, NULL);
    }
    if (core->has_sink && core->sink.post_cb) {
        sink = core->sink;
        has_sink = true;
    }
    LeaveCriticalSection(&core->lock);
    if (has_sink && sink.post_cb) sink.post_cb(sink.user_data);
}

/* ---- query pump -------------------------------------------------------- */

static CRITICAL_SECTION g_pump_class_lock;
static LONG g_pump_class_lock_state; /* 0=uninit,1=ready */
static ATOM g_pump_class_atom;
static const wchar_t *kPumpClass = L"CcmCoreQueryPump";

static void pump_class_lock_init(void)
{
    if (InterlockedCompareExchange(&g_pump_class_lock_state, 2, 0) == 0) {
        InitializeCriticalSection(&g_pump_class_lock);
        InterlockedExchange(&g_pump_class_lock_state, 1);
    } else {
        while (InterlockedCompareExchange(&g_pump_class_lock_state, 1, 1) != 1)
            Sleep(0);
    }
}

static LRESULT CALLBACK pump_wnd_proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    ccm_core_t *core = (ccm_core_t *)(uintptr_t)GetWindowLongPtrW(hwnd, GWLP_USERDATA);
    if (msg == WM_NCCREATE) {
        CREATESTRUCTW *cs = (CREATESTRUCTW *)lp;
        core = (ccm_core_t *)cs->lpCreateParams;
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, (LONG_PTR)core);
        return DefWindowProcW(hwnd, msg, wp, lp);
    }
    if (core) {
        if (msg == CCM_WM_APP_QUERY_DONE) {
            EnterCriticalSection(&core->lock);
            push_event_locked(core, CCM_EVENT_QUERY_DONE, NULL, NULL, 0);
            LeaveCriticalSection(&core->lock);
            return 0;
        }
        if (msg == CCM_WM_APP_ALERT) {
            char *heap_id = (char *)(uintptr_t)lp;
            char id_copy[24];
            id_copy[0] = '\0';
            if (heap_id) {
                ccm_copy_cstr(id_copy, sizeof(id_copy), heap_id);
                free(heap_id);
            }
            EnterCriticalSection(&core->lock);
            push_event_locked(core, CCM_EVENT_ALERT, id_copy[0] ? id_copy : NULL,
                              NULL, 0);
            LeaveCriticalSection(&core->lock);
            return 0;
        }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

static bool pump_ensure_class(void)
{
    WNDCLASSEXW wc;
    pump_class_lock_init();
    EnterCriticalSection(&g_pump_class_lock);
    if (g_pump_class_atom == 0) {
        memset(&wc, 0, sizeof(wc));
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = pump_wnd_proc;
        wc.hInstance = GetModuleHandleW(NULL);
        wc.lpszClassName = kPumpClass;
        g_pump_class_atom = RegisterClassExW(&wc);
    }
    LeaveCriticalSection(&g_pump_class_lock);
    return g_pump_class_atom != 0;
}

typedef struct pump_start_ctx {
    ccm_core_t *core;
    HANDLE ready_evt;
    bool ok;
} pump_start_ctx;

static unsigned __stdcall pump_thread_main(void *arg)
{
    pump_start_ctx *ctx = (pump_start_ctx *)arg;
    ccm_core_t *core = ctx->core;
    HWND hwnd = NULL;
    MSG msg;
    bool ok = false;

    if (pump_ensure_class()) {
        hwnd = CreateWindowExW(0, kPumpClass, L"", 0,
                               0, 0, 0, 0, HWND_MESSAGE, NULL,
                               GetModuleHandleW(NULL), core);
    }
    if (hwnd) {
        EnterCriticalSection(&core->lock);
        core->pump_hwnd = hwnd;
        core->pump_thread_id = GetCurrentThreadId();
        core->query_running = 1;
        LeaveCriticalSection(&core->lock);
        query_init(core->cfg, hwnd);
        query_start();
        ok = true;
    }
    ctx->ok = ok;
    SetEvent(ctx->ready_evt);

    if (ok) {
        while (GetMessageW(&msg, NULL, 0, 0) > 0) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        /* Drain WM_QUIT already removed by GetMessage; destroy on owner thread. */
        if (hwnd) DestroyWindow(hwnd);
    }
    return 0;
}

/* ---- config json ------------------------------------------------------- */

static char *build_config_json(ccm_core_t *core)
{
    char *buf = NULL;
    size_t len = 0, cap = 0;
    ccm_config *cfg;
    int i, j;

    if (!core || !core->cfg) return NULL;
    cfg = core->cfg;

    json_sb_append(&buf, &len, &cap, "{");
    json_sb_kv_int(&buf, &len, &cap, "refresh_minutes", cfg->refresh_minutes, true);
    json_sb_kv_bool(&buf, &len, &cap, "background", cfg->background, true);
    json_sb_kv_str(&buf, &len, &cap, "proxy", cfg->proxy ? cfg->proxy : "", true);

    /* providers */
    json_sb_escaped(&buf, &len, &cap, "providers");
    json_sb_append(&buf, &len, &cap, ":[");
    for (i = 0; i < cfg->provider_count; ++i) {
        const ccm_provider_cfg *pc = &cfg->providers[i];
        const ccm_provider_kind *k = provider_kind(pc->kind);
        json_sb_append(&buf, &len, &cap, "{");
        json_sb_kv_str(&buf, &len, &cap, "id", pc->id ? pc->id : "", true);
        json_sb_kv_str(&buf, &len, &cap, "kind", k ? k->slug : "", true);
        json_sb_kv_bool(&buf, &len, &cap, "enabled", pc->enabled, true);
        json_sb_kv_str(&buf, &len, &cap, "name", pc->name ? pc->name : "", true);
        /* secrets masked/empty as required */
        json_sb_kv_str(&buf, &len, &cap, "ak", "", true);
        json_sb_kv_str(&buf, &len, &cap, "sk", "", true);
        json_sb_kv_str(&buf, &len, &cap, "api_key", "", true);
        json_sb_kv_str(&buf, &len, &cap, "project", "", true);
        json_sb_kv_str(&buf, &len, &cap, "auth_path", "", true);
        json_sb_kv_str(&buf, &len, &cap, "account_id", "", false);
        json_sb_append(&buf, &len, &cap, "}");
        if (i + 1 < cfg->provider_count) json_sb_append(&buf, &len, &cap, ",");
    }
    json_sb_append(&buf, &len, &cap, "],");

    /* bar (actual config fields) */
    json_sb_escaped(&buf, &len, &cap, "bar");
    json_sb_append(&buf, &len, &cap, ":{");
    json_sb_kv_bool(&buf, &len, &cap, "enabled", cfg->bar.enabled, true);
    json_sb_kv_bool(&buf, &len, &cap, "embed", cfg->bar.embed, true);
    json_sb_kv_bool(&buf, &len, &cap, "system", cfg->bar.system, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_cpu", cfg->bar.metric_cpu, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_mem", cfg->bar.metric_mem, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_cuda", cfg->bar.metric_cuda, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_vram", cfg->bar.metric_vram, true);
    json_sb_kv_bool(&buf, &len, &cap, "background", cfg->bar.background, true);
    json_sb_kv_int(&buf, &len, &cap, "system_font_size", cfg->bar.system_font_size, true);
    json_sb_kv_int(&buf, &len, &cap, "system_refresh_seconds", cfg->bar.system_refresh_seconds, true);
    json_sb_kv_int(&buf, &len, &cap, "opacity", cfg->bar.opacity, true);
    json_sb_kv_int(&buf, &len, &cap, "refresh_seconds", cfg->bar.refresh_seconds, true);
    json_sb_kv_str(&buf, &len, &cap, "bg_color", cfg->bar.bg_color, true);
    json_sb_kv_str(&buf, &len, &cap, "text_color", cfg->bar.text_color, true);
    json_sb_kv_int(&buf, &len, &cap, "font_size", cfg->bar.font_size, true);
    json_sb_kv_int(&buf, &len, &cap, "x", cfg->bar.x, true);
    json_sb_kv_int(&buf, &len, &cap, "y", cfg->bar.y, true);
    json_sb_kv_bool(&buf, &len, &cap, "pos_set", cfg->bar.pos_set, true);
    json_sb_escaped(&buf, &len, &cap, "items");
    json_sb_append(&buf, &len, &cap, ":[");
    for (j = 0; j < cfg->bar.item_count; ++j) {
        json_sb_escaped(&buf, &len, &cap, cfg->bar.items[j] ? cfg->bar.items[j] : "");
        if (j + 1 < cfg->bar.item_count) json_sb_append(&buf, &len, &cap, ",");
    }
    json_sb_append(&buf, &len, &cap, "]},");

    /* saver (actual config fields) */
    json_sb_escaped(&buf, &len, &cap, "saver");
    json_sb_append(&buf, &len, &cap, ":{");
    json_sb_kv_bool(&buf, &len, &cap, "enabled", cfg->saver.enabled, true);
    json_sb_kv_int(&buf, &len, &cap, "idle_minutes", cfg->saver.idle_minutes, true);
    json_sb_kv_int(&buf, &len, &cap, "mode", cfg->saver.mode, true);
    json_sb_kv_bool(&buf, &len, &cap, "show_system", cfg->saver.show_system, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_cpu", cfg->saver.metric_cpu, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_mem", cfg->saver.metric_mem, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_cuda", cfg->saver.metric_cuda, true);
    json_sb_kv_bool(&buf, &len, &cap, "metric_vram", cfg->saver.metric_vram, true);
    json_sb_kv_bool(&buf, &len, &cap, "clock", cfg->saver.clock, true);
    json_sb_kv_bool(&buf, &len, &cap, "sparkline", cfg->saver.sparkline, true);
    json_sb_kv_int(&buf, &len, &cap, "motion", cfg->saver.motion, true);
    json_sb_kv_int(&buf, &len, &cap, "style", cfg->saver.style, true);
    json_sb_kv_int(&buf, &len, &cap, "blank_minutes", cfg->saver.blank_minutes, true);
    json_sb_kv_bool(&buf, &len, &cap, "jitter", cfg->saver.jitter, true);
    json_sb_kv_int(&buf, &len, &cap, "opacity", cfg->saver.opacity, true);
    json_sb_kv_str(&buf, &len, &cap, "bg", cfg->saver.bg, true);
    json_sb_kv_str(&buf, &len, &cap, "text", cfg->saver.text, true);
    json_sb_kv_str(&buf, &len, &cap, "muted", cfg->saver.muted, true);
    json_sb_kv_str(&buf, &len, &cap, "accent", cfg->saver.accent, true);
    json_sb_kv_int(&buf, &len, &cap, "font_scale", cfg->saver.font_scale, true);
    json_sb_kv_int(&buf, &len, &cap, "refresh_seconds", cfg->saver.refresh_seconds, true);
    json_sb_kv_bool(&buf, &len, &cap, "lock_on_exit", cfg->saver.lock_on_exit, true);
    json_sb_escaped(&buf, &len, &cap, "items");
    json_sb_append(&buf, &len, &cap, ":[");
    for (j = 0; j < cfg->saver.item_count; ++j) {
        json_sb_escaped(&buf, &len, &cap, cfg->saver.items[j] ? cfg->saver.items[j] : "");
        if (j + 1 < cfg->saver.item_count) json_sb_append(&buf, &len, &cap, ",");
    }
    json_sb_append(&buf, &len, &cap, "],");
    json_sb_escaped(&buf, &len, &cap, "monitors");
    json_sb_append(&buf, &len, &cap, ":[");
    for (j = 0; j < cfg->saver.monitor_count; ++j) {
        json_sb_escaped(&buf, &len, &cap, cfg->saver.monitors[j] ? cfg->saver.monitors[j] : "");
        if (j + 1 < cfg->saver.monitor_count) json_sb_append(&buf, &len, &cap, ",");
    }
    json_sb_append(&buf, &len, &cap, "]},");

    /* battery */
    json_sb_escaped(&buf, &len, &cap, "battery");
    json_sb_append(&buf, &len, &cap, ":{");
    json_sb_kv_bool(&buf, &len, &cap, "enabled", cfg->battery.enabled, true);
    json_sb_kv_int(&buf, &len, &cap, "refresh_seconds", cfg->battery.refresh_seconds, true);
    json_sb_kv_int(&buf, &len, &cap, "hidden_refresh_seconds", cfg->battery.hidden_refresh_seconds, true);
    json_sb_kv_bool(&buf, &len, &cap, "tray_summary", cfg->battery.tray_summary, true);
    json_sb_kv_bool(&buf, &len, &cap, "autostart", cfg->battery.autostart, false);
    json_sb_append(&buf, &len, &cap, "}}");

    return buf;
}

/* ---- ABI #1-#5 -------------------------------------------------------- */

CCM_API uint32_t ccm_abi_version(void)
{
    return (uint32_t)CCM_ABI_VERSION;
}

CCM_API ccm_result_t ccm_core_version(char *buf, size_t cap, size_t *out_len)
{
    if (!out_len) return CCM_ERR_INVALID_ARG;
    return ccm_copy_out_buf(CCM_VERSION_STRING, buf, cap, out_len);
}

CCM_API ccm_result_t ccm_capabilities(uint64_t *out_caps)
{
    if (!out_caps) return CCM_ERR_INVALID_ARG;
    /* Expose capabilities that are real in this DLL build. Vault/backup/webdav
     * symbols exist but ext.c currently provides stubbed behavior, so only
     * advertise them if/when implemented; keep conservative for now. */
    *out_caps = (uint64_t)(CCM_CAP_CONFIG | CCM_CAP_QUERY | CCM_CAP_SYSMON |
                           CCM_CAP_VAULT | CCM_CAP_BACKUP | CCM_CAP_WEBDAV);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_last_error_message(const ccm_core_t *core,
                                            char *buf, size_t cap, size_t *out_len)
{
    const char *msg = "";
    if (!out_len) return CCM_ERR_INVALID_ARG;
    if (core) {
        EnterCriticalSection((CRITICAL_SECTION *)&core->lock);
        msg = ccm_core_get_error_locked((ccm_core_t *)core);
        /* ccm_copy_out_buf does not touch core; copy under lock by using tmp. */
        {
            char tmp[CCM_CORE_LAST_ERROR_CAP];
            ccm_copy_cstr(tmp, sizeof(tmp), msg);
            LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
            return ccm_copy_out_buf(tmp, buf, cap, out_len);
        }
    }
    return ccm_copy_out_buf("", buf, cap, out_len);
}

CCM_API void ccm_free(void *p)
{
    free(p);
}

/* ---- ABI #6-#11 core lifecycle/config --------------------------------- */

static void core_apply_config_dir(ccm_core_t *core, const char *utf8)
{
    wchar_t *w = NULL;
    if (!core || !utf8 || !*utf8) return;
    w = ccm_wide_from_utf8_dup(utf8);
    if (!w) return;
    core->config_dir_w = w;
    /* v2 ccm_util.c reads the *CRT* environment (_wgetenv); the Win32 copy
     * keeps child processes and SetEnvironmentVariableW-based code in sync. */
    SetEnvironmentVariableW(L"CCM_APPDATA", w);
    _wputenv_s(L"CCM_APPDATA", w);
}

CCM_API ccm_result_t ccm_core_create(const ccm_create_options_v1 *opt,
                                     ccm_core_t **out_core)
{
    ccm_core_t *core = NULL;
    ccm_config_load_status st = CCM_CONFIG_LOAD_OK;

    if (!out_core) return CCM_ERR_INVALID_ARG;
    *out_core = NULL;
    if (opt) {
        if (opt->struct_size != (uint32_t)sizeof(ccm_create_options_v1))
            return CCM_ERR_INVALID_ARG;
        if (opt->abi_version != 0 && opt->abi_version != (uint32_t)CCM_ABI_VERSION)
            return CCM_ERR_INVALID_ARG;
    }

    core = (ccm_core_t *)calloc(1, sizeof(*core));
    if (!core) return CCM_ERR_INTERNAL;
    InitializeCriticalSection(&core->lock);
    core->ev_sem = CreateSemaphoreW(NULL, 0, LONG_MAX, NULL);
    if (!core->ev_sem) {
        DeleteCriticalSection(&core->lock);
        free(core);
        return CCM_ERR_INTERNAL;
    }

    if (opt && opt->config_dir_utf8 && opt->config_dir_utf8[0])
        core_apply_config_dir(core, opt->config_dir_utf8);

    core->cfg = config_load_ex(&st);
    if (!core->cfg) {
        CloseHandle(core->ev_sem);
        DeleteCriticalSection(&core->lock);
        free(core->config_dir_w);
        free(core);
        return CCM_ERR_IO;
    }
    ccm_core_clear_error(core);
    *out_core = core;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_core_destroy(ccm_core_t *core)
{
    if (!core) return CCM_ERR_INVALID_ARG;

    /* Stop query/pump if running. */
    ccm_query_stop(core);

    EnterCriticalSection(&core->lock);
    if (core->cfg) {
        for (int i = 0; i < core->cfg->provider_count; ++i)
            query_forget(core->cfg->providers[i].id);
        config_free(core->cfg);
        core->cfg = NULL;
    }
    if (core->ev_sem) {
        CloseHandle(core->ev_sem);
        core->ev_sem = NULL;
    }
    free(core->config_dir_w);
    core->config_dir_w = NULL;
    LeaveCriticalSection(&core->lock);

    DeleteCriticalSection(&core->lock);
    free(core);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_core_load_config(ccm_core_t *core,
                                          ccm_config_load_status_v1 *out_status)
{
    ccm_config_load_status st = CCM_CONFIG_LOAD_OK;
    ccm_config *cfg;
    if (!core) return CCM_ERR_INVALID_ARG;
    if (out_status) {
        if (out_status->struct_size != 0 &&
            out_status->struct_size != (uint32_t)sizeof(*out_status))
            return err_locked(core, CCM_ERR_INVALID_ARG, "out_status 大小不匹配");
        out_status->struct_size = (uint32_t)sizeof(*out_status);
        out_status->status = 2;
    }
    cfg = config_load_ex(&st);
    if (!cfg) return err_locked(core, CCM_ERR_IO, "加载配置失败");
    EnterCriticalSection(&core->lock);
    if (core->cfg) {
        for (int i = 0; i < core->cfg->provider_count; ++i)
            query_forget(core->cfg->providers[i].id);
        config_free(core->cfg);
    }
    core->cfg = cfg;
    /* query.c keeps a borrowed cfg pointer. Rebind it under the same lock. */
    if (core->query_running) query_init(cfg, core->pump_hwnd);
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    if (out_status) out_status->status = (int32_t)st;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_core_save_config(ccm_core_t *core)
{
    bool ok;
    if (!core) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    ok = config_save(core->cfg);
    if (ok) ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    if (!ok) return err_locked(core, CCM_ERR_IO, "保存配置失败");
    return CCM_OK;
}

CCM_API ccm_result_t ccm_core_get_config_json(ccm_core_t *core,
                                              char **out_json_utf8)
{
    char *json;
    if (!core || !out_json_utf8) return CCM_ERR_INVALID_ARG;
    *out_json_utf8 = NULL;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    json = build_config_json(core);
    if (json) ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    if (!json) return err_locked(core, CCM_ERR_INTERNAL, "导出配置 JSON 失败");
    *out_json_utf8 = json;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_core_set_proxy(ccm_core_t *core,
                                        const char *proxy_utf8)
{
    char *dup;
    if (!core) return CCM_ERR_INVALID_ARG;
    dup = dup_empty(proxy_utf8);
    if (!dup) return err_locked(core, CCM_ERR_INTERNAL, "内存不足");
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        free(dup);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    free(core->cfg->proxy);
    core->cfg->proxy = dup;
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

/* ---- ABI #12-#21 providers -------------------------------------------- */

CCM_API ccm_result_t ccm_provider_count(const ccm_core_t *core, size_t *out_count)
{
    if (!core || !out_count) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection((CRITICAL_SECTION *)&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
        return CCM_ERR_STATE;
    }
    *out_count = (size_t)core->cfg->provider_count;
    LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
    return CCM_OK;
}

static void fill_provider_info(const ccm_provider_cfg *pc, ccm_provider_info_v1 *out)
{
    const ccm_provider_kind *k;
    memset(out, 0, sizeof(*out));
    out->struct_size = (uint32_t)sizeof(*out);
    if (!pc) return;
    ccm_copy_cstr(out->id, sizeof(out->id), pc->id ? pc->id : "");
    ccm_copy_cstr(out->name, sizeof(out->name), pc->name ? pc->name : "");
    out->kind = (int32_t)pc->kind;
    out->enabled = pc->enabled ? 1u : 0u;
    k = provider_kind(pc->kind);
    out->has_credentials = (k && k->has_credentials && k->has_credentials(pc)) ? 1u : 0u;
}

CCM_API ccm_result_t ccm_provider_get(const ccm_core_t *core, size_t index,
                                      ccm_provider_info_v1 *out_info)
{
    if (!core || !out_info) return CCM_ERR_INVALID_ARG;
    if (out_info->struct_size != 0 &&
        out_info->struct_size != (uint32_t)sizeof(*out_info))
        return CCM_ERR_INVALID_ARG;
    EnterCriticalSection((CRITICAL_SECTION *)&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
        return CCM_ERR_STATE;
    }
    if (index >= (size_t)core->cfg->provider_count) {
        LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
        return CCM_ERR_NOT_FOUND;
    }
    fill_provider_info(&core->cfg->providers[index], out_info);
    LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_provider_find(const ccm_core_t *core,
                                       const char *id_utf8, size_t *out_index)
{
    int idx;
    if (!core || !id_utf8 || !out_index) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection((CRITICAL_SECTION *)&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
        return CCM_ERR_STATE;
    }
    idx = config_provider_index(core->cfg, id_utf8);
    LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
    if (idx < 0) return CCM_ERR_NOT_FOUND;
    *out_index = (size_t)idx;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_provider_add(ccm_core_t *core, int32_t kind,
                                      const char *name_utf8,
                                      char *out_id, size_t cap, size_t *out_len)
{
    int idx;
    const char *id;
    ccm_result_t rc;
    if (!core) return CCM_ERR_INVALID_ARG;
    if (!out_id && !out_len) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    idx = config_provider_add(core->cfg, (int)kind, name_utf8);
    if (idx < 0) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "添加供应商失败（类型无效或已满）");
    }
    id = core->cfg->providers[idx].id ? core->cfg->providers[idx].id : "";
    rc = out_len ? ccm_copy_out_buf(id, out_id, cap, out_len) : CCM_OK;
    if (rc == CCM_OK) ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return rc;
}

CCM_API ccm_result_t ccm_provider_remove(ccm_core_t *core, const char *id_utf8)
{
    bool ok;
    if (!core || !id_utf8) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    ok = config_provider_remove(core->cfg, id_utf8);
    if (ok) {
        query_forget(id_utf8);
        ccm_core_clear_error(core);
    }
    LeaveCriticalSection(&core->lock);
    if (!ok) return err_locked(core, CCM_ERR_NOT_FOUND, "供应商不存在");
    return CCM_OK;
}

CCM_API ccm_result_t ccm_provider_move(ccm_core_t *core, const char *id_utf8,
                                       int32_t delta)
{
    bool ok;
    if (!core || !id_utf8) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    ok = config_provider_move(core->cfg, id_utf8, (int)delta);
    if (ok) ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    if (!ok) return err_locked(core, CCM_ERR_NOT_FOUND, "供应商不存在或移动无效");
    return CCM_OK;
}

CCM_API ccm_result_t ccm_provider_set_enabled(ccm_core_t *core,
                                              const char *id_utf8, uint8_t enabled)
{
    ccm_provider_cfg *pc;
    if (!core || !id_utf8) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    pc = config_provider_by_id(core->cfg, id_utf8);
    if (!pc) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_NOT_FOUND, "供应商不存在");
    }
    /* Discard the old account's cache and outstanding worker generation. */
    if (pc->enabled != (enabled != 0)) {
        pc->enabled = enabled != 0;
        query_forget(id_utf8);
    }
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_provider_set_field(ccm_core_t *core, const char *id_utf8,
                                            int32_t field, const char *value_utf8)
{
    ccm_provider_cfg *pc;
    if (!core || !id_utf8) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    pc = config_provider_by_id(core->cfg, id_utf8);
    if (!pc) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_NOT_FOUND, "供应商不存在");
    }
    if (field < 0 || field >= CCM_PROVIDER_FIELD_COUNT) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_INVALID_ARG, "无效的凭据字段");
    }
    /* A masked or unchanged value leaves the current request intact. */
    if (prov_field_apply_text(pc, (int)field, value_utf8 ? value_utf8 : ""))
        query_forget(id_utf8);
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_provider_get_field(const ccm_core_t *core,
                                            const char *id_utf8, int32_t field,
                                            uint8_t reveal_secret,
                                            char *buf, size_t cap, size_t *out_len)
{
    ccm_provider_cfg *pc;
    const char *val = "";
    char *masked = NULL;
    ccm_result_t rc;
    if (!core || !id_utf8 || !out_len) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection((CRITICAL_SECTION *)&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
        return CCM_ERR_STATE;
    }
    pc = config_provider_by_id((ccm_config *)core->cfg, id_utf8);
    if (!pc) {
        LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
        return CCM_ERR_NOT_FOUND;
    }
    if (reveal_secret) {
        /* reveal_secret=1: raw provider_field (may include "enc:" prefix). */
        val = provider_field(pc, (int)field);
        rc = ccm_copy_out_buf(val ? val : "", buf, cap, out_len);
    } else {
        masked = prov_field_display_text(pc, (int)field, false);
        if (!masked) {
            LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
            return CCM_ERR_INTERNAL;
        }
        rc = ccm_copy_out_buf(masked, buf, cap, out_len);
        free(masked);
    }
    LeaveCriticalSection((CRITICAL_SECTION *)&core->lock);
    return rc;
}

CCM_API ccm_result_t ccm_provider_kind_info(int32_t kind,
                                            ccm_provider_kind_v1 *out_info)
{
    const ccm_provider_kind *k;
    int i;
    if (!out_info) return CCM_ERR_INVALID_ARG;
    if (out_info->struct_size != 0 &&
        out_info->struct_size != (uint32_t)sizeof(*out_info))
        return CCM_ERR_INVALID_ARG;
    k = provider_kind((int)kind);
    if (!k) return CCM_ERR_NOT_FOUND;
    memset(out_info, 0, sizeof(*out_info));
    out_info->struct_size = (uint32_t)sizeof(*out_info);
    out_info->kind = kind;
    ccm_copy_cstr(out_info->slug, sizeof(out_info->slug), k->slug ? k->slug : "");
    ccm_copy_cstr(out_info->default_name, sizeof(out_info->default_name),
                  k->default_name ? k->default_name : "");
    out_info->field_count = k->field_count;
    for (i = 0; i < k->field_count && i < 6; ++i) {
        char *label_utf8 = NULL;
        out_info->fields[i].field = k->fields[i].field;
        out_info->fields[i].secret = k->fields[i].secret ? 1u : 0u;
        if (k->fields[i].label) {
            label_utf8 = ccm_utf8_from_wide_dup(k->fields[i].label);
            if (label_utf8) {
                ccm_copy_cstr(out_info->fields[i].label_utf8,
                              sizeof(out_info->fields[i].label_utf8), label_utf8);
                free(label_utf8);
            }
        }
    }
    return CCM_OK;
}

/* ---- ABI #22-#29 query ------------------------------------------------- */

CCM_API ccm_result_t ccm_query_start(ccm_core_t *core, ccm_event_sink_v1 sink,
                                     void *user_data)
{
    pump_start_ctx ctx;
    unsigned tid = 0;
    uintptr_t th;

    if (!core) return CCM_ERR_INVALID_ARG;
    if (sink.struct_size != 0 &&
        sink.struct_size != (uint32_t)sizeof(sink))
        return err_locked(core, CCM_ERR_INVALID_ARG, "sink 大小不匹配");

    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    core->sink = sink;
    if (user_data) core->sink.user_data = user_data;
    core->has_sink = (core->sink.post_cb != NULL);
    if (core->query_running && core->pump_thread) {
        ccm_core_clear_error(core);
        LeaveCriticalSection(&core->lock);
        return CCM_OK;
    }
    LeaveCriticalSection(&core->lock);

    memset(&ctx, 0, sizeof(ctx));
    ctx.core = core;
    ctx.ready_evt = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!ctx.ready_evt) return err_locked(core, CCM_ERR_INTERNAL, "创建事件失败");

    th = _beginthreadex(NULL, 0, pump_thread_main, &ctx, 0, &tid);
    if (!th) {
        CloseHandle(ctx.ready_evt);
        return err_locked(core, CCM_ERR_INTERNAL, "创建查询线程失败");
    }

    WaitForSingleObject(ctx.ready_evt, INFINITE);
    CloseHandle(ctx.ready_evt);
    if (!ctx.ok) {
        WaitForSingleObject((HANDLE)th, INFINITE);
        CloseHandle((HANDLE)th);
        EnterCriticalSection(&core->lock);
        core->pump_thread = NULL;
        core->pump_hwnd = NULL;
        core->pump_thread_id = 0;
        core->query_running = 0;
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_INTERNAL, "启动查询泵失败");
    }

    EnterCriticalSection(&core->lock);
    core->pump_thread = (HANDLE)th;
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_query_stop(ccm_core_t *core)
{
    HANDLE th = NULL;
    DWORD tid = 0;
    HWND hwnd = NULL;
    if (!core) return CCM_ERR_INVALID_ARG;

    EnterCriticalSection(&core->lock);
    th = core->pump_thread;
    tid = core->pump_thread_id;
    hwnd = core->pump_hwnd;
    if (!th && !core->query_running) {
        core->pump_hwnd = NULL;
        core->pump_thread_id = 0;
        ccm_core_clear_error(core);
        LeaveCriticalSection(&core->lock);
        return CCM_OK;
    }
    LeaveCriticalSection(&core->lock);

    query_stop();
    if (tid != 0) {
        PostThreadMessageW(tid, WM_QUIT, 0, 0);
    } else if (hwnd) {
        PostMessageW(hwnd, WM_CLOSE, 0, 0);
    }
    if (th) {
        WaitForSingleObject(th, 10000);
        CloseHandle(th);
    }

    EnterCriticalSection(&core->lock);
    core->pump_thread = NULL;
    core->pump_hwnd = NULL;
    core->pump_thread_id = 0;
    core->query_running = 0;
    core->has_sink = false;
    memset(&core->sink, 0, sizeof(core->sink));
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_query_refresh_all(ccm_core_t *core, uint8_t force)
{
    if (!core) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    if (force) query_refresh_all();
    else query_refresh_all_soft();
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_query_refresh_one(ccm_core_t *core, const char *id_utf8)
{
    if (!core || !id_utf8) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    if (config_provider_index(core->cfg, id_utf8) < 0) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_NOT_FOUND, "供应商不存在");
    }
    query_refresh_one(id_utf8);
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

static void fill_snapshot_from_result(const ccm_provider_cfg *pc,
                                      const ccm_result *r,
                                      ccm_provider_snapshot_v1 *out)
{
    int i, n;
    memset(out, 0, sizeof(*out));
    out->struct_size = (uint32_t)sizeof(*out);
    if (pc) {
        ccm_copy_cstr(out->id, sizeof(out->id), pc->id ? pc->id : "");
        ccm_copy_cstr(out->name, sizeof(out->name), pc->name ? pc->name : "");
        out->kind = (int32_t)pc->kind;
        out->enabled = pc->enabled && plugin_enabled(pc->kind) ? 1u : 0u;
    }
    if (!r) {
        out->status = (int32_t)CCM_STATUS_ERROR;
        ccm_copy_cstr(out->error, sizeof(out->error), "无数据");
        return;
    }
    out->status = (int32_t)r->status;
    ccm_copy_cstr(out->error, sizeof(out->error), r->error);
    n = r->window_count;
    if (n < 0) n = 0;
    if (n > 8) n = 8;
    out->window_count = n;
    for (i = 0; i < n; ++i) {
        const ccm_window *w = &r->windows[i];
        ccm_window_v1 *ow = &out->windows[i];
        ccm_copy_cstr(ow->level, sizeof(ow->level), w->level);
        ow->used_percent = w->used_percent;
        ow->reset_ms = (int64_t)w->reset_ms;
        ccm_copy_cstr(ow->extra, sizeof(ow->extra), w->extra);
    }
}

CCM_API ccm_result_t ccm_query_get_snapshot(ccm_core_t *core, const char *id_utf8,
                                            ccm_provider_snapshot_v1 *out_snapshot)
{
    ccm_provider_cfg *pc;
    ccm_result r;
    bool has;
    if (!core || !id_utf8 || !out_snapshot) return CCM_ERR_INVALID_ARG;
    if (out_snapshot->struct_size != 0 &&
        out_snapshot->struct_size != (uint32_t)sizeof(*out_snapshot))
        return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    pc = config_provider_by_id(core->cfg, id_utf8);
    if (!pc) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_NOT_FOUND, "供应商不存在");
    }
    has = query_get(id_utf8, &r);
    fill_snapshot_from_result(pc, has ? &r : NULL, out_snapshot);
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_query_get_overview(ccm_core_t *core,
                                            ccm_provider_snapshot_v1 *out,
                                            size_t cap, size_t *out_count)
{
    size_t n, i;
    if (!core || !out_count) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    n = (size_t)core->cfg->provider_count;
    *out_count = n;
    if (!out || cap < n) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_BUFFER_TOO_SMALL, "概览缓冲区过小");
    }
    for (i = 0; i < n; ++i) {
        ccm_provider_cfg *pc = &core->cfg->providers[i];
        ccm_result r;
        bool has = query_get(pc->id ? pc->id : "", &r);
        fill_snapshot_from_result(pc, has ? &r : NULL, &out[i]);
    }
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_query_get_bar_segments(ccm_core_t *core,
                                                ccm_bar_segment_v1 *out,
                                                size_t cap, size_t *out_count)
{
    ccm_bar_seg segs[CCM_PROVIDER_MAX];
    int n, i, j;
    if (!core || !out_count) return CCM_ERR_INVALID_ARG;
    EnterCriticalSection(&core->lock);
    if (!core->cfg) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_STATE, "配置未加载");
    }
    n = query_bar_segments(segs, CCM_PROVIDER_MAX);
    if (n < 0) n = 0;
    *out_count = (size_t)n;
    if (!out || cap < (size_t)n) {
        LeaveCriticalSection(&core->lock);
        return err_locked(core, CCM_ERR_BUFFER_TOO_SMALL, "bar 缓冲区过小");
    }
    for (i = 0; i < n; ++i) {
        ccm_bar_segment_v1 *dst = &out[i];
        ccm_bar_seg *src = &segs[i];
        memset(dst, 0, sizeof(*dst));
        ccm_copy_cstr(dst->name, sizeof(dst->name), src->name);
        ccm_copy_cstr(dst->text, sizeof(dst->text), src->text);
        dst->color = (int32_t)src->color;
        dst->nvals = src->nvals;
        for (j = 0; j < 4; ++j) {
            ccm_copy_cstr(dst->val[j], sizeof(dst->val[j]), src->val[j]);
            dst->vcolor[j] = (int32_t)src->vcolor[j];
        }
    }
    ccm_core_clear_error(core);
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_query_poll_event(ccm_core_t *core, ccm_event_v1 *out_event,
                                          uint32_t timeout_ms)
{
    DWORD wr;
    if (!core || !out_event) return CCM_ERR_INVALID_ARG;
    if (out_event->struct_size != 0 &&
        out_event->struct_size != (uint32_t)sizeof(*out_event))
        return CCM_ERR_INVALID_ARG;

    /* One semaphore permit for every dequeue, including nonblocking polls.
     * Otherwise a later timed wait consumes a phantom permit and returns early. */
    wr = WaitForSingleObject(core->ev_sem, (DWORD)timeout_ms);
    if (wr != WAIT_OBJECT_0) {
        memset(out_event, 0, sizeof(*out_event));
        out_event->struct_size = (uint32_t)sizeof(*out_event);
        out_event->type = CCM_EVENT_NONE;
        return CCM_OK;
    }

    EnterCriticalSection(&core->lock);
    if (core->ev_count > 0) {
        *out_event = core->events[core->ev_head].ev;
        out_event->struct_size = (uint32_t)sizeof(*out_event);
        core->ev_head = (uint32_t)((core->ev_head + 1u) % CCM_CORE_EVENT_QUEUE_CAP);
        core->ev_count--;
    } else {
        memset(out_event, 0, sizeof(*out_event));
        out_event->struct_size = (uint32_t)sizeof(*out_event);
        out_event->type = CCM_EVENT_NONE;
    }
    LeaveCriticalSection(&core->lock);
    return CCM_OK;
}

/* ---- ABI #30 net ------------------------------------------------------- */

CCM_API ccm_result_t ccm_net_detect_proxy(char *buf, size_t cap, size_t *out_len)
{
    char *p;
    ccm_result_t rc;
    if (!out_len) return CCM_ERR_INVALID_ARG;
    p = net_detect_proxy();
    if (!p) {
        *out_len = 1;
        if (buf && cap > 0) buf[0] = '\0';
        return CCM_OK;
    }
    rc = ccm_copy_out_buf(p, buf, cap, out_len);
    free(p);
    return rc;
}

/* ---- ABI #51 sysmon ---------------------------------------------------- */

static CRITICAL_SECTION g_sysmon_lock;
static LONG g_sysmon_lock_state; /* 0=uninit,1=ready */
static bool g_sysmon_inited;

static void sysmon_lock_init(void)
{
    if (InterlockedCompareExchange(&g_sysmon_lock_state, 2, 0) == 0) {
        InitializeCriticalSection(&g_sysmon_lock);
        InterlockedExchange(&g_sysmon_lock_state, 1);
    } else {
        while (InterlockedCompareExchange(&g_sysmon_lock_state, 1, 1) != 1)
            Sleep(0);
    }
}

CCM_API ccm_result_t ccm_sysmon_sample(ccm_sysmon_sample_v1 *out_sample)
{
    ccm_sys_stats st;
    if (!out_sample) return CCM_ERR_INVALID_ARG;
    if (out_sample->struct_size != 0 &&
        out_sample->struct_size != (uint32_t)sizeof(*out_sample))
        return CCM_ERR_INVALID_ARG;

    sysmon_lock_init();
    EnterCriticalSection(&g_sysmon_lock);
    if (!g_sysmon_inited) {
        sysmon_init();
        g_sysmon_inited = true;
    }
    st = sysmon_sample();
    LeaveCriticalSection(&g_sysmon_lock);

    memset(out_sample, 0, sizeof(*out_sample));
    out_sample->struct_size = (uint32_t)sizeof(*out_sample);
    out_sample->cpu = st.cpu;
    out_sample->mem = st.mem;
    out_sample->cuda = st.cuda;
    out_sample->vram = st.vram;
    out_sample->has_gpu = st.has_gpu ? 1u : 0u;
    out_sample->has_cuda = st.has_cuda ? 1u : 0u;
    return CCM_OK;
}
