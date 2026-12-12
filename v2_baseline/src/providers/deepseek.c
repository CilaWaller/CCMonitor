#include "provider.h"
#include "prov_util.h"
#include "net.h"
#include "json.h"
#include "ccm_util.h"
#include "log.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void parse_deepseek_balance(ccm_result *r, const json_t *j)
{
    int arr = json_path(j, "balance_infos");
    int i;
    if (!json_is_arr(j, arr) || json_arr_len(j, arr) == 0) {
        ccm_result_set_error(r, CCM_STATUS_UNVERIFIED,
            "\xe5\x93\x8d\xe5\xba\x94\xe4\xb8\xad\xe6\x97\xa0 balance_infos");
        return;
    }
    for (i = 0; i < json_arr_len(j, arr); ++i) {
        int it = json_arr_at(j, arr, i);
        char *cur = json_str(j, json_obj_get(j, it, "currency"));
        char *bal = json_str(j, json_obj_get(j, it, "total_balance"));
        char extra[CCM_EXTRA_LEN];
        if (!cur) cur = ccm_strdup("CNY");
        if (!bal) bal = ccm_strdup("0.00");
        snprintf(extra, sizeof(extra),
                 "\xe8\xb4\xa6\xe6\x88\xb7\xe4\xbd\x99\xe9\xa2\x9d(%s): %s",
                 cur, bal);
        ccm_result_add_window(r, "balance", 0, 0, extra);
        free(cur); free(bal);
    }
}

ccm_result query_deepseek(const ccm_provider_cfg *p, const char *proxy)
{
    ccm_result r;
    net_response resp;
    json_t j;
    char *auth = NULL;
    const char *headers[4];
    char *h_auth, *h_accept, *h_ua;
    const char *key = p->api_key ? p->api_key : "";

    memset(&r, 0, sizeof(r));
    r.status = CCM_STATUS_ERROR;

    if (!key[0]) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR,
            "\xe6\x9c\xaa\xe9\x85\x8d\xe7\xbd\xae API Key"); /* 未配置 */
        return r;
    }

    auth = ccm_strf("Bearer %s", key);
    h_auth = prov_header("Authorization", auth);
    h_accept = prov_header("Accept", "application/json");
    h_ua = prov_header("User-Agent", CCM_UA);
    headers[0] = h_auth; headers[1] = h_accept; headers[2] = h_ua;
    headers[3] = NULL;

    /* Blank proxy means auto-detect for EVERY provider (see prov_proxy_arg).
     * Passing "direct" here used to force a direct connection, so DeepSeek
     * failed on machines that need a proxy while Codex/OpenCode did not. */
    resp = net_request("GET", "https://api.deepseek.com/user/balance",
                       headers, 3, NULL, prov_proxy_arg(proxy),
                       12000);
    free(auth); free(h_auth); free(h_accept); free(h_ua);

    if (resp.status_code == 0) {
        char msg[CCM_ERR_LEN];
        snprintf(msg, sizeof(msg),
                 "\xe7\xbd\x91\xe7\xbb\x9c\xe8\xaf\xb7\xe6\xb1\x82\xe5\xa4\xb1\xe8\xb4\xa5\xef\xbc\x9a%s",
                 resp.error); /* 网络请求失败 */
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
    if (resp.status_code == 402) {
        ccm_result_set_error(&r, CCM_STATUS_ERROR,
            "\xe8\xb4\xa6\xe6\x88\xb7\xe4\xbd\x99\xe9\xa2\x9d\xe4\xb8\x8d\xe8\xb6\xb3\xef\xbc\x88HTTP 402\xef\xbc\x89");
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
    parse_deepseek_balance(&r, &j);
    json_free(&j);
    /* Free the body only after parsing: json_parse() is zero-copy
     * (jsmn tokens point into resp.body). */
    net_response_free(&resp);
    return r;
}
