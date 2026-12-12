/**
 * @file ccm_api.h
 * @brief CCMonitor Core stable C ABI (S0.1 skeleton).
 *
 * Authoritative spec: v4_fluid/docs/CCM_CORE_ABI.md §9.
 * 47 exported functions. All strings UTF-8. POD structs are versioned by
 * struct_size as first field. No HWND/UI/Win32 globals exposed.
 */
#ifndef CCM_API_H
#define CCM_API_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ---- export macro ---- */
#if defined(CCM_CORE_BUILDING)
#  define CCM_API __declspec(dllexport)
#else
#  define CCM_API __declspec(dllimport)
#endif

/* ---- ABI version ---- */
#define CCM_ABI_VERSION_MAJOR 1u
#define CCM_ABI_VERSION_MINOR 0u
#define CCM_ABI_VERSION_PATCH 0u
#define CCM_ABI_VERSION \
    ((CCM_ABI_VERSION_MAJOR << 24u) | (CCM_ABI_VERSION_MINOR << 16u) | \
     (CCM_ABI_VERSION_PATCH))

/* ---- result / error codes (§2.2) ---- */
typedef int32_t ccm_result_t;

enum {
    CCM_OK                      = 0,
    CCM_ERR_INVALID_ARG         = 1,
    CCM_ERR_NOT_FOUND           = 2,
    CCM_ERR_NO_MEM              = 3,
    CCM_ERR_IO                  = 4,
    CCM_ERR_PARSE               = 5,
    CCM_ERR_CRYPTO              = 6,
    CCM_ERR_NETWORK             = 7,
    CCM_ERR_BUSY                = 8,
    CCM_ERR_STATE               = 9,
    CCM_ERR_UNSUPPORTED         = 10,
    CCM_ERR_BUFFER_TOO_SMALL    = 11,
    CCM_ERR_ALREADY_EXISTS      = 12,
    CCM_ERR_CANCELLED           = 13,
    CCM_ERR_INTERNAL            = 14
};

/* ---- capabilities bits (#3) ---- */
enum {
    CCM_CAP_CONFIG   = (1u << 0),
    CCM_CAP_QUERY    = (1u << 1),
    CCM_CAP_SYSMON   = (1u << 2),
    CCM_CAP_VAULT    = (1u << 3),
    CCM_CAP_BACKUP   = (1u << 4),
    CCM_CAP_WEBDAV   = (1u << 5)
};

/* ---- opaque handles ---- */
typedef struct ccm_core_t ccm_core_t;
typedef struct ccm_vault_t ccm_vault_t;
typedef struct ccm_backup_preview_t ccm_backup_preview_t;

/* ---- POD: create options (#6) ---- */
typedef struct ccm_create_options_v1 {
    uint32_t struct_size;        /* must == sizeof(ccm_create_options_v1) */
    uint32_t abi_version;        /* caller expected ABI, e.g. CCM_ABI_VERSION */
    const char *config_dir_utf8; /* NULL = default %APPDATA%\CCMonitor */
    const char *log_dir_utf8;    /* NULL = default */
    uint32_t flags;              /* reserved, 0 */
} ccm_create_options_v1;

/* ---- POD: config load status (#8) ---- */
typedef struct ccm_config_load_status_v1 {
    uint32_t struct_size;
    int32_t  status; /* 0=OK, 1=MISSING, 2=ERROR (maps ccm_config_load_status) */
} ccm_config_load_status_v1;

/* ---- POD: event (#29) ---- */
typedef struct ccm_event_v1 {
    uint32_t struct_size;
    uint32_t type;           /* CCM_EVENT_* */
    uint64_t seq;
    char     id_utf8[24];    /* provider id / snapshot name */
    int32_t  code;           /* ccm_result_t or provider status */
    char     message_utf8[160];
} ccm_event_v1;

enum {
    CCM_EVENT_NONE       = 0,
    CCM_EVENT_QUERY_DONE = 1,
    CCM_EVENT_ALERT      = 2
};

/* ---- POD: event sink (#22) ---- */
typedef void (*ccm_event_post_cb)(void *user_data);
typedef struct ccm_event_sink_v1 {
    uint32_t struct_size;
    ccm_event_post_cb post_cb; /* hint only: host should poll; no business logic */
    void *user_data;
} ccm_event_sink_v1;

/* ---- POD: provider info (#13) ---- */
typedef struct ccm_provider_info_v1 {
    uint32_t struct_size;
    char     id[24];
    char     name[128];
    int32_t  kind;
    uint8_t  enabled;          /* 0/1 */
    uint8_t  has_credentials;  /* 0/1 */
    uint8_t  reserved[2];
} ccm_provider_info_v1;

