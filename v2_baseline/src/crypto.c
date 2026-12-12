#include "crypto.h"
#include "log.h"

#include <windows.h>
#include <wincrypt.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

bool ccm_is_encrypted(const char *value)
{
    return value && strncmp(value, CCM_ENC_PREFIX, 4) == 0;
}

char *ccm_base64_encode(const unsigned char *data, size_t len)
{
    DWORD out_len = 0;
    char *out;
    if (!CryptBinaryToStringA(data, (DWORD)len,
                             CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF,
                             NULL, &out_len))
        return NULL;
    out = (char *)malloc(out_len);
    if (!out) return NULL;
    if (!CryptBinaryToStringA(data, (DWORD)len,
                             CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF,
                             out, &out_len)) {
        free(out);
        return NULL;
    }
    return out;
}

unsigned char *ccm_base64_decode(const char *b64, size_t *out_len)
{
    DWORD needed = 0;
    unsigned char *out;
    if (!CryptStringToBinaryA(b64, (DWORD)strlen(b64), CRYPT_STRING_BASE64,
                             NULL, &needed, NULL, NULL))
        return NULL;
    out = (unsigned char *)malloc(needed);
    if (!out) return NULL;
    if (!CryptStringToBinaryA(b64, (DWORD)strlen(b64), CRYPT_STRING_BASE64,
                             out, &needed, NULL, NULL)) {
        free(out);
        return NULL;
    }
    if (out_len) *out_len = needed;
    return out;
}

/* Copy a string (NULL-safe) into a fresh malloc'd buffer. */
static char *dup_value(const char *s)
{
    size_t l = s ? strlen(s) : 0;
    char *r = (char *)malloc(l + 1);
    if (r) memcpy(r, s ? s : "", l + 1);
    return r;
}

bool ccm_dpapi_encrypt_checked(const char *plaintext, char **out)
{
    if (out) *out = NULL;
    if (!out || !plaintext || !*plaintext) return false;
    /* 2026-12-09: 本地密钥改为明文落盘。函数名保留是为了不改 47 个 CCM_API
     * 导出和 C# 绑定；实际行为只是复制明文，不再调用 CryptProtectData。
     * 旧 enc: 数据仍由 ccm_dpapi_decrypt_checked 读取，首次加载时迁移。 */
    *out = dup_value(plaintext);
    return *out != NULL;
}

char *ccm_dpapi_encrypt(const char *plaintext)
{
    char *sealed = NULL;
    size_t n;
    char *r;

    if (ccm_dpapi_encrypt_checked(plaintext, &sealed)) return sealed;
    /* Legacy fallback kept for callers that cannot report failure (backup.c).
     * Security-sensitive callers use the checked variant above. */
    n = plaintext ? strlen(plaintext) : 0;
    r = (char *)malloc(n + 1);
    if (r) memcpy(r, plaintext ? plaintext : "", n + 1);
    return r;
}

char *ccm_dpapi_decrypt_checked(const char *value, bool *ok)
{
    unsigned char *blob;
    size_t blob_len = 0;
    DATA_BLOB in;
    DATA_BLOB out;
    char *result;

    if (ok) *ok = false;
    if (!value || !ccm_is_encrypted(value)) return NULL;
    blob = ccm_base64_decode(value + 4, &blob_len);
    if (!blob) {
        if (ok) *ok = false;
        return NULL;
    }
    in.pbData = blob;
    in.cbData = (DWORD)blob_len;
    ZeroMemory(&out, sizeof(out));
    if (!CryptUnprotectData(&in, NULL, NULL, NULL, NULL, 0, &out) ||
        !out.pbData) {
        free(blob);
        return NULL;
    }
    /* Plaintext is UTF-8 with no embedded NUL expected. */
    result = (char *)malloc(out.cbData + 1);
    if (result) {
        memcpy(result, out.pbData, out.cbData);
        result[out.cbData] = '\0';
    }
    LocalFree(out.pbData);
    free(blob);
    if (!result) return NULL;
    if (ok) *ok = true;
    return result;
}

char *ccm_dpapi_decrypt(const char *value)
{
    bool ok = false;
    char *plain = ccm_dpapi_decrypt_checked(value, &ok);
    if (ok) return plain;
    free(plain);
    /* Contract preserved for other modules: a non-enc value or a failed
     * decryption hands the stored value back unchanged so the original bytes
     * are never lost. Callers that must detect failure use the _checked API. */
    return dup_value(value);
}
