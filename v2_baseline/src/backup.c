/**
 * @file backup.c
 * @brief WebDAV backup orchestration: config file, upload, restore.
 *
 * Division of labour: backup_crypto.c owns the envelope, webdav.c owns the
 * wire, vault.c owns the plaintext document. This file only sequences them and
 * keeps backup.json.
 *
 * Restore never destroys the local book silently: it writes
 * vault.json.bak-<timestamp> first, and "merge" leaves every locally existing
 * (kind, name) pair alone.
 */
#include "backup.h"
#include "ccm_util.h"
#include "crypto.h"
#include "json.h"
#include "log.h"
#include "vault.h"

#include <windows.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define CCM_BK_LATEST "vault-latest.ccmvault"

static void now_iso(char out[24]);   /* defined below with the other helpers */

/* ---- config ------------------------------------------------------------- */

char *backup_cfg_path(void)
{
    wchar_t *p = ccm_config_path(L"backup.json");
    char *u8;
    if (!p)
        return NULL;
    u8 = ccm_wide_to_utf8(p);
    free(p);
    return u8;
}

static wchar_t *cfg_wpath(void)
{
    return ccm_config_path(L"backup.json");
}

/* Tiny append buffer with two primitives: raw text (the JSON skeleton) and
 * escaped values. Mixing them is how a file ends up with \"url\": -- the
 * skeleton must never be escaped. */
static bool raw_put(char **out, size_t *cap, size_t *len, const char *s)
{
    size_t n = strlen(s);
    if (*len + n + 1 > *cap) {
        size_t nc = *cap ? *cap : 512;
        char *nb;
        while (nc < *len + n + 1)
            nc *= 2;
        nb = (char *)realloc(*out, nc);
        if (!nb)
            return false;
        *out = nb;
        *cap = nc;
    }
    memcpy(*out + *len, s, n);
    *len += n;
    (*out)[*len] = 0;
    return true;
}

static bool esc_put(char **out, size_t *cap, size_t *len, const char *s)
{
    const char *p;
    if (!s)
        s = "";
    for (p = s; *p; ++p) {
        char tmp[8];
        if (*p == '"' || *p == '\\') {
            tmp[0] = '\\';
            tmp[1] = *p;
            tmp[2] = 0;
        } else if ((unsigned char)*p < 0x20) {
            snprintf(tmp, sizeof(tmp), "\\u%04x", (unsigned)(unsigned char)*p);
        } else {
            tmp[0] = *p;
            tmp[1] = 0;
        }
        if (!raw_put(out, cap, len, tmp))
            return false;
    }
    return true;
}

/* Legacy plaintext may be read, but an unreadable encrypted value must never
 * be treated as the user's password or written back over the original file. */
static bool cfg_read_secret(const json_t *j, int root, const char *key,
                            char **out)
{
    int tok = json_obj_get(j, root, key);
    char *value;
    bool ok = false;
    if (tok < 0) return true;
    value = json_str(j, tok);
    if (!value) return false;
    if (!ccm_is_encrypted(value)) {
        *out = value;
        return true;
    }
    *out = ccm_dpapi_decrypt_checked(value, &ok);
    free(value);
    return ok && *out;
}

