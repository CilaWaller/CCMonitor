/**
 * @file webdav.c
 * @brief Minimal WebDAV client on WinHTTP: PROPFIND / PUT / GET / DELETE with
 *        Basic auth. No third-party dependency, matching the project's "zero
 *        runtime dependencies" rule.
 *
 * Notes that shaped the code:
 *  - Basic auth is sent pre-emptively. Waiting for a 401 costs a full round
 *    trip on every call, and some servers answer 401 with a body that looks
 *    like an error to the user even though the retry would succeed.
 *  - The URL must be https. Sending the recovery passphrase's blob over plain
 *    http would make the whole encryption decorative. The ONLY exception is
 *    an exact loopback host over http, used by the offline tests; B06 closed
 *    the prefix-match hole that let "localhost.example.invalid" through.
 *  - Redirects are never followed automatically. WINHTTP is told NEVER to
 *    redirect, and any 3xx is re-validated and restricted to the SAME origin
 *    before we issue the next request, so Basic credentials cannot be sent to
 *    a different host (or downgraded to http) by a malicious redirect.
 *  - PROPFIND parsing is namespace-aware and decodes XML/URL escapes (B09).
 *  - Error strings are short and ASCII; the UI translates them.
 */
#include "backup.h"
#include "ccm_util.h"
#include "crypto.h"
#include "log.h"

#include <windows.h>
#include <winhttp.h>
#include <shlwapi.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define DAV_TIMEOUT_MS 30000
#define DAV_MAX_REDIRECTS 4

typedef struct {
    HINTERNET session, conn, req;
    wchar_t *host;
    wchar_t *path;
    INTERNET_PORT port;
    bool secure;
} dav;

static void dav_close(dav *d)
{
    if (d->req)
        WinHttpCloseHandle(d->req);
    if (d->conn)
        WinHttpCloseHandle(d->conn);
    if (d->session)
        WinHttpCloseHandle(d->session);
    free(d->host);
    free(d->path);
    memset(d, 0, sizeof(*d));
}

static void set_err(char *err, size_t err_sz, const char *msg)
{
    if (err && err_sz) {
        _snprintf(err, err_sz, "%s", msg);
        err[err_sz - 1] = 0;
    }
}

/* ---- B06: exact, parse-based URL validation ---------------------------- */

/* True when `host` is a loopback name. No prefix matching: the whole string
 * must be one of the known loopback spellings. */
static bool is_loopback_host(const wchar_t *host)
{
    if (!host || !*host)
        return false;
    if (_wcsicmp(host, L"localhost") == 0)
        return true;
    if (_wcsicmp(host, L"127.0.0.1") == 0)
        return true;
    if (_wcsicmp(host, L"::1") == 0 || _wcsicmp(host, L"[::1]") == 0)
        return true;
    return false;
}

/* Pure, network-free validation shared by the transport and the unit tests.
 * Cracks the URL and checks the scheme + parsed host, never a string prefix. */
bool webdav_url_is_safe(const char *url8, char *err, size_t err_sz)
{
    URL_COMPONENTS uc;
    wchar_t *wurl;
    bool ok = false;

    if (!url8 || !url8[0]) {
        set_err(err, err_sz, "no url");
        return false;
    }
    wurl = ccm_utf8_to_wide(url8);
    if (!wurl) {
        set_err(err, err_sz, "bad url");
        return false;
    }
    memset(&uc, 0, sizeof(uc));
    uc.dwStructSize = sizeof(uc);
    uc.dwHostNameLength = (DWORD)-1;
    uc.dwUrlPathLength = (DWORD)-1;
    uc.dwExtraInfoLength = (DWORD)-1;
    if (!WinHttpCrackUrl(wurl, 0, 0, &uc)) {
        set_err(err, err_sz, "bad url");
        free(wurl);
        return false;
    }
    if (uc.nScheme == INTERNET_SCHEME_HTTPS) {
        ok = uc.dwHostNameLength > 0;
    } else if (uc.nScheme == INTERNET_SCHEME_HTTP) {
        wchar_t *host = (wchar_t *)calloc(uc.dwHostNameLength + 1, sizeof(wchar_t));
        if (host) {
            memcpy(host, uc.lpszHostName,
                   uc.dwHostNameLength * sizeof(wchar_t));
            ok = is_loopback_host(host);
            free(host);
        }
    }
    free(wurl);
    if (!ok)
        set_err(err, err_sz, "https required");
    return ok;
}

