#include "prov_util.h"
#include "ccm_util.h"

#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <time.h>

char *prov_header(const char *name, const char *value)
{
    return ccm_strf("%s: %s", name, value);
}

const char *prov_proxy_arg(const char *proxy)
{
    /* "" tells net_request to auto-detect (system proxy + local ports).
     * Never map a blank proxy to "direct": that would make the behaviour
     * provider-dependent (B20). */
    return (proxy && *proxy) ? proxy : "";
}

bool prov_field_is_secret(const ccm_provider_cfg *pc, int field)
{
    const ccm_provider_kind *k = pc ? provider_kind(pc->kind) : NULL;
    int i;
    if (!k) return false;
    for (i = 0; i < k->field_count; ++i)
        if (k->fields[i].field == field) return k->fields[i].secret;
    return false;
}

char *prov_field_display_text(const ccm_provider_cfg *pc, int field, bool revealed)
{
    const char *v = provider_field(pc, field);
    if (!v || !*v) return ccm_strdup("");
    if (prov_field_is_secret(pc, field) && !revealed)
        return ccm_strdup(CCM_FIELD_MASK);
    return ccm_strdup(v);
}

bool prov_field_apply_text(ccm_provider_cfg *pc, int field, const char *text)
{
    const char *old;
    char *v;
    if (!pc) return false;
    /* An unrevealed secret's box carries the mask; an empty box is "leave the
     * stored secret alone". Never write either of those into the config. */
    if (prov_field_is_secret(pc, field) &&
        (!text || !*text || strcmp(text, CCM_FIELD_MASK) == 0))
        return false;
    old = provider_field(pc, field);
    if (old && text && strcmp(old, text) == 0) return false;
    v = ccm_strdup(text ? text : "");
    if (!v) return false;
    provider_set_field(pc, field, v);
    return true;
}

/* Parse the timezone suffix of an ISO-8601 timestamp and return the offset
 * in *minutes east of UTC (so +08:00 -> +480, -05:30 -> -330). `p` points at
 * the first character after the seconds field. Returns true when a suffix
 * was recognised; `*o` is left untouched on a trailing 'Z' (offset 0) and on
 * an unrecognised/absent suffix (caller treats those as UTC).
 *
 * Accepted forms: 'Z'/'z', '+HH:MM', '-HH:MM', '+HHMM', '-HHMM',
 * '+HH', '-HH'. A fraction ('.123') before the suffix is skipped. */
static bool parse_tz_offset(const char *p, int *off_min)
{
    /* Skip an optional fractional-seconds part. */
    if (*p == '.' || *p == ',') {
        ++p;
        while (*p >= '0' && *p <= '9') ++p;
    }
    if (*p == 'Z' || *p == 'z') {
        *off_min = 0;
        return true;
    }
    if (*p == '+' || *p == '-') {
        int sign = (*p == '-') ? -1 : 1;
        int hh = 0, mm = 0;
        ++p;
        if (p[0] < '0' || p[0] > '9') return false;
        hh = (p[0] - '0') * 10 + (p[1] >= '0' && p[1] <= '9' ? (p[1] - '0') : 0);
        p += (p[1] >= '0' && p[1] <= '9') ? 2 : 1;
        if (*p == ':') ++p;
        if (p[0] >= '0' && p[0] <= '9' && p[1] >= '0' && p[1] <= '9') {
            mm = (p[0] - '0') * 10 + (p[1] - '0');
        }
        *off_min = sign * (hh * 60 + mm);
        return true;
    }
    return false;
}

long long parse_reset_ms(const json_t *j, int tok)
{
    if (tok < 0) return 0;
    if (json_is_str(j, tok)) {
        char *s = json_str(j, tok);
        struct tm tm;
        long long ms = 0;
        int off_min = 0;
        if (!s) return 0;
        memset(&tm, 0, sizeof(tm));
        /* Accept "YYYY-MM-DDTHH:MM:SS[.fff][Z|+HH:MM|-HH:MM]".
         * The fields are interpreted as wall-clock time in the supplied
         * offset, then converted to a UTC epoch by subtracting that offset.
         * A missing/Z suffix is UTC. */
        if (sscanf(s, "%d-%d-%dT%d:%d:%d",
                   &tm.tm_year, &tm.tm_mon, &tm.tm_mday,
                   &tm.tm_hour, &tm.tm_min, &tm.tm_sec) >= 6) {
            const char *suffix = s;
            /* Advance past the parsed fields to the timezone portion:
             * skip the date and 'T', then HH:MM:SS (two ':'). */
            while (*suffix && *suffix != 'T') ++suffix;
            if (*suffix == 'T') {
                int colons = 0;
                ++suffix;
                /* Skip HH:MM:SS: advance past two ':' separators, then past
                 * the two-digit seconds field. */
                while (*suffix && colons < 2) {
                    if (*suffix == ':') ++colons;
                    ++suffix;
                }
                if (*suffix >= '0' && *suffix <= '9') ++suffix;
                if (*suffix >= '0' && *suffix <= '9') ++suffix;
                /* `suffix` now points just past the seconds field. */
                if (*suffix == '.' || *suffix == ',' || *suffix == 'Z' ||
                    *suffix == 'z' || *suffix == '+' || *suffix == '-')
                    parse_tz_offset(suffix, &off_min);
            }
            tm.tm_year -= 1900;
            tm.tm_mon -= 1;
            /* _mkgmtime treats the tm fields as UTC; removing the offset
             * converts a local wall-clock reading to the true UTC instant. */
            ms = (long long)(_mkgmtime(&tm)) * 1000 - (long long)off_min * 60 * 1000;
            if (ms < 0) ms = 0;
        }
        free(s);
        return ms;
    }
    /* Numeric: seconds if < 1e12, else milliseconds. */
    {
        double v = json_num(j, tok, 0);
        if (v == 0) {
            long iv = json_int(j, tok, 0);
            v = (double)iv;
        }
        if (v <= 0) return 0;
        if (v < 1.0e12) return (long long)(v * 1000.0);
        return (long long)v;
    }
}
