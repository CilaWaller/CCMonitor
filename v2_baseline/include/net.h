/**
 * @file net.h
 * @brief WinHTTP wrapper: session-scoped proxy control, timeouts, and
 *        simple GET/POST returning the body as a malloc'd UTF-8 buffer.
 *
 * Proxy semantics mirror the Python version: empty string = auto-detect
 * (system proxy then common local proxy ports), explicit "http://host:port"
 * = force that proxy, NULL/"direct" = no proxy.
 */
#ifndef CCM_NET_H
#define CCM_NET_H

#include <stdbool.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    int status_code;       /* HTTP status, 0 on transport failure */
    char *body;            /* malloc'd response body (NUL-terminated) */
    size_t body_len;
    char error[128];       /* transport error detail (empty on success) */
} net_response;

void net_response_free(net_response *r);

/* Detect a usable proxy (system proxy, then common local ports, each
 * validated through the 204 endpoint). Returns a malloc'd proxy URL or
 * NULL if a direct connection should be used. Result is cached for 5 min
 * (45 s for "nothing found"). */
char *net_detect_proxy(void);

/* Perform an HTTPS request.
 *   method  "GET" or "POST"
 *   url     full https:// URL
 *   headers array of "Name: value" strings (NULL when n_headers == 0)
 *   body    request payload for POST (NULL for GET)
 *   proxy   forced proxy URL, or "" to auto-detect, or "direct"/NULL
 *   timeout_ms overall timeout (typical 12000)
 */
net_response net_request(const char *method, const char *url,
                         const char *const *headers, int n_headers,
                         const char *body, const char *proxy,
                         int timeout_ms);

#ifdef __cplusplus
}
#endif

#endif /* CCM_NET_H */
