#include "provider.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void ccm_result_set_error(ccm_result *r, ccm_status st, const char *msg)
{
    r->status = st;
    r->window_count = 0;
    if (msg) {
        strncpy(r->error, msg, CCM_ERR_LEN - 1);
        r->error[CCM_ERR_LEN - 1] = '\0';
    } else {
        r->error[0] = '\0';
    }
}

void ccm_result_add_window(ccm_result *r, const char *level, double pct,
                           long long reset_ms, const char *extra)
{
    ccm_window *w;
    if (r->window_count >= CCM_MAX_WINDOWS) return;
    w = &r->windows[r->window_count++];
    strncpy(w->level, level ? level : "", sizeof(w->level) - 1);
    w->level[sizeof(w->level) - 1] = '\0';
    w->used_percent = pct;
    w->reset_ms = reset_ms;
    if (extra) {
        strncpy(w->extra, extra, CCM_EXTRA_LEN - 1);
        w->extra[CCM_EXTRA_LEN - 1] = '\0';
    } else {
        w->extra[0] = '\0';
    }
}

/* ---- credential slots ------------------------------------------------- */

const char *provider_field(const ccm_provider_cfg *p, int field)
{
    if (!p) return "";
    switch (field) {
    case CCM_F_AK:        return p->ak ? p->ak : "";
    case CCM_F_SK:        return p->sk ? p->sk : "";
    case CCM_F_PROJECT:   return p->project ? p->project : "";
    case CCM_F_API_KEY:   return p->api_key ? p->api_key : "";
    case CCM_F_AUTH_PATH: return p->auth_path ? p->auth_path : "";
    case CCM_F_ACCOUNT:   return p->account_id ? p->account_id : "";
    default:              return "";
    }
}

void provider_set_field(ccm_provider_cfg *p, int field, char *v)
{
    char **slot;
    if (!p) { free(v); return; }
    switch (field) {
    case CCM_F_AK:        slot = &p->ak;         break;
    case CCM_F_SK:        slot = &p->sk;         break;
    case CCM_F_PROJECT:   slot = &p->project;    break;
    case CCM_F_API_KEY:   slot = &p->api_key;    break;
    case CCM_F_AUTH_PATH: slot = &p->auth_path;  break;
    case CCM_F_ACCOUNT:   slot = &p->account_id; break;
    default:              free(v); return;
    }
    free(*slot);
    *slot = v;
}

/* ---- "is this instance configured?" rules ----------------------------- */

/* 火山 needs an AK/SK pair; Project alone is not a credential. */
static bool volc_has_credentials(const ccm_provider_cfg *p)
{
    const char *ak = provider_field(p, CCM_F_AK);
    const char *sk = provider_field(p, CCM_F_SK);
    return ak[0] && sk[0];
}

/* OpenCode and DeepSeek are plain bearer keys. */
static bool key_has_credentials(const ccm_provider_cfg *p)
{
    return provider_field(p, CCM_F_API_KEY)[0] != '\0';
}

/* Codex reads ~/.codex/auth.json (or a configured path), so it always counts
 * as "has credentials": the query itself reports a missing file. */
static bool codex_has_credentials(const ccm_provider_cfg *p)
{
    (void)p;
    return true;
}

/* ---- kind table ------------------------------------------------------- */

/* 火山方舟's usage endpoint needs the signed V4 pair plus a project. */
static const ccm_field_meta FIELDS_VOLC[] = {
    { CCM_F_AK,      L"Access Key",  true  },
    { CCM_F_SK,      L"Secret Key",  true  },
    { CCM_F_PROJECT, L"Project",     false }
};

static const ccm_field_meta FIELDS_KEY[] = {
    { CCM_F_API_KEY, L"API Key",     true  }
};

static const ccm_field_meta FIELDS_CODEX[] = {
    { CCM_F_AUTH_PATH, L"auth.json \u8def\u5f84\uff08\u7559\u7a7a=\u9ed8\u8ba4\uff09",
      false },
    { CCM_F_ACCOUNT,   L"Account ID\uff08\u7559\u7a7a=\u81ea\u52a8\uff09", false }
};

/* Labels that differ per kind even though the slot is the same. */
static const ccm_field_meta FIELDS_DEEPSEEK[] = {
    { CCM_F_API_KEY, L"API Key\uff08sk- \u5f00\u5934\uff09", true }
};

#define TABLE_ENTRY(slug, name, qfn, flds, cred) \
    { slug, name, qfn, flds, (int)(sizeof(flds) / sizeof((flds)[0])), cred }

static const ccm_provider_kind KINDS[CCM_KIND_COUNT] = {
    TABLE_ENTRY(CCM_SLUG_VOLCENGINE,
                "\xe7\x81\xab\xe5\xb1\xb1\xe6\x96\xb9\xe8\x88\x9f "
                "Coding Plan",
                query_volcengine, FIELDS_VOLC, volc_has_credentials),
    TABLE_ENTRY(CCM_SLUG_OPENCODE, "OpenCode Go",
                query_opencode, FIELDS_KEY, key_has_credentials),
    TABLE_ENTRY(CCM_SLUG_CODEX, "OpenAI Codex (ChatGPT Plan)",
                query_codex, FIELDS_CODEX, codex_has_credentials),
    TABLE_ENTRY(CCM_SLUG_DEEPSEEK,
                "DeepSeek \xe5\xbc\x80\xe6\x94\xbe\xe5\xb9\xb3\xe5\x8f\xb0",
                query_deepseek, FIELDS_DEEPSEEK, key_has_credentials)
};

const ccm_provider_kind *provider_kinds(int *count)
{
    if (count) *count = CCM_KIND_COUNT;
    return KINDS;
}

const ccm_provider_kind *provider_kind(int kind)
{
    if (kind < 0 || kind >= CCM_KIND_COUNT) return NULL;
    return &KINDS[kind];
}

int provider_kind_by_slug(const char *slug)
{
    int i;
    if (!slug) return -1;
    for (i = 0; i < CCM_KIND_COUNT; ++i)
        if (strcmp(slug, KINDS[i].slug) == 0) return i;
    return -1;
}
