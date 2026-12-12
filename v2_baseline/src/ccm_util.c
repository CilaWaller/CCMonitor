#include "ccm_util.h"

#include <windows.h>
#include <shlobj.h>

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <ctype.h>

char *ccm_strdup(const char *s)
{
    size_t n;
    char *p;
    if (!s) return NULL;
    n = strlen(s);
    p = (char *)malloc(n + 1);
    if (p) memcpy(p, s, n + 1);
    return p;
}

char *ccm_strndup(const char *s, size_t n)
{
    char *p;
    if (!s) return NULL;
    p = (char *)malloc(n + 1);
    if (!p) return NULL;
    memcpy(p, s, n);
    p[n] = '\0';
    return p;
}

wchar_t *ccm_wstrdup(const wchar_t *s)
{
    size_t n;
    wchar_t *p;
    if (!s) return NULL;
    n = wcslen(s);
    p = (wchar_t *)malloc((n + 1) * sizeof(wchar_t));
    if (p) memcpy(p, s, (n + 1) * sizeof(wchar_t));
    return p;
}

char *ccm_strf(const char *fmt, ...)
{
    va_list ap;
    int n;
    char *buf;
    va_start(ap, fmt);
    n = vsnprintf(NULL, 0, fmt, ap);
    va_end(ap);
    if (n < 0) return NULL;
    buf = (char *)malloc((size_t)n + 1);
    if (!buf) return NULL;
    va_start(ap, fmt);
    vsnprintf(buf, (size_t)n + 1, fmt, ap);
    va_end(ap);
    return buf;
}

const wchar_t *ccm_app_dir(void)
{
    static wchar_t dir[MAX_PATH];
    static bool done = false;
    if (!done) {
        DWORD n = GetModuleFileNameW(NULL, dir, MAX_PATH);
        if (n > 0 && n < MAX_PATH) {
            wchar_t *slash = wcsrchr(dir, L'\\');
            if (slash) *slash = L'\0';
        } else {
            dir[0] = L'.';
            dir[1] = L'\0';
        }
        done = true;
    }
    return dir;
}

wchar_t *ccm_utf8_to_wide(const char *utf8)
{
    int n;
    wchar_t *w;
    if (!utf8) return NULL;
    n = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, NULL, 0);
    if (n <= 0) return NULL;
    w = (wchar_t *)malloc((size_t)n * sizeof(wchar_t));
    if (!w) return NULL;
    MultiByteToWideChar(CP_UTF8, 0, utf8, -1, w, n);
    return w;
}

char *ccm_wide_to_utf8(const wchar_t *wstr)
{
    int n;
    char *s;
    if (!wstr) return NULL;
    n = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, NULL, 0, NULL, NULL);
    if (n <= 0) return NULL;
    s = (char *)malloc((size_t)n);
    if (!s) return NULL;
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, s, n, NULL, NULL);
    return s;
}

wchar_t *ccm_config_dir(void)
{
    wchar_t appdata[MAX_PATH];
    wchar_t *path;
    size_t len;
    /* Test override: CCM_APPDATA points at a scratch dir. */
    {
        wchar_t *over = _wgetenv(L"CCM_APPDATA");
        if (over && *over) {
            size_t cap = wcslen(over) + 16;
            path = (wchar_t *)malloc(cap * sizeof(wchar_t));
            if (path) {
                /* Create over\ then over\CCMonitor (scratch may not exist). */
                CreateDirectoryW(over, NULL);
                _snwprintf(path, cap, L"%ls\\CCMonitor", over);
                CreateDirectoryW(path, NULL);
            }
            return path;
        }
    }
    if (FAILED(SHGetFolderPathW(NULL, CSIDL_APPDATA, NULL, 0, appdata))) {
        wchar_t *fallback = (wchar_t *)malloc(2 * sizeof(wchar_t));
        if (fallback) { fallback[0] = L'.'; fallback[1] = L'\0'; }
        return fallback;
    }
    len = (size_t)wcslen(appdata) + 16;
    path = (wchar_t *)malloc(len * sizeof(wchar_t));
    if (!path) return NULL;
    _snwprintf(path, len, L"%ls\\CCMonitor", appdata);
    CreateDirectoryW(path, NULL);
    return path;
}

wchar_t *ccm_config_path(const wchar_t *file)
{
    wchar_t *dir = ccm_config_dir();
    wchar_t *path;
    size_t len;
    if (!dir) return NULL;
    len = wcslen(dir) + wcslen(file) + 2;
    path = (wchar_t *)malloc(len * sizeof(wchar_t));
    if (!path) { free(dir); return NULL; }
    _snwprintf(path, len, L"%ls\\%ls", dir, file);
    free(dir);
    return path;
}

char *ccm_read_file(const wchar_t *path, size_t *out_len)
{
    HANDLE h;
    LARGE_INTEGER size;
    DWORD read_bytes = 0;
    char *buf;
    h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL,
                    OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return NULL;
    if (!GetFileSizeEx(h, &size) || size.QuadPart > (64 * 1024 * 1024)) {
        CloseHandle(h);
        return NULL;
    }
    buf = (char *)malloc((size_t)size.QuadPart + 1);
    if (!buf) { CloseHandle(h); return NULL; }
    if (!ReadFile(h, buf, (DWORD)size.QuadPart, &read_bytes, NULL) ||
        read_bytes != (DWORD)size.QuadPart) {
        free(buf);
        CloseHandle(h);
        return NULL;
    }
    buf[read_bytes] = '\0';
    CloseHandle(h);
    if (out_len) *out_len = read_bytes;
    return buf;
}

bool ccm_write_file_atomic(const wchar_t *path, const void *data, size_t len)
{
    HANDLE h;
    DWORD written = 0;
    size_t plen = wcslen(path) + 8;
    wchar_t *tmp = (wchar_t *)malloc(plen * sizeof(wchar_t));
    bool ok = false;
    if (!tmp) return false;
    _snwprintf(tmp, plen, L"%ls.tmp", path);
    h = CreateFileW(tmp, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS,
                    FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) { free(tmp); return false; }
    ok = WriteFile(h, data, (DWORD)len, &written, NULL) && written == len;
    CloseHandle(h);
    if (!ok) {
        DeleteFileW(tmp);
        free(tmp);
        return false;
    }
    /* MoveFileEx can fail transiently when antivirus / indexer services
     * hold a short-lived lock on the target; retry a few times before
     * giving up so a momentary conflict does not silently drop a save. */
    {
        int attempt;
        bool moved = false;
        for (attempt = 0; attempt < 3 && !moved; ++attempt) {
            if (MoveFileExW(tmp, path,
                            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                moved = true;
            else
                Sleep(50);
        }
        if (!moved) {
            DeleteFileW(tmp);
            free(tmp);
            return false;
        }
    }
    free(tmp);
    return true;
}