bool backup_cfg_load(ccm_backup_cfg *c)
{
    wchar_t *path;
    char *text;
    size_t len = 0;
    json_t j;
    int root;
    char *v;
    DWORD attrs, error;
    bool missing;

    if (!c)
        return false;
    memset(c, 0, sizeof(*c));
    c->keep_days = 14;
    c->daily_snapshot = true;

    path = cfg_wpath();
    if (!path)
        return false;
    attrs = GetFileAttributesW(path);
    error = attrs == INVALID_FILE_ATTRIBUTES ? GetLastError() : ERROR_SUCCESS;
    missing = attrs == INVALID_FILE_ATTRIBUTES &&
              (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND);
    text = ccm_read_file(path, &len);
    free(path);
    if (!text)
        return missing;                 /* only a missing file means defaults */

    memset(&j, 0, sizeof(j));
    if (strlen(text) != len || !json_valid_strict(text) ||
        !json_parse(&j, text)) {
        free(text);
        return false;
    }
    root = json_root(&j);
    if (root < 0 || !json_is_obj(&j, root)) goto invalid;
    if (root >= 0) {
        c->enabled = json_bool(&j, json_obj_get(&j, root, "enabled"), c->enabled);
        c->daily_snapshot = json_bool(&j, json_obj_get(&j, root, "daily_snapshot"),
                                      c->daily_snapshot);
        c->keep_days = (int)json_int(&j, json_obj_get(&j, root, "keep_days"),
                                     c->keep_days);
        if (c->keep_days < 1)
            c->keep_days = 1;
        if (c->keep_days > 365)
            c->keep_days = 365;

        c->url = json_str(&j, json_obj_get(&j, root, "url"));
        /* Old backup.json files have NO save_path key: NULL means "use the
         * full URL as before". A key that exists but is not a JSON string is
         * corruption, NOT the legacy default -- loading it as NULL would let
         * an automatic job fall back to the old URL (and its retention scope)
         * while the user believes a sub-directory is configured. */
        {
            int sp = json_obj_get(&j, root, "save_path");
            if (sp >= 0) {
                c->save_path = json_str(&j, sp);
                if (!c->save_path) goto invalid;
            }
        }
        c->user = json_str(&j, json_obj_get(&j, root, "user"));
        c->auto_interval = (int)json_int(&j, json_obj_get(&j, root, "auto_interval"),
                                         c->auto_interval);
        if (c->auto_interval < CCM_BK_AUTO_OFF)
            c->auto_interval = CCM_BK_AUTO_OFF;
        if (c->auto_interval > CCM_BK_AUTO_WEEKLY)
            c->auto_interval = CCM_BK_AUTO_WEEKLY;
        c->last_run = (long long)json_int(&j, json_obj_get(&j, root, "last_run"),
                                          (long)c->last_run);
        if (c->last_run < 0)
            c->last_run = 0;
        c->last_try = (long long)json_int(&j, json_obj_get(&j, root, "last_try"),
                                          (long)c->last_try);
        if (c->last_try < 0)
            c->last_try = 0;
        if (!cfg_read_secret(&j, root, "pass", &c->pass) ||
            !cfg_read_secret(&j, root, "passphrase", &c->passphrase))
            goto invalid;
        v = json_str(&j, json_obj_get(&j, root, "last_ok"));
        if (v) {
            snprintf(c->last_ok, sizeof(c->last_ok), "%s", v);
            free(v);
        }
        v = json_str(&j, json_obj_get(&j, root, "last_err"));
        if (v) {
            snprintf(c->last_err, sizeof(c->last_err), "%s", v);
            free(v);
        }
        v = json_str(&j, json_obj_get(&j, root, "last_err_at"));
        if (v) {
            snprintf(c->last_err_at, sizeof(c->last_err_at), "%s", v);
            free(v);
        }
    }
    json_free(&j);
    free(text);
    return true;
invalid:
    json_free(&j);
    free(text);
    backup_cfg_free(c);
    return false;
}

