/**
 * @file config.h
 * @brief config.json schema, load/merge/save (semantics match Python
 *        load_config/save_config): defaults deep-copy, saved values merged
 *        by whitelist, provider references filtered to existing instances,
 *        sensitive fields DPAPI-encrypted on disk ("enc:" prefix).
 *
 *        Providers are a user-built *list of instances*, not a fixed set of
 *        supplier types:
 *
 *          providers[]   ordered array; the order IS the overview card order.
 *                        Each entry has a stable `id` (also what bar.items /
 *                        saver.items reference), a `kind` (which supplier
 *                        type it is) and a user-editable display name.
 *
 *        The same kind may appear more than once, so two OpenCode
 *        subscriptions coexist with independent credentials and cache slots.
 */
#ifndef CCM_CONFIG_H
#define CCM_CONFIG_H

#include <stdbool.h>

/* ---- provider kinds (fixed, compile-time) ----------------------------- */
/* These are *types*, not instances: a kind is never stored in the config,
 * only referenced by an instance's `kind` field. */
#define CCM_SLUG_VOLCENGINE "volcengine"
#define CCM_SLUG_OPENCODE   "opencode"
#define CCM_SLUG_CODEX      "codex"
#define CCM_SLUG_DEEPSEEK   "deepseek"

enum {
    CCM_KIND_VOLCENGINE = 0,
    CCM_KIND_OPENCODE   = 1,
    CCM_KIND_CODEX      = 2,
    CCM_KIND_DEEPSEEK   = 3,
    CCM_KIND_COUNT      = 4
};

/* ---- provider instances (user-built, runtime) ------------------------- */
/* Upper bound on how many subscriptions the app supports. This is a storage
 * capacity (fixed-size arrays in the config, the query cache and the settings
 * page), not a count of anything: provider_count says how many are in use. */
#define CCM_PROVIDER_MAX 16
/* Longest instance id, including the NUL. Ids are derived from the kind slug
 * plus a numeric suffix ("opencode-2"), so this bounds the suffix width. */
#define CCM_ID_LEN 24

/* Screensavers may cover a subset of the attached displays; the list holds
 * device names ("\\.\DISPLAY1"), so it needs its own capacity. The name length
 * is a storage constraint, so it lives here rather than in the UI header. */
#define CCM_SAVER_MONITOR_MAX 8
#define CCM_MONITOR_NAME 32

/* How many provider rows the screensaver composition can draw. Independent
 * of CCM_PROVIDER_MAX: the layout is a fixed-height canvas, so it takes a
 * handful of blocks and says so on the settings page. */
#define CCM_SAVER_PLANN_MAX 8

typedef struct {
    /* ---- identity ---- */
    char *id;          /* stable primary key, e.g. "opencode", "opencode-2" */
    int   kind;        /* CCM_KIND_*: which supplier type this instance is */
    bool  enabled;     /* paused instances keep their card and credentials */
    char *name;        /* user-editable display name */
    /* ---- credentials (slot use depends on kind; unused slots stay "") ---- */
    char *ak;
    char *sk;
    char *project;
    char *api_key;
    char *auth_path;
    char *account_id;
} ccm_provider_cfg;

typedef struct {
    bool enabled;
    bool embed;                  /* reparent into the taskbar like
                                    TrafficMonitor (Shell_TrayWnd child) */
    bool system;
    bool metric_cpu;             /* per-metric switches for the system grid */
    bool metric_mem;
    bool metric_cuda;
    bool metric_vram;
    bool background;             /* draw the pill background; false = text
                                    floats directly on the taskbar */
    int  system_font_size;       /* 0 = auto (same as font_size) */
    int  system_refresh_seconds;
    int  opacity;                /* percent */
    int  refresh_seconds;
    char bg_color[16];
    char text_color[16];
    int  font_size;
    int  x;                      /* -1 = auto */
    int  y;                      /* -1 = auto */
    bool pos_set;                /* x/y present in config */
    /* Instance ids shown on the bar, in display order. */
    char *items[CCM_PROVIDER_MAX];
    int   item_count;
} ccm_bar_cfg;

/* ---- screensaver ------------------------------------------------------- */

/* Layout mode: which of the two information zones are drawn. */
enum {
    CCM_SAVER_MODE_FULL = 0,       /* left perf + right quota */
    CCM_SAVER_MODE_PERF_ONLY = 1,  /* performance zone only (centered) */
    CCM_SAVER_MODE_QUOTA_ONLY = 2  /* plan quota zone only (centered) */
};

/* Animation tier: 0 repaints on the 1s tick only, 1 eases values at ~15fps,
 * 2 adds the drifting glow. 0 is the power/OLED-friendly choice. */
enum {
    CCM_SAVER_MOTION_NONE = 0,
    CCM_SAVER_MOTION_SOFT = 1,
    CCM_SAVER_MOTION_RICH = 2
};

/* Visual style. PIXEL renders the whole frame at a reduced logical
 * resolution and upscales it nearest-neighbour, with chunky block bars and
 * hard edges; FLAT is the smooth gradient look. */
enum {
    CCM_SAVER_STYLE_PIXEL = 0,
    CCM_SAVER_STYLE_FLAT = 1
};