/* ---- save path (sub-directory of the configured collection URL) -------- */

/* Pure, network-free validation of the directory the user typed. It is NOT a
 * URL: we own all the percent-encoding, so a raw '%' (which could hide ".."
 * or a separator) is rejected rather than interpreted. */
bool webdav_save_path_is_valid(const char *path, char *err, size_t err_sz)
{
    const char *p;
    int segments = 0;

    /* Empty keeps the legacy full-URL behaviour. */
    if (!path || !*path)
        return true;
    if (strlen(path) > 512) {
        set_err(err, err_sz, "save path too long");
        return false;
    }
    for (p = path; *p; ++p) {
        unsigned char c = (unsigned char)*p;
        if (c < 0x20 || c == 0x7f) {
            set_err(err, err_sz, "control char in save path");
            return false;
        }
        if (strchr("\\?#:@%", *p)) {
            set_err(err, err_sz, "illegal char in save path");
            return false;
        }
    }

    p = path;
    if (*p == '/')
        ++p;                      /* one optional leading separator is ignored */
    while (*p) {
        const char *q = strchr(p, '/');
        size_t n = q ? (size_t)(q - p) : strlen(p);
        if (n == 0) {
            if (!q) break;        /* a single trailing slash is fine */
            set_err(err, err_sz, "empty segment in save path");
            return false;
        }
        if ((n == 1 && p[0] == '.') ||
            (n == 2 && p[0] == '.' && p[1] == '.')) {
            set_err(err, err_sz, "traversal in save path");
            return false;
        }
        if (n > 128 || ++segments > 16) {
            set_err(err, err_sz, "save path too long");
            return false;
        }
        if (!q) break;
        p = q + 1;
    }
    return true;
}

/* Split the URL into host/port/path after it has passed validation. The path
 * keeps its trailing slash: a WebDAV collection URL without one gets
 * redirected, and a redirect on PUT turns the body into a GET. */
static bool dav_split(const char *url8, dav *d, char *err, size_t err_sz)
{
    URL_COMPONENTS uc;
    wchar_t *wurl;
    size_t n;

    if (!webdav_url_is_safe(url8, err, err_sz))
        return false;
    wurl = ccm_utf8_to_wide(url8);
    if (!wurl) {
        set_err(err, err_sz, "bad url");
        return false;
    }
    memset(&uc, 0, sizeof(uc));
    uc.dwStructSize = sizeof(uc);
    uc.dwHostNameLength = (DWORD)-1;
    uc.dwUrlPathLength = (DWORD)-1;
    uc.dwExtraInfoLength = (DWORD)-1;
    if (!WinHttpCrackUrl(wurl, 0, 0, &uc)) {
        free(wurl);
        set_err(err, err_sz, "bad url");
        return false;
    }
    d->host = (wchar_t *)calloc(uc.dwHostNameLength + 1, sizeof(wchar_t));
    n = (size_t)uc.dwUrlPathLength + (size_t)uc.dwExtraInfoLength;
    d->path = (wchar_t *)calloc(n + 2, sizeof(wchar_t));
    if (!d->host || !d->path) {
        free(wurl);
        set_err(err, err_sz, "oom");
        return false;
    }
    memcpy(d->host, uc.lpszHostName, uc.dwHostNameLength * sizeof(wchar_t));
    memcpy(d->path, uc.lpszUrlPath, (size_t)uc.dwUrlPathLength * sizeof(wchar_t));
    if (uc.dwExtraInfoLength)
        memcpy(d->path + uc.dwUrlPathLength, uc.lpszExtraInfo,
               (size_t)uc.dwExtraInfoLength * sizeof(wchar_t));
    d->port = uc.nPort;
    d->secure = uc.nScheme == INTERNET_SCHEME_HTTPS;
    free(wurl);
    return true;
}

