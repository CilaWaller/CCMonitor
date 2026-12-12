/**
 * @file vault.c
 * @brief Password-book storage: kind/field tables, masking, CRUD and the
 *        DPAPI-backed vault.json reader/writer.
 *
 * Security notes for anyone touching this file:
 *  - Never log or MessageBox a field value. Callers may log the kind and the
 *    item index only.
 *  - A value that fails to decrypt is preserved byte-for-byte. Blanking it on
 *    save would turn "opened on another machine" into permanent data loss.
 */
#include "vault.h"

#include "ccm_util.h"
#include "crypto.h"
#include "json.h"
#include "log.h"

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <windows.h>

/* ---- kind tables ---- */

static const ccm_vault_field_meta api_fields[] = {
    { CCM_VF_URL, "url", L"URL",     false, false, 0, false },
    { CCM_VF_KEY, "key", L"API Key", true,  true,  0, false }
};

static const ccm_vault_field_meta clash_fields[] = {
    { CCM_VF_SUB, "sub_url", L"\u8ba2\u9605", true, true, 0, false }
};

static const ccm_vault_field_meta account_fields[] = {
    { CCM_VF_USER, "user",     L"账号",   true,  true,  0, false },
    { CCM_VF_PASS, "password", L"密码",   true,  true,  0, false },
    { CCM_VF_NOTE, "note",     L"备注",   false, false, 0, false }
};

/* A prompt is text, not a key: it is encrypted at rest (it is somebody's
 * hard-won recipe) but NOT masked in the list -- a row of dots would make the
 * four prompts in there indistinguishable. The list shows a one-line preview
 * through vault_preview() instead. */
static const ccm_vault_field_meta prompt_fields[] = {
    { CCM_VF_PROMPT, "prompt", L"提示词", true, false,
      CCM_VAULT_TEXT_MAX, true }
};

static const ccm_vault_kind kinds[] = {
    { CCM_VK_API, "api", "api", L"API", L"新 API",
      L"＋ 添加 API", api_fields,
      (int)(sizeof(api_fields) / sizeof(api_fields[0])) },
    { CCM_VK_CLASH, "clash", "clash", L"Clash 订阅",
      L"新 Clash 订阅", L"＋ 添加订阅",
      clash_fields, (int)(sizeof(clash_fields) / sizeof(clash_fields[0])) },
    { CCM_VK_ACCOUNT, "account", "account", L"通用账号",
      L"新 账号", L"＋ 添加账号",
      account_fields,
      (int)(sizeof(account_fields) / sizeof(account_fields[0])) },
    { CCM_VK_PROMPT, "prompt", "prompt", L"提示词",
      L"新 提示词", L"＋ 添加提示词",
      prompt_fields,
      (int)(sizeof(prompt_fields) / sizeof(prompt_fields[0])) }
};

/* Per-field byte budget, with the shared default for credentials. */
static size_t field_max(const ccm_vault_field_meta *fm)
{
    if (fm && fm->max_len > 0) return (size_t)fm->max_len;
    return CCM_VAULT_VAL_MAX;
}

/* The "enc:" prefix on disk is a storage marker, not user input. Only a
 * secret field can hold our DPAPI ciphertext; a non-secret field that happens
 * to start with "enc:" is ordinary user text (B31). */
static bool stored_is_ciphertext(const ccm_vault_field_meta *fm,
                                 const char *raw)
{
    return fm && fm->secret && ccm_is_encrypted(raw);
}

const ccm_vault_kind *vault_kind(int kind)
{
    int i;
    for (i = 0; i < (int)(sizeof(kinds) / sizeof(kinds[0])); ++i)
        if (kinds[i].kind == kind) return &kinds[i];
    return NULL;
}

const ccm_vault_kind *vault_kind_by_slug(const char *slug)
{
    int i;
    if (!slug) return NULL;
    for (i = 0; i < (int)(sizeof(kinds) / sizeof(kinds[0])); ++i)
        if (kinds[i].json_kind && strcmp(kinds[i].json_kind, slug) == 0)
            return &kinds[i];
    return NULL;
}

static const ccm_vault_field_meta *field_meta(const ccm_vault_item *it,
                                              int field)
{
    const ccm_vault_kind *k;
    int i;
    if (!it) return NULL;
    k = vault_kind(it->kind);
    if (!k) return NULL;
    for (i = 0; i < k->field_count; ++i)
        if (k->fields[i].field == field) return &k->fields[i];
    return NULL;
}

/* ---- masking ---- */

/* UTF-8 length in characters, not bytes: an account name may be Chinese while
 * a key is ASCII, and the mask rules count visible characters. */
static int u8_chars(const char *s)
{
    int n = 0;
    if (!s) return 0;
    while (*s) {
        if ((*s & 0xC0) != 0x80) ++n;
        ++s;
    }
    return n;
}

/* Byte offset of the first `chars` characters (or the end). */
static const char *u8_skip(const char *s, int chars)
{
    if (!s) return NULL;
    while (*s && chars > 0) {
        ++s;
        while ((*s & 0xC0) == 0x80) ++s;
        --chars;
    }
    return s;
}

/* Byte offset of the LAST `chars` characters. */
static const char *u8_tail(const char *s, int chars)
{
    const char *p = s + strlen(s);
    while (p > s && chars > 0) {
        --p;
        while (p > s && (*p & 0xC0) == 0x80) --p;
        --chars;
    }
    return p;
}

