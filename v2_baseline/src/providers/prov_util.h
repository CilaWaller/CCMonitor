/**
 * @file prov_util.h
 * @brief Shared helpers for providers: reset-time parsing and a small
 * dynamic header list used across net_request calls.
 */
#ifndef CCM_PROV_UTIL_H
#define CCM_PROV_UTIL_H

#include "net.h"
#include "json.h"
#include "provider.h"

#define CCM_UA "CCMonitor/2.0"

/* Parse a reset time token (ISO-8601 "2026-09-05T12:00:00Z" string, or a
 * numeric epoch in seconds/milliseconds) to epoch milliseconds; 0 if null. */
long long parse_reset_ms(const json_t *j, int tok);

/* Resolve the proxy argument to pass to net_request(). A blank/unset
 * configured proxy MUST mean the same thing for every provider: auto-detect
 * (empty string), never "direct" -- otherwise DeepSeek/volcengine silently
 * bypass a proxy that Codex/OpenCode use. An explicit proxy is passed through
 * unchanged. Pure, so tests can assert the policy without network access. */
const char *prov_proxy_arg(const char *proxy);

/* Malloc'd "Name: value" header string. */
char *prov_header(const char *name, const char *value);

/* ---- settings field display / apply policy (pure, shared with the UI) ----
 *
 * Which credential slots are secrets is owned by the kind table. Both the
 * settings editor (what text to show) and the apply path (what text to write
 * back) go through these helpers, so a non-secret slot can never be
 * round-tripped as the mask placeholder. Codex auth_path/account_id and Volc
 * project are non-secret and must always carry their real value; only real
 * secrets are masked and kept untouched when the mask comes back from a box.
 */
#define CCM_FIELD_MASK "********"

/* True when `field` is a secret of `pc`'s kind. Unknown kind/field = not a
 * secret (never mask a value we cannot classify as secret). */
bool prov_field_is_secret(const ccm_provider_cfg *pc, int field);

/* Text a field editor must display. Empty stays empty; a secret is masked
 * unless `revealed`; a non-secret field always shows its real value. Returns
 * a malloc'd string; caller frees. */
char *prov_field_display_text(const ccm_provider_cfg *pc, int field, bool revealed);

/* Apply editor text `text` to `pc`'s field. A masked or empty secret keeps the
 * stored value; every other value (including an empty non-secret field, which
 * is an intentional clear) is written verbatim. `text` is borrowed, not owned.
 * Returns true when the stored value actually changed. */
bool prov_field_apply_text(ccm_provider_cfg *pc, int field, const char *text);

#endif /* CCM_PROV_UTIL_H */