bool backup_cfg_save(const ccm_backup_cfg *c)
{
    char *buf = NULL;
    size_t cap = 0, len = 0;
    wchar_t *path;
    char *ep = NULL, *pp = NULL;
    char num[64];
    char auto_num[16], run_num[32], try_num[32];
    bool ok = false, configured;

    if (!c)
        return false;
    snprintf(auto_num, sizeof(auto_num), "%d", c->auto_interval);
    snprintf(run_num, sizeof(run_num), "%lld", c->last_run);
    snprintf(try_num, sizeof(try_num), "%lld", c->last_try);
    /* pass / passphrase are DPAPI-sealed on disk; the plaintext never leaves
     * this function. */
    if (c->pass && c->pass[0] && !ccm_dpapi_encrypt_checked(c->pass, &ep))
        goto done;
    if (c->passphrase && c->passphrase[0] &&
        !ccm_dpapi_encrypt_checked(c->passphrase, &pp))
        goto done;

    /* "enabled" means "this profile is complete enough to run": the UI has no
     * separate switch, and a schedule pointing at a half-filled profile would
     * retry a doomed upload every minute. Derived on write so the file cannot
     * claim to be enabled while it is missing an address or passphrase. */
    configured = c->url && c->url[0] && c->passphrase && c->passphrase[0];

    if (!raw_put(&buf, &cap, &len, "{\n  \"schema\": 1,\n  \"enabled\": ") ||
        !raw_put(&buf, &cap, &len, configured ? "true" : "false") ||
        !raw_put(&buf, &cap, &len, ",\n  \"url\": \"") ||
        !esc_put(&buf, &cap, &len, c->url) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"save_path\": \"") ||
        !esc_put(&buf, &cap, &len, c->save_path) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"user\": \"") ||
        !esc_put(&buf, &cap, &len, c->user) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"pass\": \"") ||
        !esc_put(&buf, &cap, &len, ep) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"passphrase\": \"") ||
        !esc_put(&buf, &cap, &len, pp) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"daily_snapshot\": ") ||
        !raw_put(&buf, &cap, &len, c->daily_snapshot ? "true" : "false"))
        goto done;

    snprintf(num, sizeof(num), ",\n  \"keep_days\": %d,\n", c->keep_days);
    if (!raw_put(&buf, &cap, &len, num) ||
        !raw_put(&buf, &cap, &len, "  \"auto_interval\": ") ||
        !raw_put(&buf, &cap, &len, auto_num) ||
        !raw_put(&buf, &cap, &len, ",\n  \"last_run\": ") ||
        !raw_put(&buf, &cap, &len, run_num) ||
        !raw_put(&buf, &cap, &len, ",\n  \"last_try\": ") ||
        !raw_put(&buf, &cap, &len, try_num) ||
        !raw_put(&buf, &cap, &len, ",\n  \"last_ok\": \"") ||
        !esc_put(&buf, &cap, &len, c->last_ok) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"last_err\": \"") ||
        !esc_put(&buf, &cap, &len, c->last_err) ||
        !raw_put(&buf, &cap, &len, "\",\n  \"last_err_at\": \"") ||
        !esc_put(&buf, &cap, &len, c->last_err_at) ||
        !raw_put(&buf, &cap, &len, "\"\n}\n"))
        goto done;

    path = cfg_wpath();
    if (!path)
        goto done;
    ok = ccm_write_file_atomic(path, buf, len);
    free(path);
    if (!ok)
        log_line("backup: failed to write backup.json");

done:
    if (ep) {
        SecureZeroMemory(ep, strlen(ep));
        free(ep);
    }
    if (pp) {
        SecureZeroMemory(pp, strlen(pp));
        free(pp);
    }
    free(buf);
    return ok;
}

void backup_cfg_free(ccm_backup_cfg *c)
{
    if (!c)
        return;
    free(c->url);
    free(c->save_path);
    free(c->user);
    if (c->pass) {
        SecureZeroMemory(c->pass, strlen(c->pass));
        free(c->pass);
    }
    if (c->passphrase) {
        SecureZeroMemory(c->passphrase, strlen(c->passphrase));
        free(c->passphrase);
    }
    memset(c, 0, sizeof(*c));
}

bool backup_cfg_stamp(bool ok, const char *err)
{
    ccm_backup_cfg live;
    bool saved;

    /* B07: reload from disk RIGHT NOW. A worker that started with an old
     * in-memory copy must not write its stale url/pass/interval over values
     * the user changed while it was running. Only the bookkeeping fields
     * below are modified. */
    if (!backup_cfg_load(&live))
        return false;
    if (ok) {
        char stamp[24];
        now_iso(stamp);
        snprintf(live.last_ok, sizeof(live.last_ok), "%s", stamp);
        live.last_err[0] = 0;
        live.last_err_at[0] = 0;
        live.last_run = (long long)time(NULL);
    } else {
        char stamp[24];
        now_iso(stamp);
        snprintf(live.last_err_at, sizeof(live.last_err_at), "%s", stamp);
        snprintf(live.last_err, sizeof(live.last_err), "%s",
                 err ? err : "unknown error");
        live.last_try = (long long)time(NULL);
    }
    saved = backup_cfg_save(&live);
    backup_cfg_free(&live);
    return saved;
}

/* ---- helpers ------------------------------------------------------------ */

/* Join the collection URL and a file name, tolerating a missing or doubled
 * trailing slash. */
static char *url_join(const char *base, const char *name)
{
    size_t bl, nl;
    char *out;
    if (!base || !name)
        return NULL;
    bl = strlen(base);
    nl = strlen(name);
    out = (char *)malloc(bl + nl + 2);
    if (!out)
        return NULL;
    memcpy(out, base, bl);
    while (bl && out[bl - 1] == '/')
        bl--;
    out[bl++] = '/';
    memcpy(out + bl, name, nl + 1);
    return out;
}

