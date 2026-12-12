/**
 * @file backup_crypto.c
 * @brief The portable backup envelope: PBKDF2-HMAC-SHA256 + AES-256-GCM.
 *
 * Why not DPAPI here: the cloud copy must be restorable on a machine that has
 * never seen this Windows account. DPAPI keys never leave the profile, so a
 * DPAPI-sealed blob on a WebDAV share is a brick after a reinstall. The
 * passphrase is the one secret the user can carry in their head.
 *
 * Layout (all big-endian, 46-byte header used verbatim as the GCM AAD):
 *   [0..7]   "CCMVAULT"
 *   [8]      version = 1
 *   [9]      kdf     = 1 (PBKDF2-HMAC-SHA256)
 *   [10..13] iterations
 *   [14..29] salt (16)
 *   [30..41] nonce (12)
 *   [42..45] ciphertext length
 *   [46..]   ciphertext, then the 16-byte tag
 *
 * Everything the decryptor must trust (version, kdf, iteration count, salt)
 * is inside the AAD, so flipping a byte in the header fails authentication
 * instead of silently deriving a different key.
 */
#include "backup.h"
#include "ccm_util.h"
#include "log.h"

#include <windows.h>
#include <bcrypt.h>

#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#ifndef NT_SUCCESS
#define NT_SUCCESS(s) (((NTSTATUS)(s)) >= 0)
#endif

static void put_be32(unsigned char *p, uint32_t v)
{
    p[0] = (unsigned char)(v >> 24);
    p[1] = (unsigned char)(v >> 16);
    p[2] = (unsigned char)(v >> 8);
    p[3] = (unsigned char)(v);
}

static uint32_t get_be32(const unsigned char *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) | (uint32_t)p[3];
}

static bool derive_key(const char *pass, const unsigned char *salt, size_t salt_len,
                       uint32_t iters, unsigned char key[32])
{
    BCRYPT_ALG_HANDLE hMac = NULL;
    NTSTATUS st;
    bool ok = false;

    if (!pass || !pass[0])
        return false;
    st = BCryptOpenAlgorithmProvider(&hMac, BCRYPT_SHA256_ALGORITHM, NULL,
                                     BCRYPT_ALG_HANDLE_HMAC_FLAG);
    if (!NT_SUCCESS(st))
        return false;
    st = BCryptDeriveKeyPBKDF2(hMac, (PUCHAR)pass, (ULONG)strlen(pass),
                               (PUCHAR)salt, (ULONG)salt_len, (ULONGLONG)iters,
                               key, 32, 0);
    ok = NT_SUCCESS(st);
    BCryptCloseAlgorithmProvider(hMac, 0);
    return ok;
}

static bool gcm_crypt(bool encrypt, const unsigned char key[32],
                      const unsigned char *nonce, size_t nonce_len,
                      const unsigned char *aad, size_t aad_len,
                      const unsigned char *in, size_t in_len,
                      unsigned char *out, unsigned char tag[16])
{
    BCRYPT_ALG_HANDLE hAes = NULL;
    BCRYPT_KEY_HANDLE hKey = NULL;
    BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO info;
    ULONG done = 0;
    (void)encrypt;   /* callers pick the direction; kept for readability */
    NTSTATUS st;
    bool ok = false;

    st = BCryptOpenAlgorithmProvider(&hAes, BCRYPT_AES_ALGORITHM, NULL, 0);
    if (!NT_SUCCESS(st))
        return false;
    st = BCryptSetProperty(hAes, BCRYPT_CHAINING_MODE,
                           (PUCHAR)BCRYPT_CHAIN_MODE_GCM,
                           (ULONG)sizeof(BCRYPT_CHAIN_MODE_GCM), 0);
    if (NT_SUCCESS(st)) {
        st = BCryptGenerateSymmetricKey(hAes, &hKey, NULL, 0, (PUCHAR)key, 32, 0);
    }
    if (NT_SUCCESS(st)) {
        BCRYPT_INIT_AUTH_MODE_INFO(info);
        info.pbNonce = (PUCHAR)nonce;
        info.cbNonce = (ULONG)nonce_len;
        info.pbAuthData = (PUCHAR)aad;
        info.cbAuthData = (ULONG)aad_len;
        info.pbTag = tag;
        info.cbTag = 16;
        /* Decrypt passes the caller's tag through info.pbTag: BCryptDecrypt
         * verifies it and fails when the tag does not authenticate. Encrypt
         * fills it in. Calling BCryptEncrypt for both directions (an easy
         * slip, both take the same argument list) would leave the tag
         * unchecked and accept every wrong passphrase. */
        st = encrypt
                 ? BCryptEncrypt(hKey, (PUCHAR)in, (ULONG)in_len, &info, NULL, 0,
                                 out, (ULONG)in_len, &done, 0)
                 : BCryptDecrypt(hKey, (PUCHAR)in, (ULONG)in_len, &info, NULL, 0,
                                 out, (ULONG)in_len, &done, 0);
        ok = NT_SUCCESS(st);
    }
    if (hKey)
        BCryptDestroyKey(hKey);
    if (hAes)
        BCryptCloseAlgorithmProvider(hAes, 0);
    return ok;
}

