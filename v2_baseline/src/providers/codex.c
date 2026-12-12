#include "provider.h"
#include "prov_util.h"
#include "net.h"
#include "json.h"
#include "ccm_util.h"
#include "log.h"

#include <windows.h>
#include <shlobj.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CODEX_CLIENT_ID "app_EMoamEEZ73f0CkXaXp7hrann"

typedef struct {
    wchar_t *path;     /* auth.json path (wide) */
    char *raw;         /* full file text (kept so we can rewrite it) */
    json_t j;          /* parsed */
    int tokens;        /* tokens object token index */
    /* OAuth tokens are opaque and may grow; silently truncating one turns a
     * valid login into an unexplained 401. */
    char access[4096];
    char refresh[4096];
    char account[512];
} codex_auth;

static wchar_t *codex_default_auth_path(void)
{
    wchar_t profile[MAX_PATH];
    wchar_t *path;
    size_t len;
    if (FAILED(SHGetFolderPathW(NULL, CSIDL_PROFILE, NULL, 0, profile)))
        return NULL;
    len = wcslen(profile) + 32;
    path = (wchar_t *)malloc(len * sizeof(wchar_t));
    if (!path) return NULL;
    _snwprintf(path, len, L"%ls\\.codex\\auth.json", profile);
    return path;
}

static bool codex_load(codex_auth *a, const ccm_provider_cfg *p,
                       char *err, size_t err_len)
{
    size_t flen = 0;
    int tok;
    char *at, *rt, *acct;
    memset(a, 0, sizeof(*a));

    if (p->auth_path && *p->auth_path)
        a->path = ccm_utf8_to_wide(p->auth_path);
    else
        a->path = codex_default_auth_path();
    if (!a->path) {
        snprintf(err, err_len, "\xe6\x97\xa0\xe6\xb3\x95\xe5\xae\x9a\xe4\xbd\x8d Codex \xe5\x87\xad\xe6\x8d\xae\xe8\xb7\xaf\xe5\xbe\x84");
        return false;
    }
    a->raw = ccm_read_file(a->path, &flen);
    if (!a->raw) {
        char *u8 = ccm_wide_to_utf8(a->path);
        snprintf(err, err_len,
                 "\xe6\x9c\xaa\xe6\x89\xbe\xe5\x88\xb0 Codex \xe5\x87\xad\xe6\x8d\xae\xef\xbc\x9a%s",
                 u8 ? u8 : "auth.json");
        free(u8);
        free(a->path); a->path = NULL;
        return false;
    }
    if (!json_parse(&a->j, a->raw)) {
        snprintf(err, err_len, "\xe5\x87\xad\xe6\x8d\xae\xe6\x96\x87\xe4\xbb\xb6\xe8\xa7\xa3\xe6\x9e\x90\xe5\xa4\xb1\xe8\xb4\xa5");
        free(a->raw); a->raw = NULL;
        free(a->path); a->path = NULL;
        return false;
    }
    a->tokens = json_path(&a->j, "tokens");
    tok = json_obj_get(&a->j, a->tokens, "access_token");
    at = json_str(&a->j, tok);
    if (!at || !*at) {
        snprintf(err, err_len, "\xe5\x87\xad\xe6\x8d\xae\xe4\xb8\xad\xe7\xbc\xba\xe5\xb0\x91 access_token\xef\xbc\x88\xe8\xaf\xb7 codex login\xef\xbc\x89");
        free(at);
        free(a->raw); a->raw = NULL;
        free(a->path); a->path = NULL;
        json_free(&a->j);
        memset(a, 0, sizeof(*a));
        return false;
    }
    strncpy(a->access, at, sizeof(a->access) - 1);
    free(at);
    rt = json_str(&a->j, json_obj_get(&a->j, a->tokens, "refresh_token"));
    if (rt) { strncpy(a->refresh, rt, sizeof(a->refresh) - 1); free(rt); }
    acct = json_str(&a->j, json_obj_get(&a->j, a->tokens, "account_id"));
    if (acct) { strncpy(a->account, acct, sizeof(a->account) - 1); free(acct); }
    return true;
}

static void codex_free(codex_auth *a)
{
    free(a->path);
    free(a->raw);
    json_free(&a->j);
}

/* Replace the JSON string value of `"key": "...."` inside raw text, locating
 * the key inside the tokens object region. The token values are JWT-ish
 * opaque strings without escaped quotes, so a bounded literal replacement is
 * safe. Writes atomically (tmp + rename). Returns true on success. */
