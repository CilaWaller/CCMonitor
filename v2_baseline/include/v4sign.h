/**
 * @file v4sign.h
 * @brief Volcengine Signature V4 (HMAC-SHA256 via CNG bcrypt), terminal
 *        service suffix "request" (Volcengine convention, not AWS "aws4").
 *        Produces the same Authorization header bytes as the Python
 *        _v4_sign() given identical inputs and timestamp.
 */
#ifndef CCM_V4SIGN_H
#define CCM_V4SIGN_H

#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

#define CCM_SHA256_HEX_LEN 64
#define CCM_SHA256_RAW_LEN 32

/* Lowercase hex SHA-256 of a UTF-8 byte buffer. out_hex must hold 65 bytes. */
void v4_sha256_hex(const void *data, size_t len, char out_hex[65]);

/* RFC 3986 percent-encoding (unreserved = A-Za-z0-9-_.~).
 * Returns malloc'd string. */
char *v4_uri_encode(const char *s);

/* HMAC-SHA256(key, msg) -> 32 raw bytes in out_mac (caller buffer). */
void v4_hmac_sha256(const uint8_t *key, size_t key_len,
                    const uint8_t *msg, size_t msg_len,
                    uint8_t out_mac[CCM_SHA256_RAW_LEN]);

/* Signed headers for a Volcengine request.
 *   method   "GET"/"POST"
 *   host     e.g. "open.volcengineapi.com"
 *   path     canonical URI, e.g. "/"
 *   n_query  number of query params (key/value arrays)
 *   body     request body UTF-8 ("" for none)
 *   x_date   "YYYYMMDDTHHMMSSZ" (UTC), date_short derived from first 8 chars
 *   region   e.g. "cn-beijing"; service e.g. "ark"
 * Outputs (caller frees):
 *   authorization  full Authorization header value
 *   x_date_out     same as input (echoed), may be NULL
 *   payload_hex    x-content-sha256 hex (65-byte buffer), may be NULL
 * Returns true on success. */
bool v4_sign_request(const char *method, const char *host, const char *path,
                     const char *const *qk, const char *const *qv, int n_query,
                     const char *body, const char *ak, const char *sk,
                     const char *x_date, const char *region,
                     const char *service,
                     char **authorization, char payload_hex[65]);

#ifdef __cplusplus
}
#endif

#endif /* CCM_V4SIGN_H */
