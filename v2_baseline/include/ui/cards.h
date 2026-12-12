/**
 * @file cards.h
 * @brief Main window shell: a 40px title bar (app icon + wordmark + window
 *        controls) over a Win11-settings-style body — a 208px left navigation
 *        (总览 / 供应商 / 悬浮条 / 屏保 / 设置) plus the content area,
 *        which hosts the quota overview cards and the embedded settings pages
 *        owned by settings.c (no popup dialogs).
 */
#ifndef CCM_UI_CARDS_H
#define CCM_UI_CARDS_H

#include <windows.h>
#include <stdbool.h>

#include "config.h"

/* Title bar height (app icon + wordmark + window controls). */
#define CARDS_TITLE_H 40
/* Left navigation width (page list). */
#define CARDS_NAV_W 208

/* Default window size, in logical px. The reference mock shows the windowed
 * state as 720x660, but the settings pages inside are laid out against the
 * mock's 1120x692 maximised state — at 720 they wrap almost every row. This
 * sits between the two: the multi-column rows come back without going full
 * screen. */
#define CARDS_DEF_W 960
#define CARDS_DEF_H 700

/* Pages toggled by the left navigation.
 *
 * The overview now doubles as the provider page: it keeps its compact quota
 * cards and adds the three provider actions (add / per-card settings /
 * per-card delete) directly on those cards, so there is no separate
 * "providers" entry to keep in sync with it. */
enum {
    CARDS_PAGE_OVERVIEW = 0,   /* quota cards + add / settings / delete */
    CARDS_PAGE_VAULT = 1,      /* password book: API / Clash / accounts */
    CARDS_PAGE_BAR = 2,        /* floating bar: preview, appearance, content */
    CARDS_PAGE_SAVER = 3,      /* screensaver: trigger, content, preview */
    CARDS_PAGE_SETTINGS = 4,   /* general settings + about */
    CARDS_PAGE_BATTERY = 5,    /* peripheral battery cards */
    CARDS_PAGE_COUNT = 6
};

typedef struct {
    void (*on_open_settings)(void);
    void (*on_refresh_all)(void);   /* explicit user action: bypass cache */
    /* Periodic auto-refresh: re-query only stale entries. Separate from
     * on_refresh_all so a background tick does not spend platform quota on
     * data the cache already holds. NULL falls back to on_refresh_all. */
    void (*on_refresh_all_soft)(void);
    void (*on_refresh_one)(const char *id);
    void (*on_toggle_bar)(void);
    void (*on_quit)(void);
    void (*on_reorder)(const char *id, int delta); /* -1 up, +1 down, -99 top */
    /* Overview: the page-head "+ 添加供应商" button (or the empty state's CTA).
     * Opens the add-provider draft. */
    void (*on_add_provider)(void);
    /* Overview: a card's [设置] pill — open that instance's editor. */
    void (*on_provider_settings)(int idx);
    /* Overview: a card's [删除] pill — remove that instance (after confirm). */
    void (*on_provider_delete)(int idx);
    /* Overview: a card's status light — pause / resume that instance. The
     * shell owns the config write; this only asks for the flip. */
    void (*on_provider_toggle)(int idx);
} cards_callbacks;

bool cards_create(HINSTANCE inst, ccm_config *cfg, cards_callbacks cbs);
void cards_destroy(void);
HWND cards_hwnd(void);
void cards_show(void);

/* Reset the overview scroll to the top (after adding/removing a provider). */
void cards_overview_scroll_home(void);

/* Open the providers page's "add" draft card. Called from the overview's
 * empty state; the page itself owns the draft state. */
void cards_begin_add_provider(void);

/* Switch the content area (overview cards / one embedded settings page). */
void cards_switch_page(int page);

/* Repaint the navigation after an external state change (e.g. the
 * floating-bar toggle highlight on the overview button). */
void cards_refresh_toolbar(void);

/* Re-run the shell layout against the current client rect. WM_SIZE does this
 * on its own, but the embedded settings pages appear after the main window is
 * created, so the caller must re-run it once they exist. */
void cards_relayout(void);

/* Repaint request (WM_APP_QUERY_DONE). */
void cards_request_redraw(void);

/* Auto-refresh: (re)arm the periodic all-provider query timer on the cards
 * window; minutes <= 0 stops it. */
void cards_set_auto_refresh(int minutes);

#endif /* CCM_UI_CARDS_H */