void vault_mask_value(const char *u8, char *out, size_t out_sz)
{
    static const char BULLETS[] = "\xe2\x80\xa2\xe2\x80\xa2\xe2\x80\xa2\xe2\x80\xa2";
    int n;
    if (!out || out_sz == 0) return;
    out[0] = '\0';
    if (!u8 || !u8[0]) return;
    n = u8_chars(u8);
    if (n <= 3) {
        strncpy(out, BULLETS, out_sz - 1);
        out[out_sz - 1] = '\0';
        return;
    }
    {
        /* Head/tail are measured in characters, so a Chinese account name is
         * cut at a character boundary rather than mid-codepoint. */
        int hl = (n < 12) ? 1 : 4;
        const char *hend = u8_skip(u8, hl);
        const char *ttail = u8_tail(u8, hl);
        int head_bytes = (int)(hend - u8);
        int tail_bytes = (int)((u8 + strlen(u8)) - ttail);
        snprintf(out, out_sz, "%.*s%s%.*s", head_bytes, u8, BULLETS,
                 tail_bytes, ttail);
    }
}

/* ---- CRUD ---- */

static char *trim_dup(const char *s)
{
    const char *b, *e;
    char *o;
    int n;
    if (!s) return NULL;
    b = s;
    while (*b == ' ' || *b == '\t' || *b == '\r' || *b == '\n') ++b;
    e = b + strlen(b);
    while (e > b && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r' ||
                     e[-1] == '\n'))
        --e;
    n = (int)(e - b);
    o = malloc((size_t)n + 1);
    if (!o) return NULL;
    memcpy(o, b, (size_t)n);
    o[n] = '\0';
    return o;
}

static char *name_or_default(int kind, const char *name)
{
    const ccm_vault_kind *k = vault_kind(kind);
    char *n = trim_dup(name);
    if (n && n[0]) {
        /* CCM_VAULT_NAME_MAX is a byte budget; cut it cleanly. */
        if (strlen(n) >= CCM_VAULT_NAME_MAX) n[CCM_VAULT_NAME_MAX - 1] = '\0';
        return n;
    }
    free(n);
    if (!k) return ccm_strdup("?");
    {
        char *w = ccm_wide_to_utf8(k->default_name);
        return w ? w : ccm_strdup("?");
    }
}

int vault_add(ccm_vault *v, int kind, const char *name)
{
    ccm_vault_item *it;
    if (!v || v->count >= CCM_VAULT_MAX) return -1;
    if (!vault_kind(kind)) return -1;
    it = &v->items[v->count];
    memset(it, 0, sizeof(*it));
    it->kind = kind;
    it->name = name_or_default(kind, name);
    if (!it->name) return -1;
    return v->count++;
}

void vault_remove(ccm_vault *v, int idx)
{
    int i, f;
    if (!v || idx < 0 || idx >= v->count) return;
    free(v->items[idx].name);
    for (f = 0; f < CCM_VF_COUNT; ++f) free(v->items[idx].field[f]);
    free(v->items[idx].probed_at);
    free(v->items[idx].plan);
    free(v->items[idx].exp);
    for (i = idx; i + 1 < v->count; ++i)
        v->items[i] = v->items[i + 1];
    /* Clear the vacated tail: a stale pointer there would be released a
     * second time by vault_free(). */
    memset(&v->items[v->count - 1], 0, sizeof(v->items[0]));
    v->count--;
}

void vault_free(ccm_vault *v)
{
    int i, f;
    if (!v) return;
    for (i = 0; i < v->count && i < CCM_VAULT_MAX; ++i) {
        free(v->items[i].name);
        for (f = 0; f < CCM_VF_COUNT; ++f) free(v->items[i].field[f]);
        free(v->items[i].probed_at);
        free(v->items[i].plan);
        free(v->items[i].exp);
    }
    memset(v, 0, sizeof(*v));
}

/* Cut to a byte budget without leaving half a UTF-8 character behind. */
static void cut_utf8(char *s, size_t max)
{
    size_t n;
    if (!s) return;
    n = strlen(s);
    if (n <= max) return;
    while (max > 0 && ((unsigned char)s[max] & 0xC0) == 0x80) --max;
    s[max] = '\0';
}

bool vault_set(ccm_vault *v, int idx, int field, const char *plain)
{
    ccm_vault_item *it;
    const ccm_vault_field_meta *fm;
    char *val;
    if (!v || idx < 0 || idx >= v->count) return false;
    it = &v->items[idx];
    fm = field_meta(it, field);
    if (!fm || field < 0 || field >= CCM_VF_COUNT) return false;
    /* Exact bytes: a password's leading/trailing spaces and a prompt's leading
     * or trailing blank lines are meaningful and must survive a round trip
     * (B18). Only names are trimmed, in name_or_default(). */
    val = ccm_strdup(plain ? plain : "");
    if (!val) return false;
    if (!val[0]) {
        free(val);
        free(it->field[field]);
        it->field[field] = NULL;
        return true;                                   /* cleared field */
    }
    /* Apply the byte budget to the plaintext. 2026-12-09: local secrets are
     * persisted as plaintext; the helper is kept so callers do not need an ABI
     * change, and now returns a plain copy instead of DPAPI ciphertext. */
    cut_utf8(val, field_max(fm));
    if (fm->secret) {
        char *copy = ccm_strdup(val);
        if (!copy) {
            free(val);
            return false;
        }
        free(val);
        val = copy;
    }
    /* Do not discard the existing secret until allocation worked. */
    free(it->field[field]);
    it->field[field] = val;
    return true;
}

bool vault_set_name(ccm_vault *v, int idx, const char *name)
{
    char *n;
    if (!v || idx < 0 || idx >= v->count) return false;
    n = name_or_default(v->items[idx].kind, name);
    if (!n) return false;
    free(v->items[idx].name);
    v->items[idx].name = n;
    return true;
}