static bool replace_json_string_field(char **raw, const char *key,
                                       const char *new_value)
{
    char pat[64];
    char *found, *colon, *q1, *q2, *out;
    size_t prefix_len, suffix_len, nv_len, out_len;
    snprintf(pat, sizeof(pat), "\"%s\"", key);
    found = strstr(*raw, pat);
    if (!found) return true; /* field absent: nothing to replace */
    colon = strchr(found, ':');
    if (!colon) return false;
    q1 = strchr(colon, '"');
    if (!q1) return false;
    q2 = strchr(q1 + 1, '"');
    if (!q2) return false;
    nv_len = strlen(new_value);
    prefix_len = (size_t)(q1 + 1 - *raw);
    suffix_len = strlen(q2 + 1);
    out_len = prefix_len + nv_len + suffix_len;
    out = (char *)malloc(out_len + 1);
    if (!out) return false;
    memcpy(out, *raw, prefix_len);
    memcpy(out + prefix_len, new_value, nv_len);
    memcpy(out + prefix_len + nv_len, q2 + 1, suffix_len);
    out[out_len] = '\0';
    free(*raw);
    *raw = out;
    return true;
}

static bool codex_persist_tokens(codex_auth *a, const char *access,
                                 const char *refresh, const char *id_token)
{
    char *raw = ccm_strdup(a->raw);
    bool ok = false;
    if (!raw) return false;
    if (!replace_json_string_field(&raw, "access_token", access)) goto out;
    if (refresh && !replace_json_string_field(&raw, "refresh_token", refresh))
        goto out;
    if (id_token && !replace_json_string_field(&raw, "id_token", id_token))
        goto out;
    ok = ccm_write_file_atomic(a->path, raw, strlen(raw));
out:
    free(raw);
    return ok;
}

/* Refresh access_token, write the new tokens back into auth.json preserving
 * the rest of the file (tmp+rename). Mirrors Python _codex_refresh. */
static bool codex_refresh(codex_auth *a, const char *proxy)
{
    net_response resp;
    json_t rj;
    char *form = NULL;
    char *h_ct, *h_ua;
    const char *hdrs[3];
    char *new_at = NULL, *new_rt = NULL, *new_id = NULL;
    bool ok = false;

    if (!a->refresh[0]) return false;
    form = ccm_strf("grant_type=refresh_token&client_id=%s&refresh_token=%s",
                    CODEX_CLIENT_ID, a->refresh);
    if (!form) return false;
    h_ct = prov_header("Content-Type", "application/x-www-form-urlencoded");
    h_ua = prov_header("User-Agent", CCM_UA);
    hdrs[0] = h_ct; hdrs[1] = h_ua; hdrs[2] = NULL;

    resp = net_request("POST", "https://auth.openai.com/oauth/token",
                       hdrs, 2, form, prov_proxy_arg(proxy), 12000);
    free(form);
    free(h_ct); free(h_ua);
    if (resp.status_code == 200 && resp.body && json_parse(&rj, resp.body)) {
        new_at = json_str(&rj, json_path(&rj, "access_token"));
        if (new_at && *new_at) {
            new_rt = json_str(&rj, json_path(&rj, "refresh_token"));
            new_id = json_str(&rj, json_path(&rj, "id_token"));
            strncpy(a->access, new_at, sizeof(a->access) - 1);
            if (new_rt && *new_rt)
                strncpy(a->refresh, new_rt, sizeof(a->refresh) - 1);
            if (!codex_persist_tokens(a, new_at,
                                 (new_rt && *new_rt) ? new_rt : NULL,
                                 (new_id && *new_id) ? new_id : NULL)) {
                /* Rotated refresh_token lost -> the next query is a 401 and
                 * the login is silently bricked; leave a trace. */
                char *u8 = a->path ? ccm_wide_to_utf8(a->path) : NULL;
                log_line("codex: persist tokens FAILED (write auth.json): %s",
                         u8 ? u8 : "(auth.json)");
                free(u8);
            }
            ok = true;
        }
        json_free(&rj);
    }
    free(new_at); free(new_rt); free(new_id);
    net_response_free(&resp);
    return ok;
}

/* A window is only trustworthy when used_percent is present and in [0,100].
 * Missing used_percent used to default to 0 and produce a "normal, 100%
 * remaining" window from a malformed response (B15). json_num's -1 sentinel
 * distinguishes a missing/non-numeric field from a real 0. */
static bool codex_valid_pct(const json_t *j, int tok, double *out)
{
    double pct = json_num(j, tok, -1.0);
    if (pct < 0.0 || pct > 100.0) return false;
    *out = pct;
    return true;
}