static bool dav_begin(dav *d, const char *url8, const char *user, const char *pass,
                      const wchar_t *verb, char *err, size_t err_sz)
{
    wchar_t auth[1024];
    char cred[1024];
    char *b64 = NULL;

    memset(d, 0, sizeof(*d));
    if (!dav_split(url8, d, err, err_sz))
        return false;
    d->session = WinHttpOpen(L"CCMonitor/1.0 (WebDAV backup)",
                             WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                             WINHTTP_NO_PROXY_NAME,
                             WINHTTP_NO_PROXY_BYPASS, 0);
    if (!d->session) {
        set_err(err, err_sz, "winhttp open failed");
        return false;
    }
    WinHttpSetTimeouts(d->session, 5000, 5000, 8000, DAV_TIMEOUT_MS);
    /* B06: never let WinHTTP follow a redirect on our behalf -- it would carry
     * the Authorization header to whatever host the server names. */
    {
        DWORD policy = WINHTTP_OPTION_REDIRECT_POLICY_NEVER;
        WinHttpSetOption(d->session, WINHTTP_OPTION_REDIRECT_POLICY,
                         &policy, sizeof(policy));
    }
    d->conn = WinHttpConnect(d->session, d->host, d->port, 0);
    if (!d->conn) {
        set_err(err, err_sz, "connect failed");
        return false;
    }
    d->req = WinHttpOpenRequest(d->conn, verb, d->path, NULL,
                                WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES,
                                d->secure ? WINHTTP_FLAG_SECURE : 0);
    if (!d->req) {
        set_err(err, err_sz, "request failed");
        return false;
    }
    if (user && user[0]) {
        wchar_t *wb64;
        const wchar_t *pfx = L"Authorization: Basic ";
        size_t i, plen = wcslen(pfx);

        _snprintf(cred, sizeof(cred), "%s:%s", user, pass ? pass : "");
        cred[sizeof(cred) - 1] = 0;
        b64 = ccm_base64_encode((const unsigned char *)cred, strlen(cred));
        SecureZeroMemory(cred, sizeof(cred));
        if (!b64) {
            set_err(err, err_sz, "oom");
            return false;
        }
        wb64 = ccm_utf8_to_wide(b64);
        free(b64);
        if (!wb64) {
            set_err(err, err_sz, "oom");
            return false;
        }
        /* Build the header by hand: printf's %hs is not portable across the
         * msvcrt/ucrt runtimes this project can be built against. */
        if (plen + wcslen(wb64) + 3 >= 1024) {
            free(wb64);
            set_err(err, err_sz, "credentials too long");
            return false;
        }
        for (i = 0; i < plen; ++i)
            auth[i] = pfx[i];
        for (i = 0; wb64[i]; ++i)
            auth[plen + i] = wb64[i];
        auth[plen + i++] = L'\r';
        auth[plen + i++] = L'\n';
        auth[plen + i] = 0;
        free(wb64);
        if (!WinHttpAddRequestHeaders(d->req, auth, (DWORD)-1,
                                       WINHTTP_ADDREQ_FLAG_ADD |
                                       WINHTTP_ADDREQ_FLAG_REPLACE)) {
            set_err(err, err_sz, "bad credentials");
            return false;
        }
    }
    WinHttpAddRequestHeaders(d->req, L"User-Agent: CCMonitor\r\n", (DWORD)-1,
                             WINHTTP_ADDREQ_FLAG_ADD);
    return true;
}

/* One request. body may be NULL. The response body (when wanted) is malloc'd
 * and NUL-terminated. */