/* Trimmed copy, or NULL for absent/empty input (meta slots are optional). */
static char *dup_or_null(const char *s)
{
    char *d = trim_dup(s);
    if (!d) return NULL;
    if (!d[0]) { free(d); return NULL; }
    if (strlen(d) >= CCM_VAULT_NAME_MAX) d[CCM_VAULT_NAME_MAX - 1] = '\0';
    return d;
}

void vault_set_meta(ccm_vault *v, int idx, const char *probed_at,
                    const char *plan, const char *exp)
{
    ccm_vault_item *it;
    char *a, *b, *c;
    if (!v || idx < 0 || idx >= v->count) return;
    it = &v->items[idx];
    a = dup_or_null(probed_at);
    b = dup_or_null(plan);
    c = dup_or_null(exp);
    free(it->probed_at); it->probed_at = a;
    free(it->plan);      it->plan = b;
    free(it->exp);       it->exp = c;
}

/* ---- dates (UTC, no CRT locale involved) ---- */

/* Howard Hinnant's civil_from_days: days since 1970-01-01 -> y/m/d. Doing the
 * arithmetic here keeps the token expiry identical no matter what the image's
 * locale or time zone is, and keeps the conversion unit-testable. */
static void civil_from_days(long long z, int *y, int *m, int *d)
{
    long long era, doe, yoe, doy, mp, yy;
    z += 719468;
    era = (z >= 0 ? z : z - 146096) / 146097;
    doe = z - era * 146097;
    yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    yy = yoe + era * 400;
    doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    mp = (5 * doy + 2) / 153;
    *d = (int)(doy - (153 * mp + 2) / 5 + 1);
    *m = (int)(mp < 10 ? mp + 3 : mp - 9);
    *y = (int)(yy + (*m <= 2));
}

void vault_format_utc_date(long long unix_secs, char out[11])
{
    long long days = unix_secs / 86400;
    int y = 1970, m = 1, d = 1;
    if (unix_secs % 86400 < 0) --days;      /* floor, not truncation */
    civil_from_days(days, &y, &m, &d);
    snprintf(out, 11, "%04d-%02d-%02d", y, m, d);
}

void vault_utc_today(char out[11])
{
    vault_format_utc_date((long long)time(NULL), out);
}

bool vault_expired(const ccm_vault_item *it)
{
    int y, m, d;
    char today[11];
    if (!it || !it->exp) return false;
    if (sscanf(it->exp, "%d-%d-%d", &y, &m, &d) != 3) return false;
    if (m < 1 || m > 12 || d < 1 || d > 31) return false;
    vault_utc_today(today);
    return strcmp(it->exp, today) < 0;
}

const char *vault_get(const ccm_vault_item *it, int field)
{
    if (!it || field < 0 || field >= CCM_VF_COUNT) return NULL;
    return it->field[field];
}

char *vault_plain_checked(const ccm_vault_item *it, int field, bool *success)
{
    const ccm_vault_field_meta *fm = field_meta(it, field);
    const char *raw = vault_get(it, field);
    bool ok = false;
    char *plain;
    if (success) *success = false;
    if (!raw || !raw[0] || !fm) return NULL;
    if (!stored_is_ciphertext(fm, raw)) {
        /* Non-secret fields are stored verbatim. An old build may have sealed
         * one of these: decrypt it when possible, otherwise hand the exact
         * stored text back (a note starting with "enc:" is user data). */
        if (ccm_is_encrypted(raw)) {
            plain = ccm_dpapi_decrypt_checked(raw, &ok);
            if (ok) {
                if (success) *success = true;
                return plain;
            }
            free(plain);
        }
        plain = ccm_strdup(raw);
        if (success) *success = plain != NULL;
        return plain;
    }
    plain = ccm_dpapi_decrypt_checked(raw, &ok);
    if (ok) {
        if (success) *success = true;
        return plain;
    }
    free(plain);
    return NULL;
}

char *vault_plain(const ccm_vault_item *it, int field)
{
    bool ok = false;
    char *plain = vault_plain_checked(it, field, &ok);
    const char *raw = vault_get(it, field);
    if (ok || !raw || !raw[0]) return plain;
    /* Keep the legacy API contract for callers that need the original blob. */
    return ccm_strdup(raw);
}

/* Masked values are read straight out of the paint path, several per row, so
 * a single static buffer would be overwritten between calls. */
#define MASK_RING 8
static char g_mask_ring[MASK_RING][256];
static int  g_mask_next = 0;

const char *vault_first_masked(const ccm_vault_item *it, int field)
{
    const ccm_vault_field_meta *fm = field_meta(it, field);
    char *buf;
    const char *raw;
    if (!fm) return "";
    buf = g_mask_ring[g_mask_next];
    g_mask_next = (g_mask_next + 1) % MASK_RING;
    raw = vault_get(it, field);
    if (!raw || !raw[0]) { buf[0] = '\0'; return buf; }
    if (!fm->mask) {
        /* URL / note: shown as stored, which for these is plaintext. Defensive
         * decrypt in case an older build stored this slot encrypted; a value
         * that merely starts with "enc:" is ordinary user text (B31). */
        if (ccm_is_encrypted(raw)) {
            bool ok = false;
            char *plain = ccm_dpapi_decrypt_checked(raw, &ok);
            if (ok) {
                snprintf(buf, sizeof(g_mask_ring[0]), "%s", plain);
                free(plain);
                return buf;
            }
            free(plain);
        }
        snprintf(buf, sizeof(g_mask_ring[0]), "%s", raw);
        return buf;
    }
    {
        bool ok = false;
        char *plain = vault_plain_checked(it, field, &ok);
        if (!ok) {
            /* Foreign ciphertext or bad encoding: never show the blob, never
             * pretend it is a real value. Plaintext secrets take the same
             * helper and return their stored text. */
            free(plain);
            snprintf(buf, sizeof(g_mask_ring[0]), "\uff08\u65e0\u6cd5\u8bfb\u53d6\uff09");
            return buf;
        }
        vault_mask_value(plain, buf, sizeof(g_mask_ring[0]));
        free(plain);
    }
    return buf;
}

