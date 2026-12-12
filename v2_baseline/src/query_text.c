/**
 * @file query_text.c
 * @brief Pure text shaping shared by the bar, the cards and the screensaver.
 *
 * Split out of query.c so it can be unit-tested without a UI thread or a
 * worker pool: these functions only do string arithmetic on caller-provided
 * buffers.
 */
#include "query.h"
#include "config.h"

#include <stdio.h>
#include <string.h>

/* Byte length of the UTF-8 sequence starting at p, bounded so scanning it
 * never reads past the NUL terminator: the lead byte announces 1-4 bytes,
 * but the sequence is cut short (returning the valid prefix, at least 1)
 * at the first byte that is not a continuation byte (0x80..0xBF) -- which
 * includes the NUL that ends the string. Without this a CJK lead byte in
 * the final bytes of a buffer (e.g. a truncated volcengine error message)
 * would read past the allocation. */
static size_t utf8_seq_len(const unsigned char *p)
{
    size_t len = 1;
    size_t i;
    if (p[0] >= 0xF0) len = 4;
    else if (p[0] >= 0xE0) len = 3;
    else if (p[0] >= 0xC0) len = 2;
    for (i = 1; i < len; ++i) {
        if (p[i] < 0x80 || p[i] > 0xBF) return i;
    }
    return len;
}

/* Copy at most keep_cp UTF-8 code points from src into dst (bounded, always
 * NUL-terminated; never splits a multi-byte sequence, and the memcpy never
 * crosses the NUL). */
void ccm_utf8_clip(const char *src, size_t keep_cp, char *dst, size_t cap)
{
    const unsigned char *p = (const unsigned char *)src;
    size_t o = 0, cp = 0;
    if (!cap) return;
    while (*p && cp < keep_cp && o + 1 < cap) {
        size_t len = utf8_seq_len(p);
        if (o + len >= cap) break;
        memcpy(dst + o, p, len);
        o += len;
        p += len;
        cp++;
    }
    dst[o] = '\0';
}

size_t ccm_utf8_len(const char *s)
{
    const unsigned char *p = (const unsigned char *)s;
    size_t cp = 0;
    while (*p) {
        p += utf8_seq_len(p);
        cp++;
    }
    return cp;
}

/* Short bar label for an instance name.
 *
 * Three cases, in order:
 *   1. the name is exactly a kind's default name -> that kind's short label
 *      (火山 / OpenCode / Codex / DeepSeek).
 *   2. the name starts with a default name and adds a suffix
 *      ("OpenCode Go 2") -> the short label plus the suffix ("OpenCode 2"),
 *      so two subscriptions of one kind stay distinguishable on the bar.
 *   3. any other custom name -> the whole name clipped to 10 code points.
 *      (The old rule took only the first whitespace-delimited word, which
 *      threw away exactly the "2" that tells two instances apart.) */
void query_short_name(const char *full, int kind, char *out, size_t out_len)
{
    static const struct { int kind; const char *full; const char *ab; } map[] = {
        { CCM_KIND_VOLCENGINE,
          "\xe7\x81\xab\xe5\xb1\xb1\xe6\x96\xb9\xe8\x88\x9f Coding Plan",
          "\xe7\x81\xab\xe5\xb1\xb1" },                       /* 火山方舟…→火山 */
        { CCM_KIND_OPENCODE, "OpenCode Go", "OpenCode" },
        { CCM_KIND_CODEX, "OpenAI Codex (ChatGPT Plan)", "Codex" },
        { CCM_KIND_DEEPSEEK,
          "DeepSeek \xe5\xbc\x80\xe6\x94\xbe\xe5\xb9\xb3\xe5\x8f\xb0",
          "DeepSeek" }
    };
    size_t i;
    if (out_len == 0) return;
    if (!full || !*full) { snprintf(out, out_len, "?"); return; }

    /* Case 2 first: a longer name that begins with a default name. */
    for (i = 0; i < sizeof(map) / sizeof(map[0]); ++i) {
        size_t dl;
        if (kind != map[i].kind) continue;
        dl = strlen(map[i].full);
        if (strncmp(full, map[i].full, dl) != 0 || full[dl] == '\0') continue;
        snprintf(out, out_len, "%s%s", map[i].ab, full + dl);
        return;
    }
    /* Case 1: exactly the default name. */
    for (i = 0; i < sizeof(map) / sizeof(map[0]); ++i) {
        if (strcmp(full, map[i].full) == 0) {
            snprintf(out, out_len, "%s", map[i].ab);
            return;
        }
    }
    /* Case 3: user-authored name. */
    ccm_utf8_clip(full, 10, out, out_len);
}