/* Resolve the effective WebDAV collection URL. See backup.h for the contract.
 * Empty save_path is deliberately the legacy path: no validation, no path
 * rewrite, the configured URL is used byte-for-byte. */
char *backup_effective_url(const ccm_backup_cfg *c, char *err, size_t err_sz)
{
    char e[128];
    const char *p;
    char *out;
    size_t base_len, cap, used, i;

    if (!c || !c->url || !c->url[0]) {
        if (err && err_sz) snprintf(err, err_sz, "no url");
        return NULL;
    }
    if (!c->save_path || !c->save_path[0])
        return ccm_strdup(c->url);       /* legacy: full URL used verbatim */

    if (!webdav_url_is_safe(c->url, err, err_sz))
        return NULL;
    /* The save path is a sub-directory of the CONFIGURED COLLECTION, so the
     * address is kept in full (scheme, host, port and its existing path). A
     * query/fragment or backslash in the base would make the appended path
     * ambiguous -- reject instead of guessing where the file would land. */
    if (strpbrk(c->url, "?#\\")) {
        if (err && err_sz)
            snprintf(err, err_sz, "base url has query/fragment/backslash");
        return NULL;
    }
    if (!webdav_save_path_is_valid(c->save_path, err, err_sz))
        return NULL;

    base_len = strlen(c->url);
    while (base_len > 0 && c->url[base_len - 1] == '/')
        --base_len;
    /* Each non-ASCII / space byte expands to at most three chars. */
    cap = base_len + strlen(c->save_path) * 3 + 6;
    out = (char *)malloc(cap);
    if (!out) {
        if (err && err_sz) snprintf(err, err_sz, "oom");
        return NULL;
    }
    /* Do NOT add a slash here: the segment loop below does. Adding one in
     * both places produced ".../dav//backups/" and some servers treat a
     * doubled slash as a different collection. */
    used = (size_t)snprintf(out, cap, "%.*s", (int)base_len, c->url);
    p = c->save_path;
    if (*p == '/') ++p;             /* one optional leading separator is ignored */
    while (*p) {
        const char *q = strchr(p, '/');
        size_t n = q ? (size_t)(q - p) : strlen(p);
        if (!n) {
            if (!q) break;          /* single trailing slash is harmless */
            ++p;
            continue;
        }
        if (used + 1 >= cap) goto too_long;
        out[used++] = '/';
        for (i = 0; i < n; ++i) {
            unsigned char ch = (unsigned char)p[i];
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                (ch >= '0' && ch <= '9') || ch == '-' || ch == '_' ||
                ch == '.' || ch == '~') {
                if (used + 1 >= cap) goto too_long;
                out[used++] = (char)ch;
            } else {
                if (used + 3 >= cap) goto too_long;
                used += (size_t)snprintf(out + used, cap - used,
                                         "%%%02X", ch);
            }
        }
        if (!q) break;
        p = q + 1;
    }
    if (used + 2 >= cap) goto too_long;
    out[used++] = '/';              /* WebDAV collection URLs end in '/' */
    out[used] = 0;
    e[0] = 0;
    if (!webdav_url_is_safe(out, e, sizeof(e))) {
        if (err && err_sz)
            snprintf(err, err_sz, "bad effective url");
        free(out);
        return NULL;
    }
    return out;

too_long:
    free(out);
    if (err && err_sz) snprintf(err, err_sz, "save path too long");
    return NULL;
}

static void now_iso(char out[24])
{
    time_t now = time(NULL);
    struct tm *tmv = gmtime(&now);
    char tmp[64];
    if (!tmv) {
        snprintf(out, 24, "-");
        return;
    }
    /* Write into a generously sized buffer first: gcc's -Wformat-truncation
     * cannot prove that %02d fields stay two digits and warns on a 24-byte
     * destination even though the ISO stamp is always 21 bytes + NUL. */
    snprintf(tmp, sizeof(tmp), "%04d-%02d-%02dT%02d:%02d:%02dZ",
             tmv->tm_year + 1900, tmv->tm_mon + 1, tmv->tm_mday,
             tmv->tm_hour, tmv->tm_min, tmv->tm_sec);
    memcpy(out, tmp, 21);
    out[21] = 0;
}


