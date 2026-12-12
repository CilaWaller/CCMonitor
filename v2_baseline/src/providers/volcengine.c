#include "provider.h"
#include "prov_util.h"
#include "net.h"
#include "json.h"
#include "v4sign.h"
#include "ccm_util.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static void utc_now(char x_date[17], char date_short[9])
{
    time_t now = time(NULL);
    struct tm tmv;
    gmtime_s(&tmv, &now);
    if (x_date)     strftime(x_date, 17, "%Y%m%dT%H%M%SZ", &tmv);
    if (date_short) strftime(date_short, 9, "%Y%m%d", &tmv);
}

/* Accept a quota percentage only when Percent is present and in [0,100].
 * -1 is json_num's sentinel for a missing/non-numeric field, so a malformed
 * item can no longer masquerade as "0% used / 100% left" (B15). */
static bool volc_valid_pct(const json_t *j, int tok, double *out)
{
    double pct = json_num(j, tok, -1.0);
    if (pct < 0.0 || pct > 100.0) return false;
    *out = pct;
    return true;
}

/* Parse GetCodingPlanUsage response -> windows (session/weekly/monthly). */
void parse_volc_usage(ccm_result *r, const json_t *j)
{
    int usage = json_path(j, "Result.QuotaUsage");
    int n, i, added = 0;
    static const char *order[3] = {"session", "weekly", "monthly"};
    if (usage < 0 || !json_is_arr(j, usage))
        usage = json_path(j, "QuotaUsage");
    if (usage < 0 || !json_is_arr(j, usage)) {
        ccm_result_set_error(r, CCM_STATUS_UNVERIFIED,
            "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\xad\xe6\x9c\xaa\xe6\x89\xbe\xe5\x88\xb0 QuotaUsage");
        return;
    }
    n = json_arr_len(j, usage);
    r->status = CCM_STATUS_OK;
    /* Emit in fixed order session/weekly/monthly like Python. */
    for (int oi = 0; oi < 3; ++oi) {
        for (i = 0; i < n; ++i) {
            int it = json_arr_at(j, usage, i);
            char *lvl = json_str(j, json_obj_get(j, it, "Level"));
            char *lvl2 = NULL;
            int match = lvl && strcmp(lvl, order[oi]) == 0;
            double pct;
            /* B15: the Level fallback to lowercase `level` must also run when
             * `Level` is absent entirely, not only when it exists but differs. */
            if (!match) {
                lvl2 = json_str(j, json_obj_get(j, it, "level"));
                match = lvl2 && strcmp(lvl2, order[oi]) == 0;
            }
            if (match && volc_valid_pct(j, json_obj_get(j, it, "Percent"), &pct)) {
                int rt = json_obj_get(j, it, "ResetTimestamp");
                if (rt < 0) rt = json_obj_get(j, it, "ResetTime");
                if (rt < 0) rt = json_obj_get(j, it, "NextResetTime");
                ccm_result_add_window(r, order[oi], pct,
                                      parse_reset_ms(j, rt), NULL);
                added++;
            }
            free(lvl); free(lvl2);
        }
    }
    /* OK with zero usable windows is the bug: it renders as "normal, 100%".
     * Report the response as unverifiable instead. */
    if (added == 0) {
        ccm_result_set_error(r, CCM_STATUS_UNVERIFIED,
            "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\xad\xe6\x97\xa0\xe6\x9c\x89\xe6\x95\x88\xe7\x9a\x84\xe9\x85\x8d\xe9\xa2\x9d\xe6\x95\xb0\xe6\x8d\xae");
    }
}

static bool action_not_found(const json_t *j);