/* ---- one-line preview (prompts, notes) ----
 * A prompt is multi-line and far too long for a row, but a masked value makes
 * several prompts indistinguishable and the raw "enc:..." blob is worse. Paint
 * a readable one-liner: whitespace folded, clipped on a character boundary. */
#define PREVIEW_RING 4
#define PREVIEW_MAX  256
static char g_preview_ring[PREVIEW_RING][PREVIEW_MAX];
static int  g_preview_next = 0;

static void fold_clip(const char *in, char *out, size_t out_sz)
{
    size_t n = 0, limit;
    const char *p;
    if (out_sz == 0) return;
    out[0] = '\0';
    if (!in) return;
    /* Leave room for the ellipsis (3 bytes) plus the terminator. */
    limit = (out_sz > 4) ? out_sz - 4 : 0;
    for (p = in; *p && n < limit; ) {
        unsigned char c = (unsigned char)*p;
        int len = 1;
        if (c >= 0xF0)      len = 4;
        else if (c >= 0xE0) len = 3;
        else if (c >= 0xC0) len = 2;
        if (len == 1) {
            /* Fold runs of whitespace (a prompt is usually multi-line) to a
             * single space, and never start the preview with one. */
            if (c == '\r' || c == '\n' || c == '\t' || c == ' ') {
                if (n > 0 && out[n - 1] != ' ') out[n++] = ' ';
                ++p;
                continue;
            }
            out[n++] = (char)c;
            ++p;
            continue;
        }
        if (n + (size_t)len > limit) break;      /* would split a character */
        memcpy(out + n, p, (size_t)len);
        n += (size_t)len;
        p += len;
    }
    out[n] = '\0';
    if (*p && out_sz >= n + 4) {
        out[n++] = '\xe2'; out[n++] = '\x80'; out[n++] = '\xa6';  /* "…" */
        out[n] = '\0';
    }
}

const char *vault_preview(const ccm_vault_item *it, int field)
{
    const ccm_vault_field_meta *fm = field_meta(it, field);
    const char *raw = vault_get(it, field);
    char *buf = g_preview_ring[g_preview_next];
    bool ok = false;
    char *plain;
    g_preview_next = (g_preview_next + 1) % PREVIEW_RING;
    buf[0] = '\0';
    if (!raw || !raw[0]) return buf;
    if (!stored_is_ciphertext(fm, raw)) {
        /* A non-secret "enc:..." value is plain user text; try a legacy
         * decrypt only to stay compatible with old files. */
        if (ccm_is_encrypted(raw)) {
            plain = ccm_dpapi_decrypt_checked(raw, &ok);
            if (ok) { fold_clip(plain, buf, PREVIEW_MAX); free(plain); return buf; }
            free(plain);
        }
        fold_clip(raw, buf, PREVIEW_MAX);
        return buf;
    }
    plain = ccm_dpapi_decrypt_checked(raw, &ok);
    if (!ok) {
        free(plain);
        snprintf(buf, PREVIEW_MAX, "\uff08\u65e0\u6cd5\u89e3\u5bc6\uff09");
        return buf;
    }
    fold_clip(plain, buf, PREVIEW_MAX);
    free(plain);
    return buf;
}

/* ---- JSON ---- */

static char *esc(const char *s)
{
    size_t n = 0, cap = 8;
    const char *p;
    char *o;
    if (!s) s = "";
    /* Sizing must agree with the writing loop below, or a note holding a
     * newline overruns the allocation by five bytes per control character:
     * quotes and backslashes take two bytes, control characters take six
     * ("\u000a"), everything else one. */
    for (p = s; *p; ++p) {
        unsigned char c = (unsigned char)*p;
        n += (c == '"' || c == '\\') ? 2 : (c < 0x20 ? 6 : 1);
    }
    cap = n + 1;
    o = malloc(cap);
    if (!o) return NULL;
    n = 0;
    for (p = s; *p; ++p) {
        if (*p == '"' || *p == '\\') o[n++] = '\\';
        if ((unsigned char)*p < 0x20) {
            /* Newlines/tabs are legitimate in a note; escape them so the file
             * stays valid JSON instead of being silently truncated. */
            char tmp[8];
            snprintf(tmp, sizeof(tmp), "\\u%04x", (unsigned)(unsigned char)*p);
            o[n++] = tmp[0]; o[n++] = tmp[1]; o[n++] = tmp[2];
            o[n++] = tmp[3]; o[n++] = tmp[4]; o[n++] = tmp[5];
            continue;
        }
        o[n++] = *p;
    }
    o[n] = '\0';
    return o;
}

wchar_t *vault_file_path(void)
{
    return ccm_config_path(L"vault.json");
}