/* Copy the current vault.json aside before a restore overwrites it. */
static bool backup_local_copy(char *err, size_t err_sz)
{
    wchar_t *src = ccm_config_path(L"vault.json");
    wchar_t name[64];
    wchar_t *dst;
    size_t len = 0;
    char *data;
    bool ok = true;
    DWORD attrs, attr_error;

    if (!src)
        return false;
    attrs = GetFileAttributesW(src);
    attr_error = attrs == INVALID_FILE_ATTRIBUTES ? GetLastError() : ERROR_SUCCESS;
    data = ccm_read_file(src, &len);
    free(src);
    if (!data) {
        if (attrs == INVALID_FILE_ATTRIBUTES &&
            (attr_error == ERROR_FILE_NOT_FOUND || attr_error == ERROR_PATH_NOT_FOUND))
            return true;                /* nothing to lose */
        if (err && err_sz) snprintf(err, err_sz, "cannot copy vault.json");
        return false;
    }
    {
        time_t now = time(NULL);
        /* Local time: this name is read by a human comparing it against the
         * file's own "Date modified", so it must not be UTC. */
        struct tm *tmv = localtime(&now);
        if (tmv) {
            swprintf(name, 64, L"vault.json.bak-%04d%02d%02d-%02d%02d%02d",
                     tmv->tm_year + 1900, tmv->tm_mon + 1, tmv->tm_mday,
                     tmv->tm_hour, tmv->tm_min, tmv->tm_sec);
        } else {
            swprintf(name, 64, L"vault.json.bak");
        }
    }
    dst = ccm_config_path(name);
    if (!dst) {
        free(data);
        return false;
    }
    ok = ccm_write_file_atomic(dst, data, len);
    free(dst);
    free(data);
    if (!ok && err && err_sz)
        snprintf(err, err_sz, "cannot write vault.json.bak");
    return ok;
}

/* ---- upload ------------------------------------------------------------- */

bool backup_run(const ccm_backup_cfg *c, char *err, size_t err_sz)
{
    ccm_vault v;
    char *json = NULL;
    unsigned char *blob = NULL;
    size_t blob_len = 0;
    char *base = NULL, *url = NULL, *day_url = NULL;
    char day_name[64];
    time_t now;
    struct tm *tmv;
    bool ok = false;

    if (!c) {
        if (err && err_sz) snprintf(err, err_sz, "no config");
        return false;
    }
    if (!c->url || !c->url[0]) {
        if (err && err_sz) snprintf(err, err_sz, "no url");
        return false;
    }
    if (!c->passphrase || !c->passphrase[0]) {
        if (err && err_sz) snprintf(err, err_sz, "no passphrase");
        return false;
    }
    if (!vault_load(&v, NULL)) {
        if (err && err_sz) snprintf(err, err_sz, "cannot read vault.json");
        return false;
    }
    json = vault_export_json(&v);
    vault_free(&v);
    if (!json) {
        if (err && err_sz) snprintf(err, err_sz, "cannot export");
        return false;
    }
    if (!backup_seal(json, strlen(json), c->passphrase, &blob, &blob_len)) {
        SecureZeroMemory(json, strlen(json));
        free(json);
        if (err && err_sz) snprintf(err, err_sz, "seal failed");
        return false;
    }
    SecureZeroMemory(json, strlen(json));
    free(json);

    base = backup_effective_url(c, err, err_sz);
    if (!base) {
        free(blob);
        return false;
    }
    url = url_join(base, CCM_BK_LATEST);
    if (!url) {
        free(base);
        free(blob);
        if (err && err_sz) snprintf(err, err_sz, "oom");
        return false;
    }
    ok = webdav_put(url, c->user, c->pass, blob, blob_len, err, err_sz);
    free(url);

    if (ok && c->daily_snapshot) {
        now = time(NULL);
        tmv = gmtime(&now);
        if (tmv) {
            snprintf(day_name, sizeof(day_name), "vault-%04d%02d%02d.ccmvault",
                     tmv->tm_year + 1900, tmv->tm_mon + 1, tmv->tm_mday);
            day_url = url_join(base, day_name);
            if (day_url) {
                char e2[128];
                /* A snapshot failure must not fail the backup: the latest
                 * copy already landed. */
                if (!webdav_put(day_url, c->user, c->pass, blob, blob_len, e2, sizeof(e2)))
                    log_line("backup: daily snapshot failed");
                free(day_url);
            }
        }
    }
    free(base);
    free(blob);
    /* Bookkeeping (last_ok/last_run/last_err) is stamped by the CALLER through
     * backup_cfg_stamp(), which reloads the live config first. Mutating the
     * caller's struct here would let a worker write stale settings back over
     * edits the user made while it was running (B07). */
    return ok;
}