static bool dav_do(dav *d, const wchar_t *extra_headers,
                   const void *body, size_t body_len, bool want_body,
                   DWORD *status, char **resp, size_t *resp_len,
                   char *err, size_t err_sz)
{
    DWORD code = 0, len = sizeof(code);
    char *buf = NULL;
    size_t cap = 0, used = 0;
    LPVOID b = (LPVOID)(body_len ? body : NULL);

    if (status)
        *status = 0;
    if (resp)
        *resp = NULL;
    if (resp_len)
        *resp_len = 0;
    if (extra_headers && extra_headers[0]) {
        WinHttpAddRequestHeaders(d->req, extra_headers, (DWORD)-1,
                                  WINHTTP_ADDREQ_FLAG_ADD);
    }
    if (!WinHttpSendRequest(d->req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, b,
                            (DWORD)body_len, (DWORD)body_len, 0)) {
        set_err(err, err_sz, "send failed");
        return false;
    }
    if (!WinHttpReceiveResponse(d->req, NULL)) {
        set_err(err, err_sz, "receive failed");
        return false;
    }
    if (!WinHttpQueryHeaders(d->req,
                             WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                             WINHTTP_HEADER_NAME_BY_INDEX, &code, &len,
                             WINHTTP_NO_HEADER_INDEX)) {
        set_err(err, err_sz, "no status");
        return false;
    }
    if (status)
        *status = code;

    if (want_body) {
        for (;;) {
            DWORD got = 0;
            if (!WinHttpQueryDataAvailable(d->req, &got)) {
                free(buf);
                set_err(err, err_sz, "read failed");
                return false;
            }
            if (!got)
                break;
            if (used + got + 1 > cap) {
                size_t ncap = cap ? cap * 2 : 8192;
                char *nb;
                while (ncap < used + got + 1)
                    ncap *= 2;
                if (ncap > CCM_BK_MAX_BLOB) {
                    free(buf);
                    set_err(err, err_sz, "response too large");
                    return false;
                }
                nb = (char *)realloc(buf, ncap);
                if (!nb) {
                    free(buf);
                    set_err(err, err_sz, "oom");
                    return false;
                }
                buf = nb;
                cap = ncap;
            }
            if (!WinHttpReadData(d->req, buf + used, got, &got)) {
                free(buf);
                set_err(err, err_sz, "read failed");
                return false;
            }
            used += got;
        }
        if (!buf)
            buf = (char *)calloc(1, 1);
        else
            buf[used] = 0;
        if (resp)
            *resp = buf;
        else
            free(buf);
        if (resp_len)
            *resp_len = used;
    }
    return true;
}

/* ---- same-origin redirect handling ------------------------------------ */

/* Read the Location header of a 3xx response. Returns a malloc'd UTF-8 string
 * (caller frees) or NULL. */
static char *redirect_location(dav *d)
{
    wchar_t wloc[2048];
    DWORD n = sizeof(wloc);
    char *u8;

    if (!WinHttpQueryHeaders(d->req, WINHTTP_QUERY_LOCATION,
                             WINHTTP_HEADER_NAME_BY_INDEX, wloc, &n,
                             WINHTTP_NO_HEADER_INDEX))
        return NULL;
    wloc[(sizeof(wloc) / sizeof(wloc[0])) - 1] = 0;
    u8 = ccm_wide_to_utf8(wloc);
    return u8;
}

/* True when `next` is safe to redirect to: it must pass the same URL check AND
 * resolve to the exact same scheme, host and port as `from`. This prevents a
 * redirect from downgrading https->http or moving Basic auth to another host. */
static bool same_origin(const dav *from, const char *next)
{
    wchar_t *wurl = ccm_utf8_to_wide(next);
    URL_COMPONENTS uc;
    bool ok = false;
    wchar_t host[512];

    if (!wurl)
        return false;
    if (!webdav_url_is_safe(next, NULL, 0)) {
        free(wurl);
        return false;
    }
    memset(&uc, 0, sizeof(uc));
    uc.dwStructSize = sizeof(uc);
    uc.dwHostNameLength = (DWORD)-1;
    if (!WinHttpCrackUrl(wurl, 0, 0, &uc)) {
        free(wurl);
        return false;
    }
    if (uc.dwHostNameLength >= sizeof(host) / sizeof(host[0])) {
        free(wurl);
        return false;
    }
    memcpy(host, uc.lpszHostName, uc.dwHostNameLength * sizeof(wchar_t));
    host[uc.dwHostNameLength] = 0;
    ok = (_wcsicmp(host, from->host) == 0 &&
          uc.nPort == from->port &&
          (uc.nScheme == INTERNET_SCHEME_HTTPS) == from->secure);
    free(wurl);
    return ok;
}

/* Resolve relative Location headers before checking the resulting origin. */
static char *resolve_redirect(const char *current, const char *location)
{
    wchar_t *base = ccm_utf8_to_wide(current);
    wchar_t *rel = ccm_utf8_to_wide(location);
    wchar_t combined[2048];
    DWORD count = (DWORD)(sizeof(combined) / sizeof(combined[0]));
    char *result = NULL;
    const char *p;
    if (!base || !rel) goto done;
    /* Backslashes and controls have inconsistent URL interpretation across
     * clients and servers. Reject them before origin checking. */
    for (p = location; *p; ++p)
        if ((unsigned char)*p < 0x20 || *p == '\\') goto done;
    if (SUCCEEDED(UrlCombineW(base, rel, combined, &count, 0)))
        result = ccm_wide_to_utf8(combined);
done:
    free(base);
    free(rel);
    return result;
}

