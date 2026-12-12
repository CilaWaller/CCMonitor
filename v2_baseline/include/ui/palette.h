/**
 * @file palette.h
 * @brief The single colour table for every surface in the app.
 *
 * There used to be two tables (cards_int.h for the light main window,
 * bar_int.h for the dark taskbar strip) plus two copy-pasted
 * "segment colour on a dark background" switch functions in cards.c and
 * settings_bar.c. They drifted: the settings preview painted the light-surface
 * inks on a dark strip, and a colour change landed in one table and missed the
 * other. Everything now reads from here.
 *
 * Two ink families, because the same semantic colour needs a different value
 * per surface:
 *   COL_*      ink for light surfaces (main window, settings cards, previews'
 *              light chrome) -- WCAG-tuned against white/#F5F7FA.
 *   BAR_INK_*  ink for the taskbar strip and the floating pill (dark surface),
 *              and what the real bar render paints.
 */
#ifndef CCM_UI_PALETTE_H
#define CCM_UI_PALETTE_H

#include "ui/gdiutil.h"
#include "query.h"   /* ccm_seg_color */

/* ---- light surfaces: chrome -------------------------------------------- */

#define COL_WINDOW_BG       ARGB_MAKE(255, 245, 247, 250)
#define COL_WINDOW_BG_FADE  ARGB_MAKE(0, 245, 247, 250)  /* COL_WINDOW_BG at
                        * alpha 0: ramp end of the page-head mask fade */
#define COL_NAV_BG          ARGB_MAKE(255, 250, 251, 253)
#define COL_CARD_BG         ARGB_MAKE(255, 255, 255, 255)
#define COL_CARD_BORDER     ARGB_MAKE(255, 226, 231, 237)
#define COL_GHOST           ARGB_MAKE(255, 246, 246, 248)
#define COL_TRACK           ARGB_MAKE(255, 236, 236, 240)
#define COL_ROW_HOVER       ARGB_MAKE(255, 236, 236, 240)
#define COL_DISABLED        ARGB_MAKE(255, 201, 201, 209)

/* ---- light surfaces: text ------------------------------------------------- */

#define COL_TEXT_DARK       ARGB_MAKE(255, 28, 28, 33)
#define COL_TEXT_SUB        ARGB_MAKE(255, 95, 95, 107)
#define COL_MUTED           ARGB_MAKE(255, 105, 116, 130)
#define COL_NAV_ICON        ARGB_MAKE(255, 110, 110, 120)
#define COL_TB_TEXT         ARGB_MAKE(255, 61, 61, 69)

/* ---- light surfaces: accent ---------------------------------------------- */

#define COL_ACCENT          ARGB_MAKE(255, 15, 108, 189)
#define COL_ACCENT_HOVER    ARGB_MAKE(255, 13, 97, 170)  /* one step darker */
#define COL_ACCENT_SOFT     ARGB_MAKE(255, 232, 242, 251)
#define COL_ACCENT_DOWN     ARGB_MAKE(255, 219, 236, 250)

/* ---- light surfaces: semantic status ------------------------------------- */

#define COL_GREEN           ARGB_MAKE(255, 15, 123, 15)
#define COL_ORANGE          ARGB_MAKE(255, 239, 166, 48)
#define COL_ORANGE_TXT      ARGB_MAKE(255, 168, 91, 0)   /* readable amber text */
#define COL_RED             ARGB_MAKE(255, 196, 43, 28)

#define COL_BADGE_GREEN     ARGB_MAKE(255, 220, 252, 231)
#define COL_BADGE_AMBER     ARGB_MAKE(255, 254, 243, 199)
#define COL_BADGE_RED       ARGB_MAKE(255, 254, 226, 226)
#define COL_BADGE_RED_HOVER ARGB_MAKE(255, 250, 208, 208)  /* one step darker */
#define COL_BADGE_GRAY      ARGB_MAKE(255, 236, 236, 240)

/* ---- dark surfaces: taskbar strip / floating pill ------------------------ */

#define COL_BAR_DARK        ARGB_MAKE(255, 27, 27, 31)   /* faux taskbar */

#define BAR_INK_WHITE       ARGB_MAKE(255, 255, 255, 255)
#define BAR_INK_MUTED       ARGB_MAKE(255, 210, 210, 210)
#define BAR_INK_NONE        ARGB_MAKE(255, 142, 142, 152)  /* "—" / no data */
#define BAR_INK_GREEN       ARGB_MAKE(255,  94, 234, 118)
#define BAR_INK_AMBER       ARGB_MAKE(255, 255, 207, 102)
#define BAR_INK_RED         ARGB_MAKE(255, 255, 116, 116)
#define BAR_INK_BLUE        ARGB_MAKE(255, 130, 188, 255)

/* ---- shared lookups ---------------------------------------------------- */

/* Segment ink for a light surface (cards, settings rows). */
static inline ARGB pal_seg_ink(ccm_seg_color c)
{
    switch (c) {
    case CCM_SEG_GREEN:  return COL_GREEN;
    case CCM_SEG_ORANGE: return COL_ORANGE;
    case CCM_SEG_RED:    return COL_RED;
    case CCM_SEG_BLUE:   return COL_ACCENT;
    default:             return COL_MUTED;
    }
}

/* Segment ink for a dark surface: what bar_render.c actually paints, and
 * therefore what both previews must paint too. */
static inline ARGB pal_seg_on_dark(ccm_seg_color c)
{
    switch (c) {
    case CCM_SEG_GREEN:  return BAR_INK_GREEN;
    case CCM_SEG_ORANGE: return BAR_INK_AMBER;
    case CCM_SEG_RED:    return BAR_INK_RED;
    case CCM_SEG_BLUE:   return BAR_INK_BLUE;
    default:             return BAR_INK_MUTED;
    }
}

#endif /* CCM_UI_PALETTE_H */
