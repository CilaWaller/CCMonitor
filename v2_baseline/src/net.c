#include "net.h"
#include "ccm_util.h"
#include "log.h"

#include <windows.h>
#include <winhttp.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void net_response_free(net_response *r)
{
    if (r) { free(r->body); r->body = NULL; }
}

/* Split "https://host[:port]/path?query" into components using WinHTTP's
 * cracker. WinHttpCrackUrl skips any component given as (NULL pointer,
 * 0 length) -- leaving its returned length at 0 -- so crack in two passes:
 * first ask for the lengths (NULL pointer + nonzero length), then copy
 * the components into allocated buffers. */
static bool crack_url(const wchar_t *wurl, wchar_t **scheme, wchar_t **host,
                      INTERNET_PORT *port, wchar_t **path, bool *is_https)
{
    URL_COMPONENTS uc;
    DWORD slen, hlen, plen, elen;
    wchar_t *extra = NULL;
    bool ok = false;

    *scheme = NULL; *host = NULL; *path = NULL;

    /* Pass 1: component lengths. */
    ZeroMemory(&uc, sizeof(uc));
    uc.dwStructSize = sizeof(uc);
    uc.lpszScheme = NULL; uc.dwSchemeLength = 1;
    uc.lpszHostName = NULL; uc.dwHostNameLength = 1;
    uc.lpszUrlPath = NULL; uc.dwUrlPathLength = 1;
    uc.lpszExtraInfo = NULL; uc.dwExtraInfoLength = 1;
    if (!WinHttpCrackUrl(wurl, 0, 0, &uc))
        return false;
    slen = uc.dwSchemeLength; hlen = uc.dwHostNameLength;
    plen = uc.dwUrlPathLength; elen = uc.dwExtraInfoLength;
    *port = uc.nPort;
    *is_https = (uc.nScheme == INTERNET_SCHEME_HTTPS);

    *scheme = (wchar_t *)malloc((slen + 1) * sizeof(wchar_t));
    *host = (wchar_t *)malloc((hlen + 1) * sizeof(wchar_t));
    extra = (wchar_t *)malloc((elen + 1) * sizeof(wchar_t));
    /* Path buffer holds the URL path plus the extra info (query/fragment),
     * which WinHttpOpenRequest needs as one object name. Always reserve at
     * least space for "/" + NUL when the URL has no path component. */
    *path = (wchar_t *)malloc(((plen == 0 ? 1 : plen) + elen + 1) * sizeof(wchar_t));
    if (!*scheme || !*host || !*path || !extra) goto out;

    /* Pass 2: copy components into the buffers. */
    ZeroMemory(&uc, sizeof(uc));
    uc.dwStructSize = sizeof(uc);
    uc.lpszScheme = *scheme; uc.dwSchemeLength = slen + 1;
    uc.lpszHostName = *host; uc.dwHostNameLength = hlen + 1;
    uc.lpszUrlPath = *path; uc.dwUrlPathLength = plen + 1;
    if (elen) {
        uc.lpszExtraInfo = extra; uc.dwExtraInfoLength = elen + 1;
    } else {
        uc.lpszExtraInfo = NULL; uc.dwExtraInfoLength = 0;
    }
    if (!WinHttpCrackUrl(wurl, 0, 0, &uc))
        goto out;
    (*scheme)[slen] = L'\0';
    (*host)[hlen] = L'\0';
    if (plen == 0) {
        /* No path: WinHttpOpenRequest expects an object name. Keep "/" and
         * append any query/fragment extra info after it. */
        (*path)[0] = L'/';
        if (elen) {
            memcpy(*path + 1, extra, elen * sizeof(wchar_t));
            (*path)[1 + elen] = L'\0';
        } else {
            (*path)[1] = L'\0';
        }
    } else {
        (*path)[plen] = L'\0';
        if (elen) {
            memcpy(*path + plen, extra, elen * sizeof(wchar_t));
            (*path)[plen + elen] = L'\0';
        }
    }
    ok = true;
out:
    free(extra);
    return ok;
}