void parse_codex_usage(ccm_result *r, const json_t *j)
{
    int rl = json_path(j, "rate_limit");
    static const char *keys[2] = {"primary_window", "secondary_window"};
    (void)rl;
    for (int i = 0; i < 2; ++i) {
        int w = json_obj_get(j, rl, keys[i]);
        double pct;
        if (w >= 0 && json_is_obj(j, w) &&
            codex_valid_pct(j, json_obj_get(j, w, "used_percent"), &pct)) {
            ccm_result_add_window(r, keys[i], pct,
                parse_reset_ms(j, json_obj_get(j, w, "reset_at")),
                NULL);
        }
    }
    {
        int cr = json_path(j, "code_review_rate_limit.primary_window");
        double pct;
        if (cr >= 0 && json_is_obj(j, cr) &&
            codex_valid_pct(j, json_obj_get(j, cr, "used_percent"), &pct)) {
            ccm_result_add_window(r, "code_review", pct,
                parse_reset_ms(j, json_obj_get(j, cr, "reset_at")),
                NULL);
        }
    }
    if (r->window_count == 0)
        ccm_result_set_error(r, CCM_STATUS_UNVERIFIED,
            "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\xad\xe6\x97\xa0 rate_limit \xe7\xaa\x97\xe5\x8f\xa3");
}

ccm_result query_codex(const ccm_provider_cfg *p, const char *proxy)
{
    ccm_result r;
    codex_auth auth;
    char err[CCM_ERR_LEN];
    net_response resp;
    json_t j;
    char *h_au = NULL, *h_acc = NULL, *h_orig = NULL, *h_ua = NULL,
         *h_acct = NULL;
    const char *hdrs[6];
    int nh = 0;
    const char *account = NULL;

    memset(&r, 0, sizeof(r));
    r.status = CCM_STATUS_ERROR;
    if (!codex_load(&auth, p, err, sizeof(err))) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR, err);
        codex_free(&auth);
        return r;
    }
    account = (p->account_id && *p->account_id) ? p->account_id
              : (auth.account[0] ? auth.account : NULL);

    for (int attempt = 0; attempt < 2; ++attempt) {
        char bearer[4200];
        snprintf(bearer, sizeof(bearer), "Bearer %s", auth.access);
        h_au = prov_header("Authorization", bearer);
        h_acc = prov_header("Accept", "application/json");
        h_orig = prov_header("originator", "Codex Desktop");
        h_ua = prov_header("User-Agent", CCM_UA);
        nh = 0;
        hdrs[nh++] = h_au;
        hdrs[nh++] = h_acc;
        hdrs[nh++] = h_orig;
        hdrs[nh++] = h_ua;
        if (account && *account) {
            h_acct = prov_header("ChatGPT-Account-Id", account);
            hdrs[nh++] = h_acct;
        }
        hdrs[nh] = NULL;

        resp = net_request("GET",
                           "https://chatgpt.com/backend-api/wham/usage",
                           hdrs, nh, NULL, prov_proxy_arg(proxy),
                           12000);
        free(h_au); free(h_acc); free(h_orig); free(h_ua); free(h_acct);
        h_au = h_acc = h_orig = h_ua = h_acct = NULL;

        if ((resp.status_code == 401 || resp.status_code == 403)
            && attempt == 0 && codex_refresh(&auth, proxy)) {
            net_response_free(&resp);
            continue; /* retry with refreshed access token */
        }
        break;
    }

    if (resp.status_code == 0) {
        char msg[CCM_ERR_LEN];
        snprintf(msg, sizeof(msg), "\xe7\xbd\x91\xe7\xbb\x9c\xe8\xaf\xb7\xe6\xb1\x82\xe5\xa4\xb1\xe8\xb4\xa5\xef\xbc\x9a%s", resp.error);
        ccm_result_set_error(&r, CCM_STATUS_ERROR, msg);
        codex_free(&auth);
        net_response_free(&resp);
        return r;
    }
    if (resp.status_code == 401 || resp.status_code == 403) {
        char msg[80];
        snprintf(msg, sizeof(msg), "\xe7\x99\xbb\xe5\xbd\x95\xe6\x80\x81\xe5\xb7\xb2\xe5\xa4\xb1\xe6\x95\x88\xef\xbc\x88HTTP %d\xef\xbc\x89", resp.status_code);
        ccm_result_set_error(&r, CCM_STATUS_EXPIRED, msg);
        codex_free(&auth);
        net_response_free(&resp);
        return r;
    }
    if (resp.status_code != 200 || !resp.body || !json_parse(&j, resp.body)) {
        char msg[64];
        snprintf(msg, sizeof(msg), "HTTP %d", resp.status_code);
        ccm_result_set_error(&r, CCM_STATUS_ERROR, msg);
        codex_free(&auth);
        net_response_free(&resp);
        return r;
    }
    codex_free(&auth);

    r.status = CCM_STATUS_OK;
    parse_codex_usage(&r, &j);
    json_free(&j);
    /* Free the body only after parsing: json_parse() is zero-copy
     * (jsmn tokens point into resp.body). */
    net_response_free(&resp);
    return r;
}
