/**
 * @file provider.h
 * @brief Uniform provider interface + the provider-*kind* table (internal).
 *
 * Two concepts are kept apart on purpose:
 *
 *   kind      a fixed, compile-time supplier type (火山 / OpenCode / Codex /
 *             DeepSeek). A kind owns the query routine, the default display
 *             name, the credential field list, which of those fields are
 *             secrets, and the "is it configured?" rule. A kind holds no
 *             user data.
 *   instance  a user-added subscription of some kind, stored in
 *             ccm_config.providers[] with its own id, display name and
 *             credentials. The same kind may be instantiated any number of
 *             times, which is what makes "two OpenCode subscriptions" work.
 *
 * Everything a kind knows used to be spread over four switch statements in
 * three files (config.c DEFAULT_NAMES/SENSITIVE, settings_prov.c
 * provider_secret_rows/provider_has_credentials, registry.c ENTRIES); the
 * table below is now the single source of truth.
 */
#ifndef CCM_PROVIDER_H
#define CCM_PROVIDER_H

#include <stdbool.h>

#include "config.h"
#include "json.h"

#define CCM_MAX_WINDOWS 8
#define CCM_EXTRA_LEN  96
#define CCM_ERR_LEN    160

typedef enum {
    CCM_STATUS_OK = 0,      /* windows populated */
    CCM_STATUS_ERROR,       /* transient/network/parse error */
    CCM_STATUS_EXPIRED,     /* auth invalid (401/403) */
    CCM_STATUS_UNVERIFIED   /* endpoint unsupported / needs attention */
} ccm_status;

typedef struct {
    char level[24];         /* session/weekly/monthly/rolling */
    double used_percent;    /* 0..100 */
    long long reset_ms;     /* epoch ms; 0 if unknown */
    char extra[CCM_EXTRA_LEN];
} ccm_window;

typedef struct {
    ccm_status status;
    ccm_window windows[CCM_MAX_WINDOWS];
    int window_count;
    char error[CCM_ERR_LEN];
} ccm_result;

/* Credential slots of ccm_provider_cfg. The numeric values are what the
 * settings page stores in settings_state.secret_field[][], so they must stay
 * stable. */
enum {
    CCM_F_AK        = 0,
    CCM_F_SK        = 1,
    CCM_F_PROJECT   = 2,
    CCM_F_API_KEY   = 3,
    CCM_F_AUTH_PATH = 4,
    CCM_F_ACCOUNT   = 5,
    CCM_F_COUNT     = 6
};

/* One credential field of a kind: which slot, its UI label, and whether the
 * value is a secret (masked in the UI, DPAPI-encrypted on disk). */
typedef struct {
    int field;                 /* CCM_F_* */
    const wchar_t *label;
    bool secret;
} ccm_field_meta;

/* Per-kind entry point. Reads the instance's cfg (plaintext secrets). */
typedef ccm_result (*ccm_query_fn)(const ccm_provider_cfg *cfg, const char *proxy);

typedef struct {
    const char *slug;          /* "opencode"; id prefix and JSON "kind" value */
    const char *default_name;  /* UTF-8 display name offered when adding */
    ccm_query_fn query;
    const ccm_field_meta *fields;
    int field_count;
    /* True when the instance has enough credentials to be worth enabling.
     * Drives the provider page's status dot. */
    bool (*has_credentials)(const ccm_provider_cfg *p);
} ccm_provider_kind;

/* Kind table, indexed by CCM_KIND_*. *count receives CCM_KIND_COUNT. */
const ccm_provider_kind *provider_kinds(int *count);
/* Kind by index, or NULL when out of range. */
const ccm_provider_kind *provider_kind(int kind);
/* Kind index by slug ("opencode"), or -1. Used when parsing config.json. */
int provider_kind_by_slug(const char *slug);
/* Read a credential slot of an instance (never NULL; "" when unset). */
const char *provider_field(const ccm_provider_cfg *p, int field);
/* Write a credential slot (frees the old value; takes ownership of `v`). */
void provider_set_field(ccm_provider_cfg *p, int field, char *v);

/* Result helpers (shared by providers). */
void ccm_result_set_error(ccm_result *r, ccm_status st, const char *msg);
void ccm_result_add_window(ccm_result *r, const char *level, double pct,
                           long long reset_ms, const char *extra);

/* Provider query implementations, one .c file per kind. */
ccm_result query_volcengine(const ccm_provider_cfg *p, const char *proxy);
ccm_result query_opencode(const ccm_provider_cfg *p, const char *proxy);
ccm_result query_codex(const ccm_provider_cfg *p, const char *proxy);
ccm_result query_deepseek(const ccm_provider_cfg *p, const char *proxy);

/* Pure parsers (offline-testable): consume a parsed json_t and fill result.
 * Used by both the live query path and fixture replay tests. */
void parse_opencode_usage(ccm_result *r, const json_t *j);
void parse_deepseek_balance(ccm_result *r, const json_t *j);
void parse_codex_usage(ccm_result *r, const json_t *j);
void parse_volc_usage(ccm_result *r, const json_t *j);
void parse_volc_error(ccm_result *r, const json_t *j);

#endif /* CCM_PROVIDER_H */
