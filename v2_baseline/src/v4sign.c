#include "v4sign.h"
#include "ccm_util.h"

#include <windows.h>
#include <bcrypt.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <ctype.h>

#ifndef STATUS_SUCCESS
#define STATUS_SUCCESS ((NTSTATUS)0x00000000L)
#endif

static void to_hex(const uint8_t *in, size_t n, char *out)
{
    static const char hexd[] = "0123456789abcdef";
    size_t i;
    for (i = 0; i < n; ++i) {
        out[i * 2] = hexd[in[i] >> 4];
        out[i * 2 + 1] = hexd[in[i] & 0xF];
    }
    out[n * 2] = '\0';
}

/* BCrypt-backed SHA-256/HMAC. The *_checked variants return false when any
 * BCrypt step fails and always leave the output fully written (zeroed on
 * failure) -- the digest is never read uninitialized. The public wrappers
 * keep the historical void signature; v4_sign_request() uses the checked
 * variants and refuses to sign with a garbage digest. */
static bool sha256_hex_checked(const void *data, size_t len, char out_hex[65])
{
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hash = NULL;
    uint8_t digest[CCM_SHA256_RAW_LEN];
    bool ok = false;
    memset(digest, 0, sizeof(digest));
    memset(out_hex, 0, 65);
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL, 0) ==
        STATUS_SUCCESS) {
        if (BCryptCreateHash(alg, &hash, NULL, 0, NULL, 0, 0) == STATUS_SUCCESS) {
            if (BCryptHashData(hash, (PUCHAR)data, (ULONG)len, 0) ==
                    STATUS_SUCCESS &&
                BCryptFinishHash(hash, digest, CCM_SHA256_RAW_LEN, 0) ==
                    STATUS_SUCCESS)
                ok = true;
            BCryptDestroyHash(hash);
        }
        BCryptCloseAlgorithmProvider(alg, 0);
    }
    to_hex(digest, CCM_SHA256_RAW_LEN, out_hex);
    return ok;
}

void v4_sha256_hex(const void *data, size_t len, char out_hex[65])
{
    (void)sha256_hex_checked(data, len, out_hex);
}

static bool hmac_sha256_checked(const uint8_t *key, size_t key_len,
                                const uint8_t *msg, size_t msg_len,
                                uint8_t out_mac[CCM_SHA256_RAW_LEN])
{
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hash = NULL;
    bool ok = false;
    memset(out_mac, 0, CCM_SHA256_RAW_LEN);
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL,
                                    BCRYPT_ALG_HANDLE_HMAC_FLAG) ==
        STATUS_SUCCESS) {
        if (BCryptCreateHash(alg, &hash, NULL, 0, (PUCHAR)key,
                             (ULONG)key_len, 0) == STATUS_SUCCESS) {
            if (BCryptHashData(hash, (PUCHAR)msg, (ULONG)msg_len, 0) ==
                    STATUS_SUCCESS &&
                BCryptFinishHash(hash, out_mac, CCM_SHA256_RAW_LEN, 0) ==
                    STATUS_SUCCESS)
                ok = true;
            BCryptDestroyHash(hash);
        }
        BCryptCloseAlgorithmProvider(alg, 0);
    }
    return ok;
}

void v4_hmac_sha256(const uint8_t *key, size_t key_len,
                    const uint8_t *msg, size_t msg_len,
                    uint8_t out_mac[CCM_SHA256_RAW_LEN])
{
    (void)hmac_sha256_checked(key, key_len, msg, msg_len, out_mac);
}

char *v4_uri_encode(const char *s)
{
    static const char hex[] = "0123456789ABCDEF";
    size_t cap = strlen(s) * 3 + 1;
    char *out = (char *)malloc(cap);
    size_t o = 0;
    const unsigned char *p;
    if (!out) return NULL;
    for (p = (const unsigned char *)s; *p; ++p) {
        unsigned char c = *p;
        if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
            (c >= '0' && c <= '9') || c == '-' || c == '_' ||
            c == '.' || c == '~') {
            out[o++] = (char)c;
        } else {
            out[o++] = '%';
            out[o++] = hex[c >> 4];
            out[o++] = hex[c & 0xF];
        }
    }
    out[o] = '\0';
    return out;
}

/* Comparator for query-param indices by encoded key then value. */
typedef struct { char *k; char *v; } kv_t;

static int kv_cmp(const void *a, const void *b)
{
    const kv_t *ka = (const kv_t *)a;
    const kv_t *kb = (const kv_t *)b;
    int c = strcmp(ka->k, kb->k);
    if (c != 0) return c;
    return strcmp(ka->v, kb->v);
}