/* ---- request with redirects ------------------------------------------- */

typedef struct {
    const wchar_t *headers;
    const void *body;
    size_t body_len;
    bool want_body;
} dav_request_spec;

static const char *status_text(DWORD st)
{
    switch (st) {
    case 200: case 201: case 204: case 207: return "ok";
    case 301: case 302: case 303: case 307: case 308: return "redirected";
    case 401: return "401 unauthorized";
    case 403: return "403 forbidden";
    case 404: return "404 not found";
    case 405: return "405 method not allowed";
    case 409: return "409 conflict";
    case 423: return "423 locked";
    case 507: return "507 insufficient storage";
    default: return "http error";
    }
}

/* A variant that also returns the final status code, used by all wrappers. */
static bool dav_request_status(const char *url, const char *user, const char *pass,
                               const wchar_t *verb, const dav_request_spec *spec,
                               DWORD *status, char **resp, size_t *resp_len,
                               char *err, size_t err_sz)
{
    char current[2048];
    int redirects = 0;
    DWORD st = 0;

    if (status)
        *status = 0;
    _snprintf(current, sizeof(current), "%s", url);
    current[sizeof(current) - 1] = 0;

    for (;;) {
        dav d;
        bool ok;
        DWORD home_port;
        bool home_secure;

        if (!dav_begin(&d, current, user, pass, verb, err, err_sz))
            return false;
        home_port = d.port;
        home_secure = d.secure;

        ok = dav_do(&d, spec->headers, spec->body, spec->body_len,
                    spec->want_body, &st, resp, resp_len, err, err_sz);
        if (!ok) {
            dav_close(&d);
            return false;
        }
        if (st >= 300 && st < 400 && st != 304) {
            char *loc;
            char *next;
            dav tmp;
            bool safe;

            /* Build a temporary `dav` describing the CURRENT origin so
             * same_origin can compare against it before we close d. */
            memset(&tmp, 0, sizeof(tmp));
            tmp.host = ccm_wstrdup(d.host ? d.host : L"");
            tmp.port = home_port;
            tmp.secure = home_secure;
            loc = redirect_location(&d);
            next = loc ? resolve_redirect(current, loc) : NULL;
            safe = next && strlen(next) < sizeof(current) && tmp.host &&
                   same_origin(&tmp, next);
            free(tmp.host);
            dav_close(&d);
            free(loc);
            if (!safe) {
                free(next);
                set_err(err, err_sz, "redirect blocked");
                return false;
            }
            if (++redirects > DAV_MAX_REDIRECTS) {
                free(next);
                set_err(err, err_sz, "too many redirects");
                return false;
            }
            _snprintf(current, sizeof(current), "%s", next);
            current[sizeof(current) - 1] = 0;
            free(next);
            continue;
        }
        dav_close(&d);
        if (status)
            *status = st;
        return true;
    }
}

bool webdav_test(const char *url, const char *user, const char *pass,
                  char *err, size_t err_sz)
{
    static const char BODY[] =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
        "<d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/></d:prop>"
        "</d:propfind>";
    dav_request_spec spec;
    DWORD st = 0;
    bool ok;

    memset(&spec, 0, sizeof(spec));
    spec.headers = L"Depth: 0\r\nContent-Type: application/xml; charset=utf-8\r\n";
    spec.body = BODY;
    spec.body_len = sizeof(BODY) - 1;
    ok = dav_request_status(url, user, pass, L"PROPFIND", &spec, &st,
                            NULL, NULL, err, err_sz);
    if (!ok)
        return false;
    if (st == 207 || st == 200)
        return true;
    if (st == 401 || st == 403)
        set_err(err, err_sz, "auth failed");
    else if (st == 404 || st == 409)
        set_err(err, err_sz, "remote directory does not exist");
    else
        set_err(err, err_sz, status_text(st));
    return false;
}

