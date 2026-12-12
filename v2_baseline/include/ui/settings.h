/**
 * @file settings.h
 * @brief Embedded settings pages shown inside the main window's content
 *        area (no popup dialog), one per left-navigation entry below
 *        "总览": providers (credentials + connection tests), the floating
 *        bar (appearance + display items + live preview), the screensaver
 *        (trigger + style + content + layout preview) and global settings.
 *        The pages are WS_EX_CONTROLPARENT children; the main window shows
 *        one via settings_show_page(). Save persists via config_save();
 *        provider secrets are only written when the user enters a new
 *        (non-masked, non-empty) value.
 */
#ifndef CCM_UI_SETTINGS_H
#define CCM_UI_SETTINGS_H

#include <windows.h>
#include <stdbool.h>

#include "config.h"

/* Page selection for settings_show_page(). One entry per left-navigation
 * entry below the overview: the screensaver is a navigation page of its own
 * (a sibling of the floating bar), so it is not a settings sub-tab.
 *
 * SETTINGS_PAGE_PROVIDERS has no navigation entry of its own any more: it is
 * the per-card settings panel the overview opens (see
 * settings_open_provider_editor), and it covers the content area while open. */
enum {
    SETTINGS_PAGE_HIDE      = -1,
    SETTINGS_PAGE_PROVIDERS = 0,  /* one instance's settings (overview panel) */
    SETTINGS_PAGE_BAR       = 1,  /* floating bar: preview + appearance */
    SETTINGS_PAGE_SAVER     = 2,  /* screensaver: trigger + content + preview */
    SETTINGS_PAGE_SETTINGS  = 3,  /* general settings + about */
    /* Appended, not inserted: the four existing page indices are baked into
     * the rebuild masks and the scroll tables. */
    SETTINGS_PAGE_VAULT     = 4,  /* password book */
    SETTINGS_PAGE_COUNT     = 5
};
typedef struct {
    void (*on_saved)(void);                 /* config changed -> refresh UI */
    /* Raise the screensaver overlay right now (deferred by the host so it
     * never runs inside a modal menu loop). */
    void (*on_preview)(void);
    /* Async connection test. snapshot reflects the page's current
     * values (freshly typed fields override the saved config, masked or
     * empty secrets keep the saved ones). on_test takes ownership of
     * snapshot and must release it with config_provider_free(). */
    void (*on_test)(const char *id, ccm_provider_cfg *snapshot);
    /* The provider list changed (added / removed / reordered). The host
     * persists the config and refreshes the overview, bar and screensaver. */
    void (*on_providers_changed)(void);
} settings_callbacks;

/* Heap-allocated async test result. The worker thread fills it and posts
 * (WM_APP_TEST_DONE, 0, (LPARAM)settings_test_msg*) to the main window,
 * which forwards it to settings_report_test on the UI thread.
 * The instance is identified by id, not by index: the list may be reordered
 * or edited while the test is in flight. */
typedef struct {
    char *id;     /* malloc'd UTF-8, the instance the result belongs to */
    char *msg;    /* malloc'd UTF-8 */
    bool ok;
} settings_test_msg;

/* Create the pages as children of `parent` (the main window), laid out
 * from (x,y) with the given size by settings_layout(). Pages start
 * hidden; the main window shows one via settings_show_page(). */
bool settings_create_pages(HINSTANCE inst, HWND parent,
                           ccm_config *cfg, settings_callbacks cbs);

/* Tear the pages down (main window destruction). */
void settings_destroy(void);

/* Reposition the pages inside the main window's content area. */
void settings_layout(int x, int y, int w, int h);

/* Rebuild every page at the current DPI. Control rects and card rectangles
 * are baked in physical pixels when the pages are built, so a per-monitor
 * DPI change (WM_DPICHANGED) has to rebuild them. */
void settings_on_dpi_changed(void);

/* Show one page, or SETTINGS_PAGE_HIDE to hide all. */
void settings_show_page(int page);

/* Open the per-instance settings panel with the "add provider" draft card
 * already showing (the overview's "+ 添加供应商" button). */
void settings_begin_add_provider(void);

/* The overview's [自动查找] button: probe this machine for a Codex/ChatGPT
 * login (see vault_probe.h) and open the add-provider dialog prefilled with
 * it. Read-only until the user presses 保存; a miss only shows a message. */
void settings_probe_local(void);

/* Open the per-instance settings panel for instance `idx` (the overview's
 * [设置] pill). This is not a nav page: it covers the content area and its
 * "取消" returns to the overview. */
void settings_open_provider_editor(int idx);

/* Leave that per-card panel without saving. The panel is a transient mode
 * rather than a section, so it must not survive a nav click: the shell calls
 * this whenever the left nav moves anywhere. */
void settings_end_editor(void);

/* Delete instance `idx` (the overview's [删除] pill), after confirmation. */
void settings_delete_provider(int idx);

/* The currently visible page window, or NULL (for the message loop's
 * IsDialogMessageW keyboard routing). */
HWND settings_active_page(void);

/* Report an async connection-test result. MUST be called on the UI thread
 * (e.g. from the main window's CCM_WM_APP_TEST_DONE handler). Takes no
 * ownership of m. */
void settings_report_test(const settings_test_msg *m);

/* Report the result of an automatic WebDAV backup (CCM_WM_APP_BACKUP_DONE).
 * UI thread only; `err` is the short ASCII token from backup_run, or NULL on
 * success. Reloads backup.json so the card's timestamps are the ones the
 * worker just wrote. */
void settings_backup_note_auto(bool ok, const char *err);

/* Free a settings_test_msg including its strings. */
void settings_test_msg_free(settings_test_msg *m);

#endif /* CCM_UI_SETTINGS_H */