static bool load_item(ccm_vault *v, const json_t *j, int tok, bool *migrated)
{
    char *slug, *name;
    const ccm_vault_kind *k;
    int fobj, f;
    int known_fields = 0;

    if (!json_is_obj(j, tok)) return false;
    slug = json_str(j, json_obj_get(j, tok, "kind"));
    if (!slug) return false;
    k = vault_kind_by_slug(slug);
    free(slug);
    /* Skipping an unsupported item would destroy it on the next save. */
    if (!k) return false;

    name = json_str(j, json_obj_get(j, tok, "name"));
    if (vault_add(v, k->kind, name) < 0) { free(name); return false; }
    free(name);

    fobj = json_obj_get(j, tok, "field");
    if (fobj >= 0 && !json_is_obj(j, fobj)) return false;
    for (f = 0; fobj >= 0 && f < k->field_count; ++f) {
        const ccm_vault_field_meta *fm = &k->fields[f];
        int ftok = json_obj_get(j, fobj, fm->slug);
        char *raw;
        if (ftok < 0) continue;
        ++known_fields;
        raw = json_str(j, ftok);
        if (!raw) return false;
        if (fm->secret && ccm_is_encrypted(raw)) {
            /* B01: legacy DPAPI+base64 values can be much longer than the
             * plaintext budget. Never truncate ciphertext before decryption;
             * after decryption enforce the normal plaintext limit. */
            bool ok = false;
            char *plain = ccm_dpapi_decrypt_checked(raw, &ok);
            free(raw);
            if (!ok || !plain) {
                /* A foreign/corrupt blob must stay untouched so a later save
                 * does not destroy data this account cannot read. */
                free(plain);
                return false;
            }
            raw = plain;
            if (migrated) *migrated = true;
        }
        if (strlen(raw) > field_max(fm)) { free(raw); return false; }
        v->items[v->count - 1].field[fm->field] = raw;   /* take ownership */
    }
    /* The tokeniser counts each object key and value as a child. Unknown or
     * duplicate keys would be silently discarded on the next save. */
    if (fobj >= 0 && j->tok[fobj].size != known_fields * 2) return false;
    {
        int mobj = json_obj_get(j, tok, "meta");
        if (mobj >= 0 && !json_is_obj(j, mobj)) return false;
        if (mobj >= 0) {
            char *pa = json_str(j, json_obj_get(j, mobj, "probed_at"));
            char *pl = json_str(j, json_obj_get(j, mobj, "plan"));
            char *ex = json_str(j, json_obj_get(j, mobj, "exp"));
            vault_set_meta(v, v->count - 1, pa, pl, ex);
            free(pa);
            free(pl);
            free(ex);
        }
    }
    return true;
}

/* An access error is not evidence that the vault is absent. */
static bool path_is_definitely_missing(const wchar_t *path)
{
    DWORD a;
    if (!path) return false;
    a = GetFileAttributesW(path);
    if (a != INVALID_FILE_ATTRIBUTES) return false;
    a = GetLastError();
    return a == ERROR_FILE_NOT_FOUND || a == ERROR_PATH_NOT_FOUND;
}

bool vault_load_ex(ccm_vault *v, bool *migrated, ccm_vault_load_status *status)
{
    wchar_t *path;
    char *text;
    size_t len = 0;
    json_t j;
    int root, items, n, i;
    bool missing;

    if (status) *status = CCM_VAULT_LOAD_ERROR;
    if (!v) return false;
    memset(v, 0, sizeof(*v));
    if (migrated) *migrated = false;

    path = vault_file_path();
    if (!path) return false;
    missing = path_is_definitely_missing(path);
    text = ccm_read_file(path, &len);
    free(path);
    if (!text) {
        /* Only a genuinely missing file is a safe empty book. An existing but
         * unreadable file must enter the read-only protection path (B03). */
        if (missing) {
            if (status) *status = CCM_VAULT_LOAD_MISSING;
            return true;
        }
        log_line("vault: vault.json exists but is unreadable; refusing to "
                 "treat it as an empty book");
        return false;
    }

    memset(&j, 0, sizeof(j));
    if (strlen(text) != len || !json_valid_strict(text) ||
        !json_parse(&j, text)) {
        /* Corrupt / truncated file: report an ERROR and leave the file alone.
         * Callers must not save over it or export an empty book (B03). */
        log_line("vault: vault.json unparseable, keeping the file as-is");
        free(text);
        return false;
    }
    root = json_root(&j);
    items = (root >= 0 && json_is_obj(&j, root))
          ? json_obj_get(&j, root, "items") : -1;
    if (items < 0 || !json_is_arr(&j, items) ||
        (json_obj_get(&j, root, "schema") >= 0 &&
         json_int(&j, json_obj_get(&j, root, "schema"), -1) != 1))
        goto invalid;
    n = json_arr_len(&j, items);
    if (n > CCM_VAULT_MAX) goto invalid;
    for (i = 0; i < n; ++i) {
        int tok = json_arr_at(&j, items, i);
        if (tok < 0 || !load_item(v, &j, tok, migrated)) goto invalid;
    }
    json_free(&j);
    free(text);
    if (status) *status = CCM_VAULT_LOAD_OK;
    return true;
invalid:
    log_line("vault: unsupported or invalid contents; keeping the file as-is");
    json_free(&j);
    free(text);
    vault_free(v);
    if (migrated) *migrated = false;
    return false;
}

bool vault_load(ccm_vault *v, bool *migrated)
{
    return vault_load_ex(v, migrated, NULL);
}

/* ---- save -----------------------------------------------------------------
 * Growable append buffer. The old fixed 64 KB buffer was enough for short
 * values but not for the theoretical worst case (64 items x 6 fields x 1 KB,
 * and every secret grows by base64 on the way out): snprintf would silently
 * truncate and vault_save() would then fail on the size check, losing the
 * user's edits with no explanation. */

typedef struct {
    char  *buf;
    size_t len;
    size_t cap;
    bool   oom;
} outbuf;

static void ob_need(outbuf *b, size_t extra)
{
    size_t nc;
    char *nb;
    if (b->oom) return;
    if (b->len + extra + 1 <= b->cap) return;
    nc = b->cap ? b->cap : 1024;
    while (nc < b->len + extra + 1) nc *= 2;
    nb = (char *)realloc(b->buf, nc);
    if (!nb) { b->oom = true; return; }
    b->buf = nb;
    b->cap = nc;
}

