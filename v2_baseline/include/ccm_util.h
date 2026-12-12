/**
 * @file ccm_util.h
 * @brief Small string/path helpers shared by all modules.
 */
#ifndef CCM_UTIL_H
#define CCM_UTIL_H

#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

/** Duplicate a NUL-terminated string (malloc). NULL -> NULL. */
char *ccm_strdup(const char *s);

/** Duplicate a wide string (malloc). NULL -> NULL. */
wchar_t *ccm_wstrdup(const wchar_t *s);

/** Duplicate at most n bytes, always NUL-terminated. */
char *ccm_strndup(const char *s, size_t n);

/** snprintf into a freshly malloc'd buffer. */
char *ccm_strf(const char *fmt, ...);

/** Path of the running executable directory (no trailing backslash). */
const wchar_t *ccm_app_dir(void);

/** Convert UTF-8 -> malloc'd wide string (caller frees). */
wchar_t *ccm_utf8_to_wide(const char *utf8);

/** Convert wide -> malloc'd UTF-8 (caller frees). */
char *ccm_wide_to_utf8(const wchar_t *w);

/** %APPDATA%\CCMonitor config path (malloc'd wide). */
wchar_t *ccm_config_dir(void);

/** Join config dir with a file name (malloc'd wide). */
wchar_t *ccm_config_path(const wchar_t *file);

/** Write whole file atomically: write to tmp then MoveFileEx rename.
 *  Returns true on success. */
bool ccm_write_file_atomic(const wchar_t *path, const void *data, size_t len);

/** Read whole file into malloc'd buffer (NUL-terminated).
 *  Returns NULL on failure; *out_len set when non-NULL. */
char *ccm_read_file(const wchar_t *path, size_t *out_len);

#ifdef __cplusplus
}
#endif

#endif /* CCM_UTIL_H */