bool webdav_put(const char *url, const char *user, const char *pass,
                 const void *data, size_t len, char *err, size_t err_sz)
{
    dav_request_spec spec;
    DWORD st = 0;
    bool ok;

    memset(&spec, 0, sizeof(spec));
    spec.headers = L"Content-Type: application/octet-stream\r\n";
    spec.body = data;
    spec.body_len = len;
    ok = dav_request_status(url, user, pass, L"PUT", &spec, &st,
                            NULL, NULL, err, err_sz);
    if (!ok)
        return false;
    if (st == 200 || st == 201 || st == 204)
        return true;
    if (st == 401 || st == 403)
        set_err(err, err_sz, "auth failed");
    else if (st == 404 || st == 409)
        /* Do NOT fall back to the configured root URL here: a missing save
         * directory must be reported, never silently uploaded elsewhere. */
        set_err(err, err_sz, "remote directory does not exist");
    else
        set_err(err, err_sz, status_text(st));
    return false;
}

bool webdav_get(const char *url, const char *user, const char *pass,
                 unsigned char **out, size_t *out_len, char *err, size_t err_sz)
{
    dav_request_spec spec;
    DWORD st = 0;
    char *body = NULL;
    size_t n = 0;
    bool ok;

    *out = NULL;
    *out_len = 0;
    memset(&spec, 0, sizeof(spec));
    spec.want_body = true;
    ok = dav_request_status(url, user, pass, L"GET", &spec, &st,
                            &body, &n, err, err_sz);
    if (!ok)
        return false;
    if (st != 200) {
        free(body);
        set_err(err, err_sz, st == 401 || st == 403 ? "auth failed" : status_text(st));
        return false;
    }
    *out = (unsigned char *)body;
    *out_len = n;
    return true;
}

bool webdav_delete(const char *url, const char *user, const char *pass,
                   char *err, size_t err_sz)
{
    dav_request_spec spec;
    DWORD st = 0;
    bool ok;

    memset(&spec, 0, sizeof(spec));
    ok = dav_request_status(url, user, pass, L"DELETE", &spec, &st,
                            NULL, NULL, err, err_sz);
    if (!ok)
        return false;
    if (st == 200 || st == 202 || st == 204)
        return true;
    if (st == 401 || st == 403)
        set_err(err, err_sz, "auth failed");
    else
        set_err(err, err_sz, status_text(st));
    return false;
}

/* ---- B09: namespace-correct PROPFIND parsing -------------------------- */

/* Decode one XML character reference at `p` (which points just after '&')
 * into `out`, returning the number of input bytes consumed (including '&' and
 * ';'), or 0 if this is not a recognised reference. */
static size_t decode_entity(const char *p, char *out)
{
    if (!p || !*p)
        return 0;
    if (*p == '#') {
        unsigned long cp = 0;
        const char *q = p + 1;
        int base = 10;
        int digits = 0;
        if (*q == 'x' || *q == 'X') {
            base = 16;
            q++;
        }
        while (*q && *q != ';') {
            int d;
            if (*q >= '0' && *q <= '9') d = *q - '0';
            else if (base == 16 && *q >= 'a' && *q <= 'f') d = *q - 'a' + 10;
            else if (base == 16 && *q >= 'A' && *q <= 'F') d = *q - 'A' + 10;
            else return 0;
            cp = cp * (unsigned long)base + (unsigned long)d;
            if (cp > 0x10FFFFUL)
                return 0;
            q++;
            digits++;
        }
        if (!digits || *q != ';' || cp == 0 ||
            (cp >= 0xD800UL && cp <= 0xDFFFUL))
            return 0;
        /* Encode the code point as UTF-8. */
        if (cp < 0x80) {
            out[0] = (char)cp;
            return (size_t)(q - p) + 2;
        } else if (cp < 0x800) {
            out[0] = (char)(0xC0 | (cp >> 6));
            out[1] = (char)(0x80 | (cp & 0x3F));
            return (size_t)(q - p) + 2;
        } else if (cp < 0x10000) {
            out[0] = (char)(0xE0 | (cp >> 12));
            out[1] = (char)(0x80 | ((cp >> 6) & 0x3F));
            out[2] = (char)(0x80 | (cp & 0x3F));
            return (size_t)(q - p) + 2;
        } else {
            out[0] = (char)(0xF0 | (cp >> 18));
            out[1] = (char)(0x80 | ((cp >> 12) & 0x3F));
            out[2] = (char)(0x80 | ((cp >> 6) & 0x3F));
            out[3] = (char)(0x80 | (cp & 0x3F));
            return (size_t)(q - p) + 2;
        }
    }
    if (_strnicmp(p, "amp;", 4) == 0)  { out[0] = '&'; return 5; }
    if (_strnicmp(p, "lt;", 3) == 0)   { out[0] = '<'; return 4; }
    if (_strnicmp(p, "gt;", 3) == 0)   { out[0] = '>'; return 4; }
    if (_strnicmp(p, "quot;", 5) == 0) { out[0] = '"'; return 6; }
    if (_strnicmp(p, "apos;", 5) == 0) { out[0] = '\''; return 6; }
    return 0;
}