/* Provider window levels are English keys from the upstream APIs; the
 * screensaver labels them in CJK like the main-window cards do. Unknown
 * levels pass through so a custom provider stays readable. */
void query_level_label(const char *level, char *out, size_t out_len)
{
    static const struct { const char *key; const char *zh; } map[] = {
        { "session",         "\xe4\xbc\x9a\xe8\xaf\x9d" },              /* 会话 */
        { "weekly",          "\xe5\x91\xa8" },                          /* 周 */
        { "monthly",         "\xe6\x9c\x88" },                          /* 月 */
        { "rolling",         "5\xe5\xb0\x8f\xe6\x97\xb6" },             /* 5小时 */
        { "primary_window",  "5\xe5\xb0\x8f\xe6\x97\xb6" },             /* 5小时 */
        /* Codex's secondary_window is the 7-day quota (parse_codex_usage),
         * i.e. the same notion as weekly -> label it 周, not 天. */
        { "secondary_window","\xe5\x91\xa8" },                           /* 周 */
        { "code_review",     "Code Review" },
        { "balance",         "\xe4\xbd\x99\xe9\xa2\x9d" }               /* 余额 */
    };
    size_t i;
    if (!out || !out_len) return;
    out[0] = '\0';
    if (!level || !*level) return;
    for (i = 0; i < sizeof(map) / sizeof(map[0]); ++i) {
        if (strcmp(level, map[i].key) == 0) {
            strncpy(out, map[i].zh, out_len - 1);
            out[out_len - 1] = '\0';
            return;
        }
    }
    strncpy(out, level, out_len - 1);
    out[out_len - 1] = '\0';
}

bool query_format_reset_countdown(long long reset_ms, long long now_ms,
                                  char *out, size_t out_len)
{
    long long left, d, h, m;
    if (!out || !out_len) return false;
    out[0] = '\0';
    if (reset_ms <= 0) return false;
    left = (reset_ms - now_ms) / 1000;
    if (left < 0) left = 0;
    d = left / 86400;
    h = (left % 86400) / 3600;
    m = (left % 3600) / 60;
    if (d > 0)
        snprintf(out, out_len,
                 "%lld\xe5\xa4\xa9%lld\xe5\xb0\x8f\xe6\x97\xb6", d, h);
    else if (h > 0)
        snprintf(out, out_len,
                 "%lld\xe5\xb0\x8f\xe6\x97\xb6%lld\xe5\x88\x86", h, m);
    else
        snprintf(out, out_len, "%lld\xe5\x88\x86", m);
    return true;
}

/* Extract "CUR" and "amount" from a deepseek-style extra
 * ("账户余额(CNY): 38.42") into a short "¥38.42" bar value. */
void query_balance_text(const char *extra, char *out, size_t out_len)
{
    const char *ob = strchr(extra, '(');
    const char *cb = ob ? strchr(ob, ')') : NULL;
    const char *colon = cb ? strchr(cb, ':') : NULL;
    char cur[8] = "";
    const char *amt;
    size_t cl;
    if (!colon) { snprintf(out, out_len, "-"); return; }
    cl = (size_t)(cb - (ob + 1));
    if (cl >= sizeof(cur)) cl = sizeof(cur) - 1;
    memcpy(cur, ob + 1, cl);
    cur[cl] = '\0';
    amt = colon + 1;
    while (*amt == ' ') ++amt;
    if (strcmp(cur, "CNY") == 0) snprintf(out, out_len, "\xc2\xa5%s", amt);
    else if (strcmp(cur, "USD") == 0) snprintf(out, out_len, "$%s", amt);
    else if (strcmp(cur, "EUR") == 0) snprintf(out, out_len, "\xe2\x82\xac%s", amt);
    else snprintf(out, out_len, "%s", amt);
}