/* ---- automatic cadence -------------------------------------------------- */

long long backup_interval_secs(int auto_interval)
{
    switch (auto_interval) {
    case CCM_BK_AUTO_DAILY:  return 24ll * 3600ll;
    case CCM_BK_AUTO_WEEKLY: return 7ll * 24ll * 3600ll;
    default:                 return 0;   /* OFF */
    }
}

/* A failed upload retries after this long. Without it, a wrong password or a
 * server that is down would be retried every minute forever, filling the log
 * and hammering the host -- and the user would only see a status line that
 * never changes. */
#define CCM_BK_RETRY_SECS (15ll * 60ll)

bool backup_due(const ccm_backup_cfg *c, long long now)
{
    long long every;

    if (!c)
        return false;
    every = backup_interval_secs(c->auto_interval);
    if (every <= 0)
        return false;
    if (c->last_err[0] && c->last_try > 0 && now >= c->last_try &&
        now - c->last_try < CCM_BK_RETRY_SECS)
        return false;                 /* backing off after a failure */
    /* Nothing has ever been uploaded: the user just turned the schedule on.
     * Run at the next tick instead of waiting a full day, so the feature
     * proves itself while they are still looking at the card. */
    if (c->last_run <= 0)
        return true;
    /* A clock that moved backwards (DST fix, manual time change) must not
     * stall the schedule until the old timestamp is passed again. */
    if (now < c->last_run)
        return true;
    return now - c->last_run >= every;
}

/* ---- restore ------------------------------------------------------------ */

/* ---- snapshot metadata + selection (B21) ------------------------------ */

long long backup_snapshot_date(const char *name)
{
    int Y, M, D;
    struct tm t;
    time_t utc;

    if (!name)
        return 0;
    if (strncmp(name, "vault-", 6) != 0 ||
        strlen(name) != strlen("vault-YYYYMMDD.ccmvault") ||
        _strnicmp(name + strlen(name) - 9, ".ccmvault", 9) != 0)
        return 0;
    if (sscanf(name + 6, "%4d%2d%2d", &Y, &M, &D) != 3)
        return 0;
    if (Y < 2000 || Y > 2100 || M < 1 || M > 12 || D < 1 || D > 31)
        return 0;
    memset(&t, 0, sizeof(t));
    t.tm_year = Y - 1900;
    t.tm_mon = M - 1;
    t.tm_mday = D;
    t.tm_isdst = 0;
    utc = _mkgmtime64(&t);
    return utc == (time_t)-1 ? 0 : (long long)utc;
}

int backup_snapshot_cmp(const void *a, const void *b)
{
    const ccm_snapshot *x = (const ccm_snapshot *)a;
    const ccm_snapshot *y = (const ccm_snapshot *)b;
    /* The rolling "latest" file always sorts ahead of dated snapshots. */
    if (x->is_latest != y->is_latest)
        return x->is_latest ? -1 : 1;
    if (x->date != y->date)
        return x->date > y->date ? -1 : 1;
    return strcmp(y->name, x->name);
}

bool backup_snapshot_is_old(const char *name, long long cutoff)
{
    long long d = backup_snapshot_date(name);
    return d > 0 && d < cutoff;
}

bool backup_list_snapshots(const ccm_backup_cfg *c, ccm_snapshot **out, int *n,
                           char *err, size_t err_sz)
{
    ccm_dav_entry *list = NULL;
    int count = 0, i;
    ccm_snapshot *arr;
    char *base;

    if (out)
        *out = NULL;
    if (n)
        *n = 0;
    if (!c || !c->url) {
        if (err && err_sz) snprintf(err, err_sz, "no url");
        return false;
    }
    base = backup_effective_url(c, err, err_sz);
    if (!base)
        return false;
    if (!webdav_list(base, c->user, c->pass, &list, &count, err, err_sz)) {
        free(base);
        return false;
    }
    free(base);
    arr = (ccm_snapshot *)calloc((size_t)(count ? count : 1), sizeof(*arr));
    if (!arr) {
        free(list);
        if (err && err_sz) snprintf(err, err_sz, "oom");
        return false;
    }
    for (i = 0; i < count; ++i) {
        snprintf(arr[i].name, sizeof(arr[i].name), "%s", list[i].name);
        arr[i].size = list[i].size;
        arr[i].is_latest = (_stricmp(list[i].name, CCM_BK_LATEST) == 0);
        arr[i].date = backup_snapshot_date(list[i].name);
    }
    free(list);
    qsort(arr, (size_t)count, sizeof(*arr), backup_snapshot_cmp);
    if (out)
        *out = arr;
    else
        free(arr);
    if (n)
        *n = count;
    return true;
}