/* Decode %-escapes in a URL path segment into UTF-8 bytes. */
static void pct_decode(const char *src, size_t n, char *out, size_t out_cap)
{
    size_t i = 0, o = 0;
    while (i < n && o + 1 < out_cap) {
        if (src[i] == '%' && i + 2 < n &&
            ((src[i+1] >= '0' && src[i+1] <= '9') ||
             (src[i+1] >= 'a' && src[i+1] <= 'f') ||
             (src[i+1] >= 'A' && src[i+1] <= 'F')) &&
            ((src[i+2] >= '0' && src[i+2] <= '9') ||
             (src[i+2] >= 'a' && src[i+2] <= 'f') ||
             (src[i+2] >= 'A' && src[i+2] <= 'F'))) {
            unsigned v;
            char hex[3] = { src[i+1], src[i+2], 0 };
            sscanf(hex, "%x", &v);
            out[o++] = (char)(unsigned char)v;
            i += 3;
        } else {
            out[o++] = src[i++];
        }
    }
    out[o] = 0;
}

/* Case-insensitive substring search (portable: _stristr is MSVC-only). */
static const char *stristr_ci(const char *h, const char *n)
{
    size_t nl;
    if (!h || !n || !*n)
        return NULL;
    nl = strlen(n);
    for (; *h; ++h)
        if (_strnicmp(h, n, nl) == 0)
            return h;
    return NULL;
}

/* Find the closing '>' of a tag starting at `<`, honouring quotes so a '>'
 * inside an attribute value is not mistaken for the end. Returns pointer to
 * the '>' or NULL. */
static const char *tag_end(const char *lt)
{
    const char *p = lt;
    char quote = 0;
    if (!lt || *lt != '<')
        return NULL;
    for (p = lt + 1; *p; ++p) {
        if (quote) {
            if (*p == quote) quote = 0;
        } else if (*p == '"' || *p == '\'') {
            quote = *p;
        } else if (*p == '>') {
            return p;
        }
    }
    return NULL;
}

/* Is `tag` (the text between '<' and '>') an <href ...> element in the DAV
 * namespace? We accept a bare <href> with no prefix or with xmlns="DAV:" in
 * scope, and any <prefix:href> (servers bind DAV: to d:, D:, lp: etc.). We
 * deliberately ignore hrefs whose prefix is explicitly bound to a non-DAV
 * namespace, which a full parser would do; in practice PROPFIND responses bind
 * only DAV: and a few standard namespaces, none of which use "href". */
static bool is_dav_href(const char *tag)
{
    const char *p = tag, *name, *end;

    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n')
        p++;
    if (*p == '/')
        return false;                    /* </href> closing tag */
    /* The element name ends at whitespace or '/'. Locate it BEFORE looking
     * for ':' so an xmlns="DAV:" attribute value cannot be mistaken for a
     * namespace prefix (e.g. <href xmlns="DAV:">). */
    name = p;
    while (*p && *p != ' ' && *p != '\t' && *p != '\r' && *p != '\n' && *p != '/')
        p++;
    end = p;
    for (p = name; p < end; ++p) {
        if (*p == ':') {
            name = p + 1;
            break;
        }
    }
    if ((size_t)(end - name) != 4)
        return false;
    return _strnicmp(name, "href", 4) == 0;
}

