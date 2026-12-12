/**
 * @file backup.h
 * @brief Password-book cloud backup over WebDAV.
 *
 * The local vault.json holds DPAPI ciphertext, which is bound to the Windows
 * account: copying that file to another machine produces a file full of
 * undecryptable "enc:" blobs. A backup that is only restorable on the machine
 * that already has the data is not a backup, so the remote artifact is a
 * portable envelope instead:
 *
 *   "CCMVAULT" | ver | kdf | iter(4) | salt(16) | nonce(12) | len(4) |
 *   ciphertext(len) | tag(16)
 *
 * key  = PBKDF2-HMAC-SHA256(passphrase, salt, iter, 32)
 * blob = AES-256-GCM(key, nonce, plaintext JSON, AAD = the 46-byte header)
 *
 * Inside the envelope the fields are plain UTF-8 JSON (the vault layer turns
 * them into text); on restore they are sealed again with this machine's DPAPI
 * and written back to vault.json.
 */
#ifndef CCM_BACKUP_H
#define CCM_BACKUP_H

#include <stdbool.h>
#include <stddef.h>
#include <wchar.h>

/* Envelope. */
#define CCM_BK_MAGIC      "CCMVAULT"
#define CCM_BK_MAGIC_LEN  8
#define CCM_BK_VERSION    1
#define CCM_BK_KDF_PBKDF2 1
#define CCM_BK_ITER       210000
#define CCM_BK_SALT_LEN   16
#define CCM_BK_NONCE_LEN  12
#define CCM_BK_TAG_LEN    16
#define CCM_BK_HEADER_LEN 46   /* 8 + 1 + 1 + 4 + 16 + 12 + 4 */
#define CCM_BK_MAX_BLOB   (8u * 1024u * 1024u)

/* Automatic backup cadence, stored as an enum so a future "monthly" does not
 * need a migration: the number on disk stays small and self-describing. */
enum {
    CCM_BK_AUTO_OFF = 0,
    CCM_BK_AUTO_DAILY = 1,
    CCM_BK_AUTO_WEEKLY = 2
};

/* Per-user configuration, persisted in %APPDATA%\CCMonitor\backup.json.
 * pass and passphrase are DPAPI-sealed there ("enc:..."). */
typedef struct {
    bool  enabled;
    char *url;        /* UTF-8, https:// only (server address / legacy full collection URL) */
    char *save_path;  /* UTF-8 sub-directory APPENDED to `url`; NULL/"" = use `url` as-is */
    char *user;
    char *pass;
    char *passphrase; /* recovery passphrase, DPAPI-sealed at rest */
    bool  daily_snapshot;
    int   keep_days;
    int   auto_interval;  /* CCM_BK_AUTO_* */
    long long last_run;   /* unix seconds of the last successful upload */
    long long last_try;   /* unix seconds of the last attempt (success or not) */
    char  last_ok[24];    /* "YYYY-MM-DDTHH:MM:SSZ" */
    char  last_err[160];
    char  last_err_at[24];
} ccm_backup_cfg;

char *backup_cfg_path(void);
bool  backup_cfg_load(ccm_backup_cfg *c);
bool  backup_cfg_save(const ccm_backup_cfg *c);
void  backup_cfg_free(ccm_backup_cfg *c);
/* B07: update only the bookkeeping fields (last_run/last_try/last_ok/
 * last_err/last_err_at) by reloading the CURRENT file first, so a worker that
 * began with an old snapshot cannot overwrite settings the user just changed. */
bool backup_cfg_stamp(bool ok, const char *err);

/* ---- envelope (backup_crypto.c) ---- */

/* Seal plaintext into a malloc'd envelope. pass is UTF-8. */
bool backup_seal(const void *plain, size_t len, const char *pass,
                 unsigned char **out, size_t *out_len);

/* Open an envelope. Returns false for a wrong passphrase, a corrupt tag or an
 * unknown version -- never a partial plaintext. */
bool backup_open(const unsigned char *blob, size_t len, const char *pass,
                 unsigned char **out, size_t *out_len);

/* ---- WebDAV (webdav.c) ---- */

typedef struct {
    char name[160];   /* UTF-8 basename */
    long long size;
} ccm_dav_entry;

/* B06: validate a WebDAV URL before ANY credential is sent. https is required
 * except for an exact loopback host over http (the offline-test exception).
 * Pure and network-free, so it is unit-testable with hostile host names such
 * as "localhost.example.invalid". */
bool webdav_url_is_safe(const char *url8, char *err, size_t err_sz);

