/**
 * @file bar.h
 * @brief Taskbar overlay floating bar (WS_EX_LAYERED, GDI+ self-drawn).
 */
#ifndef CCM_UI_BAR_H
#define CCM_UI_BAR_H

#include <windows.h>
#include <stdbool.h>

#include "sysmon.h"
#include "config.h"
#include "ui/gdiutil.h"   /* ARGB */

typedef struct {
    void (*on_open_main)(void);
    void (*on_refresh)(void);
    void (*on_quit)(void);
} bar_callbacks;

bool bar_create(HINSTANCE inst, ccm_config *cfg, bar_callbacks cbs);
void bar_destroy(void);

/* Ensure the bar window exists when enabled (UI-thread recovery helper).
 * No-op/false on worker threads or when disabled/user-closed. */
bool bar_ensure_window(void);

/* Request a redraw (coalesced); called on WM_APP_QUERY_DONE / SYS_TICK. */
void bar_request_redraw(void);

/* Recover the strip after explorer restarted (TaskbarCreated).
 *
 * An embedded strip is a child of Shell_TrayWnd, so explorer's restart takes
 * the bar window down with it; the bar's own window procedure can never
 * receive TaskbarCreated afterwards. The main window owns the recovery path
 * and calls this from its own TaskbarCreated handler. */
void bar_recover_after_explorer(void);

/* Toggle visibility per cfg->bar.enabled; applies immediately. */
void bar_apply_enabled(void);

/* Push fresh system stats (sampler thread -> UI). */
void bar_set_sys_stats(ccm_sys_stats s);

/* Snapshot of the latest system stats for previews (settings page).
 * Returns false before the first sampler tick. */
bool bar_get_sys_stats(ccm_sys_stats *out);

/* WYSIWYG inputs for the two bar previews (settings page + overview mini
 * strip). Both previews and the real render() read the strip's look through
 * this, so a preview cannot drift from the actual bar (the preview used to
 * hard-code a dark strip, white names and font 12 regardless of bg_color,
 * text_color, opacity and font_size). */
typedef struct {
    bool  capsule;        /* bar.background: draw the pill background */
    ARGB  capsule_ink;    /* bar.bg_color, full alpha */
    int   capsule_alpha;  /* bar.opacity, 30..100 percent */
    ARGB  text_ink;       /* bar.text_color */
    float font_scale;     /* bar.font_size / 14.0; 1.0 == the default size */
} bar_preview_style;

/* Fill `out` from the live config (bar defaults when it is not loaded yet). */
void bar_preview_style_get(bar_preview_style *out);

/* Compose `over` on `under` at `alpha_pct` (0..100). Lets a preview show what
 * bar.opacity does to a real layered/alpha-blended pill. */
ARGB bar_blend_argb(ARGB under, ARGB over, int alpha_pct);

#endif /* CCM_UI_BAR_H */
