/**
 * @file vault.h
 * @brief The password book ("密码本"): API keys, Clash subscriptions and
 *        generic accounts, stored in their own vault.json with DPAPI.
 *
 * Design notes that matter more than the struct layout:
 *
 *  - ONE flat `items` array plus a `kind` slug, not three arrays. One load /
 *    save / validate path, and adding a fourth kind (SSH, mailbox, card...) is
 *    one more row in vault_kind_table[] rather than a new set of branches.
 *  - NO id. Nothing outside this page references a vault item (the floating
 *    bar and the screensaver know nothing about it), so an index is the
 *    identity and there is no "id vs index" drift to debug.
 *  - Sensitive fields are stored as "enc:" + base64 via ccm_dpapi_encrypt,
 *    the same bytes the Python build wrote. A value that fails to decrypt is
 *    kept verbatim: a machine change must never silently blank a password.
 *  - vault.json is its own file precisely so that a downgrade to an older
 *    build -- whose config_save() rewrites config.json from its own schema --
 *    cannot take the passwords down with it.
 */
#ifndef CCM_VAULT_H
#define CCM_VAULT_H

#include <stdbool.h>
#include <stddef.h>

#define CCM_VAULT_MAX      64    /* total items, all kinds together */
#define CCM_VAULT_NAME_MAX 128   /* UTF-8 bytes */
/* One stored value. 4096 because an OpenAI/ChatGPT access token is a JWT of
 * roughly 1.8 KB, and a value truncated at 1 KB would be stored, shown and
 * copied as a key that can never authenticate. */
#define CCM_VAULT_VAL_MAX  4096
/* One prompt. Prompts are the only values here that are meant to be long: a
 * system prompt or a jailbreak recipe runs to a few thousand words, and cut at
 * 4 KB it would be stored, shown and copied as a prompt that silently changed
 * meaning. 32 KB holds roughly 8 K Chinese characters. */
#define CCM_VAULT_TEXT_MAX 32768

enum { CCM_VK_API = 0, CCM_VK_CLASH, CCM_VK_ACCOUNT, CCM_VK_PROMPT,
       CCM_VK_COUNT };

/* Field slots. Global and shared by all kinds, so one CCM_VF_* value means
 * the same thing in JSON, in the form and in the clipboard path. */
enum {
    CCM_VF_URL = 0,     /* api    : endpoint */
    CCM_VF_KEY,         /* api    : API key */
    CCM_VF_SUB,         /* clash  : subscription url */
    CCM_VF_USER,        /* account: user id */
    CCM_VF_PASS,        /* account: password */
    CCM_VF_NOTE,        /* account: free-text note */
    CCM_VF_PROMPT,      /* prompt : the prompt body, multi-line */
    CCM_VF_COUNT
};

typedef struct {
    int   kind;                       /* CCM_VK_* */
    char *name;                       /* UTF-8, never NULL once added */
    char *field[CCM_VF_COUNT];        /* by slot; unused slots stay NULL */
    /* Provenance recorded by the "自动查找" probe. All optional and all
     * non-sensitive: a date, a plan name and an expiry date. The account /
     * e-mail shown next to a probe hit is deliberately NOT stored here. */
    char *probed_at;                  /* "YYYY-MM-DD" */
    char *plan;                       /* "prolite" ... */
    char *exp;                        /* "YYYY-MM-DD" (UTC date of the token) */
} ccm_vault_item;

typedef struct {
    ccm_vault_item items[CCM_VAULT_MAX];
    int count;
} ccm_vault;

/* Table-driven kind description -- the single source of truth for JSON keys,
 * form generation, row rendering, mask decisions and copy-button labels. */
typedef struct {
    int            field;      /* CCM_VF_* */
    const char    *slug;       /* JSON key inside "field" */
    const wchar_t *label;      /* "URL" / "API Key" ... */
    bool           secret;     /* DPAPI-encrypted on disk */
    bool           mask;       /* masked in the list; false = shown plain */
    int            max_len;    /* 0 = CCM_VAULT_VAL_MAX, else this byte budget */
    bool           multiline;  /* the add form needs a multi-line box */
} ccm_vault_field_meta;

typedef struct {
    int         kind;
    const char *slug;
    const char *json_kind;         /* separate, so old names stay readable */
    const wchar_t *title;          /* card title */
    const wchar_t *default_name;   /* "新 API" ... */
    const wchar_t *add_label;      /* "＋ 添加 API" ... */
    const ccm_vault_field_meta *fields;
    int         field_count;
} ccm_vault_kind;

const ccm_vault_kind *vault_kind(int kind);
const ccm_vault_kind *vault_kind_by_slug(const char *slug);   /* NULL if unknown */

/* Mask a UTF-8 value into something safe to put on screen; always NUL
 * terminated. Fixed 4 bullets regardless of length -- the length of a secret
 * is itself information. Head/tail are kept by CHARACTER, not byte. */
void vault_mask_value(const char *u8, char *out, size_t out_sz);

/* Add an item of `kind`; the name is trimmed, empty falls back to the kind's
 * default_name and is truncated to CCM_VAULT_NAME_MAX. Returns the new index
 * or -1 when full. */