bool backup_seal(const void *plain, size_t len, const char *pass,
                 unsigned char **out, size_t *out_len)
{
    unsigned char hdr[CCM_BK_HEADER_LEN];
    unsigned char key[32];
    unsigned char *blob;
    size_t total;

    if (out)
        *out = NULL;
    if (out_len)
        *out_len = 0;
    if (!plain || !len || !pass || !pass[0] || !out || !out_len)
        return false;
    if (len > CCM_BK_MAX_BLOB)
        return false;

    memset(hdr, 0, sizeof(hdr));
    memcpy(hdr, CCM_BK_MAGIC, CCM_BK_MAGIC_LEN);
    hdr[8] = CCM_BK_VERSION;
    hdr[9] = CCM_BK_KDF_PBKDF2;
    put_be32(hdr + 10, CCM_BK_ITER);
    /* BCryptGenRandom returns NTSTATUS: 0 (== STATUS_SUCCESS) means success,
     * so the usual !call() test would invert the result. */
    if (!NT_SUCCESS(BCryptGenRandom(NULL, hdr + 14, CCM_BK_SALT_LEN,
                                   BCRYPT_USE_SYSTEM_PREFERRED_RNG)))
        return false;
    if (!NT_SUCCESS(BCryptGenRandom(NULL, hdr + 30, CCM_BK_NONCE_LEN,
                                   BCRYPT_USE_SYSTEM_PREFERRED_RNG)))
        return false;
    put_be32(hdr + 42, (uint32_t)len);

    if (!derive_key(pass, hdr + 14, CCM_BK_SALT_LEN, CCM_BK_ITER, key))
        return false;

    total = CCM_BK_HEADER_LEN + len + CCM_BK_TAG_LEN;
    blob = (unsigned char *)malloc(total);
    if (!blob) {
        SecureZeroMemory(key, sizeof(key));
        return false;
    }
    memcpy(blob, hdr, CCM_BK_HEADER_LEN);
    /* Encrypt in place: the plaintext is copied first so a failure leaves no
     * half-written blob behind. */
    memcpy(blob + CCM_BK_HEADER_LEN, plain, len);
    if (!gcm_crypt(true, key, hdr + 30, CCM_BK_NONCE_LEN, hdr, CCM_BK_HEADER_LEN,
                   (const unsigned char *)plain, len,
                   blob + CCM_BK_HEADER_LEN, blob + CCM_BK_HEADER_LEN + len)) {
        SecureZeroMemory(key, sizeof(key));
        free(blob);
        return false;
    }
    SecureZeroMemory(key, sizeof(key));
    *out = blob;
    *out_len = total;
    return true;
}

bool backup_open(const unsigned char *blob, size_t len, const char *pass,
                 unsigned char **out, size_t *out_len)
{
    unsigned char key[32];
    unsigned char tag[CCM_BK_TAG_LEN];
    unsigned char *pt;
    uint32_t clen;
    uint32_t iters;

    if (out)
        *out = NULL;
    if (out_len)
        *out_len = 0;
    if (!blob || len < CCM_BK_HEADER_LEN + CCM_BK_TAG_LEN || !pass || !pass[0])
        return false;
    if (memcmp(blob, CCM_BK_MAGIC, CCM_BK_MAGIC_LEN) != 0)
        return false;
    if (blob[8] != CCM_BK_VERSION || blob[9] != CCM_BK_KDF_PBKDF2)
        return false;
    iters = get_be32(blob + 10);
    if (iters < 10000u || iters > 10000000u)
        return false;
    clen = get_be32(blob + 42);
    if ((size_t)clen + CCM_BK_HEADER_LEN + CCM_BK_TAG_LEN != len || clen > CCM_BK_MAX_BLOB)
        return false;

    if (!derive_key(pass, blob + 14, CCM_BK_SALT_LEN, iters, key))
        return false;
    memcpy(tag, blob + CCM_BK_HEADER_LEN + clen, CCM_BK_TAG_LEN);

    pt = (unsigned char *)malloc((size_t)clen + 1);
    if (!pt) {
        SecureZeroMemory(key, sizeof(key));
        return false;
    }
    if (!gcm_crypt(false, key, blob + 30, CCM_BK_NONCE_LEN, blob,
                   CCM_BK_HEADER_LEN, blob + CCM_BK_HEADER_LEN, clen, pt, tag)) {
        SecureZeroMemory(key, sizeof(key));
        free(pt);
        return false;
    }
    SecureZeroMemory(key, sizeof(key));
    pt[clen] = 0;   /* the plaintext is always UTF-8 JSON */
    *out = pt;
    *out_len = clen;
    return true;
}
