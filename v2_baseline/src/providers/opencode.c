#include "provider.h"
#include "prov_util.h"
#include "net.h"
#include "json.h"
#include "ccm_util.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void parse_opencode_usage(ccm_result *r, const json_t *j)
{
    static const char *levels[3] = {"rolling", "weekly", "monthly"};
    bool any = false;
    int i;
    for (i = 0; i < 3; ++i) {
        char path[48];
        int lv;
        int ptok;
        double pct;
        snprintf(path, sizeof(path), "usage.%s", levels[i]);
        lv = json_path(j, path);
        if (lv < 0 || !json_is_obj(j, lv)) continue;
        ptok = json_obj_get(j, lv, "percent");
        pct = json_num(j, ptok, -1.0);
        if (pct < 0) continue;
        any = true;
        /* extra is reserved for deepseek-style balance text; passing a
         * window label here made a 0%-used rolling window render as "-"
         * (misread as a balance) instead of "100%". */
        ccm_result_add_window(r, levels[i], pct,
            parse_reset_ms(j, json_obj_get(j, lv, "resetsAt")), NULL);
    }
    if (!any)
        ccm_result_set_error(r, CCM_STATUS_UNVERIFIED,
            "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\xad\xe6\x97\xa0 rolling/weekly/monthly");
}

ccm_result query_opencode(const ccm_provider_cfg *p, const char *proxy)
{
    ccm_result r;
    net_response resp;
    json_t j;
    char *auth = NULL;
    char *h_auth, *h_accept, *h_ua;
    const char *headers[4];
    const char *key = p->api_key ? p->api_key : "";

    memset(&r, 0, sizeof(r));
    r.status = CCM_STATUS_ERROR;
    if (!key[0]) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR, "\xe6\x9c\xaa\xe9\x85\x8d\xe7\xbd\xae API Key");
        return r;
    }

    auth = ccm_strf("Bearer %s", key);
    h_auth = prov_header("Authorization", auth);
    h_accept = prov_header("Accept", "application/json");
    h_ua = prov_header("User-Agent", CCM_UA);
    headers[0] = h_auth; headers[1] = h_accept; headers[2] = h_ua;
    headers[3] = NULL;

    resp = net_request("GET", "https://opencode.ai/zen/go/v1/usage",
                       headers, 3, NULL, prov_proxy_arg(proxy), 12000);
    free(auth); free(h_auth); free(h_accept); free(h_ua);

    if (resp.status_code == 0) {
        char msg[CCM_ERR_LEN];
        snprintf(msg, sizeof(msg), "\xe7\xbd\x91\xe7\xbb\x9c\xe8\xaf\xb7\xe6\xb1\x82\xe5\xa4\xb1\xe8\xb4\xa5\xef\xbc\x9a%s", resp.error);
        ccm_result_set_error(&r, CCM_STATUS_ERROR, msg);
        net_response_free(&resp);
        return r;
    }
    /* 401/403 both mean the credential is rejected -> EXPIRED, matching
     * the volcengine/codex classification. */
    if (resp.status_code == 401 || resp.status_code == 403) {
        char msg[80];
        snprintf(msg, sizeof(msg),
                 "\xe6\x9c\xaa\xe9\x80\x9a\xe8\xbf\x87\xe9\x89\xb4\xe6\x9d\x83"
                 "\xef\xbc\x88HTTP %d\xef\xbc\x89", /* 未通过鉴权（HTTP %d） */
                 resp.status_code);
        ccm_result_set_error(&r, CCM_STATUS_EXPIRED, msg);
        net_response_free(&resp);
        return r;
    }
    if (resp.status_code != 200 || !resp.body) {
        char msg[64];
        snprintf(msg, sizeof(msg), "HTTP %d", resp.status_code);
        ccm_result_set_error(&r, CCM_STATUS_ERROR, msg);
        net_response_free(&resp);
        return r;
    }
    if (!json_parse(&j, resp.body)) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR, "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\x8d\xe6\x98\xaf\xe6\x9c\x89\xe6\x95\x88 JSON");
        net_response_free(&resp);
        return r;
    }

    r.status = CCM_STATUS_OK;
    parse_opencode_usage(&r, &j);
    json_free(&j);
    /* Free the body only after parsing: json_parse() is zero-copy
     * (jsmn tokens point into resp.body), so freeing earlier makes the
     * parser read freed memory (intermittent "no rolling/weekly/monthly"). */
    net_response_free(&resp);
    return r;
}