/* Pure validation of the user's "save path" (a sub-directory of the
 * configured collection URL, NOT a second address).
 * Empty is valid and means "keep the old behaviour". Rejects traversal,
 * cross-host / scheme tricks, query/fragment, backslashes and raw '%' (we
 * encode characters ourselves, so an incoming '%' would be ambiguous). */
bool webdav_save_path_is_valid(const char *path, char *err, size_t err_sz);

/* B09: namespace-correct PROPFIND href extraction. Pure parser over a 207
 * body: recognises <href>, <d:href>, <DAV:href> ... (any prefix), decodes XML
 * character references and %-escapes, returns UTF-8 basenames of *.ccmvault
 * files. Caller frees *out with free(). */
bool webdav_parse_propfind(const char *xml, ccm_dav_entry **out, int *n);

/* PROPFIND Depth:0 -- "can I reach this collection with these credentials". */
bool webdav_test(const char *url, const char *user, const char *pass,
                 char *err, size_t err_sz);
bool webdav_put(const char *url, const char *user, const char *pass,
                const void *data, size_t len, char *err, size_t err_sz);
bool webdav_get(const char *url, const char *user, const char *pass,
                unsigned char **out, size_t *out_len, char *err, size_t err_sz);
/* PROPFIND Depth:1; returns the entries whose name contains ".ccmvault". */
bool webdav_list(const char *url, const char *user, const char *pass,
                 ccm_dav_entry **out, int *n, char *err, size_t err_sz);

/* DELETE one remote file (retention cleanup, B21). */
bool webdav_delete(const char *url, const char *user, const char *pass,
                   char *err, size_t err_sz);

/* ---- orchestration (backup.c) ---- */

/* Effective WebDAV collection URL for this config. Empty save_path keeps the
 * legacy behaviour (the full `url` is used verbatim); otherwise the ENTIRE
 * configured URL (scheme, host, port and its existing path) is kept and the
 * URL-encoded sub-directory is appended to it. Returns a malloc'd string
 * (caller frees) or NULL with `err` set. Every operation
 * (test / upload / list / restore / retention) must go through this one
 * function so they cannot silently target different directories. */
char *backup_effective_url(const ccm_backup_cfg *c, char *err, size_t err_sz);

/* Export the vault, seal it and upload vault-latest.ccmvault. */
bool backup_run(const ccm_backup_cfg *c, char *err, size_t err_sz);

/* Download the newest backup, decrypt it, and apply it to the vault.
 * merge=true keeps local entries and adds the missing ones. */
bool backup_restore(const ccm_backup_cfg *c, bool merge, char *err,
                    size_t err_sz);

/* Count items of the newest backup without touching the local vault --
 * used by the restore confirmation dialog. */
bool backup_peek(const ccm_backup_cfg *c, int *items, char *err, size_t err_sz);

/* ---- selectable snapshots + verified preview (B08, B21, art 7) ---- */

/* One remote snapshot with the date parsed from its file name. `date` is a
 * unix seconds value at 00:00 UTC, or 0 when the name carries no date
 * (vault-latest.ccmvault). `is_latest` distinguishes the rolling file. */
typedef struct {
    char       name[160];
    long long  size;
    long long  date;
    bool       is_latest;
} ccm_snapshot;

/* List all *.ccmvault snapshots on the server, newest first. Caller frees
 * the array with backup_snapshots_free(). */
bool backup_list_snapshots(const ccm_backup_cfg *c, ccm_snapshot **out, int *n,
                           char *err, size_t err_sz);
void backup_snapshots_free(ccm_snapshot *s);

/* Pure helpers used by both the UI and the tests. */
/* Parse "vault-YYYYMMDD.ccmvault" -> unix seconds at 00:00 UTC; returns 0 for
 * any other name (including vault-latest.ccmvault). */
long long backup_snapshot_date(const char *name);
/* qsort comparator: newest first (latest file always ahead of dated ones). */
int backup_snapshot_cmp(const void *a, const void *b);
/* True if `name` is a dated snapshot older than cutoff (unix seconds).
 * The rolling latest file and undated names are never "old". */
bool backup_snapshot_is_old(const char *name, long long cutoff);

/* Delete remote dated snapshots older than keep_days. The rolling latest file
 * is always kept. Returns the number deleted, or -1 on error (err set).
 * Never touches local data. */
int backup_apply_retention(const ccm_backup_cfg *c, char *err, size_t err_sz);

/* A verified preview: the EXACT decrypted bytes that were downloaded and
 * authenticated, plus the name/date of the snapshot they came from. Keeping
 * this handle is what stops the confirmation dialog and the restore from
 * downloading two potentially different versions of the file (B08). */
