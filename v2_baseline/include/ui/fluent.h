/**
 * @file fluent.h
 * @brief Win11 Fluent self-drawn control library for CCMonitor.
 *
 * Replaces the classic USER32 controls (STATIC / EDIT / COMBOBOX /
 * BS_AUTOCHECKBOX) with owner-drawn equivalents so that the whole
 * surface speaks one visual language: a 6px field radius, three-state
 * borders, an accent focus ring, #E8F2FB selection and a shared type
 * ladder.
 *
 * Every control is a drop-in replacement. Text travels through the
 * system window text (WM_GETTEXT / WM_SETTEXT), the check box answers
 * BM_GETCHECK / BM_SETCHECK and the combo answers CB_ADDSTRING /
 * CB_GETCURSEL / CB_SETCURSEL, so the existing apply-and-refresh
 * pipeline needs no changes at all.
 *
 * The controls keep the accessibility guarantees the system controls
 * used to provide for free: WS_TABSTOP keyboard navigation, a drawn
 * focus ring, WM_GETDLGCODE routing for IsDialogMessageW, and a
 * minimal MSAA surface via WM_GETOBJECT.
 */
#ifndef CCM_UI_FLUENT_H
#define CCM_UI_FLUENT_H

#include <windows.h>
#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Text roles: index into the shared colour ramp. */
enum {
    FL_ROLE_PRIMARY   = 0,  /* #1B1B1F  body and control text      */
    FL_ROLE_SECONDARY = 1,  /* #616166  supporting text            */
    FL_ROLE_MUTED     = 2,  /* #8A8A90  hints and placeholders     */
    FL_ROLE_DISABLED  = 3   /* #BDBDC4  disabled text              */
};

/* Type ladder steps, in logical pixels at 96 DPI. */
enum {
    FL_PX_10 = 0,  /* badges, micro labels    */
    FL_PX_11,      /* field labels            */
    FL_PX_12,      /* body / control text     */
    FL_PX_13,      /* emphasized body         */
    FL_PX_14,      /* card and section titles */
    FL_PX_COUNT
};

/* Register the window classes. Idempotent; also called lazily by the
 * factories, so an explicit call from main() is belt-and-braces. */
bool fluent_init(HINSTANCE inst);
void fluent_shutdown(void);

/* Rebuild the font ladder on WM_DPICHANGED. No-op when unchanged. */
void fluent_set_dpi(int dpi);

/* Cached HFONT for a ladder step. Owned by the library; do not delete. */
HFONT fluent_font(int step, bool bold);

/* ---- factories ----------------------------------------------------
 * `id` is the control id. Changes are reported to the parent as
 * WM_COMMAND with EN_CHANGE / CBN_SELCHANGE / BN_CLICKED, exactly as
 * the system controls did. All return NULL on failure.
 */
HWND fluent_label(HWND parent, HINSTANCE inst, const wchar_t *text,
                  int x, int y, int w, int h,
                  int role, bool bold, bool right_align);

HWND fluent_edit(HWND parent, HINSTANCE inst, int id, const wchar_t *text,
                 int x, int y, int w, int h,
                 bool password, const wchar_t *placeholder);

HWND fluent_combo(HWND parent, HINSTANCE inst, int id,
                  int x, int y, int w, int h);

HWND fluent_check(HWND parent, HINSTANCE inst, int id, const wchar_t *text,
                  int x, int y, int w, int h);

/* Physical width a check box needs to show `label` without clipping it:
 * box edge + gap + caption advance + breathing room. Callers use it to lay
 * captions out in columns that survive a resize. */
int fluent_check_width_px(const wchar_t *label);

#ifdef __cplusplus
}
#endif

#endif /* CCM_UI_FLUENT_H */