net_response net_request(const char *method, const char *url,
                         const char *const *headers, int n_headers,
                         const char *body, const char *proxy,
                         int timeout_ms)
{
    net_response res = {0, NULL, 0, {0}};
    wchar_t *wurl = ccm_utf8_to_wide(url);
    wchar_t *scheme = NULL, *host = NULL, *path = NULL;
    INTERNET_PORT port = 0;
    bool is_https = true;
    HINTERNET hsession = NULL, hconnect = NULL, hrequest = NULL;
    wchar_t *proxy_server = NULL;
    wchar_t *wmethod = ccm_utf8_to_wide(method);
    DWORD access = WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY;
    DWORD code = 0;
    DWORD code_size = sizeof(code);
    struct { char *buf; size_t cap, len; } rb = {0};

    if (!wurl || !crack_url(wurl, &scheme, &host, &port, &path, &is_https)) {
        snprintf(res.error, sizeof(res.error), "invalid URL");
        goto done;
    }

    /* Resolve the proxy server for this request ("host:port", scheme
     * stripped). Semantics (see net.h):
     *   proxy == NULL or "direct" -> no proxy
     *   proxy non-empty           -> that proxy
     *   proxy == "" (auto)        -> net_detect_proxy(); when nothing is
     *                                found, fall back to WinHTTP automatic
     *                                (system/PAC) handling. */
    if (!proxy || strcmp(proxy, "direct") == 0) {
        access = WINHTTP_ACCESS_TYPE_NO_PROXY;
    } else if (*proxy) {
        wchar_t *wp = ccm_utf8_to_wide(proxy);
        if (wp) {
            /* Strip scheme: WinHTTP wants "host:port". */
            wchar_t *p = wcsstr(wp, L"://");
            proxy_server = ccm_wstrdup(p ? p + 3 : wp);
            free(wp);
        }
        if (proxy_server) access = WINHTTP_ACCESS_TYPE_NAMED_PROXY;
        /* else AUTOMATIC (the initial value) still applies system/PAC. */
    } else {
        char *detected = net_detect_proxy();
        if (detected) {
            wchar_t *wp = ccm_utf8_to_wide(detected);
            if (wp) {
                wchar_t *p = wcsstr(wp, L"://");
                proxy_server = ccm_wstrdup(p ? p + 3 : wp);
                free(wp);
            }
            free(detected);
        }
        if (proxy_server) access = WINHTTP_ACCESS_TYPE_NAMED_PROXY;
        /* else AUTOMATIC handles system/PAC proxy. */
    }

    hsession = WinHttpOpen(L"CCMonitor/2.0",
                            access,
                            proxy_server ? proxy_server : WINHTTP_NO_PROXY_NAME,
                            WINHTTP_NO_PROXY_BYPASS,
                            0);
    if (!hsession) {
        snprintf(res.error, sizeof(res.error), "WinHttpOpen failed %lu",
                 GetLastError());
        goto done;
    }
    WinHttpSetTimeouts(hsession, timeout_ms, timeout_ms,
                       timeout_ms, timeout_ms);

    hconnect = WinHttpConnect(hsession, host, port, 0);
    if (!hconnect) {
        snprintf(res.error, sizeof(res.error), "WinHttpConnect failed %lu",
                 GetLastError());
        goto done;
    }

    {
        DWORD flags = is_https ? WINHTTP_FLAG_SECURE : 0;
        hrequest = WinHttpOpenRequest(hconnect, wmethod, path,
                                      NULL, WINHTTP_NO_REFERER,
                                      WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
    }
    if (!hrequest) {
        snprintf(res.error, sizeof(res.error), "WinHttpOpenRequest failed %lu",
                 GetLastError());
        goto done;
    }

    /* Add headers individually.  A fixed aggregate buffer would silently
     * truncate long OAuth Authorization headers, producing misleading 401s. */
    if (n_headers > 0) {
        int i;
        for (i = 0; i < n_headers; ++i) {
            wchar_t *wheader;
            if (!headers[i]) continue;
            wheader = ccm_utf8_to_wide(headers[i]);
            if (!wheader || !WinHttpAddRequestHeaders(
                    hrequest, wheader, (DWORD)-1, WINHTTP_ADDREQ_FLAG_ADD)) {
                snprintf(res.error, sizeof(res.error), "invalid request header");
                free(wheader);
                goto done;
            }
            free(wheader);
        }
    }

    {
        DWORD bsize = body ? (DWORD)strlen(body) : 0;
        BOOL ok = WinHttpSendRequest(hrequest,
                                     WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                                     (LPVOID)(body ? body : WINHTTP_NO_REQUEST_DATA),
                                     bsize, bsize, 0);
        if (!ok) {
            snprintf(res.error, sizeof(res.error), "send failed %lu",
                     GetLastError());
            goto done;
        }
    }

    if (!WinHttpReceiveResponse(hrequest, NULL)) {
        snprintf(res.error, sizeof(res.error), "receive failed %lu",
                 GetLastError());
        goto done;
    }

    WinHttpQueryHeaders(hrequest,
                        WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                        WINHTTP_HEADER_NAME_BY_INDEX, &code, &code_size,
                        WINHTTP_NO_HEADER_INDEX);
    res.status_code = (int)code;

    for (;;) {
        DWORD avail = 0;
        if (!WinHttpQueryDataAvailable(hrequest, &avail)) {
            snprintf(res.error, sizeof(res.error), "read availability failed %lu",
                     GetLastError());
            free(rb.buf);
            rb.buf = NULL;
            goto done;
        }
        if (avail == 0) break;
        /* Bound response size to prevent untrusted servers from exhausting
         * memory before JSON parsing (which also enforces its own limits). */
        if (rb.len + (size_t)avail > 8u * 1024u * 1024u) {
            snprintf(res.error, sizeof(res.error), "response too large");
            free(rb.buf);
            rb.buf = NULL;
            goto done;
        }
        if (rb.len + avail + 1 > rb.cap) {
            size_t nc = rb.cap ? rb.cap * 2 : 4096;
            char *nb;
            while (nc < rb.len + avail + 1) nc *= 2;
            nb = (char *)realloc(rb.buf, nc);
            if (!nb) {
                snprintf(res.error, sizeof(res.error), "out of memory reading response");
                free(rb.buf);
                rb.buf = NULL;
                goto done;
            }
            rb.buf = nb;
            rb.cap = nc;
        }
        DWORD read = 0;
        if (!WinHttpReadData(hrequest, rb.buf + rb.len, avail, &read) ||
            read == 0) {
            snprintf(res.error, sizeof(res.error), "response read failed %lu",
                     GetLastError());
            free(rb.buf);
            rb.buf = NULL;
            goto done;
        }
        rb.len += read;
    }
    if (rb.buf) {
        rb.buf[rb.len] = '\0';
        res.body = rb.buf;
        res.body_len = rb.len;
    } else {
        res.body = ccm_strdup("");
    }

done:
    if (hrequest) WinHttpCloseHandle(hrequest);
    if (hconnect) WinHttpCloseHandle(hconnect);
    if (hsession) WinHttpCloseHandle(hsession);
    free(proxy_server);
    free(wmethod);
    free(scheme);
    free(host);
    free(path);
    free(wurl);
    if (res.error[0]) {
        free(rb.buf);
        rb.buf = NULL;
        res.status_code = 0;
    }
    if (res.status_code == 0 && res.error[0] == '\0')
        snprintf(res.error, sizeof(res.error), "unknown transport error");
    return res;
}

/* --- proxy auto-detection --------------------------------------------- */

/* Cache + lock shared by worker threads calling net_request concurrently.
 * InitOnce guards the critical-section creation (a plain Interlocked
 * compare-exchange cannot guarantee the CS is fully initialized before
 * another thread uses it). */
static CRITICAL_SECTION g_proxy_lock;
static INIT_ONCE g_proxy_once = INIT_ONCE_STATIC_INIT;
static char g_proxy_cached[256];
static DWORD g_proxy_tick;
static DWORD g_proxy_ttl = 5u * 60u * 1000u; /* refreshed after each probe */
static bool g_proxy_have;

#define PROXY_TTL_OK_MS   (5u * 60u * 1000u) /* found: cache 5 minutes */
#define PROXY_TTL_NONE_MS (45u * 1000u)      /* none: short cache so a
                                                recovered node heals fast */

static BOOL CALLBACK proxy_lock_init(PINIT_ONCE once, PVOID param, PVOID *ctx)
{
    (void)once; (void)param; (void)ctx;
    InitializeCriticalSection(&g_proxy_lock);
    return TRUE;
}

/* Validate a proxy candidate by fetching the standard 204 endpoint through
 * it (mirrors Python _validate_proxy). Refused/closed ports fail fast. */
static bool proxy_validate(const char *proxy_url, int timeout_ms)
{
    net_response r = net_request("GET",
                                 "https://www.gstatic.com/generate_204",
                                 NULL, 0, NULL, proxy_url, timeout_ms);
    bool ok = (r.status_code == 204);
    net_response_free(&r);
    return ok;
}

/* Static proxy configured in the user's Internet Settings (what Python
 * reads from the registry). Returns a malloc'd "http://host:port" or NULL. */
static char *system_static_proxy(void)
{
    WINHTTP_CURRENT_USER_IE_PROXY_CONFIG ie;
    char *result = NULL;
    if (!WinHttpGetIEProxyConfigForCurrentUser(&ie))
        return NULL;
    if (ie.lpszProxy && *ie.lpszProxy) {
        wchar_t *choice = NULL;
        /* Accept "http=...;https=..." per-protocol syntax: prefer the
         * https entry, then http, else the whole string. */
        wchar_t *ctx = NULL;
        wchar_t *part = wcstok_s(ie.lpszProxy, L";", &ctx);
        while (part) {
            while (*part == L' ') ++part;
            if (wcsstr(part, L"https=") == part)
                choice = wcsstr(part, L"=") + 1;
            else if (!choice && wcsstr(part, L"http=") == part)
                choice = wcsstr(part, L"=") + 1;
            else if (!choice && !wcschr(part, L'='))
                choice = part;
            part = wcstok_s(NULL, L";", &ctx);
        }
        if (choice && *choice) {
            char *u8 = ccm_wide_to_utf8(choice);
            if (u8) {
                size_t k = 0;
                while (u8[k] == '/') ++k; /* tolerate leading slashes */
                result = ccm_strf("http://%s", u8 + k);
                free(u8);
            }
        }
    }
    if (ie.lpszProxy) GlobalFree(ie.lpszProxy);
    if (ie.lpszProxyBypass) GlobalFree(ie.lpszProxyBypass);
    if (ie.lpszAutoConfigUrl) GlobalFree(ie.lpszAutoConfigUrl);
    return result;
}

/* Probe a list of common local proxy ports; the first candidate that
 * answers the 204 validation wins. */
static const char *const COMMON_PROXY_PORTS[] = {
    "http://127.0.0.1:7897", "http://127.0.0.1:7890",
    "http://127.0.0.1:10809", "http://127.0.0.1:10808",
    "http://127.0.0.1:1080", "http://127.0.0.1:8080"
};

char *net_detect_proxy(void)
{
    DWORD now = GetTickCount();
    DWORD prev_tick;
    bool prev_have;
    char found[sizeof(g_proxy_cached)];
    const char *found_src = NULL;
    char *ret = NULL;

    found[0] = '\0';

    InitOnceExecuteOnce(&g_proxy_once, proxy_lock_init, NULL, NULL);

    /* Under the lock: only the fast-path cache hit and the bookkeeping.
     * The actual probing runs OUTSIDE the lock -- holding it across a
     * ~50 s probe (system proxy + 2 x 6 ports x 3.5 s) starved every
     * concurrent auto-proxy request. */
    EnterCriticalSection(&g_proxy_lock);
    if (g_proxy_have && now - g_proxy_tick < g_proxy_ttl) {
        ret = g_proxy_cached[0] ? ccm_strdup(g_proxy_cached) : NULL;
        LeaveCriticalSection(&g_proxy_lock);
        return ret;
    }
    prev_have = g_proxy_have;
    prev_tick = g_proxy_tick;
    LeaveCriticalSection(&g_proxy_lock);

    /* 1. User-configured static system proxy (validated). Probes are
     * retried once: local Clash nodes flap and a single probe can fail
     * transiently (same reason as the retry round below). */
    {
        char *sys = system_static_proxy();
        if (sys) {
            if (proxy_validate(sys, 3500) || proxy_validate(sys, 3500)) {
                if (strlen(sys) < sizeof(found)) {
                    strcpy(found, sys);
                    found_src = "system";
                } else {
                    /* Never cache a truncated proxy string: a silently
                     * clipped host:port would fail confusingly forever. */
                    log_line("proxy auto-detect: system proxy too long, "
                             "ignored (%u bytes)", (unsigned)strlen(sys));
                }
            }
            free(sys);
        }
    }

    /* 2. Common local proxy ports (validated). Two rounds: node flapping
     * can make every candidate fail once and succeed moments later. */
    if (!found[0]) {
        size_t round;
        for (round = 0; round < 2 && !found[0]; ++round) {
            size_t i;
            for (i = 0;
                 i < sizeof(COMMON_PROXY_PORTS) / sizeof(COMMON_PROXY_PORTS[0]);
                 ++i) {
                if (proxy_validate(COMMON_PROXY_PORTS[i], 3500)) {
                    strcpy(found, COMMON_PROXY_PORTS[i]);
                    found_src = round ? "local (retry)" : "local";
                    break;
                }
            }
        }
    }

    /* Re-enter the lock to publish. Double-check: another thread may have
     * probed and committed while we were outside -- if the cache tick moved
     * on, its (equally fresh) answer wins and ours is dropped. */
    EnterCriticalSection(&g_proxy_lock);
    if ((prev_have && g_proxy_tick != prev_tick) ||
        (!prev_have && g_proxy_have)) {
        ret = g_proxy_cached[0] ? ccm_strdup(g_proxy_cached) : NULL;
        LeaveCriticalSection(&g_proxy_lock);
        return ret;
    }
    g_proxy_cached[0] = '\0';
    if (found[0]) {
        strcpy(g_proxy_cached, found);
        log_line("proxy detected (%s): %s", found_src, g_proxy_cached);
    }
    g_proxy_have = true;
    g_proxy_tick = GetTickCount();
    /* A found proxy is cached for 5 minutes; an empty result only for
     * 45s. A long "none" cache forced requests onto a direct connection
     * (which trips the Cloudflare challenge on opencode.ai). */
    g_proxy_ttl = g_proxy_cached[0] ? PROXY_TTL_OK_MS : PROXY_TTL_NONE_MS;
    if (!g_proxy_cached[0])
        log_line("proxy auto-detect: none found (cached 45s)");
    ret = g_proxy_cached[0] ? ccm_strdup(g_proxy_cached) : NULL;
    LeaveCriticalSection(&g_proxy_lock);
    return ret;
}