typedef struct ccm_backup_preview ccm_backup_preview;

/* Download + decrypt + verify one snapshot (name == NULL means "newest").
 * On success stores a preview handle and the item count. No local vault is
 * touched. Caller owns *out and frees it with backup_preview_free(). */
bool backup_preview_open(const ccm_backup_cfg *c, const char *snapshot_name,
                         ccm_backup_preview **out, int *items,
                         char *err, size_t err_sz);
void  backup_preview_free(ccm_backup_preview *p);
const char *backup_preview_name(const ccm_backup_preview *p);
long long   backup_preview_date(const ccm_backup_preview *p);
int         backup_preview_items(const ccm_backup_preview *p);

/* Apply a previously verified preview to the local vault. Uses only the bytes
 * already held by the handle -- no network. A local .bak copy is written first
 * and merge keeps existing (kind,name) pairs (see backup.c's file header). */
bool backup_restore_preview(const ccm_backup_preview *p, bool merge,
                            char *err, size_t err_sz);

/* ---- automatic backup (backup_sched.c) ---- */

/* Seconds between two automatic uploads for an interval value; 0 for
 * CCM_BK_AUTO_OFF. A week is 7 days of wall clock, not "same weekday at
 * 03:00": the app is not a service, so the only honest promise it can keep is
 * "one upload per interval while it is running". */
long long backup_interval_secs(int auto_interval);

/* Is an upload due at 'now'? Never for OFF, immediately when nothing has ever
 * been uploaded, otherwise interval elapsed since the last success. */
bool backup_due(const ccm_backup_cfg *c, long long now);

/* Worker plumbing. The upload must not run on the UI thread: PBKDF2 with
 * 210000 iterations plus a network round trip freezes the window for
 * hundreds of milliseconds to seconds. */
void backup_sched_init(void *notify_hwnd);   /* HWND, kept opaque for tests */
void backup_sched_tick(void);                /* cheap; call about once a minute */
bool backup_sched_busy(void);

/* ---- shared operation lock + async jobs (B07, B22) ---- */
/* Every backup operation -- automatic or user-initiated, including config
 * changes -- takes this one lock, so two uploads can never race to write the
 * same remote file and a worker can never hold a stale config while the user
 * edits it. Returns false when another operation is already in flight. */
bool backup_ops_lock(void);
void backup_ops_unlock(void);

/* Async job kinds posted through CCM_WM_APP_BACKUP_DONE. */
enum {
    BK_JOB_AUTO = 0,     /* automatic scheduled upload */
    BK_JOB_TEST,         /* "测试连接" */
    BK_JOB_BACKUP,       /* "立即备份" */
    BK_JOB_LIST,         /* list snapshots for the history picker */
    BK_JOB_PREVIEW,      /* download + verify a snapshot for the confirm dialog */
    BK_JOB_RESTORE,      /* apply a verified preview */
    BK_JOB_PROGRESS      /* progress note; not a completion */
};

/* Result carried as the LPARAM of CCM_WM_APP_BACKUP_DONE. cards.c frees the
 * whole struct after dispatch with free(), so it must stay a plain malloc'd
 * POD. The UI consumes (and takes ownership of) `payload` for PREVIEW jobs. */
typedef struct {
    int   magic;         /* BK_RESULT_MAGIC */
    int   job;           /* BK_JOB_* */
    int   ok;            /* 1 success / 0 failure (progress: phase code) */
    void *payload;       /* ccm_backup_preview* for PREVIEW, else NULL */
    int   items;         /* item count for PREVIEW */
    char  text[192];     /* error text, or progress text */
} bk_async_result;
#define BK_RESULT_MAGIC 0x43434B52   /* "CCKR" */

/* Start a user-initiated job on a worker thread. `cfg` is deep-copied inside;
 * the caller may free it as soon as this returns. `snapshot` (for PREVIEW) is
 * copied too. Returns false if the operation lock is held or the thread could
 * not start (no completion message is posted in that case). */
bool backup_async_start(int job, const ccm_backup_cfg *cfg,
                        const char *snapshot, bool merge);
/* Restore from an ALREADY verified preview on a worker. Takes ownership of
 * `preview` (the worker frees it when done, including on failure). */
bool backup_async_restore(const ccm_backup_cfg *cfg, ccm_backup_preview *preview,
                          bool merge);
/* Cooperative cancellation: workers check this between phases. */
void backup_async_cancel(void);
bool backup_async_cancelled(void);

#endif /* CCM_BACKUP_H */
