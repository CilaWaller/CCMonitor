/**
 * @file crypto.h
 * @brief DPAPI credential protection, byte-compatible with the Python
 *        version: ciphertext on disk is "enc:" + standard base64 of the
 *        CryptProtectData output blob (UTF-8 plaintext input, flags=0,
 *        no entropy/description). Same Windows user can decrypt both.
 */
#ifndef CCM_CRYPTO_H
#define CCM_CRYPTO_H

#include <stdbool.h>
#include <stddef.h>

#define CCM_ENC_PREFIX "enc:"

/* Encrypt UTF-8 plaintext -> malloc'd "enc:..." string.
 * On failure returns a malloc'd copy of plaintext (graceful fallback kept for
 * byte-compatibility with callers that cannot report an error). Code that
 * must never persist plaintext should use ccm_dpapi_encrypt_checked() instead. */
char *ccm_dpapi_encrypt(const char *plaintext);

/* Fail-safe encrypt. On success writes a malloc'd "enc:..." string to *out and
 * returns true; on any DPAPI/base64/OOM failure returns false and leaves *out
 * NULL. Callers MUST treat false as "do not persist this value". */
bool ccm_dpapi_encrypt_checked(const char *plaintext, char **out);

/* Decrypt an "enc:..." value -> malloc'd UTF-8 plaintext.
 * Non-enc values or failures return a malloc'd copy of the input. */
char *ccm_dpapi_decrypt(const char *value);

/* Decrypt with an explicit success flag. On success returns malloc'd plaintext
 * and sets *ok=true; on failure (bad base64, foreign ciphertext, OOM, or a
 * non-enc value) returns NULL and sets *ok=false. `ok` may be NULL. This is
 * what callers use to tell real ciphertext from user plaintext that happens
 * to start with "enc:", and to refuse to export undecryptable secrets. */
char *ccm_dpapi_decrypt_checked(const char *value, bool *ok);

/* True when value starts with enc: prefix. */
bool ccm_is_encrypted(const char *value);

/* Standard base64 encode/decode (malloc'd outputs). */
char *ccm_base64_encode(const unsigned char *data, size_t len);
unsigned char *ccm_base64_decode(const char *b64, size_t *out_len);

#endif /* CCM_CRYPTO_H */
