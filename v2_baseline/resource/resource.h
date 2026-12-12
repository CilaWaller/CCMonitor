/**
 * @file resource.h
 * @brief CCMonitor version single source of truth + resource identifiers.
 *
 * CMakeLists.txt reads CCM_VERSION below via file(STRINGS)+REGEX; bump the
 * version here only.
 */
#ifndef CCM_RESOURCE_H
#define CCM_RESOURCE_H

#define CCM_VERSION "2.1.0"

#define IDI_CCMONITOR 101

/* Message protocol (plan v2.1 section 4.1). Own numbering segment; legacy
 * Python used 0x8064/0x8065/0x80C8/0x812C on its own window classes. */
#define CCM_WM_APP_TRAY        0x80C8  /* system -> tray callback */
#define CCM_WM_APP_QUERY_DONE  0x80D0  /* query worker -> main window */
#define CCM_WM_APP_TEST_DONE   0x80D2  /* connection test -> settings */
#define CCM_WM_APP_ALERT       0x80D3  /* query -> tray low-quota bubble */
#define CCM_WM_APP_CARD_HIT    0x80D4  /* e2e probe: centre of an overview card button */
#define CCM_WM_APP_BACKUP_DONE 0x80D5  /* auto-backup worker -> main window */
#define CCM_WM_APP_BAR_BASE    0x80E0  /* bar internal: refresh/config reload */

#endif /* CCM_RESOURCE_H */
