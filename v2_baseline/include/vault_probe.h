/**
 * @file vault_probe.h
 * @brief "自动查找": read the Codex CLI login state that is already on this
 *        machine and hand it back as a prefilled vault entry.
 *
 * Contract that the UI depends on:
 *  - READ ONLY. The probe never writes the source file, never adds an item by
 *    itself and never uploads anything. The caller shows the hit in the draft
 *    form; the entry only exists after the user presses 确定.
 *  - "Not found" is a normal answer (0), not an error: callers show the list
 *    of places that were checked plus a hint ("先运行一次 codex login").
 *  - The account / e-mail in a hit is for display only. It must never be
 *    written into vault.json (see the meta comment in vault.h).
 */
#ifndef CCM_VAULT_PROBE_H
#define CCM_VAULT_PROBE_H

#include <stdbool.h>
#include <windows.h>

typedef enum {
    VAULT_PROBE_AUTH_JSON = 0,   /* ~/.codex/auth.json */
    VAULT_PROBE_ENV              /* OPENAI_API_KEY in the environment */
} vault_probe_src;

typedef struct {
    int   kind;                /* CCM_VK_API */
    char *name;                /* malloc'd UTF-8, e.g. "ChatGPT（Codex CLI）" */
    char *url;
    char *key;                 /* the credential itself */
    vault_probe_src src;
    wchar_t source[MAX_PATH];  /* file the values came from ("" for env) */
    char *hint;                /* one short line shown under the source */
    char *plan;                /* "prolite" or NULL */
    char *exp_iso;             /* "2026-12-13" (UTC date of the token) or NULL */
    char *account;             /* e-mail / account id, display only */
} vault_probe_hit;

/* Scan the default Codex location, then the environment. Returns the number
 * of hits (0 = nothing found) or -1 on bad arguments. */
int  vault_probe_chatgpt(vault_probe_hit *out, int max);

/* Same scan with an injectable path / env switch, so tests never touch the
 * developer's real ~/.codex. */
int  vault_probe_chatgpt_from(const wchar_t *auth_path, bool use_env,
                              vault_probe_hit *out, int max);

/* Release every malloc'd member of `count` hits. Safe on a zeroed array. */
void vault_probe_free(vault_probe_hit *hits, int count);

/* %USERPROFILE%\.codex\auth.json, malloc'd. NULL when the profile folder
 * cannot be resolved. */
wchar_t *vault_probe_default_auth_path(void);

#endif /* CCM_VAULT_PROBE_H */