/* Inspect ResponseMetadata.Error; sets an error result if present. */
void parse_volc_error(ccm_result *r, const json_t *j)
{
    int meta = json_path(j, "ResponseMetadata.Error");
    if (meta < 0) return;
    if (action_not_found(j)) {
        ccm_result_set_error(r, CCM_STATUS_UNVERIFIED,
            "\xe5\xae\x98\xe6\x96\xb9\xe7\xbd\x91\xe5\x85\xb3\xe4\xb8\x8d\xe6\x94\xaf\xe6\x8c\x81\xe8\xaf\xa5 Action");
        return;
    }
    {
        char *code = json_str(j, json_obj_get(j, meta, "Code"));
        char *emsg = json_str(j, json_obj_get(j, meta, "Message"));
        char buf[CCM_ERR_LEN];
        snprintf(buf, sizeof(buf),
                 "\xe7\xbd\x91\xe5\x85\xb3\xe9\x94\x99\xe8\xaf\xaf %s: %s",
                 code ? code : "", emsg ? emsg : "");
        ccm_result_set_error(r, CCM_STATUS_ERROR, buf);
        free(code); free(emsg);
    }
}

static bool action_not_found(const json_t *j)
{
    int code_tok = json_path(j, "ResponseMetadata.Error.Code");
    char *code = json_str(j, code_tok);
    bool found = false;
    if (code) {
        for (char *c = code; *c; ++c) *c = (char)tolower((unsigned char)*c);
        found = strstr(code, "notfound") || strstr(code, "invalidaction");
    }
    free(code);
    return found;
}