void backup_snapshots_free(ccm_snapshot *s)
{
    free(s);
}

int backup_apply_retention(const ccm_backup_cfg *c, char *err, size_t err_sz)
{
    ccm_snapshot *snaps = NULL;
    int n = 0, i, deleted = 0;
    long long cutoff;
    bool any_failure = false;
    char *base = NULL;

    if (!c || !c->url) {
        if (err && err_sz) snprintf(err, err_sz, "no url");
        return -1;
    }
    base = backup_effective_url(c, err, err_sz);
    if (!base)
        return -1;
    if (!backup_list_snapshots(c, &snaps, &n, err, err_sz)) {
        free(base);
        return -1;
    }
    /* keep_days days ago at 00:00 UTC. Anything strictly older goes. */
    cutoff = (long long)time(NULL) - (long long)c->keep_days * 86400ll;
    for (i = 0; i < n; ++i) {
        char *url;
        if (!backup_snapshot_is_old(snaps[i].name, cutoff))
            continue;
        url = url_join(base, snaps[i].name);
        if (!url) {
            any_failure = true;
            continue;
        }
        if (webdav_delete(url, c->user, c->pass, err, err_sz))
            deleted++;
        else
            any_failure = true;
        free(url);
    }
    backup_snapshots_free(snaps);
    free(base);
    if (any_failure && err && err_sz && !err[0])
        snprintf(err, err_sz, "retention: some snapshots could not be deleted");
    return any_failure ? -1 : deleted;
}

/* ---- verified preview (B08, art 7) ------------------------------------ */

struct ccm_backup_preview {
    char  name[160];
    long long date;
    char *json;          /* the EXACT authenticated plaintext bytes */
    size_t len;
    int   items;
};

static int count_items(const char *json)
{
    json_t j;
    int root, arr, n = 0;
    memset(&j, 0, sizeof(j));
    if (json_parse(&j, json)) {
        root = json_root(&j);
        arr = (root >= 0) ? json_obj_get(&j, root, "items") : -1;
        if (arr >= 0 && json_is_arr(&j, arr))
            n = json_arr_len(&j, arr);
        json_free(&j);
    }
    return n;
}

