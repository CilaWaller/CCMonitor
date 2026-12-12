/**
 * @file saver_monitor.h
 * @brief Monitor enumeration shared by the screensaver shell (which creates
 *        one window per selected display) and the settings page (which lists
 *        the displays to pick from).
 */
#ifndef CCM_UI_SAVER_MONITOR_H
#define CCM_UI_SAVER_MONITOR_H

#include <windows.h>
#include <stdbool.h>

#include "config.h"

/* Device names are short ("\\.\DISPLAY12"); the capacity constants live in
 * config.h because they are a storage constraint of the saved selection. */
#define SAV_MONITOR_NAME  CCM_MONITOR_NAME
#define SAV_MONITOR_MAX   CCM_SAVER_MONITOR_MAX

typedef struct {
    wchar_t device[SAV_MONITOR_NAME];  /* stable identity across reordering */
    RECT    rc;                        /* full monitor area, physical pixels */
    bool    primary;
} saver_monitor;

/* Enumerate the active displays in system order. Returns the count (0 on
 * failure, in which case the caller should fall back to the primary screen). */
int saver_monitor_list(saver_monitor *out, int max);

/* True when `device` is one of the configured selections. An empty selection
 * means "every display", so a config written before the option existed keeps
 * covering all screens. */
bool saver_monitor_selected(const char *const *items, int count,
                            const wchar_t *device);

#endif /* CCM_UI_SAVER_MONITOR_H */