/* ---- POD: provider kind field meta (#21) ---- */
typedef struct ccm_provider_kind_field_v1 {
    int32_t field;         /* CCM_F_* slot */
    char    label_utf8[64];
    uint8_t secret;        /* 0/1 */
    uint8_t reserved[3];
} ccm_provider_kind_field_v1;

/* ---- POD: provider kind info (#21) ---- */
typedef struct ccm_provider_kind_v1 {
    uint32_t struct_size;
    int32_t  kind;
    char     slug[24];
    char     default_name[64];
    int32_t  field_count;
    ccm_provider_kind_field_v1 fields[6];
} ccm_provider_kind_v1;

/* ---- POD: window (#26 snapshot member) ---- */
typedef struct ccm_window_v1 {
    char      level[24];
    double    used_percent; /* 0..100 */
    int64_t   reset_ms;     /* epoch ms, 0 if unknown */
    char      extra[96];
} ccm_window_v1;

/* ---- POD: provider snapshot (#26, #27) ---- */
typedef struct ccm_provider_snapshot_v1 {
    uint32_t struct_size;
    char     id[24];
    char     name[128];
    int32_t  kind;
    uint8_t  enabled;      /* 0/1 */
    uint8_t  reserved[3];
    int32_t  status;       /* ccm_status */
    int32_t  window_count;
    ccm_window_v1 windows[8];
    char     error[160];
} ccm_provider_snapshot_v1;

/* ---- POD: bar segment (#28) ---- */
typedef struct ccm_bar_segment_v1 {
    char    name[24];
    char    text[32];
    int32_t color;         /* ccm_seg_color */
    int32_t nvals;
    char    val[4][12];
    int32_t vcolor[4];
} ccm_bar_segment_v1;

/* ---- POD: sysmon sample (#51) ---- */
typedef struct ccm_sysmon_sample_v1 {
    uint32_t struct_size;
    double   cpu;      /* 0..100, -1 unavailable */
    double   mem;      /* 0..100 */
    double   cuda;     /* 0..100, -1 unavailable */
    double   vram;     /* 0..100, -1 unavailable */
    uint8_t  has_gpu;
    uint8_t  has_cuda;
    uint8_t  reserved[6];
} ccm_sysmon_sample_v1;

/* ---- POD: vault item view (#40) ---- */
typedef struct ccm_vault_item_view_v1 {
    uint32_t struct_size;
    int32_t  kind;
    char     name[128];
    char     masked[7][64]; /* CCM_VF_COUNT slots, masked/preview text */
} ccm_vault_item_view_v1;

/* ---- POD: backup cfg (#45-#48) ---- */
/* Fixed-width mirror of v2 ccm_backup_cfg. Strings are UTF-8, NUL-terminated. */
typedef struct ccm_backup_cfg_v1 {
    uint32_t struct_size;
    uint8_t  enabled;
    uint8_t  daily_snapshot;
    uint8_t  reserved[2];
    char     url[512];
    char     save_path[256];
    char     user[128];
    char     pass[256];
    char     passphrase[256];
    int32_t  keep_days;
    int32_t  auto_interval; /* CCM_BK_AUTO_* */
    int64_t  last_run;
    int64_t  last_try;
    char     last_ok[24];
    char     last_err[160];
    char     last_err_at[24];
} ccm_backup_cfg_v1;

/* ---- POD: snapshot (#47) ---- */
/* name[160] aligned with v2 ccm_snapshot.name to avoid silent truncation. */
typedef struct ccm_snapshot_v1 {
    char    name[160];
    int64_t size;
    int64_t mtime; /* unix seconds */
} ccm_snapshot_v1;

/* ---- buffer / ownership convention ----
 * Functions that write text into a caller buffer use (buf, cap, out_len).
 * On success out_len receives the required size INCLUDING the trailing NUL;
 * when cap is too small the function returns CCM_ERR_BUFFER_TOO_SMALL and
 * out_len still receives the required size, so the caller can retry. Passing
 * buf == NULL with cap == 0 only queries the required size. */

/* ---- provider kinds (ABI-prefixed: the v2 headers already own CCM_KIND_*) ---- */
enum {
    CCM_PROVIDER_KIND_VOLCENGINE = 0,
    CCM_PROVIDER_KIND_OPENCODE   = 1,
    CCM_PROVIDER_KIND_CODEX      = 2,
    CCM_PROVIDER_KIND_DEEPSEEK   = 3,
    CCM_PROVIDER_KIND_COUNT      = 4
};