bool backup_preview_open(const ccm_backup_cfg *c, const char *snapshot_name,
                         ccm_backup_preview **out, int *items,
                         char *err, size_t err_sz)
{
    ccm_dav_entry *list = NULL;
    int n = 0, i;
    char *chosen = NULL, *url = NULL, *base = NULL;
    unsigned char *blob = NULL, *pt = NULL;
    size_t blob_len = 0, pt_len = 0;
    ccm_backup_preview *p = NULL;
    bool ok = false;

    if (out)
        *out = NULL;
    if (items)
        *items = 0;
    if (!c || !c->url || !c->passphrase) {
        if (err && err_sz) snprintf(err, err_sz, "no config");
        return false;
    }
    base = backup_effective_url(c, err, err_sz);
    if (!base)
        return false;
    if (!webdav_list(base, c->user, c->pass, &list, &n, err, err_sz)) {
        free(base);
        return false;
    }

    if (snapshot_name && snapshot_name[0]) {
        for (i = 0; i < n; ++i) {
            if (strcmp(list[i].name, snapshot_name) == 0) {
                chosen = ccm_strdup(list[i].name);
                break;
            }
        }
        if (!chosen) {
            free(list);
            free(base);
            if (err && err_sz) snprintf(err, err_sz, "snapshot not found");
            return false;
        }
    } else {
        /* Newest: latest file wins, then lexicographically largest dated name. */
        for (i = 0; i < n; ++i) {
            if (_stricmp(list[i].name, CCM_BK_LATEST) == 0) {
                chosen = ccm_strdup(list[i].name);
                break;
            }
        }
        if (!chosen) {
            for (i = 0; i < n; ++i) {
                if (!chosen || strcmp(list[i].name, chosen) > 0) {
                    free(chosen);
                    chosen = ccm_strdup(list[i].name);
                }
            }
        }
    }
    free(list);
    if (!chosen) {
        free(base);
        if (err && err_sz) snprintf(err, err_sz, "no backup found");
        return false;
    }

    url = url_join(base, chosen);
    free(base);
    if (!url) {
        free(chosen);
        if (err && err_sz) snprintf(err, err_sz, "oom");
        return false;
    }
    if (!webdav_get(url, c->user, c->pass, &blob, &blob_len, err, err_sz)) {
        free(url);
        free(chosen);
        return false;
    }
    free(url);
    if (!backup_open(blob, blob_len, c->passphrase, &pt, &pt_len)) {
        free(blob);
        free(chosen);
        if (err && err_sz) snprintf(err, err_sz, "wrong passphrase or corrupt");
        return false;
    }
    free(blob);

    p = (ccm_backup_preview *)calloc(1, sizeof(*p));
    if (!p) {
        SecureZeroMemory(pt, pt_len);
        free(pt);
        free(chosen);
        if (err && err_sz) snprintf(err, err_sz, "oom");
        return false;
    }
    snprintf(p->name, sizeof(p->name), "%s", chosen);
    p->date = backup_snapshot_date(chosen);
    p->json = (char *)pt;
    p->len = pt_len;
    p->items = count_items(p->json);
    free(chosen);

    if (items)
        *items = p->items;
    if (out)
        *out = p;
    else {
        SecureZeroMemory(p->json, p->len);
        free(p->json);
        free(p);
    }
    ok = true;
    return ok;
}

void backup_preview_free(ccm_backup_preview *p)
{
    if (!p)
        return;
    if (p->json) {
        SecureZeroMemory(p->json, p->len);
        free(p->json);
    }
    free(p);
}

const char *backup_preview_name(const ccm_backup_preview *p)
{
    return p ? p->name : NULL;
}

long long backup_preview_date(const ccm_backup_preview *p)
{
    return p ? p->date : 0;
}

int backup_preview_items(const ccm_backup_preview *p)
{
    return p ? p->items : 0;
}

bool backup_restore_preview(const ccm_backup_preview *p, bool merge,
                            char *err, size_t err_sz)
{
    ccm_vault v;
    int added = 0, skipped = 0;
    bool ok;

    if (!p || !p->json) {
        if (err && err_sz) snprintf(err, err_sz, "no verified preview");
        return false;
    }
    if (!vault_load(&v, NULL)) {
        if (err && err_sz) snprintf(err, err_sz, "cannot read vault.json");
        return false;
    }
    if (!merge)
        vault_free(&v);                 /* replace: start from nothing */

    ok = vault_import_json(&v, p->json, merge, &added, &skipped, err, err_sz);
    if (!ok) {
        vault_free(&v);
        return false;
    }
    if (!backup_local_copy(err, err_sz)) {
        vault_free(&v);
        return false;
    }
    if (!vault_save(&v)) {
        vault_free(&v);
        if (err && err_sz) snprintf(err, err_sz, "cannot write vault.json");
        return false;
    }
    log_line("backup: restored snapshot=%s merge=%d added=%d skipped=%d",
             p->name, merge ? 1 : 0, added, skipped);
    vault_free(&v);
    return true;
}

/* Kept for callers that only need a count (legacy API). Uses a preview so the
 * count and any later restore come from the same verification path. */
bool backup_peek(const ccm_backup_cfg *c, int *items, char *err, size_t err_sz)
{
    ccm_backup_preview *p = NULL;
    bool ok;

    if (items)
        *items = 0;
    ok = backup_preview_open(c, NULL, &p, items, err, err_sz);
    if (p)
        backup_preview_free(p);
    return ok;
}

bool backup_restore(const ccm_backup_cfg *c, bool merge, char *err, size_t err_sz)
{
    ccm_backup_preview *p = NULL;
    bool ok;

    if (!backup_preview_open(c, NULL, &p, NULL, err, err_sz))
        return false;
    ok = backup_restore_preview(p, merge, err, err_sz);
    backup_preview_free(p);
    return ok;
}