typedef struct {
    bool enabled;            /* idle-overlay switch (C mode) */
    int  idle_minutes;       /* overlay trigger delay; 0 = never auto-trigger */
    int  mode;               /* CCM_SAVER_MODE_* */
    /* Displays to cover, by device name ("\\.\DISPLAY1"). Empty means every
     * attached monitor; every covered monitor draws the SAME layout, so this
     * replaces the old per-monitor "secondary mode" idea. */
    char *monitors[CCM_SAVER_MONITOR_MAX];
    int   monitor_count;
    bool show_system;        /* draw the performance zone at all */
    bool metric_cpu;
    bool metric_mem;
    bool metric_cuda;
    bool metric_vram;
    /* Instance ids drawn in the quota zone, in display order. */
    char *items[CCM_PROVIDER_MAX];
    int   item_count;
    bool clock;              /* top-right clock + date */
    bool sparkline;          /* CPU history line */
    int  motion;             /* CCM_SAVER_MOTION_* */
    int  style;              /* CCM_SAVER_STYLE_* (pixel by default) */
    /* Deprecated: the timed anti-burn blank phase was removed — the overlay
     * now stays on screen continuously. Kept only so older config.json files
     * still load/save without losing data; no runtime code reads it. */
    int  blank_minutes;
    bool jitter;             /* slow layout micro-offset (anti-burn) */
    int  opacity;            /* percent; <100 lets the desktop show through */
    char bg[16];
    char text[16];
    char muted[16];
    char accent[16];
    int  font_scale;         /* percent, 60..200 */
    int  refresh_seconds;    /* provider re-query period while running */
    bool lock_on_exit;       /* LockWorkStation when the overlay dismisses */
} ccm_saver_cfg;

typedef struct {
    bool enabled;              /* battery page sampler on/off */
    int  refresh_seconds;      /* 15 / 30 / 90 while the page is visible */
    int  hidden_refresh_seconds; /* slow cadence while hidden in tray */
    bool tray_summary;
    bool autostart;
} ccm_battery_cfg;
typedef struct {
    int  refresh_minutes;
    bool background;
    char *proxy;
    /* Ordered instances: this array's order is the overview card order. */
    ccm_provider_cfg providers[CCM_PROVIDER_MAX];
    int  provider_count;
    ccm_bar_cfg bar;
    ccm_saver_cfg saver;
    ccm_battery_cfg battery;
} ccm_config;

/* Load result. A missing file yields defaults (CCM_CONFIG_LOAD_MISSING), which
 * is safe. An existing but unreadable/unparseable file yields defaults plus
 * CCM_CONFIG_LOAD_ERROR; in that state config_save() refuses to overwrite the
 * original so a later ordinary save cannot destroy the user's configuration. */
typedef enum {
    CCM_CONFIG_LOAD_OK = 0,
    CCM_CONFIG_LOAD_MISSING,
    CCM_CONFIG_LOAD_ERROR
} ccm_config_load_status;

/* Load with an explicit status. Returns a default config even on ERROR so the
 * app can start; check `status` and surface the problem to the user. */
ccm_config *config_load_ex(ccm_config_load_status *status);
/* Compatibility wrapper (no status out-param). */
ccm_config *config_load(void);

/* Save: encrypt sensitive fields into an isolated copy, atomic tmp+rename.
 * The in-memory cfg stays plaintext. Returns false -- without writing -- if a
 * secret could not be encrypted (never persist plaintext) or if the last load
 * found a corrupt config file (never overwrite it). */
bool config_save(ccm_config *cfg);

void config_free(ccm_config *cfg);

/* ---- provider instance lookup / mutation ------------------------------ */

/* Instance index by id, or -1. */
int config_provider_index(const ccm_config *cfg, const char *id);
/* Instance id by index, or NULL when out of range. */
const char *config_provider_id(const ccm_config *cfg, int index);
/* Mutable instance by id, or NULL. */
ccm_provider_cfg *config_provider_by_id(ccm_config *cfg, const char *id);

/* Append an instance of `kind`. `name` may be NULL to use the kind's default
 * name; a duplicate name gets a " 2"/" 3" suffix. The id is derived from the
 * kind slug and made unique the same way. Returns the new index, or -1 when
 * the list is full or out of memory. */
int config_provider_add(ccm_config *cfg, int kind, const char *name);

/* Remove an instance and drop every bar.items / saver.items reference to it.
 * Returns false when the id is unknown. */
bool config_provider_remove(ccm_config *cfg, const char *id);

/* Move an instance within the array. delta: -1 up, +1 down, -99 to top.
 * Returns false when the id is unknown or the move is a no-op. */
bool config_provider_move(ccm_config *cfg, const char *id, int delta);

/* Deep copy of one provider config (all strings duplicated; NULL on OOM).
 * Used to hand background worker threads a stable snapshot, isolated from
 * UI-thread mutations (settings apply / reorder). */
ccm_provider_cfg *config_provider_clone(const ccm_provider_cfg *p);

/* Release a clone returned by config_provider_clone. */
void config_provider_free(ccm_provider_cfg *p);

#endif /* CCM_CONFIG_H */