/* Credential slots (the v2 headers already own CCM_F_*) */
enum {
    CCM_PROVIDER_FIELD_AK        = 0,
    CCM_PROVIDER_FIELD_SK        = 1,
    CCM_PROVIDER_FIELD_PROJECT   = 2,
    CCM_PROVIDER_FIELD_API_KEY   = 3,
    CCM_PROVIDER_FIELD_AUTH_PATH = 4,
    CCM_PROVIDER_FIELD_ACCOUNT   = 5,
    CCM_PROVIDER_FIELD_COUNT     = 6
};

/* ---- vault slots (the v2 headers already own CCM_VF_*) ----
 * CCM_VAULT_SLOT_NAME is the item name; pass it to ccm_vault_set_field /
 * ccm_vault_get_field to address the name instead of a value slot. */
enum {
    CCM_VAULT_SLOT_NAME   = -1,
    CCM_VAULT_SLOT_URL    = 0,
    CCM_VAULT_SLOT_KEY    = 1,
    CCM_VAULT_SLOT_SUB    = 2,
    CCM_VAULT_SLOT_USER   = 3,
    CCM_VAULT_SLOT_PASS   = 4,
    CCM_VAULT_SLOT_NOTE   = 5,
    CCM_VAULT_SLOT_PROMPT = 6,
    CCM_VAULT_SLOT_COUNT  = 7
};

/* ---- ABI functions (47) ---- */

/* #1 */  CCM_API uint32_t ccm_abi_version(void);
/* #2 */  CCM_API ccm_result_t ccm_core_version(char *buf, size_t cap, size_t *out_len);
/* #3 */  CCM_API ccm_result_t ccm_capabilities(uint64_t *out_caps);
/* #4 */  CCM_API ccm_result_t ccm_last_error_message(const ccm_core_t *core,
                                                     char *buf, size_t cap,
                                                     size_t *out_len);
/* #5 */  CCM_API void ccm_free(void *p);

/* #6 */  CCM_API ccm_result_t ccm_core_create(const ccm_create_options_v1 *opt,
                                              ccm_core_t **out_core);
/* #7 */  CCM_API ccm_result_t ccm_core_destroy(ccm_core_t *core);
/* #8 */  CCM_API ccm_result_t ccm_core_load_config(ccm_core_t *core,
                                                    ccm_config_load_status_v1 *out_status);
/* #9 */  CCM_API ccm_result_t ccm_core_save_config(ccm_core_t *core);
/* #10 */ CCM_API ccm_result_t ccm_core_get_config_json(ccm_core_t *core,
                                                        char **out_json_utf8);
/* #11 */ CCM_API ccm_result_t ccm_core_set_proxy(ccm_core_t *core,
                                                  const char *proxy_utf8);

/* #12 */ CCM_API ccm_result_t ccm_provider_count(const ccm_core_t *core, size_t *out_count);
/* #13 */ CCM_API ccm_result_t ccm_provider_get(const ccm_core_t *core, size_t index,
                                               ccm_provider_info_v1 *out_info);
/* #14 */ CCM_API ccm_result_t ccm_provider_find(const ccm_core_t *core,
                                                const char *id_utf8, size_t *out_index);
/* #15 */ CCM_API ccm_result_t ccm_provider_add(ccm_core_t *core, int32_t kind,
                                               const char *name_utf8,
                                               char *out_id, size_t cap, size_t *out_len);
/* #16 */ CCM_API ccm_result_t ccm_provider_remove(ccm_core_t *core, const char *id_utf8);
/* #17 */ CCM_API ccm_result_t ccm_provider_move(ccm_core_t *core, const char *id_utf8,
                                                int32_t delta);
/* #18 */ CCM_API ccm_result_t ccm_provider_set_enabled(ccm_core_t *core,
                                                        const char *id_utf8, uint8_t enabled);
/* #19 */ CCM_API ccm_result_t ccm_provider_set_field(ccm_core_t *core, const char *id_utf8,
                                                      int32_t field, const char *value_utf8);
/* #20 */ CCM_API ccm_result_t ccm_provider_get_field(const ccm_core_t *core,
                                                      const char *id_utf8, int32_t field,
                                                      uint8_t reveal_secret,
                                                      char *buf, size_t cap, size_t *out_len);