static void ob_put(outbuf *b, const char *s)
{
    size_t n = strlen(s);
    ob_need(b, n);
    if (b->oom) return;
    memcpy(b->buf + b->len, s, n);
    b->len += n;
    b->buf[b->len] = '\0';
}

static void ob_fmt(outbuf *b, const char *fmt, ...)
{
    char tmp[512];
    va_list ap;
    int n;
    va_start(ap, fmt);
    n = vsnprintf(tmp, sizeof(tmp), fmt, ap);
    va_end(ap);
    if (n < 0) { b->oom = true; return; }
    if ((size_t)n < sizeof(tmp)) { ob_put(b, tmp); return; }
    /* Longer than the scratch buffer (only a 1 KB note can get here). */
    ob_need(b, (size_t)n);
    if (b->oom) return;
    {
        va_list ap2;
        va_start(ap2, fmt);
        vsnprintf(b->buf + b->len, b->cap - b->len, fmt, ap2);
        va_end(ap2);
    }
    b->len += (size_t)n;
    b->buf[b->len] = '\0';
}

/* Append a quoted JSON string. esc() returns the escaped CONTENT, so the
 * surrounding quotes are added here -- exactly once. */
static void ob_esc(outbuf *b, const char *s)
{
    char *e = esc(s);
    if (!e) { b->oom = true; return; }
    ob_put(b, "\"");
    ob_put(b, e);
    ob_put(b, "\"");
    free(e);
}

bool vault_save(const ccm_vault *v)
{
    outbuf b;
    wchar_t *path;
    int i, f;
    bool ok, first_item = true;

    if (!v) return false;
    memset(&b, 0, sizeof(b));
    ob_fmt(&b, "{\n  \"schema\": 1,\n  \"items\": [");

    for (i = 0; i < v->count; ++i) {
        const ccm_vault_item *it = &v->items[i];
        const ccm_vault_kind *k = vault_kind(it->kind);
        bool first_field = true;
        if (!k) continue;
        ob_fmt(&b, "%s\n    {\n      \"kind\": ", first_item ? "" : ",");
        ob_esc(&b, k->slug);
        ob_fmt(&b, ",\n      \"name\": ");
        ob_esc(&b, it->name ? it->name : "");
        ob_fmt(&b, ",\n      \"field\": {");
        for (f = 0; f < k->field_count; ++f) {
            const ccm_vault_field_meta *fm = &k->fields[f];
            const char *raw = it->field[fm->field];
            if (!raw || !raw[0]) continue;
            ob_fmt(&b, "%s\"%s\": ", first_field ? "" : ", ", fm->slug);
            ob_esc(&b, raw);
            first_field = false;
        }
        ob_fmt(&b, "}");
        /* meta stays plaintext on purpose: a date and a plan name are not
         * secrets, and a readable meta block makes a broken file diagnosable
         * without touching the encrypted values. */
        if (it->probed_at || it->plan || it->exp) {
            bool first_meta = true;
            ob_fmt(&b, ",\n      \"meta\": {");
            if (it->probed_at) {
                ob_fmt(&b, "\"probed_at\": ");
                ob_esc(&b, it->probed_at);
                first_meta = false;
            }
            if (it->plan) {
                ob_fmt(&b, "%s\"plan\": ", first_meta ? "" : ", ");
                ob_esc(&b, it->plan);
                first_meta = false;
            }
            if (it->exp) {
                ob_fmt(&b, "%s\"exp\": ", first_meta ? "" : ", ");
                ob_esc(&b, it->exp);
            }
            ob_fmt(&b, "}");
        }
        ob_fmt(&b, "\n    }");
        first_item = false;
    }
    ob_fmt(&b, "\n  ]\n}\n");
    if (b.oom || !b.buf) { free(b.buf); return false; }

    path = vault_file_path();
    if (!path) { free(b.buf); return false; }
    ok = ccm_write_file_atomic(path, b.buf, b.len);
    if (!ok) log_line("vault: failed to write vault.json");
    free(path);
    free(b.buf);
    return ok;
}

/* ---- portable export / import (cloud backup) -------------------------------
 * The cloud copy cannot carry DPAPI ciphertext: those blobs only open for the
 * Windows account that wrote them. Export therefore decrypts every secret into
 * plaintext, and the backup layer wraps the whole document in a passphrase
 * envelope. Import re-seals with whatever account is running now.
 *
 * Neither function touches vault.json; the caller decides when to save. */

