/**
 * @file dpi.h
 * @brief Per-monitor DPI layout scale for the Win32 UI.
 *
 * The whole layout is authored in logical pixels against the 720x660
 * design mock, so every geometry constant is wrapped in UIP() and every
 * font size in UIPF(). The process is PerMonitorV2 aware (see the
 * manifest), which means Win32 coordinates are *physical* pixels and the
 * mapping changes while the app runs: dragging the window to a display
 * with a different scale factor re-sends WM_DPICHANGED.
 *
 * The value here is therefore the DPI of the monitor the main window is
 * on — everything laid out through UIP() is a child of it. On
 * WM_DPICHANGED the window calls ui_dpi_refresh(), which re-reads the
 * DPI from the window itself and becomes the value the whole layout uses
 * until the next move.
 */
#ifndef CCM_UI_DPI_H
#define CCM_UI_DPI_H

#include <windows.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Current layout DPI, never below 96. Resolved on first use. */
int  ui_dpi(void);

/* Override, e.g. from a WM_DPICHANGED handler. */
void ui_dpi_set(int dpi);

/* Re-read the DPI of the monitor `hwnd` is on and make it current.
 * Returns the new value. */
int  ui_dpi_refresh(HWND hwnd);

/* DPI of an arbitrary window's monitor (NULL = primary display), without
 * touching the current layout scale. */
int  ui_dpi_of(HWND hwnd);

/* logical -> physical, and back (using the current layout DPI). */
int  ui_px(int logical);
int  ui_unpx(int device);

/* logical -> physical, and back, for an explicit DPI. */
int  ui_px_for(int logical, int dpi);

#define UIP(v)  ui_px(v)
#define UID(v)  ui_unpx(v)
/* Float form, for the GDI+ font sizes in cards.c and the live previews. */
#define UIPF(v) ((float)(v) * (float)ui_dpi() / 96.0f)
#define UIPF_FOR(v, dpi) ((float)(v) * (float)(dpi) / 96.0f)

#ifdef __cplusplus
}
#endif

#endif /* CCM_UI_DPI_H */
