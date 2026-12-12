/**
 * @file ccm_autostart.h
 * @brief Current-user Run entry. No elevation, no service, no extra process.
 */
#ifndef CCM_AUTOSTART_H
#define CCM_AUTOSTART_H

#include <stdbool.h>

/* True when the HKCU Run value points at this executable. */
bool ccm_autostart_is_enabled(void);

/* Add or remove the value. On enable the command is the full path of the
 * running exe in quotes, so a relocated build does not start a stale copy. */
bool ccm_autostart_set(bool on);

#endif /* CCM_AUTOSTART_H */