int  vault_add(ccm_vault *v, int kind, const char *name);
/* Store a field value: trimmed, then DPAPI-encrypted when the field is
 * declared secret. This is the ONLY place plaintext becomes ciphertext, so
 * "enc:enc:..." can never be produced and nothing is stored unencrypted. */
bool vault_set(ccm_vault *v, int idx, int field, const char *plain);
/* Rename; empty falls back to the kind's default name. */
bool vault_set_name(ccm_vault *v, int idx, const char *name);
/* Record probe provenance (any argument may be NULL/empty to clear it). */
void vault_set_meta(ccm_vault *v, int idx, const char *probed_at,
                    const char *plan, const char *exp);
/* True when `exp` names a date strictly before today (UTC). A missing or
 * malformed date is never "expired": better to show a stale token than to
 * claim a valid one is dead. */
bool vault_expired(const ccm_vault_item *it);
/* Shift later items forward. The vacated tail is cleared, so vault_free() can
 * never reach a pointer that was already released. */
void vault_remove(ccm_vault *v, int idx);
/* Release every string and zero the struct. Safe on a zeroed struct. */
void vault_free(ccm_vault *v);

/* Raw stored value of a field (may be "enc:..." or NULL). */
const char *vault_get(const ccm_vault_item *it, int field);
/* Decrypted plaintext, malloc'd. Returns NULL when the field is empty. When
 * decryption fails the returned string is the raw "enc:" blob, so callers can
 * tell the two apart with ccm_is_encrypted(). */
char *vault_plain(const ccm_vault_item *it, int field);
/* Unlike vault_plain(), reports decryption failure separately from plaintext
 * that happens to start with "enc:". The returned string is caller-owned. */
char *vault_plain_checked(const ccm_vault_item *it, int field, bool *success);
/* Masked display form of a field (empty string when absent). Decryption
 * failures render as "（无法解密）". */
const char *vault_first_masked(const ccm_vault_item *it, int field);
/* One-line preview of a field for the list: whitespace folded to single
 * spaces, cut on a character boundary with a trailing "…". Safe to paint for
 * both encrypted and plaintext values (it decrypts when needed). Returns ""
 * when the field is empty and "（无法解密）" when the ciphertext is foreign. */
const char *vault_preview(const ccm_vault_item *it, int field);

/* Load result: distinguishes "no file yet" (safe empty book) from "file is
 * present but unreadable/corrupt" (the caller must NOT overwrite it). */
typedef enum {
    CCM_VAULT_LOAD_OK = 0,       /* parsed, or no file yet (empty book) */
    CCM_VAULT_LOAD_MISSING,      /* no file yet (also OK, reported explicitly) */
    CCM_VAULT_LOAD_ERROR         /* file exists but read/parse failed */
} ccm_vault_load_status;

/* Load with an explicit status. `migrated` (optional) reports that plaintext
 * secrets were found and encrypted in memory. On CCM_VAULT_LOAD_ERROR the
 * vault is left empty and callers MUST NOT save over the existing file. */
bool vault_load_ex(ccm_vault *v, bool *migrated, ccm_vault_load_status *status);
/* Compatibility wrapper: returns false when the file exists but is corrupt /
 * unreadable; true for a fresh or valid book. */
bool vault_load(ccm_vault *v, bool *migrated);
bool vault_save(const ccm_vault *v);
/* Path of vault.json under %APPDATA%\CCMonitor. NULL on failure. */
wchar_t *vault_file_path(void);

/* ---- portable export / import (cloud backup) ----
 * vault_export_json() writes the whole book as plaintext JSON: every secret is
 * decrypted, because DPAPI ciphertext is useless on another machine. Callers
 * must treat the result as a secret and hand it straight to the passphrase
 * envelope (backup_seal). Caller frees.
 *
 * vault_import_json() reads such a document and re-seals every secret with the
 * current account's DPAPI. merge keeps existing (kind,name) pairs and counts
 * the backup's duplicates as skipped. Neither function writes vault.json. */
char *vault_export_json(const ccm_vault *v);
/* As above, but on failure writes a human-readable reason to `err` (naming the
 * affected item/field when a secret cannot be decrypted). Returns NULL on any
 * failure, including an undecryptable secret -- a portable backup is only
 * valid when every secret could be decrypted. */
char *vault_export_json_ex(const ccm_vault *v, char *err, size_t err_sz);
/* Import is transactional: on any failure (bad JSON, capacity overflow when
 * merging, or an encryption failure) `v` is left byte-for-byte unchanged and
 * false is returned with a reason in `err`. */
bool vault_import_json(ccm_vault *v, const char *json, bool merge,
                       int *added, int *skipped, char *err, size_t err_sz);

/* Date helpers shared with vault_probe.c so "expired" and the probe's
 * probed_at/exp strings can never disagree about what day it is.
 * Both write exactly 11 bytes ("YYYY-MM-DD" + NUL) when `out` is at least 11. */
void vault_format_utc_date(long long unix_secs, char out[11]);
void vault_utc_today(char out[11]);

#endif /* CCM_VAULT_H */