char *vault_export_json_ex(const ccm_vault *v, char *err, size_t err_sz)
{
    outbuf b;
    int i, f;
    char stamp[64];   /* wide enough that -Wformat-truncation stays quiet */
    time_t now = time(NULL);
    struct tm tmv;
    bool failed = false;

    if (err && err_sz) err[0] = '\0';
    if (!v) {
        if (err && err_sz) snprintf(err, err_sz, "no vault data");
        return NULL;
    }
    memset(&b, 0, sizeof(b));
    memset(&tmv, 0, sizeof(tmv));
    {
        /* gmtime is locale-independent; the manual date math elsewhere in this
         * file exists for the calendar, not for the clock. */
        struct tm *tmp = gmtime(&now);
        if (tmp)
            tmv = *tmp;
    }
    snprintf(stamp, sizeof(stamp), "%04d-%02d-%02dT%02d:%02d:%02dZ",
             tmv.tm_year + 1900, tmv.tm_mon + 1, tmv.tm_mday,
             tmv.tm_hour, tmv.tm_min, tmv.tm_sec);

    ob_fmt(&b, "{\n  \"schema\": 1,\n  \"app\": \"CCMonitor\",\n"
               "  \"exported_at\": \"%s\",\n  \"items\": [", stamp);
    for (i = 0; i < v->count; ++i) {
        const ccm_vault_item *it = &v->items[i];
        const ccm_vault_kind *k = vault_kind(it->kind);
        bool first_field = true;
        if (!k)
            continue;
        ob_fmt(&b, "%s\n    {\n      \"kind\": ", i ? "," : "");
        ob_esc(&b, k->slug);
        ob_fmt(&b, ",\n      \"name\": ");
        ob_esc(&b, it->name ? it->name : "");
        ob_fmt(&b, ",\n      \"field\": {");
        for (f = 0; f < k->field_count; ++f) {
            const ccm_vault_field_meta *fm = &k->fields[f];
            const char *raw = it->field[fm->field];
            char *plain = NULL;
            if (!raw || !raw[0])
                continue;
            if (stored_is_ciphertext(fm, raw)) {
                bool ok = false;
                plain = ccm_dpapi_decrypt_checked(raw, &ok);
                if (!ok) {
                    /* B04: foreign ciphertext cannot be carried in a portable
                     * backup. Refuse the whole export and name the field; a
                     * partial backup must never be reported as success. */
                    free(plain);
                    if (!failed && err && err_sz)
                        snprintf(err, err_sz,
                                 "item %d field \"%s\" cannot be decrypted; "
                                 "backup refused", i, fm->slug);
                    failed = true;
                    continue;
                }
            } else {
                /* Plaintext secret (legacy) or non-secret field: verbatim, but
                 * attempt a legacy decrypt for old files that sealed notes. */
                bool ok = false;
                if (ccm_is_encrypted(raw)) {
                    plain = ccm_dpapi_decrypt_checked(raw, &ok);
                    if (!ok) { free(plain); plain = NULL; }
                }
                if (!plain) plain = ccm_strdup(raw);
            }
            if (!plain) { b.oom = true; continue; }
            ob_fmt(&b, "%s\"%s\": ", first_field ? "" : ", ", fm->slug);
            ob_esc(&b, plain);
            first_field = false;
            free(plain);
        }
        ob_fmt(&b, "}");
        if (it->probed_at || it->plan || it->exp) {
            bool first_meta = true;
            ob_fmt(&b, ",\n      \"meta\": {");
            if (it->probed_at) {
                ob_fmt(&b, "\"probed_at\": ");
                ob_esc(&b, it->probed_at);
                first_meta = false;
            }
            if (it->plan) {
                ob_fmt(&b, "%s\"plan\": ", first_meta ? "" : ", ");
                ob_esc(&b, it->plan);
                first_meta = false;
            }
            if (it->exp) {
                ob_fmt(&b, "%s\"exp\": ", first_meta ? "" : ", ");
                ob_esc(&b, it->exp);
            }
            ob_fmt(&b, "}");
        }
        ob_fmt(&b, "\n    }");
    }
    ob_fmt(&b, "\n  ]\n}\n");
    if (failed || b.oom) {
        if (failed && err && err_sz && !err[0])
            snprintf(err, err_sz, "vault export failed");
        free(b.buf);
        return NULL;
    }
    return b.buf;
}

char *vault_export_json(const ccm_vault *v)
{
    return vault_export_json_ex(v, NULL, 0);
}

static bool same_name(const ccm_vault *v, int kind, const char *name)
{
    int i;
    for (i = 0; i < v->count; ++i) {
        if (v->items[i].kind != kind)
            continue;
        if (strcmp(v->items[i].name ? v->items[i].name : "", name ? name : "") == 0)
            return true;
    }
    return false;
}

/* Deep copy used by the transactional importer: the live vault is untouched
 * until every item (and every encryption) has succeeded. */
static bool vault_clone(const ccm_vault *src, ccm_vault *c)
{
    int i, f;
    memset(c, 0, sizeof(*c));
    if (!src) return false;
    for (i = 0; i < src->count && i < CCM_VAULT_MAX; ++i) {
        const ccm_vault_item *s = &src->items[i];
        ccm_vault_item *d = &c->items[c->count++];
        memset(d, 0, sizeof(*d));
        d->kind = s->kind;
        d->name = ccm_strdup(s->name ? s->name : "");
        if (!d->name) goto fail;
        for (f = 0; f < CCM_VF_COUNT; ++f) {
            d->field[f] = s->field[f] ? ccm_strdup(s->field[f]) : NULL;
            if (s->field[f] && !d->field[f]) goto fail;
        }
        d->probed_at = s->probed_at ? ccm_strdup(s->probed_at) : NULL;
        d->plan = s->plan ? ccm_strdup(s->plan) : NULL;
        d->exp = s->exp ? ccm_strdup(s->exp) : NULL;
        if ((s->probed_at && !d->probed_at) || (s->plan && !d->plan) ||
            (s->exp && !d->exp)) goto fail;
    }
    return true;
fail:
    vault_free(c);
    return false;
}

