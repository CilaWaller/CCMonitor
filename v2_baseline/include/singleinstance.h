/**
 * @file singleinstance.h
 * @brief Single-instance mutex + wake-the-running-instance.
 */
#ifndef CCM_SINGLE_INSTANCE_H
#define CCM_SINGLE_INSTANCE_H

#include <windows.h>
#include <stdbool.h>

/* Creates the named mutex. Returns true if this is the first instance;
 * false (and closes the handle) if another instance owns it. When false is
 * caused by CreateMutexW itself failing (NULL handle, no mutex was created
 * at all -- e.g. sandboxed/locked-down sessions), *create_failed is set to
 * true so the caller can log and continue as the de-facto first instance
 * instead of broadcasting a wake-up into the void and exiting. */
bool singleinstance_acquire(bool *create_failed);

/* Signal the existing instance to restore its window (broadcast custom
 * message to the CCMonitor main window class). */
void singleinstance_signal_existing(void);

/* Registered message id used by singleinstance_signal_existing. The main
 * window's wnd proc must handle it (restore/show) for wake-up to work. */
UINT singleinstance_wake_message(void);

void singleinstance_release(void);

#endif /* CCM_SINGLE_INSTANCE_H */
