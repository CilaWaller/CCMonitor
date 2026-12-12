/**
 * @file tray.h
 * @brief Tray icon, context menu, and balloon notifications.
 */
#ifndef CCM_UI_TRAY_H
#define CCM_UI_TRAY_H

#include <windows.h>
#include <stdbool.h>

#define CCM_TRAY_UID 1

/* Callbacks the tray menu invokes into the application (host wires these). */
typedef struct {
    void (*on_show)(void);
    void (*on_refresh)(void);
    void (*on_toggle_bar)(void);
    void (*on_settings)(void);
    void (*on_quit)(void);
    /* Optional (NULL entries hide nothing, they just no-op): */
    void (*on_toggle_saver)(void);   /* flip the screensaver switch */
    void (*on_preview_saver)(void);  /* raise the overlay right now */
} tray_callbacks;

bool tray_init(HWND host_hwnd, HINSTANCE inst, tray_callbacks cbs);
void tray_remove(void);

/* Handle the tray callback message (CCM_WM_APP_TRAY). */
void tray_handle_message(WPARAM wp, LPARAM lp);

/* Update tooltip text (UTF-16, up to 127 chars). */
void tray_set_tip(const wchar_t *tip);

/* Show a balloon notification (info flag). */
void tray_notify(const wchar_t *title, const wchar_t *msg);

/* Handle WM_COMMAND/menu selections from the tray window. */
void tray_handle_command(WPARAM wp);

/* TaskbarCreated window message id used by the tray (0 if unavailable). */
UINT tray_taskbar_created_msg(void);

/* Re-add the tray icon after explorer/taskbar restarts (TaskbarCreated). */
void tray_on_taskbar_created(void);

#endif /* CCM_UI_TRAY_H */