bool v4_sign_request(const char *method, const char *host, const char *path,
                     const char *const *qk, const char *const *qv, int n_query,
                     const char *body, const char *ak, const char *sk,
                     const char *x_date, const char *region,
                     const char *service,
                     char **authorization, char payload_hex[65])
{
    char payload[65];
    char date_short[9];
    char scope[128];
    char *canonical_headers = NULL;
    char *canonical_request = NULL;
    char *string_to_sign = NULL;
    char *cr_hash = NULL;
    char *qs = NULL;
    kv_t *kvs = NULL;
    size_t qs_len = 0, qs_cap = 0;
    uint8_t k_date[32], k_region[32], k_service[32], k_signing[32];
    uint8_t sig_mac[32];
    char sig_hex[65];
    char auth[2048];
    int i;
    bool ok = false;

    if (!body) body = "";
    if (!path || !*path) path = "/";
    /* date_short is derived from the ISO basic-format x_date's first eight
     * bytes (YYYYMMDD); a shorter stamp would memcpy past its end. */
    if (!x_date || strlen(x_date) < 8) return false;

    if (!sha256_hex_checked(body, strlen(body), payload)) return false;
    if (payload_hex) memcpy(payload_hex, payload, 65);

    memcpy(date_short, x_date, 8);
    date_short[8] = '\0';

    /* Canonical query string: params sorted by encoded key (and value). */
    kvs = (kv_t *)calloc((size_t)(n_query > 0 ? n_query : 1), sizeof(kv_t));
    if (!kvs) return false;
    for (i = 0; i < n_query; ++i) {
        kvs[i].k = v4_uri_encode(qk[i]);
        kvs[i].v = v4_uri_encode(qv[i]);
    }
    qsort(kvs, (size_t)n_query, sizeof(kv_t), kv_cmp);
    for (i = 0; i < n_query; ++i) {
        const char *fmt = (i == 0) ? "%s=%s" : "&%s=%s";
        char *piece = ccm_strf(fmt, kvs[i].k, kvs[i].v);
        size_t pl;
        if (!piece) goto out;
        pl = strlen(piece);
        if (qs_len + pl + 1 > qs_cap) {
            size_t ncap = qs_cap ? qs_cap * 2 : 64;
            char *nq;
            while (ncap < qs_len + pl + 1) ncap *= 2;
            nq = (char *)realloc(qs, ncap);
            if (!nq) {
                /* realloc left the old block untouched: release it here,
                 * never memcpy into a NULL base. */
                free(piece);
                free(qs);
                qs = NULL;
                goto out;
            }
            qs = nq;
            qs_cap = ncap;
        }
        memcpy(qs + qs_len, piece, pl + 1);
        qs_len += pl;
        free(piece);
    }
    if (!qs) { qs = (char *)malloc(1); qs[0] = '\0'; }

    /* Canonical headers. host, x-content-sha256, x-date are always present;
     * content-type only when there is a body. Signed header names sorted:
     * content-type < host < x-content-sha256 < x-date. */
    if (body && *body) {
        canonical_headers = ccm_strf(
            "content-type:application/json\nhost:%s\nx-content-sha256:%s\nx-date:%s\n",
            host, payload, x_date);
    } else {
        canonical_headers = ccm_strf(
            "host:%s\nx-content-sha256:%s\nx-date:%s\n",
            host, payload, x_date);
    }
    if (!canonical_headers) goto out;

    /* canonical_request = "\n".join([method, uri, qs, ch, sh, ph]).
     * ch (canonical_headers) already ends with '\n'; concatenating it
     * directly supplies the join newline between ch and sh. */
    {
        const char *signed_headers =
            (body && *body)
                ? "content-type;host;x-content-sha256;x-date"
                : "host;x-content-sha256;x-date";
        /* join([method, uri, qs, ch, sh, ph], '\n'); ch ends with '\n' so
         * the ch|sh separator adds a blank line: ...headers\n\nsh\nph */
        canonical_request = ccm_strf("%s\n%s\n%s\n%s\n%s\n%s",
            method, path, qs, canonical_headers, signed_headers, payload);
    }
    if (!canonical_request) goto out;

    cr_hash = (char *)malloc(65);
    if (!cr_hash) goto out;
    if (!sha256_hex_checked(canonical_request, strlen(canonical_request),
                            cr_hash))
        goto out;
#ifdef CCM_V4_DEBUG
    fprintf(stderr, "CR_DBG:");
    for (const char *z = canonical_request; *z; ++z)
        fputc((*z == '\n') ? '|' : *z, stderr);
    fprintf(stderr, "\nCR_HASH: %s\n", cr_hash);
#endif

    snprintf(scope, sizeof(scope), "%s/%s/%s/request",
             date_short, region, service);
    string_to_sign = ccm_strf("HMAC-SHA256\n%s\n%s\n%s", x_date, scope, cr_hash);
    if (!string_to_sign) goto out;

    /* Derive signing key: HMAC chain with "request" terminal. A failed
     * step would sign with an uninitialized key/mac -> refuse instead. */
    if (!hmac_sha256_checked((const uint8_t *)sk, strlen(sk),
                             (const uint8_t *)date_short, 8, k_date) ||
        !hmac_sha256_checked(k_date, 32, (const uint8_t *)region,
                             strlen(region), k_region) ||
        !hmac_sha256_checked(k_region, 32, (const uint8_t *)service,
                             strlen(service), k_service) ||
        !hmac_sha256_checked(k_service, 32,
                             (const uint8_t *)"request", 7, k_signing) ||
        !hmac_sha256_checked(k_signing, 32,
                             (const uint8_t *)string_to_sign,
                             strlen(string_to_sign), sig_mac))
        goto out;
    to_hex(sig_mac, 32, sig_hex);

    {
        const char *signed_headers =
            (body && *body)
                ? "content-type;host;x-content-sha256;x-date"
                : "host;x-content-sha256;x-date";
        snprintf(auth, sizeof(auth),
                 "HMAC-SHA256 Credential=%s/%s, SignedHeaders=%s, Signature=%s",
                 ak, scope, signed_headers, sig_hex);
    }

    *authorization = ccm_strdup(auth);
    ok = (*authorization != NULL);

out:
    for (i = 0; i < n_query; ++i) { free(kvs[i].k); free(kvs[i].v); }
    free(kvs);
    free(qs);
    free(canonical_headers);
    free(canonical_request);
    free(cr_hash);
    free(string_to_sign);
    return ok;
}
