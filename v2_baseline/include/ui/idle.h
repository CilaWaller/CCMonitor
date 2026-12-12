/**
 * @file idle.h
 * @brief "C mode" shell: raise the screensaver overlay from the resident
 *        process after a user-idle timeout (no .scr registration).
 */
#ifndef CCM_UI_IDLE_H
#define CCM_UI_IDLE_H

#include <windows.h>
#include <stdbool.h>

#include "config.h"

typedef struct {
    void (*on_shown)(void);    /* overlay raised (hide tray-busy UI, etc.) */
} idle_callbacks;

bool idle_init(HINSTANCE inst, ccm_config *cfg, idle_callbacks cbs);
void idle_destroy(void);

/* Reflect saver.enabled at runtime: turning the switch off also takes down a
 * running overlay and disarms the watchdog until it is turned back on. */
void idle_set_enabled(bool on);

/* Raise the screensaver right now (tray "预览屏保" / --saver-preview).
 * Deferred through the watchdog window's own queue so it never runs inside
 * TrackPopupMenu's modal loop, where SetForegroundWindow would be ignored.
 * Safe to call from a menu command handler. */
void idle_request_preview(void);

#endif /* CCM_UI_IDLE_H */