/* #21 */ CCM_API ccm_result_t ccm_provider_kind_info(int32_t kind,
                                                      ccm_provider_kind_v1 *out_info);

/* #22 */ CCM_API ccm_result_t ccm_query_start(ccm_core_t *core, ccm_event_sink_v1 sink,
                                               void *user_data);
/* #23 */ CCM_API ccm_result_t ccm_query_stop(ccm_core_t *core);
/* #24 */ CCM_API ccm_result_t ccm_query_refresh_all(ccm_core_t *core, uint8_t force);
/* #25 */ CCM_API ccm_result_t ccm_query_refresh_one(ccm_core_t *core, const char *id_utf8);
/* #26 */ CCM_API ccm_result_t ccm_query_get_snapshot(ccm_core_t *core, const char *id_utf8,
                                                      ccm_provider_snapshot_v1 *out_snapshot);
/* #27 */ CCM_API ccm_result_t ccm_query_get_overview(ccm_core_t *core,
                                                     ccm_provider_snapshot_v1 *out,
                                                     size_t cap, size_t *out_count);
/* #28 */ CCM_API ccm_result_t ccm_query_get_bar_segments(ccm_core_t *core,
                                                         ccm_bar_segment_v1 *out,
                                                         size_t cap, size_t *out_count);
/* #29 */ CCM_API ccm_result_t ccm_query_poll_event(ccm_core_t *core, ccm_event_v1 *out_event,
                                                    uint32_t timeout_ms);

/* #30 */ CCM_API ccm_result_t ccm_net_detect_proxy(char *buf, size_t cap, size_t *out_len);

/* #36 */ CCM_API ccm_result_t ccm_vault_open(ccm_core_t *core, ccm_vault_t **out_vault);
/* #37 */ CCM_API ccm_result_t ccm_vault_close(ccm_vault_t *vault);
/* #38 */ CCM_API ccm_result_t ccm_vault_save(ccm_vault_t *vault);
/* #39 */ CCM_API ccm_result_t ccm_vault_count(const ccm_vault_t *vault, size_t *out_count);
/* #40 */ CCM_API ccm_result_t ccm_vault_get_item(const ccm_vault_t *vault, size_t index,
                                                  ccm_vault_item_view_v1 *out_item);
/* #41 */ CCM_API ccm_result_t ccm_vault_add(ccm_vault_t *vault, int32_t kind,
                                             const char *name_utf8, size_t *out_index);
/* #42 */ CCM_API ccm_result_t ccm_vault_set_field(ccm_vault_t *vault, size_t index,
                                                    int32_t field, const char *plain_utf8);
/* #43 */ CCM_API ccm_result_t ccm_vault_get_field(ccm_vault_t *vault, size_t index,
                                                   int32_t field, uint8_t reveal_secret,
                                                   char *buf, size_t cap, size_t *out_len);
/* #44 */ CCM_API ccm_result_t ccm_vault_remove(ccm_vault_t *vault, size_t index);

/* #45 */ CCM_API ccm_result_t ccm_backup_test(const ccm_backup_cfg_v1 *cfg,
                                              char *err, size_t err_cap);
/* #46 */ CCM_API ccm_result_t ccm_backup_run(const ccm_backup_cfg_v1 *cfg,
                                             char *err, size_t err_cap);
/* #47 */ CCM_API ccm_result_t ccm_backup_list_snapshots(const ccm_backup_cfg_v1 *cfg,
                                                         ccm_snapshot_v1 *out, size_t cap,
                                                         size_t *out_count,
                                                         char *err, size_t err_cap);
/* #48 */ CCM_API ccm_result_t ccm_backup_preview_open(const ccm_backup_cfg_v1 *cfg,
                                                       const char *snapshot_name_utf8,
                                                       ccm_backup_preview_t **out_preview,
                                                       int32_t *out_items,
                                                       char *err, size_t err_cap);
/* #49 */ CCM_API ccm_result_t ccm_backup_restore_preview(ccm_backup_preview_t *preview,
                                                          uint8_t merge,
                                                          char *err, size_t err_cap);
/* #50 */ CCM_API ccm_result_t ccm_backup_preview_free(ccm_backup_preview_t *preview);

/* #51 */ CCM_API ccm_result_t ccm_sysmon_sample(ccm_sysmon_sample_v1 *out_sample);

/* #52 */ CCM_API ccm_result_t ccm_singleinstance_acquire(uint8_t *out_is_first,
                                                         uint8_t *out_create_failed);

#ifdef __cplusplus
}
#endif

#endif /* CCM_API_H */
