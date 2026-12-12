/**
 * @file ccm_api_internal.h
 * @brief Internal types/helpers for ccm_core.dll ABI adapter (not exported).
 */
#ifndef CCM_API_INTERNAL_H
#define CCM_API_INTERNAL_H

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "ccm_api.h"

/* v2 headers (resolved via CMake include dirs) */
#include "config.h"
#include "query.h"
#include "vault.h"
#include "backup.h"
#include "sysmon.h"
#include "singleinstance.h"
#include "ccm_util.h"
#include "log.h"
#include "net.h"

#define CCM_CORE_LAST_ERROR_CAP 256
#define CCM_CORE_EVENT_QUEUE_CAP 64

typedef struct ccm_event_node {
    ccm_event_v1 ev;
} ccm_event_node;

struct ccm_core_t {
    ccm_config *cfg;
    CRITICAL_SECTION lock;

    /* event queue (ring) */
    ccm_event_node events[CCM_CORE_EVENT_QUEUE_CAP];
    uint32_t ev_head;
    uint32_t ev_tail;
    uint32_t ev_count;
    uint64_t ev_seq;
    HANDLE ev_sem; /* signaled when event enqueued */

    /* sink hint */
    ccm_event_sink_v1 sink;
    void *sink_user_data;
    bool has_sink;

    /* message-only pump for v2 query callbacks */
    HWND pump_hwnd;
    HANDLE pump_thread;
    DWORD pump_thread_id;
    volatile LONG query_running;

    /* last error (protected by lock) */
    char last_error[CCM_CORE_LAST_ERROR_CAP];

    /* config dir override (wchar_t), NULL = default */
    wchar_t *config_dir_w;
};

struct ccm_vault_t {
    ccm_vault v;
    bool loaded;
    bool load_error;
    ccm_core_t *owner; /* not owned */
};

struct ccm_backup_preview_t {
    ccm_backup_preview *p; /* v2 preview handle */
};

/* ---- helpers ---- */
void ccm_core_set_error(ccm_core_t *core, const char *msg);
void ccm_core_clear_error(ccm_core_t *core);
const char *ccm_core_get_error_locked(ccm_core_t *core);

ccm_result_t ccm_copy_out_buf(const char *src, char *buf, size_t cap, size_t *out_len);
ccm_result_t ccm_copy_out_buf_w(const wchar_t *src, char *buf, size_t cap, size_t *out_len);

char *ccm_utf8_from_wide_dup(const wchar_t *w);
wchar_t *ccm_wide_from_utf8_dup(const char *u8);

void ccm_core_push_event(ccm_core_t *core, uint32_t type, const char *id_utf8,
                         int32_t code, const char *msg_utf8);

/* UTF-8 safe copy into fixed field */
void ccm_copy_cstr(char *dst, size_t dst_cap, const char *src);

#endif /* CCM_API_INTERNAL_H */
