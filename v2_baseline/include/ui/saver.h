/**
 * @file saver.h
 * @brief Information screensaver engine: full-screen, near-black backdrop with
 *        system performance on the left and plan quota remaining on the
 *        right. Rendered with the same GDI+ helpers and status colour tiers
 *        as the taskbar bar.
 *
 * Two shells share this engine:
 *   - C mode (now): CCMonitor.exe shows the overlay itself after an idle
 *     timeout (src/ui/idle.c) — no registration, no admin rights.
 *   - A mode (later): CCMonitor.scr runs it as the real system screen saver
 *     (src/saver_main.c). That shell must NOT reuse main.c's tray / bar /
 *     single-instance initialisation, hence the engine keeps its own
 *     message loop and never touches those subsystems.
 *
 * There is no modal saver_run(): saver_show() is NON-modal by design — it
 * creates one borderless topmost window per monitor (or one child window for
 * the /p preview) on the caller's UI thread and returns immediately; the
 * caller's existing message loop pumps the windows until user input (or
 * WM_CLOSE / a session change) dismisses them. A nested GetMessage loop
 * would re-enter the settings dialog, which is exactly what non-modality
 * avoids. It never writes config.json.
 */
#ifndef CCM_UI_SAVER_H
#define CCM_UI_SAVER_H

#include <windows.h>
#include <stdbool.h>

#include "config.h"
#include "sysmon.h"

typedef struct {
    /* Optional (NULL allowed). Called ONCE on the UI thread after the
     * overlay fully came down — every window destroyed — no matter why:
     * user input, WM_CLOSE, WM_ENDSESSION, the enabled switch turning off,
     * or saver_shutdown(). It runs after the lock_on_exit decision, so by
     * the time it fires the workstation has already been locked when the
     * config asked for it (user-activity dismissals only; the /p preview
     * never locks). C mode uses it to restore the tray/bar state the
     * overlay covered; the .scr shell will use it to end its loop. */
    void (*on_dismiss)(void);
} saver_callbacks;

/* Run flags. */
#define SAV_FLAG_PREVIEW 0x0001u  /* /p thumbnail: render into `parent`'s
                                     client area; must NOT dismiss on input,
                                     go topmost, hide the cursor or ease */

/* Parameters for saver_show(). One struct instead of positional args so the
 * .scr shell (S4) can add modes without churning the signature again. */
typedef struct {
    ccm_config      *cfg;
    saver_callbacks  cbs;
    DWORD            flags;
    HWND             parent;   /* required with SAV_FLAG_PREVIEW */
} saver_params;

/* Register the window class. Safe to call once per process. */
bool saver_init(HINSTANCE inst);
void saver_shutdown(void);

/* Show the screensaver and return immediately: the windows are owned by the
 * caller's UI thread and are pumped by the caller's existing message loop
 * (non-modal by design — a nested GetMessage loop would re-enter the settings
 * dialog). Returns false if no window could be created. Ignored while a
 * previous run is still up. */
bool saver_show(const saver_params *p);

/* True while the overlay windows are up. */
bool saver_is_active(void);

/* Ask a running overlay to come down (tray "exit", shutdown, ...). */
void saver_dismiss(void);

/* Push the latest sampler stats (sampler thread -> UI thread handoff is done
 * by the caller; this stores a snapshot for the next frame). */
void saver_set_sys_stats(ccm_sys_stats s);

/* Immediately hide the overlay if the user turned the switch off. */
void saver_apply_enabled(void);

#endif /* CCM_UI_SAVER_H */
