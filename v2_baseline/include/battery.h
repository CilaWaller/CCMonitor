/**
 * @file battery.h
 * @brief Public interface of the peripheral-battery subsystem.
 *
 * Design goal: the UI never opens a HID handle and never runs a protocol.
 * A worker thread refreshes all providers into an immutable double buffer;
 * the UI copies a snapshot on the UI thread and paints it.
 */
#ifndef CCM_BATTERY_H
#define CCM_BATTERY_H

#include <windows.h>
#include <stdbool.h>
#include <stdint.h>

#define BAT_MAX_DEVICES 32
#define BAT_ID_LEN      96
#define BAT_NAME_LEN    64
#define BAT_MODEL_LEN   48
#define BAT_PATH_LEN    512
#define BAT_STR_LEN     256

enum {
    BAT_KIND_UNKNOWN = 0,
    BAT_KIND_MOUSE = 1,
    BAT_KIND_KEYBOARD = 2,
    BAT_KIND_HEADSET = 3,
    BAT_KIND_OTHER = 4
};

enum {
    BAT_LVL_UNKNOWN = 0,
    BAT_LVL_CRITICAL = 1,
    BAT_LVL_LOW = 2,
    BAT_LVL_MEDIUM = 3,
    BAT_LVL_HIGH = 4,
    BAT_LVL_FULL = 5
};

typedef struct {
    char id[BAT_ID_LEN];
    char name[BAT_NAME_LEN];
    char brand[32];
    char model[BAT_MODEL_LEN];
    char short_model[BAT_MODEL_LEN];
    int  kind;
    uint16_t vid, pid;
    wchar_t path[BAT_PATH_LEN];
    char provider[32];
    /* Non-empty for an explicitly paired child sharing a receiver (ROG Omni).
     * Such a device is never collapsed into a same-model sibling. */
    char receiver_id[64];
} bat_device_info;

typedef struct {
    int  percent;             /* -1 = unknown */
    int  level;               /* BAT_LVL_* */
    bool charging;
    bool charging_known;      /* false when the reply could not confirm it */
    bool online;
    bool sleeping;            /* dongle present, device did not answer */
    wchar_t detail[128];
    wchar_t raw[256];
    wchar_t error[256];
    FILETIME updated_at;
} bat_reading;

typedef struct {
    bat_device_info info;
    bat_reading reading;
} bat_snapshot;

typedef struct {
    bat_snapshot items[BAT_MAX_DEVICES];
    int count;
} bat_snap_list;

/* Create the page child window + start the sampler worker. Idempotent. */
bool battery_init(HINSTANCE inst, HWND notify_hwnd);
void battery_shutdown(void);

/* Non-blocking: coalesces repeated clicks into one extra refresh. */
void battery_request_refresh(bool force);

/* UI-thread only: returns a deep copy; caller calls bat_free_snapshot(). */
int battery_copy_snapshot(bat_snap_list *out);
void bat_free_snapshot(bat_snap_list *s);

/* Forwarded by main.c from WM_APP_BATTERY_DONE; updates the page. */
void battery_on_refresh_done(void);

/* Show/hide the battery page (owned by the left-nav shell). */
void battery_page_show(bool show);
void battery_page_layout(int x, int y, int w, int h);
bool battery_page_is_visible(void);

/* Interval in seconds while visible (15/30/90); hidden uses hidden_seconds. */
void battery_set_interval(int seconds, int hidden_seconds);

/* Tray menu summary support: last known level, -1 when never reported. */
int battery_last_percent(const char *id);

#define CCM_WM_APP_BATTERY_DONE (WM_APP + 21)

#endif /* CCM_BATTERY_H */