ccm_result query_volcengine(const ccm_provider_cfg *p, const char *proxy)
{
    ccm_result r;
    const char *ak = p->ak ? p->ak : "";
    const char *sk = p->sk ? p->sk : "";
    const char *project = (p->project && *p->project) ? p->project : "default";
    const char *host = "open.volcengineapi.com";
    char x_date[17];
    char *auth_get = NULL, *auth_post = NULL;
    char *get_url = NULL;
    char *encoded_project = NULL;
    char payload[65];
    char body[192];
    net_response resp;
    json_t j;
    bool j_valid = false;
    const char *qk[3] = {"Action", "Version", "ProjectName"};
    const char *qv[3] = {"GetCodingPlanUsage", "2024-01-01", project};
    const char *qk_post[2] = {"Action", "Version"};
    const char *qv_post[2] = {"GetCodingPlanUsage", "2024-01-01"};

    memset(&r, 0, sizeof(r));
    r.status = CCM_STATUS_ERROR;
    if (!ak[0] || !sk[0]) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR,
            "\xe6\x9c\xaa\xe9\x85\x8d\xe7\xbd\xae Access Key / Secret Key");
        return r;
    }
    utc_now(x_date, NULL);

    /* GET first. */
    if (!v4_sign_request("GET", host, "/", qk, qv, 3, "", ak, sk,
                         x_date, "cn-beijing", "ark", &auth_get, payload)) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR, "sign failed");
        return r;
    }
    {
        char *h_auth = prov_header("Authorization", auth_get);
        char *h_date = prov_header("X-Date", x_date);
        char *h_sha = prov_header("X-Content-Sha256", payload);
        char *h_host = prov_header("Host", host);
        char *h_acc = prov_header("Accept", "application/json");
        char *h_ua = prov_header("User-Agent", CCM_UA);
        const char *hdrs[7] = {h_auth, h_date, h_sha, h_host, h_acc, h_ua, NULL};
        /* The URL must contain exactly the query string covered by the V4
         * signature, in the same canonical (sorted) order the signature
         * produced: Action & ProjectName & Version. */
        encoded_project = v4_uri_encode(project);
        get_url = encoded_project ? ccm_strf(
            "https://%s/?Action=GetCodingPlanUsage&ProjectName=%s&Version=2024-01-01",
            host, encoded_project) : NULL;
        /* Blank proxy = auto-detect for all providers (see prov_proxy_arg).
         * "direct" here used to bypass a proxy the machine needs. */
        resp = get_url ? net_request("GET", get_url, hdrs, 6, NULL,
                                     prov_proxy_arg(proxy), 12000)
                       : (net_response){0, NULL, 0, "out of memory"};
        free(get_url); get_url = NULL;
        free(encoded_project); encoded_project = NULL;
        free(h_auth); free(h_date); free(h_sha); free(h_host);
        free(h_acc); free(h_ua);
    }
    if (resp.body)
        j_valid = json_parse(&j, resp.body);

    /* Fallback to POST on 404/405 or action-not-found body. */
    if (resp.status_code == 404 || resp.status_code == 405 ||
        (j_valid && action_not_found(&j))) {
        net_response_free(&resp);
        if (j_valid) { json_free(&j); j_valid = false; }
        {
            /* Escape project for the JSON body (quotes/backslash). */
            char esc[96];
            size_t o = 0;
            const char *s;
            for (s = project; *s && o + 6 < sizeof(esc); ++s) {
                if (*s == '"' || *s == '\\') { esc[o++] = '\\'; esc[o++] = *s; }
                else if ((unsigned char)*s < 0x20) o += (size_t)sprintf(esc + o, "\\u%04x", (unsigned char)*s);
                else esc[o++] = *s;
            }
            esc[o] = '\0';
            snprintf(body, sizeof(body), "{\"ProjectName\":\"%s\"}", esc);
        }
        if (!v4_sign_request("POST", host, "/", qk_post, qv_post, 2, body,
                             ak, sk, x_date, "cn-beijing", "ark",
                             &auth_post, payload)) {
            ccm_result_set_error(&r, CCM_STATUS_ERROR, "sign failed");
            free(auth_get);
            return r;
        }
        {
            char *h_auth = prov_header("Authorization", auth_post);
            char *h_date = prov_header("X-Date", x_date);
            char *h_sha = prov_header("X-Content-Sha256", payload);
            char *h_host = prov_header("Host", host);
            char *h_ct = prov_header("Content-Type", "application/json");
            char *h_acc = prov_header("Accept", "application/json");
            char *h_ua = prov_header("User-Agent", CCM_UA);
            const char *hdrs[8] = {h_auth, h_date, h_sha, h_host, h_ct,
                                   h_acc, h_ua, NULL};
            char url[256];
            snprintf(url, sizeof(url),
                     "https://%s/?Action=GetCodingPlanUsage&Version=2024-01-01",
                     host);
            resp = net_request("POST", url, hdrs, 7, body,
                               prov_proxy_arg(proxy), 12000);
            free(h_auth); free(h_date); free(h_sha); free(h_host);
            free(h_ct); free(h_acc); free(h_ua);
        }
        if (resp.body)
            j_valid = json_parse(&j, resp.body);
    }

    free(auth_get); free(auth_post);
    free(get_url); free(encoded_project);

    if (resp.status_code == 0) {
        char msg[CCM_ERR_LEN];
        snprintf(msg, sizeof(msg), "\xe7\xbd\x91\xe7\xbb\x9c\xe8\xaf\xb7\xe6\xb1\x82\xe5\xa4\xb1\xe8\xb4\xa5\xef\xbc\x9a%s", resp.error);
        ccm_result_set_error(&r, CCM_STATUS_ERROR, msg);
        net_response_free(&resp);
        if (j_valid) json_free(&j);
        return r;
    }
    if (resp.status_code == 401 || resp.status_code == 403) {
        char msg[80];
        snprintf(msg, sizeof(msg), "\xe7\xad\xbe\xe5\x90\x8d/\xe6\x9d\x83\xe9\x99\x90\xe8\xa2\xab\xe6\x8b\x92\xef\xbc\x88HTTP %d\xef\xbc\x89", resp.status_code);
        ccm_result_set_error(&r, CCM_STATUS_EXPIRED, msg);
        net_response_free(&resp);
        if (j_valid) json_free(&j);
        return r;
    }
    if (!j_valid) {
        char msg[80];
        snprintf(msg, sizeof(msg), "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\x8d\xe6\x98\xaf\xe6\x9c\x89\xe6\x95\x88 JSON\xef\xbc\x88HTTP %d\xef\xbc\x89", resp.status_code);
        ccm_result_set_error(&r, CCM_STATUS_ERROR, msg);
        net_response_free(&resp);
        return r;
    }

    if (json_path(&j, "ResponseMetadata.Error") >= 0) {
        parse_volc_error(&r, &j);
        json_free(&j);
        net_response_free(&resp); /* after json_free: jsmn points into body */
        return r;
    }
    parse_volc_usage(&r, &j);
    json_free(&j);
    net_response_free(&resp); /* after json_free: jsmn points into body */
    return r;
}
