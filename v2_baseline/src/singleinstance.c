#include "singleinstance.h"

#include <windows.h>

#define CCM_MUTEX_NAME   L"Global\\CCMonitor_SingleInstance_Mutex_v2"
#define CCM_WAKE_MESSAGE L"CCMonitor_WakeExisting_v2"

static HANDLE g_mutex;

bool singleinstance_acquire(bool *create_failed)
{
    if (create_failed) *create_failed = false;
    g_mutex = CreateMutexW(NULL, TRUE, CCM_MUTEX_NAME);
    if (g_mutex == NULL) {
        /* CreateMutexW failed outright: no mutex exists, so this is NOT
         * "another instance is running". Report the distinction. */
        if (create_failed) *create_failed = true;
        return false;
    }
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        CloseHandle(g_mutex);
        g_mutex = NULL;
        return false;
    }
    return true;
}

void singleinstance_signal_existing(void)
{
    DWORD msg = singleinstance_wake_message();
    DWORD mask = BSM_APPLICATIONS;
    BroadcastSystemMessageW(BSF_IGNORECURRENTTASK | BSF_POSTMESSAGE,
                            &mask, msg, 0, 0);
}

UINT singleinstance_wake_message(void)
{
    /* RegisterWindowMessage returns the same atom for the same string in
     * every process, so the running instance can compare against it. */
    static UINT msg;
    if (!msg)
        msg = RegisterWindowMessageW(CCM_WAKE_MESSAGE);
    return msg;
}

void singleinstance_release(void)
{
    if (g_mutex) {
        ReleaseMutex(g_mutex);
        CloseHandle(g_mutex);
        g_mutex = NULL;
    }
}