bool vault_import_json(ccm_vault *v, const char *json, bool merge,
                       int *added, int *skipped, char *err, size_t err_sz)
{
    json_t j;
    int root, items, n, i, planned = 0, n_added = 0, n_skipped = 0;
    ccm_vault tmp;
    bool committed = false;

    if (added) *added = 0;
    if (skipped) *skipped = 0;
    if (!v || !json) {
        if (err && err_sz) snprintf(err, err_sz, "no data");
        return false;
    }
    memset(&j, 0, sizeof(j));
    if (!json_valid_strict(json) || !json_parse(&j, json)) {
        if (err && err_sz) snprintf(err, err_sz, "backup json unparseable");
        return false;
    }
    root = json_root(&j);
    items = (root >= 0) ? json_obj_get(&j, root, "items") : -1;
    if (items < 0 || !json_is_arr(&j, items) ||
        (json_obj_get(&j, root, "schema") >= 0 &&
         json_int(&j, json_obj_get(&j, root, "schema"), -1) != 1)) {
        json_free(&j);
        if (err && err_sz) snprintf(err, err_sz, "backup json has no items");
        return false;
    }
    n = json_arr_len(&j, items);

    /* Pass 1: pre-flight capacity check. The old loop stopped at the 64-item
     * limit and reported "success, 0 added, 0 skipped", silently losing the
     * tail of a merge (B10). Count everything first and reject with an
     * explicit error before touching the live vault. */
    for (i = 0; i < n; ++i) {
        int tok = json_arr_at(&j, items, i);
        int fobj, f, ntok, known_fields = 0;
        char *slug, *name;
        const ccm_vault_kind *k;
        if (tok < 0 || !json_is_obj(&j, tok)) {
            if (err && err_sz) snprintf(err, err_sz, "invalid backup item %d", i);
            json_free(&j);
            return false;
        }
        slug = json_str(&j, json_obj_get(&j, tok, "kind"));
        ntok = json_obj_get(&j, tok, "name");
        name = json_str(&j, ntok);
        k = slug ? vault_kind_by_slug(slug) : NULL;
        free(slug);
        if (!k || (ntok >= 0 && !name) ||
            (name && strlen(name) >= CCM_VAULT_NAME_MAX)) {
            if (err && err_sz) snprintf(err, err_sz, "unsupported backup item %d", i);
            free(name);
            json_free(&j);
            return false;
        }
        fobj = json_obj_get(&j, tok, "field");
        if (fobj >= 0 && !json_is_obj(&j, fobj)) {
            if (err && err_sz) snprintf(err, err_sz, "invalid fields in item %d", i);
            free(name);
            json_free(&j);
            return false;
        }
        for (f = 0; fobj >= 0 && f < k->field_count; ++f) {
            const ccm_vault_field_meta *fm = &k->fields[f];
            int ftok = json_obj_get(&j, fobj, fm->slug);
            char *value;
            if (ftok < 0) continue;
            ++known_fields;
            value = json_str(&j, ftok);
            if (!value || strlen(value) > field_max(fm)) {
                if (err && err_sz)
                    snprintf(err, err_sz, "invalid or oversized field in item %d", i);
                free(value);
                free(name);
                json_free(&j);
                return false;
            }
            free(value);
        }
        if (fobj >= 0 && j.tok[fobj].size != known_fields * 2) {
            if (err && err_sz) snprintf(err, err_sz, "unsupported field in item %d", i);
            free(name);
            json_free(&j);
            return false;
        }
        if (merge && same_name(v, k->kind, name)) {
            n_skipped++; free(name); continue;
        }
        free(name);
        planned++;
    }
    if (v->count + planned > CCM_VAULT_MAX) {
        if (err && err_sz)
            snprintf(err, err_sz,
                     "capacity: %d item(s) to import, only %d slot(s) free "
                     "(%d max); import refused",
                     planned, CCM_VAULT_MAX - v->count, CCM_VAULT_MAX);
        json_free(&j);
        return false;
    }

    /* Pass 2: build into a private clone; commit only on complete success. */
    if (!vault_clone(v, &tmp)) {
        if (err && err_sz) snprintf(err, err_sz, "out of memory");
        json_free(&j);
        return false;
    }
    for (i = 0; i < n; ++i) {
        int tok = json_arr_at(&j, items, i);
        char *slug, *name;
        const ccm_vault_kind *k;
        int fobj, f, idx;

        if (tok < 0) continue;
        slug = json_str(&j, json_obj_get(&j, tok, "kind"));
        name = json_str(&j, json_obj_get(&j, tok, "name"));
        k = slug ? vault_kind_by_slug(slug) : NULL;
        free(slug);
        if (!k) { free(name); continue; }
        if (merge && same_name(v, k->kind, name)) { free(name); continue; }
        idx = vault_add(&tmp, k->kind, name);
        free(name);
        if (idx < 0) {
            if (err && err_sz) snprintf(err, err_sz, "capacity exceeded");
            goto fail;
        }
        fobj = json_obj_get(&j, tok, "field");
        if (fobj >= 0 && json_is_obj(&j, fobj)) {
            for (f = 0; f < k->field_count; ++f) {
                const ccm_vault_field_meta *fm = &k->fields[f];
                int ftok = json_obj_get(&j, fobj, fm->slug);
                char *val;
                if (ftok < 0) continue;
                val = json_str(&j, ftok);
                if (!val) {
                    if (err && err_sz) snprintf(err, err_sz, "out of memory");
                    goto fail;
                }
                /* vault_set seals plaintext with this machine's DPAPI and fails
                 * rather than persisting plaintext (B05). */
                if (!vault_set(&tmp, idx, fm->field, val)) {
                    free(val);
                    if (err && err_sz)
                        snprintf(err, err_sz,
                                 "encryption failed for item %d field \"%s\"; "
                                 "import refused", i, fm->slug);
                    goto fail;
                }
                free(val);
            }
        }
        {
            int mobj = json_obj_get(&j, tok, "meta");
            if (mobj >= 0 && json_is_obj(&j, mobj)) {
                char *pa = json_str(&j, json_obj_get(&j, mobj, "probed_at"));
                char *pl = json_str(&j, json_obj_get(&j, mobj, "plan"));
                char *ex = json_str(&j, json_obj_get(&j, mobj, "exp"));
                vault_set_meta(&tmp, idx, pa, pl, ex);
                free(pa); free(pl); free(ex);
            }
        }
        n_added++;
    }
    vault_free(v);
    *v = tmp;
    committed = true;
    if (added) *added = n_added;
    if (skipped) *skipped = n_skipped;

fail:
    if (!committed) vault_free(&tmp);
    json_free(&j);
    return committed;
}
