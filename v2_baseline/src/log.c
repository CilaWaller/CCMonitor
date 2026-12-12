#include "log.h"
#include "ccm_util.h"

#include <windows.h>
#include <dbghelp.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define CCM_LOG_MAX_BYTES (256u * 1024u)
#define CCM_LOG_KEEP_BYTES (128u * 1024u)
#define CCM_LOG_ROTATE_CHECK_EVERY 64u

static CRITICAL_SECTION g_log_lock;
static wchar_t *g_log_path;
static unsigned g_log_write_count;
static INIT_ONCE g_log_once = INIT_ONCE_STATIC_INIT;

static BOOL CALLBACK log_lock_init(PINIT_ONCE once, PVOID param, PVOID *ctx)
{
    (void)once; (void)param; (void)ctx;
    InitializeCriticalSection(&g_log_lock);
    return TRUE;
}

static void log_lock_ensure(void)
{
    /* InitOnceExecuteOnce guarantees the critical section is fully
     * initialized before any waiter proceeds (a bare Interlocked
     * compare-exchange cannot: the second thread may enter the lock
     * before the first finished InitializeCriticalSection). */
    InitOnceExecuteOnce(&g_log_once, log_lock_init, NULL, NULL);
}

/* Keep only the newest CCM_LOG_KEEP_BYTES when the file grows past the cap.
 * Called with g_log_lock held. Closes the read handle before replacing the
 * file so atomic rename can succeed (requires delete sharing on the target). */
static void log_rotate_if_needed(void)
{
    HANDLE h;
    LARGE_INTEGER size;
    LARGE_INTEGER off;
    char *tail = NULL;
    DWORD got = 0;

    if (!g_log_path) return;

    h = CreateFileW(g_log_path, GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return;
    if (!GetFileSizeEx(h, &size) ||
        (unsigned long long)size.QuadPart < CCM_LOG_MAX_BYTES) {
        CloseHandle(h);
        return;
    }
    off.QuadPart = size.QuadPart - (long long)CCM_LOG_KEEP_BYTES;
    if (off.QuadPart < 0) off.QuadPart = 0;
    SetFilePointerEx(h, off, NULL, FILE_BEGIN);
    tail = (char *)malloc(CCM_LOG_KEEP_BYTES + 1);
    if (tail) {
        if (!ReadFile(h, tail, CCM_LOG_KEEP_BYTES, &got, NULL) || got == 0) {
            free(tail);
            tail = NULL;
        } else {
            tail[got] = '\0';
        }
    }
    CloseHandle(h);
    if (tail) {
        ccm_write_file_atomic(g_log_path, tail, got);
        free(tail);
    }
}

void log_init(void)
{
    log_lock_ensure();
    EnterCriticalSection(&g_log_lock);
    if (!g_log_path) {
        g_log_path = ccm_config_path(L"ccmonitor.log");
        log_rotate_if_needed();
    }
    LeaveCriticalSection(&g_log_lock);
    log_line("=== CCMonitor %s starting (pid %lu) ===",
             CCM_VERSION_STRING, (unsigned long)GetCurrentProcessId());
}

void log_line(const char *fmt, ...)
{
    va_list ap;
    char line[1024];
    char stamp[32];
    time_t now;
    struct tm tmv;
    FILE *f;

    log_lock_ensure();
    now = time(NULL);
    localtime_s(&tmv, &now);
    strftime(stamp, sizeof(stamp), "%Y-%m-%d %H:%M:%S", &tmv);

    va_start(ap, fmt);
    vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);

    EnterCriticalSection(&g_log_lock);
    if (g_log_path) {
        f = _wfopen(g_log_path, L"ab");
        if (f) {
            /* Prepend a UTF-8 BOM once, on a freshly created file. */
            fseek(f, 0, SEEK_END);
            if (ftell(f) == 0) {
                const unsigned char bom[3] = {0xEF, 0xBB, 0xBF};
                fwrite(bom, 1, 3, f);
            }
            fprintf(f, "[%s] %s\n", stamp, line);
            fclose(f);
        }
        if (++g_log_write_count % CCM_LOG_ROTATE_CHECK_EVERY == 0)
            log_rotate_if_needed();
    }
    LeaveCriticalSection(&g_log_lock);
}

void log_close(void)
{
    log_lock_ensure();
    EnterCriticalSection(&g_log_lock);
    free(g_log_path);
    g_log_path = NULL;
    LeaveCriticalSection(&g_log_lock);
    /* The critical section is intentionally NOT deleted: detached worker
     * threads may still be inside log_line while the process tears down,
     * and DeleteCriticalSection during that would be undefined behavior.
     * The OS reclaims it at process exit. */
}

static LONG WINAPI crash_filter(EXCEPTION_POINTERS *ep)
{
    wchar_t *dir;
    wchar_t stamp[32];
    SYSTEMTIME st;
    HANDLE h;
    MINIDUMP_EXCEPTION_INFORMATION mei;

    GetLocalTime(&st);
    _snwprintf(stamp, 32, L"%04u%02u%02u_%02u%02u%02u",
               st.wYear, st.wMonth, st.wDay,
               st.wHour, st.wMinute, st.wSecond);
    dir = ccm_config_dir();
    if (dir) {
        wchar_t full[MAX_PATH * 2];
        _snwprintf(full, MAX_PATH * 2, L"%ls\\ccmonitor_crash_%ls.dmp",
                   dir, stamp);
        free(dir);
        h = CreateFileW(full, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS,
                        FILE_ATTRIBUTE_NORMAL, NULL);
        if (h != INVALID_HANDLE_VALUE) {
            mei.ThreadId = GetCurrentThreadId();
            mei.ExceptionPointers = ep;
            mei.ClientPointers = FALSE;
            MiniDumpWriteDump(GetCurrentProcess(), GetCurrentProcessId(), h,
                              MiniDumpNormal, &mei, NULL, NULL);
            CloseHandle(h);
        }
    }
    log_line("FATAL: unhandled exception 0x%08lx at %p",
             (unsigned long)ep->ExceptionRecord->ExceptionCode,
             ep->ExceptionRecord->ExceptionAddress);
    return EXCEPTION_EXECUTE_HANDLER;
}

void log_install_crash_handler(void)
{
    SetUnhandledExceptionFilter(crash_filter);
}