bool webdav_parse_propfind(const char *xml, ccm_dav_entry **out, int *n)
{
    const char *p;
    ccm_dav_entry *list = NULL;
    int count = 0, cap = 0;

    if (out)
        *out = NULL;
    if (n)
        *n = 0;
    if (!xml)
        return false;

    for (p = xml; *p; ) {
        const char *lt = strchr(p, '<');
        const char *gt;
        char tag[128];
        size_t tlen;

        if (!lt)
            break;
        gt = tag_end(lt);
        if (!gt)
            break;
        tlen = (size_t)(gt - lt - 1);
        if (tlen >= sizeof(tag))
            tlen = sizeof(tag) - 1;
        memcpy(tag, lt + 1, tlen);
        tag[tlen] = 0;

        if (is_dav_href(tag)) {
            const char *close = stristr_ci(gt + 1, "</");
            const char *ce, *raw_start, *seg, *q;
            char decoded[512];
            size_t dlen = 0, k;
            char name[160];

            if (!close)
                break;
            /* The href TEXT ends where the closing tag BEGINS ('<'), not at
             * its '>'; using tag_end() here swallowed "</href" into the name. */
            ce = close;
            raw_start = gt + 1;
            /* Decode XML entities in the href text. */
            for (q = raw_start; q < ce && dlen < sizeof(decoded) - 1; ) {
                if (*q == '&') {
                    char e[8] = {0};
                    size_t used = decode_entity(q + 1, e);
                    if (used) {
                        size_t j;
                        for (j = 0; e[j] && dlen < sizeof(decoded) - 1; ++j)
                            decoded[dlen++] = e[j];
                        q += used;
                        continue;
                    }
                }
                decoded[dlen++] = *q++;
            }
            decoded[dlen] = 0;
            /* Discard any ?query / #fragment. */
            {
                char *qm = strpbrk(decoded, "?#");
                if (qm)
                    *qm = 0;
            }
            /* Last path segment. */
            seg = decoded;
            for (q = decoded; *q; ++q)
                if (*q == '/')
                    seg = q + 1;
            k = strlen(seg);
            if (k == 0)
                goto next_tag;
            /* %-decode the basename into name. */
            {
                char tmp[512];
                pct_decode(seg, k, tmp, sizeof(tmp));
                k = strlen(tmp);
                if (k < 9 || _strnicmp(tmp + k - 9, ".ccmvault", 9) != 0)
                    goto next_tag;
                if (k > sizeof(name) - 1)
                    k = sizeof(name) - 1;
                memcpy(name, tmp, k);
                name[k] = 0;
            }
            if (count == cap) {
                int ncap = cap ? cap * 2 : 8;
                ccm_dav_entry *nl =
                    (ccm_dav_entry *)realloc(list, (size_t)ncap * sizeof(*nl));
                if (!nl) {
                    free(list);
                    return false;
                }
                list = nl;
                cap = ncap;
            }
            memset(&list[count], 0, sizeof(list[count]));
            memcpy(list[count].name, name, k + 1);
            count++;
        }
next_tag:
        p = gt + 1;
    }
    if (out)
        *out = list;
    if (n)
        *n = count;
    return true;
}

bool webdav_list(const char *url, const char *user, const char *pass,
                  ccm_dav_entry **out, int *n, char *err, size_t err_sz)
{
    static const char BODY[] =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
        "<d:propfind xmlns:d=\"DAV:\"><d:prop>"
        "<d:displayname/><d:getcontentlength/></d:prop></d:propfind>";
    dav_request_spec spec;
    DWORD st = 0;
    char *body = NULL;
    size_t len = 0;
    bool ok;

    *out = NULL;
    *n = 0;
    memset(&spec, 0, sizeof(spec));
    spec.headers = L"Depth: 1\r\nContent-Type: application/xml; charset=utf-8\r\n";
    spec.body = BODY;
    spec.body_len = sizeof(BODY) - 1;
    spec.want_body = true;
    ok = dav_request_status(url, user, pass, L"PROPFIND", &spec, &st,
                            &body, &len, err, err_sz);
    if (!ok)
        return false;
    if (st != 207 && st != 200) {
        free(body);
        if (st == 401 || st == 403)
            set_err(err, err_sz, "auth failed");
        else if (st == 404 || st == 409)
            set_err(err, err_sz, "remote directory does not exist");
        else
            set_err(err, err_sz, status_text(st));
        return false;
    }
    ok = webdav_parse_propfind(body, out, n);
    free(body);
    if (!ok && err && err_sz)
        set_err(err, err_sz, "oom");
    return ok;
}
