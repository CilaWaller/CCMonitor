#include "config.h"
#include "crypto.h"
#include "json.h"
#include "ccm_util.h"
#include "log.h"

#include "providers/provider.h"

#include <windows.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ---- small helpers ---------------------------------------------------- */

static char *dup_or_empty(const char *s)
{
    return ccm_strdup(s ? s : "");
}

static int clamp_int(int value, int minimum, int maximum)
{
    if (value < minimum) return minimum;
    if (value > maximum) return maximum;
    return value;
}

/* Copy a UTF-8 string into a fixed buffer, always NUL-terminated. */
static void copy_fixed(char *dst, size_t dst_sz, const char *src)
{
    if (!dst || !dst_sz) return;
    if (src) {
        strncpy(dst, src, dst_sz - 1);
        dst[dst_sz - 1] = '\0';
    } else {
        dst[0] = '\0';
    }
}

/* ---- instance lookup ------------------------------------------------- */

int config_provider_index(const ccm_config *cfg, const char *id)
{
    int i;
    if (!cfg || !id || !*id) return -1;
    for (i = 0; i < cfg->provider_count; ++i)
        if (cfg->providers[i].id && strcmp(cfg->providers[i].id, id) == 0)
            return i;
    return -1;
}

const char *config_provider_id(const ccm_config *cfg, int index)
{
    if (!cfg || index < 0 || index >= cfg->provider_count) return NULL;
    return cfg->providers[index].id;
}

ccm_provider_cfg *config_provider_by_id(ccm_config *cfg, const char *id)
{
    int idx = config_provider_index(cfg, id);
    return idx >= 0 ? &cfg->providers[idx] : NULL;
}

/* ---- one instance ----------------------------------------------------- */

static void provider_free_fields(ccm_provider_cfg *p)
{
    free(p->id);
    free(p->name);
    free(p->ak);
    free(p->sk);
    free(p->project);
    free(p->api_key);
    free(p->auth_path);
    free(p->account_id);
    memset(p, 0, sizeof(*p));
}

/* Reset `p` to an empty instance of `kind` with empty credential strings.
 * Returns false on OOM (the caller then drops the instance). */
static bool provider_init(ccm_provider_cfg *p, int kind, const char *id,
                          const char *name)
{
    memset(p, 0, sizeof(*p));
    p->kind = kind;
    p->enabled = true;
    p->id = dup_or_empty(id);
    p->name = dup_or_empty(name);
    p->ak = dup_or_empty("");
    p->sk = dup_or_empty("");
    /* 火山's V4 signature needs a project name; "default" matches the
     * platform's own default so a fresh instance can be tested immediately. */
    p->project = dup_or_empty(kind == CCM_KIND_VOLCENGINE ? "default" : "");
    p->api_key = dup_or_empty("");
    p->auth_path = dup_or_empty("");
    p->account_id = dup_or_empty("");
    if (!p->id || !p->name || !p->ak || !p->sk || !p->project ||
        !p->api_key || !p->auth_path || !p->account_id) {
        provider_free_fields(p);
        return false;
    }
    return true;
}

ccm_provider_cfg *config_provider_clone(const ccm_provider_cfg *p)
{
    ccm_provider_cfg *c;
    if (!p) return NULL;
    c = (ccm_provider_cfg *)calloc(1, sizeof(*c));
    if (!c) return NULL;
    c->kind = p->kind;
    c->enabled = p->enabled;
    c->id = ccm_strdup(p->id ? p->id : "");
    c->name = ccm_strdup(p->name ? p->name : "");
    c->ak = ccm_strdup(p->ak ? p->ak : "");
    c->sk = ccm_strdup(p->sk ? p->sk : "");
    c->project = ccm_strdup(p->project ? p->project : "");
    c->api_key = ccm_strdup(p->api_key ? p->api_key : "");
    c->auth_path = ccm_strdup(p->auth_path ? p->auth_path : "");
    c->account_id = ccm_strdup(p->account_id ? p->account_id : "");
    if (!c->id || !c->name || !c->ak || !c->sk || !c->project ||
        !c->api_key || !c->auth_path || !c->account_id) {
        config_provider_free(c);
        return NULL;
    }
    return c;
}

void config_provider_free(ccm_provider_cfg *p)
{
    if (!p) return;
    provider_free_fields(p);
    free(p);
}

/* ---- add / remove / move --------------------------------------------- */

/* Is `candidate` already an id in the list? */
static bool id_taken(const ccm_config *cfg, const char *candidate)
{
    return config_provider_index(cfg, candidate) >= 0;
}

static bool name_taken(const ccm_config *cfg, const char *candidate)
{
    int i;
    for (i = 0; i < cfg->provider_count; ++i)
        if (cfg->providers[i].name &&
            strcmp(cfg->providers[i].name, candidate) == 0)
            return true;
    return false;
}

/* Build "slug", "slug-2", "slug-3", ... until unique. */
static void unique_id(const ccm_config *cfg, int kind, char *out, size_t out_sz)
{
    const ccm_provider_kind *k = provider_kind(kind);
    const char *slug = k ? k->slug : "provider";
    int n;
    snprintf(out, out_sz, "%s", slug);
    if (!id_taken(cfg, out)) return;
    for (n = 2; n < 1000; ++n) {
        snprintf(out, out_sz, "%s-%d", slug, n);
        if (!id_taken(cfg, out)) return;
    }
    /* 1000 instances of one kind is far past CCM_PROVIDER_MAX; fall through
     * with the last candidate and let the caller's capacity check refuse. */
}

/* Build "name", "name 2", "name 3", ... until unique. */
static void unique_name(const ccm_config *cfg, const char *want,
                        char *out, size_t out_sz)
{
    int n;
    snprintf(out, out_sz, "%s", want);
    if (!name_taken(cfg, out)) return;
    for (n = 2; n < 1000; ++n) {
        snprintf(out, out_sz, "%s %d", want, n);
        if (!name_taken(cfg, out)) return;
    }
}

int config_provider_add(ccm_config *cfg, int kind, const char *name)
{
    const ccm_provider_kind *k = provider_kind(kind);
    ccm_provider_cfg *slot;
    char id[CCM_ID_LEN];
    char unique[128];
    const char *wanted;
    int idx;

    if (!cfg || !k) return -1;
    if (cfg->provider_count >= CCM_PROVIDER_MAX) return -1;

    wanted = (name && *name) ? name : k->default_name;
    unique_id(cfg, kind, id, sizeof(id));
    unique_name(cfg, wanted, unique, sizeof(unique));

    idx = cfg->provider_count;
    slot = &cfg->providers[idx];
    if (!provider_init(slot, kind, id, unique)) return -1;
    cfg->provider_count = idx + 1;
    return idx;
}

/* Drop every reference to `id` from a bar/saver item list. */
static void items_forget(char **items, int *count, const char *id)
{
    int i, kept = 0;
    for (i = 0; i < *count; ++i) {
        if (strcmp(items[i], id) == 0) {
            free(items[i]);
            continue;
        }
        items[kept++] = items[i];
    }
    for (i = kept; i < *count; ++i) items[i] = NULL;
    *count = kept;
}

bool config_provider_remove(ccm_config *cfg, const char *id)
{
    int idx, i;
    if (!cfg || !id) return false;
    idx = config_provider_index(cfg, id);
    if (idx < 0) return false;

    /* References first: they point at the id we are about to destroy. */
    items_forget(cfg->bar.items, &cfg->bar.item_count, id);
    items_forget(cfg->saver.items, &cfg->saver.item_count, id);

    provider_free_fields(&cfg->providers[idx]);
    /* Close the gap in the ordered array (order == card order, so a hole
     * would silently reshuffle nothing and leak the tail slot). */
    for (i = idx; i + 1 < cfg->provider_count; ++i)
        cfg->providers[i] = cfg->providers[i + 1];
    if (cfg->provider_count > 0) {
        memset(&cfg->providers[cfg->provider_count - 1], 0,
               sizeof(cfg->providers[0]));
        cfg->provider_count--;
    }
    return true;
}

bool config_provider_move(ccm_config *cfg, const char *id, int delta)
{
    int from, to;
    ccm_provider_cfg tmp;
    if (!cfg || !id) return false;
    from = config_provider_index(cfg, id);
    if (from < 0) return false;

    if (delta == -99) {
        to = 0;
    } else {
        to = from + delta;
        if (to < 0 || to >= cfg->provider_count) return false;
    }
    if (to == from) return false;

    tmp = cfg->providers[from];
    if (to < from) {
        memmove(&cfg->providers[to + 1], &cfg->providers[to],
                (size_t)(from - to) * sizeof(cfg->providers[0]));
    } else {
        memmove(&cfg->providers[from], &cfg->providers[from + 1],
                (size_t)(to - from) * sizeof(cfg->providers[0]));
    }
    cfg->providers[to] = tmp;
    return true;
}

/* ---- defaults --------------------------------------------------------- */

/* Config is user-editable.  Keep persisted numeric values within the same
 * operational ranges as the settings UI before they reach timers/layout. */
static void sanitize_config(ccm_config *cfg)
{
    int i;
    cfg->refresh_minutes = clamp_int(cfg->refresh_minutes, 0, 10080);
    cfg->bar.opacity = clamp_int(cfg->bar.opacity, 30, 100);
    cfg->bar.font_size = clamp_int(cfg->bar.font_size, 8, 28);
    cfg->bar.system_font_size = clamp_int(cfg->bar.system_font_size, 0, 28);
    cfg->bar.system_refresh_seconds =
        clamp_int(cfg->bar.system_refresh_seconds, 1, 3600);
    cfg->bar.refresh_seconds = clamp_int(cfg->bar.refresh_seconds, 1, 3600);

    cfg->saver.idle_minutes = clamp_int(cfg->saver.idle_minutes, 0, 999);
    cfg->saver.mode = clamp_int(cfg->saver.mode,
                                CCM_SAVER_MODE_FULL, CCM_SAVER_MODE_QUOTA_ONLY);
    cfg->saver.motion = clamp_int(cfg->saver.motion,
                                  CCM_SAVER_MOTION_NONE, CCM_SAVER_MOTION_RICH);
    cfg->saver.style = clamp_int(cfg->saver.style,
                                 CCM_SAVER_STYLE_PIXEL, CCM_SAVER_STYLE_FLAT);
    cfg->saver.blank_minutes = clamp_int(cfg->saver.blank_minutes, 0, 240);
    cfg->saver.opacity = clamp_int(cfg->saver.opacity, 20, 100);
    cfg->saver.font_scale = clamp_int(cfg->saver.font_scale, 60, 200);
    cfg->saver.refresh_seconds = clamp_int(cfg->saver.refresh_seconds, 5, 3600);

    if (cfg->battery.refresh_seconds != 15 && cfg->battery.refresh_seconds != 30 &&
        cfg->battery.refresh_seconds != 90) cfg->battery.refresh_seconds = 90;
    if (cfg->battery.hidden_refresh_seconds < 30 ||
        cfg->battery.hidden_refresh_seconds > 3600)
        cfg->battery.hidden_refresh_seconds = 300;

    for (i = 0; i < cfg->provider_count; ++i)
        if (cfg->providers[i].kind < 0 ||
            cfg->providers[i].kind >= CCM_KIND_COUNT)
            cfg->providers[i].kind = CCM_KIND_OPENCODE;
}

static void set_defaults(ccm_config *cfg)
{
    cfg->refresh_minutes = 5;
    cfg->battery.enabled = true;
    cfg->battery.refresh_seconds = 90;
    cfg->battery.hidden_refresh_seconds = 300;
    cfg->battery.tray_summary = false;
    cfg->battery.autostart = false;
    cfg->background = true;
    cfg->proxy = dup_or_empty("");
    /* A fresh install starts with an EMPTY provider list: the whole point of
     * this schema is that the user adds the subscriptions they actually have
     * (and may add the same kind twice). An upgraded config keeps its
     * providers - see migrate_legacy_providers(). */
    cfg->provider_count = 0;
    memset(cfg->providers, 0, sizeof(cfg->providers));

    cfg->bar.enabled = true;
    /* Embed into the taskbar by default (TrafficMonitor style): the text
     * is drawn directly on the taskbar, no separate floating pill. */
    cfg->bar.embed = true;
    cfg->bar.system = true;
    cfg->bar.metric_cpu = true;
    cfg->bar.metric_mem = true;
    cfg->bar.metric_cuda = true;
    cfg->bar.metric_vram = true;
    cfg->bar.background = false;
    cfg->bar.system_font_size = 0;
    cfg->bar.system_refresh_seconds = 3;
    cfg->bar.opacity = 92;
    cfg->bar.refresh_seconds = 30;
    strcpy(cfg->bar.bg_color, "#1f2328");
    /* Light ink on the dark pill: #000000 made the names ~1.2:1 against this
     * background (invisible). #e6e6e6 reads at ~13:1. */
    strcpy(cfg->bar.text_color, "#e6e6e6");
    cfg->bar.font_size = 18;   /* larger bold+outlined taskbar text */
    cfg->bar.pos_set = false;
    cfg->bar.x = -1;
    cfg->bar.y = -1;
    cfg->bar.item_count = 0;

    /* Screensaver: off by default so an upgraded config keeps the exact
     * behaviour the user had before (D7). */
    cfg->saver.enabled = false;
    cfg->saver.idle_minutes = 5;
    cfg->saver.mode = CCM_SAVER_MODE_FULL;
    /* Empty selection = cover every attached display. */
    cfg->saver.monitor_count = 0;
    cfg->saver.show_system = true;
    cfg->saver.metric_cpu = true;
    cfg->saver.metric_mem = true;
    cfg->saver.metric_cuda = true;
    cfg->saver.metric_vram = true;
    cfg->saver.clock = true;
    cfg->saver.sparkline = true;
    /* Flat is the accepted visual mock's look (anti-aliased type, pill
     * bars); PIXEL stays available as the retro variant. */
    cfg->saver.style = CCM_SAVER_STYLE_FLAT;
    cfg->saver.motion = CCM_SAVER_MOTION_SOFT;
    cfg->saver.blank_minutes = 0;   /* deprecated: blank phase removed */
    cfg->saver.jitter = true;
    cfg->saver.opacity = 100;
    /* Mock palette: near-black blue-grey canvas, GitHub-dark status tiers
     * (ok/warn/crit are fixed design constants in saver_theme.c) and a
     * steel-blue accent for the CPU history. */
    strcpy(cfg->saver.bg, "#101014");
    strcpy(cfg->saver.text, "#e8e8ec");
    strcpy(cfg->saver.muted, "#84848d");
    strcpy(cfg->saver.accent, "#4cb2ff");
    cfg->saver.font_scale = 100;
    cfg->saver.refresh_seconds = 60;
    cfg->saver.lock_on_exit = false;
    cfg->saver.item_count = 0;
}

/* ---- merge helpers ---------------------------------------------------- */

static void merge_str(char **dst, const json_t *j, int tok)
{
    char *v = json_str(j, tok);
    if (v) { free(*dst); *dst = v; }
}

/* Merge an instance-id array.
 *
 * The array *is* the user's selection and order, so ids that no longer exist
 * are dropped and nothing is backfilled: an empty array legitimately means
 * "show none". A missing key returns early, leaving defaults untouched. */
static void merge_id_list(char **out, int *out_count,
                          const ccm_config *cfg, const json_t *j, int arr_tok)
{
    int n, i, kept = 0;
    if (arr_tok < 0 || !json_is_arr(j, arr_tok)) return;
    n = json_arr_len(j, arr_tok);
    for (i = 0; i < n && kept < CCM_PROVIDER_MAX; ++i) {
        int et = json_arr_at(j, arr_tok, i);
        char *v = json_str(j, et);
        int k, dup = 0;
        if (!v) continue;
        if (config_provider_index(cfg, v) >= 0) {
            for (k = 0; k < kept; ++k)
                if (strcmp(out[k], v) == 0) { dup = 1; break; }
        } else {
            dup = 1;   /* unknown / already deleted instance */
        }
        if (dup) { free(v); continue; }
        free(out[kept]);
        out[kept] = v;
        kept++;
    }
    for (i = kept; i < *out_count; ++i) {
        free(out[i]);
        out[i] = NULL;
    }
    *out_count = kept;
}

/* Merge a display-device list. Unlike merge_id_list this validates against
 * nothing but length: device names are only known at runtime, and a saved
 * entry for a monitor that is currently unplugged must survive so plugging it
 * back in restores the user's selection. */
static void merge_monitor_list(char **out, int *out_count,
                               const json_t *j, int arr_tok)
{
    int n, i, kept = 0;
    if (arr_tok < 0 || !json_is_arr(j, arr_tok)) return;
    n = json_arr_len(j, arr_tok);
    for (i = 0; i < n && kept < CCM_SAVER_MONITOR_MAX; ++i) {
        int et = json_arr_at(j, arr_tok, i);
        char *v = json_str(j, et);
        size_t len;
        int k, dup = 0;
        if (!v) continue;
        len = strlen(v);
        if (len == 0 || len >= CCM_MONITOR_NAME) { free(v); continue; }
        for (k = 0; k < kept; ++k)
            if (strcmp(out[k], v) == 0) { dup = 1; break; }
        if (dup) { free(v); continue; }
        free(out[kept]);
        out[kept] = v;
        kept++;
    }
    for (i = kept; i < *out_count; ++i) {
        free(out[i]);
        out[i] = NULL;
    }
    *out_count = kept;
}

/* Read one instance object. `kind` is resolved by the caller (new schema) or
 * supplied (legacy schema, where the object key was the pid). */
static void merge_instance_fields(ccm_provider_cfg *p, const json_t *j,
                                  int pobj)
{
    int f;
    if (pobj < 0 || !json_is_obj(j, pobj)) return;
    for (f = CCM_F_AK; f < CCM_F_COUNT; ++f) {
        static const char *const keys[CCM_F_COUNT] = {
            "ak", "sk", "project", "api_key", "auth_path", "account_id"
        };
        int t = json_obj_get(j, pobj, keys[f]);
        if (t >= 0) {
            char *v = json_str(j, t);
            if (v) provider_set_field(p, f, v);
        }
    }
}

/* Merge the settings shared by every provider block (bar / saver). */
static void merge_bar(ccm_bar_cfg *bar, const json_t *j, int bar_tok,
                      const ccm_config *cfg)
{
    int t;
    if (bar_tok < 0 || !json_is_obj(j, bar_tok)) return;
    t = json_obj_get(j, bar_tok, "enabled");
    if (t >= 0) bar->enabled = json_bool(j, t, bar->enabled);
    t = json_obj_get(j, bar_tok, "embed");
    if (t >= 0) bar->embed = json_bool(j, t, bar->embed);
    t = json_obj_get(j, bar_tok, "system");
    if (t >= 0) bar->system = json_bool(j, t, bar->system);
    t = json_obj_get(j, bar_tok, "metric_cpu");
    if (t >= 0) bar->metric_cpu = json_bool(j, t, bar->metric_cpu);
    t = json_obj_get(j, bar_tok, "metric_mem");
    if (t >= 0) bar->metric_mem = json_bool(j, t, bar->metric_mem);
    t = json_obj_get(j, bar_tok, "metric_cuda");
    if (t >= 0) bar->metric_cuda = json_bool(j, t, bar->metric_cuda);
    t = json_obj_get(j, bar_tok, "metric_vram");
    if (t >= 0) bar->metric_vram = json_bool(j, t, bar->metric_vram);
    t = json_obj_get(j, bar_tok, "background");
    if (t >= 0) bar->background = json_bool(j, t, bar->background);
    t = json_obj_get(j, bar_tok, "system_font_size");
    if (t >= 0) bar->system_font_size = (int)json_int(j, t, bar->system_font_size);
    t = json_obj_get(j, bar_tok, "system_refresh_seconds");
    if (t >= 0) bar->system_refresh_seconds = (int)json_int(j, t, bar->system_refresh_seconds);
    t = json_obj_get(j, bar_tok, "opacity");
    if (t >= 0) bar->opacity = (int)json_int(j, t, bar->opacity);
    t = json_obj_get(j, bar_tok, "refresh_seconds");
    if (t >= 0) bar->refresh_seconds = (int)json_int(j, t, bar->refresh_seconds);
    t = json_obj_get(j, bar_tok, "font_size");
    if (t >= 0) bar->font_size = (int)json_int(j, t, bar->font_size);
    t = json_obj_get(j, bar_tok, "bg_color");
    if (t >= 0) { char *v = json_str(j, t); if (v) { copy_fixed(bar->bg_color, sizeof(bar->bg_color), v); free(v);} }
    t = json_obj_get(j, bar_tok, "text_color");
    if (t >= 0) { char *v = json_str(j, t); if (v) { copy_fixed(bar->text_color, sizeof(bar->text_color), v); free(v);} }
    {
        int tx = json_obj_get(j, bar_tok, "x");
        int ty = json_obj_get(j, bar_tok, "y");
        bool x_ok = false, y_ok = false;
        /* Serialization/parse symmetry: save_bar() writes x/y as a PAIR --
         * both numbers when pos_set, both null otherwise -- so parse only
         * counts the position as set when BOTH axes are numeric primitives.
         * A token that is present but not a number ("x": null, true/false,
         * a string) must not set pos_set: treating null as a position made
         * every save round-trip pin the bar at the workspace origin
         * (x=y=-1 clamped). */
        if (tx >= 0 && j->tok[tx].type == JSMN_PRIMITIVE &&
            j->src[j->tok[tx].start] != 'n' && j->src[j->tok[tx].start] != 't' &&
            j->src[j->tok[tx].start] != 'f') {
            bar->x = (int)json_int(j, tx, bar->x);
            x_ok = true;
        }
        if (ty >= 0 && j->tok[ty].type == JSMN_PRIMITIVE &&
            j->src[j->tok[ty].start] != 'n' && j->src[j->tok[ty].start] != 't' &&
            j->src[j->tok[ty].start] != 'f') {
            bar->y = (int)json_int(j, ty, bar->y);
            y_ok = true;
        }
        if (tx >= 0 || ty >= 0) {
            /* Coordinates mentioned but not a valid number pair: do not pin. */
            bar->pos_set = x_ok && y_ok;
        }
    }
    t = json_obj_get(j, bar_tok, "items");
    if (t >= 0) merge_id_list(bar->items, &bar->item_count, cfg, j, t);
}

/* Merge a "#rrggbb" string into a fixed colour buffer. */
static void merge_color(char *dst, size_t dst_sz, const json_t *j, int tok)
{
    char *v;
    if (tok < 0) return;
    v = json_str(j, tok);
    if (!v) return;
    copy_fixed(dst, dst_sz, v);
    free(v);
}

static void merge_saver(ccm_saver_cfg *sv, const json_t *j, int tok,
                        const ccm_config *cfg)
{
    int t;
    if (tok < 0 || !json_is_obj(j, tok)) return;
    t = json_obj_get(j, tok, "enabled");
    if (t >= 0) sv->enabled = json_bool(j, t, sv->enabled);
    t = json_obj_get(j, tok, "idle_minutes");
    if (t >= 0) sv->idle_minutes = (int)json_int(j, t, sv->idle_minutes);
    t = json_obj_get(j, tok, "mode");
    if (t >= 0) sv->mode = (int)json_int(j, t, sv->mode);
    t = json_obj_get(j, tok, "show_system");
    if (t >= 0) sv->show_system = json_bool(j, t, sv->show_system);
    t = json_obj_get(j, tok, "metric_cpu");
    if (t >= 0) sv->metric_cpu = json_bool(j, t, sv->metric_cpu);
    t = json_obj_get(j, tok, "metric_mem");
    if (t >= 0) sv->metric_mem = json_bool(j, t, sv->metric_mem);
    t = json_obj_get(j, tok, "metric_cuda");
    if (t >= 0) sv->metric_cuda = json_bool(j, t, sv->metric_cuda);
    t = json_obj_get(j, tok, "metric_vram");
    if (t >= 0) sv->metric_vram = json_bool(j, t, sv->metric_vram);
    t = json_obj_get(j, tok, "clock");
    if (t >= 0) sv->clock = json_bool(j, t, sv->clock);
    t = json_obj_get(j, tok, "sparkline");
    if (t >= 0) sv->sparkline = json_bool(j, t, sv->sparkline);
    t = json_obj_get(j, tok, "motion");
    if (t >= 0) sv->motion = (int)json_int(j, t, sv->motion);
    t = json_obj_get(j, tok, "style");
    if (t >= 0) sv->style = (int)json_int(j, t, sv->style);
    t = json_obj_get(j, tok, "blank_minutes");
    if (t >= 0) sv->blank_minutes = (int)json_int(j, t, sv->blank_minutes);
    t = json_obj_get(j, tok, "jitter");
    if (t >= 0) sv->jitter = json_bool(j, t, sv->jitter);
    t = json_obj_get(j, tok, "opacity");
    if (t >= 0) sv->opacity = (int)json_int(j, t, sv->opacity);
    t = json_obj_get(j, tok, "font_scale");
    if (t >= 0) sv->font_scale = (int)json_int(j, t, sv->font_scale);
    t = json_obj_get(j, tok, "refresh_seconds");
    if (t >= 0) sv->refresh_seconds = (int)json_int(j, t, sv->refresh_seconds);
    t = json_obj_get(j, tok, "lock_on_exit");
    if (t >= 0) sv->lock_on_exit = json_bool(j, t, sv->lock_on_exit);
    /* "preview" was a dead field (written, merged, never read). Files that
     * still carry it are simply ignored now. */
    merge_color(sv->bg, sizeof(sv->bg), j, json_obj_get(j, tok, "bg"));
    merge_color(sv->text, sizeof(sv->text), j, json_obj_get(j, tok, "text"));
    merge_color(sv->muted, sizeof(sv->muted), j, json_obj_get(j, tok, "muted"));
    merge_color(sv->accent, sizeof(sv->accent), j, json_obj_get(j, tok, "accent"));
    t = json_obj_get(j, tok, "items");
    if (t >= 0) merge_id_list(sv->items, &sv->item_count, cfg, j, t);
    t = json_obj_get(j, tok, "monitors");
    if (t >= 0) merge_monitor_list(sv->monitors, &sv->monitor_count, j, t);
}

/* ---- providers: new array schema -------------------------------------- */

static bool load_instances(ccm_config *cfg, const json_t *j, int arr_tok)
{
    int n = json_arr_len(j, arr_tok);
    int i;
    if (n > CCM_PROVIDER_MAX) return false;
    for (i = 0; i < n && cfg->provider_count < CCM_PROVIDER_MAX; ++i) {
        int it = json_arr_at(j, arr_tok, i);
        int t;
        int kind;
        char *kind_str, *id, *name;
        ccm_provider_cfg *p;

        if (!json_is_obj(j, it)) return false;
        kind_str = json_str(j, json_obj_get(j, it, "kind"));
        kind = provider_kind_by_slug(kind_str);
        free(kind_str);
        if (kind < 0) {
            /* Skipping it would erase a newer build's entry on save. */
            log_line("config: unsupported provider kind; preserving file");
            return false;
        }
        id = json_str(j, json_obj_get(j, it, "id"));
        name = json_str(j, json_obj_get(j, it, "name"));
        p = &cfg->providers[cfg->provider_count];
        if (!provider_init(p, kind, id ? id : "", name ? name : "")) {
            free(id); free(name);
            return false;
        }
        free(id); free(name);
        /* An id must be unique and non-empty; a duplicated or blank one gets
         * re-derived so bar.items / saver.items can still address exactly
         * one instance. (config_provider_index only searches the instances
         * committed so far, which is precisely the set we must not collide
         * with, so -1 means "free".) */
        if (!p->id[0] || config_provider_index(cfg, p->id) >= 0) {
            char fixed[CCM_ID_LEN];
            unique_id(cfg, kind, fixed, sizeof(fixed));
            free(p->id);
            p->id = ccm_strdup(fixed);
            if (!p->id || config_provider_index(cfg, p->id) >= 0) {
                provider_free_fields(p);
                return false;
            }
        }
        if (!p->name[0]) {
            const ccm_provider_kind *k = provider_kind(kind);
            free(p->name);
            p->name = ccm_strdup(k ? k->default_name : p->id);
            if (!p->name) { provider_free_fields(p); return false; }
        }
        cfg->provider_count++;
        t = json_obj_get(j, it, "enabled");
        if (t >= 0) p->enabled = json_bool(j, t, p->enabled);
        merge_instance_fields(p, j, it);
    }
    return true;
}

/* ---- providers: legacy object schema (upgrade path) ------------------- */
/*
 * The pre-instance schema stored providers as an object keyed by pid, with a
 * separate `card_order` array driving the overview. Migration turns each
 * present pid into one instance whose id IS the old pid, so every saved
 * bar.items / saver.items / card_order reference stays valid without being
 * rewritten.
 */
static void load_legacy_providers(ccm_config *cfg, const json_t *j,
                                  int prov_obj, int card_order)
{
    static const int LEGACY_ORDER[] = {
        CCM_KIND_VOLCENGINE, CCM_KIND_OPENCODE, CCM_KIND_CODEX,
        CCM_KIND_DEEPSEEK
    };
    int order[CCM_KIND_COUNT];
    int norder = 0;
    int i;

    /* Preferred order: the saved card_order, then anything in providers that
     * card_order did not mention. Both are filtered to kinds that actually
     * exist, so a missing provider block does not create an empty card. */
    if (card_order >= 0 && json_is_arr(j, card_order)) {
        int n = json_arr_len(j, card_order);
        for (i = 0; i < n && norder < CCM_KIND_COUNT; ++i) {
            char *pid = json_str(j, json_arr_at(j, card_order, i));
            int kind = provider_kind_by_slug(pid);
            int k, dup = 0;
            free(pid);
            if (kind < 0) continue;
            for (k = 0; k < norder; ++k)
                if (order[k] == kind) { dup = 1; break; }
            if (!dup) order[norder++] = kind;
        }
    }
    {
        int k;
        const int legacy_count =
            (int)(sizeof(LEGACY_ORDER) / sizeof(LEGACY_ORDER[0]));
        for (k = 0; k < legacy_count; ++k) {
            const ccm_provider_kind *kind = provider_kind(LEGACY_ORDER[k]);
            int pobj, dup = 0;
            if (!kind) continue;
            pobj = prov_obj >= 0
                 ? json_obj_get(j, prov_obj, kind->slug) : -1;
            if (pobj < 0 || !json_is_obj(j, pobj)) continue;
            for (i = 0; i < norder; ++i)
                if (order[i] == LEGACY_ORDER[k]) { dup = 1; break; }
            if (!dup && norder < CCM_KIND_COUNT) order[norder++] = LEGACY_ORDER[k];
        }
    }
    if (norder == 0) return;

    for (i = 0; i < norder && cfg->provider_count < CCM_PROVIDER_MAX; ++i) {
        int kind = order[i];
        const ccm_provider_kind *k = provider_kind(kind);
        ccm_provider_cfg *p;
        int pobj, t;
        char *name;

        if (!k) continue;
        pobj = prov_obj >= 0 ? json_obj_get(j, prov_obj, k->slug) : -1;
        p = &cfg->providers[cfg->provider_count];
        name = pobj >= 0 ? json_str(j, json_obj_get(j, pobj, "name")) : NULL;
        /* id == old pid: keeps every existing reference addressable. */
        if (!provider_init(p, kind, k->slug, name ? name : k->default_name)) {
            free(name);
            continue;
        }
        free(name);
        cfg->provider_count++;
        if (pobj >= 0) {
            t = json_obj_get(j, pobj, "enabled");
            if (t >= 0) p->enabled = json_bool(j, t, p->enabled);
            merge_instance_fields(p, j, pobj);
        }
    }
    log_line("config: migrated %d legacy provider(s) to instances",
             cfg->provider_count);
}

/* ---- load ------------------------------------------------------------- */
static wchar_t *config_file_path(void)
{
    return ccm_config_path(L"config.json");
}

/* Set when config_load_ex() finds an existing but unreadable/corrupt config.
 * config_save() refuses to write while it is set, so an ordinary later save
 * cannot overwrite the user's only copy with defaults (B17). */
static bool g_config_load_failed = false;

static bool config_path_is_missing(const wchar_t *path)
{
    DWORD a;
    if (!path) return false;
    a = GetFileAttributesW(path);
    if (a != INVALID_FILE_ATTRIBUTES) return false;
    a = GetLastError();
    return a == ERROR_FILE_NOT_FOUND || a == ERROR_PATH_NOT_FOUND;
}

/* Legacy enc: values are decrypted for compatibility. With the 2026-12-09
 * plaintext policy, a successful decrypt also marks the config for a rewrite,
 * so the next save persists the value without the enc: marker. */
static bool decrypt_sensitive(ccm_config *cfg, bool *migrated)
{
    int i, f;
    bool all_ok = true;
    for (i = 0; i < cfg->provider_count; ++i) {
        ccm_provider_cfg *p = &cfg->providers[i];
        const ccm_provider_kind *k = provider_kind(p->kind);
        int fi;
        if (!k) continue;
        for (fi = 0; fi < k->field_count; ++fi) {
            char **slot;
            char *dec;
            f = k->fields[fi].field;
            if (!k->fields[fi].secret) continue;
            switch (f) {
            case CCM_F_AK:      slot = &p->ak;      break;
            case CCM_F_SK:      slot = &p->sk;      break;
            case CCM_F_API_KEY: slot = &p->api_key; break;
            default:            slot = NULL;        break;
            }
            if (!slot || !*slot) continue;
            if (ccm_is_encrypted(*slot)) {
                bool ok = false;
                dec = ccm_dpapi_decrypt_checked(*slot, &ok);
                free(*slot);
                *slot = ok ? dec : NULL;
                if (!ok) {
                    free(dec);
                    all_ok = false;
                } else if (migrated) {
                    *migrated = true;
                }
            }
        }
    }
    return all_ok;
}

ccm_config *config_load_ex(ccm_config_load_status *status)
{
    ccm_config *cfg;
    wchar_t *path;
    char *text;
    size_t len = 0;
    json_t j;
    bool migrated = false;
    bool parsed = false;
    bool had_text;
    bool missing;
    bool supported = true;

    if (status) *status = CCM_CONFIG_LOAD_ERROR;
    g_config_load_failed = false;

    cfg = (ccm_config *)calloc(1, sizeof(ccm_config));
    if (!cfg) return NULL;
    set_defaults(cfg);

    path = config_file_path();
    missing = config_path_is_missing(path);
    text = path ? ccm_read_file(path, &len) : NULL;
    if (text && len >= 3 &&
        (unsigned char)text[0] == 0xEF &&
        (unsigned char)text[1] == 0xBB &&
        (unsigned char)text[2] == 0xBF) {
        /* Notepad and other editors prepend a UTF-8 BOM; the JSON parser
         * trips on it and the whole config would silently fall back to
         * defaults (observed in the field). Skip the BOM. */
        memmove(text, text + 3, (size_t)len - 2);   /* keep the NUL */
        len -= 3;
    }
    if (text && strlen(text) == len && json_valid_strict(text) &&
        json_parse(&j, text)) {
        int root = json_root(&j);
        int t;
        int prov_tok;
        if (!json_is_obj(&j, root)) {
            json_free(&j);
            goto after_parse;
        }
        parsed = true;
        t = json_obj_get(&j, root, "refresh_minutes");
        if (t >= 0) cfg->refresh_minutes = (int)json_int(&j, t, cfg->refresh_minutes);
        t = json_obj_get(&j, root, "background");
        if (t >= 0) cfg->background = json_bool(&j, t, cfg->background);
        t = json_obj_get(&j, root, "proxy");
        if (t >= 0) merge_str(&cfg->proxy, &j, t);

        /* Providers first: bar.items / saver.items validate against the
         * instance list, so it has to exist before those merge. */
        prov_tok = json_obj_get(&j, root, "providers");
        if (json_is_arr(&j, prov_tok)) {
            supported = load_instances(cfg, &j, prov_tok);
        } else if (json_is_obj(&j, prov_tok)) {
            int card_order = json_obj_get(&j, root, "card_order");
            load_legacy_providers(cfg, &j, prov_tok, card_order);
            migrated = true;
        } else if (prov_tok >= 0) {
            supported = false;
        }

        t = json_obj_get(&j, root, "bar");
        merge_bar(&cfg->bar, &j, t, cfg);
        t = json_obj_get(&j, root, "saver");
        merge_saver(&cfg->saver, &j, t, cfg);
        t = json_obj_get(&j, root, "battery");
        if (t >= 0 && json_is_obj(&j, t)) {
            int f = json_obj_get(&j, t, "enabled");
            if (f >= 0) cfg->battery.enabled = json_bool(&j, f, cfg->battery.enabled);
            f = json_obj_get(&j, t, "refresh_seconds");
            if (f >= 0) cfg->battery.refresh_seconds = (int)json_int(&j, f, cfg->battery.refresh_seconds);
            f = json_obj_get(&j, t, "hidden_refresh_seconds");
            if (f >= 0) cfg->battery.hidden_refresh_seconds = (int)json_int(&j, f, cfg->battery.hidden_refresh_seconds);
            f = json_obj_get(&j, t, "tray_summary");
            if (f >= 0) cfg->battery.tray_summary = json_bool(&j, f, cfg->battery.tray_summary);
            f = json_obj_get(&j, t, "autostart");
            if (f >= 0) cfg->battery.autostart = json_bool(&j, f, cfg->battery.autostart);
        }
        json_free(&j);
    }
after_parse:
    had_text = (text != NULL);
    free(text);
    free(path);

    if (parsed && supported) {
        if (status) *status = CCM_CONFIG_LOAD_OK;
    } else if (!had_text && missing) {
        /* No file yet: defaults are a legitimate first-run state. */
        if (status) *status = CCM_CONFIG_LOAD_MISSING;
    } else {
        /* An existing file could not be read or parsed. Keep defaults for the
         * process to start, but mark the load as failed so config_save() refuses
         * to overwrite the original (B17). */
        g_config_load_failed = true;
        if (status) *status = CCM_CONFIG_LOAD_ERROR;
        log_line("config.json exists but is unreadable/unparseable; "
                 "protecting the original file from overwrite");
    }

    /* Existing enc: values are read once with DPAPI for compatibility, then
     * rewritten by config_save() as plaintext. Fresh plaintext values are the
     * expected state and must not trigger a rewrite on every launch. */
    {
        bool legacy_secret = false;
        if (parsed && !decrypt_sensitive(cfg, &legacy_secret)) {
            g_config_load_failed = true;
            if (status) *status = CCM_CONFIG_LOAD_ERROR;
            log_line("config: credential decryption failed; preserving file");
        }
        sanitize_config(cfg);
        if (parsed && !g_config_load_failed && (legacy_secret || migrated)) {
            if (legacy_secret)
                log_line("config: migrating legacy DPAPI secrets to plaintext");
            config_save(cfg);
        }
    }
    return cfg;
}

ccm_config *config_load(void)
{
    return config_load_ex(NULL);
}

/* ---- save (serialize with enc:) --------------------------------------- */

/* JSON-escape a UTF-8 string into a malloc'd buffer (includes quotes). */
static char *json_escape(const char *s)
{
    size_t cap = strlen(s) * 6 + 3;
    char *out = (char *)malloc(cap);
    size_t o = 0;
    const unsigned char *p;
    if (!out) return NULL;
    out[o++] = '"';
    for (p = (const unsigned char *)s; *p; ++p) {
        unsigned char c = *p;
        if (c == '"' || c == '\\') { out[o++] = '\\'; out[o++] = (char)c; }
        else if (c == '\n') { out[o++] = '\\'; out[o++] = 'n'; }
        else if (c == '\r') { out[o++] = '\\'; out[o++] = 'r'; }
        else if (c == '\t') { out[o++] = '\\'; out[o++] = 't'; }
        else if (c < 0x20) { o += (size_t)sprintf(out + o, "\\u%04x", c); }
        else out[o++] = (char)c;
        if (o + 8 >= cap) break;
    }
    out[o++] = '"';
    out[o] = '\0';
    return out;
}

/* Append-only growable string, so the JSON writer can be split across
 * helpers without every call site spelling out three pointers. */
typedef struct {
    char  *buf;
    size_t len;
    size_t cap;
    bool   enc_failed;   /* a secret could not be sealed: refuse to save */
} strbuf;

static void sb_put(strbuf *b, const char *s)
{
    size_t n = strlen(s);
    if (b->len + n + 1 > b->cap) {
        size_t nc = (b->cap ? b->cap * 2 : 256);
        char *nb;
        while (nc < b->len + n + 1) nc *= 2;
        nb = (char *)realloc(b->buf, nc);
        if (!nb) return;
        b->buf = nb;
        b->cap = nc;
    }
    memcpy(b->buf + b->len, s, n);
    b->len += n;
    b->buf[b->len] = '\0';
}

static void sb_escaped(strbuf *b, const char *s)
{
    char *e = json_escape(s ? s : "");
    if (e) { sb_put(b, e); free(e); }
}

/* Append an encrypted field as a JSON string (frees the enc buffer).
 * B05: on encryption failure refuse the whole save rather than emitting the
 * plaintext secret. */
static void sb_enc(strbuf *b, const char *plain)
{
    char *enc = NULL;
    if (!plain || !*plain) {
        /* Unused slot: preserve the on-disk convention (empty string), not an
         * "enc:" blob of an empty plaintext. */
        sb_escaped(b, "");
        return;
    }
    if (!ccm_dpapi_encrypt_checked(plain, &enc) || !enc) {
        b->enc_failed = true;
        return;
    }
    sb_escaped(b, enc);
    free(enc);
}

/* printf into the buffer. */
static void sb_fmt(strbuf *b, const char *fmt, ...)
{
    char tmp[512];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(tmp, sizeof(tmp), fmt, ap);
    va_end(ap);
    sb_put(b, tmp);
}

static void save_bar(strbuf *out, const ccm_bar_cfg *bar)
{
    int i;
    sb_put(out, "  \"bar\": {\n");
    sb_fmt(out, "    \"enabled\": %s,\n", bar->enabled ? "true" : "false");
    sb_fmt(out, "    \"embed\": %s,\n", bar->embed ? "true" : "false");
    sb_fmt(out, "    \"system\": %s,\n", bar->system ? "true" : "false");
    sb_fmt(out, "    \"metric_cpu\": %s,\n", bar->metric_cpu ? "true" : "false");
    sb_fmt(out, "    \"metric_mem\": %s,\n", bar->metric_mem ? "true" : "false");
    sb_fmt(out, "    \"metric_cuda\": %s,\n", bar->metric_cuda ? "true" : "false");
    sb_fmt(out, "    \"metric_vram\": %s,\n", bar->metric_vram ? "true" : "false");
    sb_fmt(out, "    \"background\": %s,\n", bar->background ? "true" : "false");
    sb_fmt(out, "    \"system_font_size\": %d,\n", bar->system_font_size);
    sb_fmt(out, "    \"system_refresh_seconds\": %d,\n", bar->system_refresh_seconds);
    sb_fmt(out, "    \"opacity\": %d,\n", bar->opacity);
    sb_fmt(out, "    \"refresh_seconds\": %d,\n", bar->refresh_seconds);
    sb_put(out, "    \"bg_color\": ");
    sb_escaped(out, bar->bg_color);
    sb_put(out, ",\n    \"text_color\": ");
    sb_escaped(out, bar->text_color);
    sb_fmt(out, ",\n    \"font_size\": %d,\n", bar->font_size);
    if (bar->pos_set) {
        sb_fmt(out, "    \"x\": %d,\n", bar->x);
        sb_fmt(out, "    \"y\": %d,\n", bar->y);
    } else {
        sb_put(out, "    \"x\": null,\n    \"y\": null,\n");
    }
    sb_put(out, "    \"items\": [");
    for (i = 0; i < bar->item_count; ++i) {
        if (i) sb_put(out, ", ");
        sb_escaped(out, bar->items[i]);
    }
    sb_put(out, "]\n  },\n");
}

static void save_saver(strbuf *out, const ccm_saver_cfg *sv)
{
    int i;
    sb_put(out, "  \"saver\": {\n");
    sb_fmt(out, "    \"enabled\": %s,\n", sv->enabled ? "true" : "false");
    sb_fmt(out, "    \"idle_minutes\": %d,\n", sv->idle_minutes);
    sb_fmt(out, "    \"mode\": %d,\n", sv->mode);
    sb_put(out, "    \"monitors\": [");
    for (i = 0; i < sv->monitor_count; ++i) {
        if (i) sb_put(out, ", ");
        sb_escaped(out, sv->monitors[i]);
    }
    sb_put(out, "],\n");
    sb_fmt(out, "    \"show_system\": %s,\n", sv->show_system ? "true" : "false");
    sb_fmt(out, "    \"metric_cpu\": %s,\n", sv->metric_cpu ? "true" : "false");
    sb_fmt(out, "    \"metric_mem\": %s,\n", sv->metric_mem ? "true" : "false");
    sb_fmt(out, "    \"metric_cuda\": %s,\n", sv->metric_cuda ? "true" : "false");
    sb_fmt(out, "    \"metric_vram\": %s,\n", sv->metric_vram ? "true" : "false");
    sb_fmt(out, "    \"clock\": %s,\n", sv->clock ? "true" : "false");
    sb_fmt(out, "    \"sparkline\": %s,\n", sv->sparkline ? "true" : "false");
    sb_fmt(out, "    \"motion\": %d,\n", sv->motion);
    sb_fmt(out, "    \"style\": %d,\n", sv->style);
    sb_fmt(out, "    \"blank_minutes\": %d,\n", sv->blank_minutes);
    sb_fmt(out, "    \"jitter\": %s,\n", sv->jitter ? "true" : "false");
    sb_fmt(out, "    \"opacity\": %d,\n", sv->opacity);
    sb_put(out, "    \"bg\": ");
    sb_escaped(out, sv->bg);
    sb_put(out, ",\n    \"text\": ");
    sb_escaped(out, sv->text);
    sb_put(out, ",\n    \"muted\": ");
    sb_escaped(out, sv->muted);
    sb_put(out, ",\n    \"accent\": ");
    sb_escaped(out, sv->accent);
    sb_fmt(out, ",\n    \"font_scale\": %d,\n", sv->font_scale);
    sb_fmt(out, "    \"refresh_seconds\": %d,\n", sv->refresh_seconds);
    sb_fmt(out, "    \"lock_on_exit\": %s,\n", sv->lock_on_exit ? "true" : "false");
    sb_put(out, "    \"items\": [");
    for (i = 0; i < sv->item_count; ++i) {
        if (i) sb_put(out, ", ");
        sb_escaped(out, sv->items[i]);
    }
    /* saver is written LAST, so its object must NOT be followed by a comma:
     * a trailing comma is a hard JSON syntax error for every reader other
     * than this project's tolerant tokenizer. */
    sb_put(out, "]\n  },\n");
}

/* One instance object. Only the credential slots the kind declares are
 * written, so the file stays readable and a kind that gains a field does not
 * retroactively encrypt empty strings. */
static void save_instance(strbuf *out, const ccm_provider_cfg *p, bool last)
{
    const ccm_provider_kind *k = provider_kind(p->kind);
    int fi;
    sb_put(out, "    {\n      \"id\": ");
    sb_escaped(out, p->id);
    sb_put(out, ",\n      \"kind\": ");
    sb_escaped(out, k ? k->slug : CCM_SLUG_OPENCODE);
    sb_put(out, ",\n      \"name\": ");
    sb_escaped(out, p->name);
    sb_fmt(out, ",\n      \"enabled\": %s", p->enabled ? "true" : "false");
    if (!k) {
        sb_put(out, "\n    }");
    } else {
        for (fi = 0; fi < k->field_count; ++fi) {
            static const char *const keys[CCM_F_COUNT] = {
                "ak", "sk", "project", "api_key", "auth_path", "account_id"
            };
            int f = k->fields[fi].field;
            if (f < 0 || f >= CCM_F_COUNT) continue;
            sb_put(out, ",\n      \"");
            sb_put(out, keys[f]);
            sb_put(out, "\": ");
            if (k->fields[fi].secret)
                sb_enc(out, provider_field(p, f));
            else
                sb_escaped(out, provider_field(p, f));
        }
        sb_put(out, "\n    }");
    }
    sb_put(out, last ? "\n" : ",\n");
}

bool config_save(ccm_config *cfg)
{
    strbuf out;
    wchar_t *path;
    bool ok;
    int i;

    if (!cfg) return false;
    /* B17: never overwrite a config file we know is corrupt/unreadable. */
    if (g_config_load_failed) {
        log_line("config_save refused: last load found a corrupt config.json");
        return false;
    }
    memset(&out, 0, sizeof(out));

    sb_put(&out, "{\n");
    /* Schema marker: lets a future build distinguish this shape from the
     * pre-instance one without probing the providers node. */
    sb_put(&out, "  \"schema\": 2,\n");
    sb_fmt(&out, "  \"refresh_minutes\": %d,\n", cfg->refresh_minutes);
    sb_fmt(&out, "  \"background\": %s,\n", cfg->background ? "true" : "false");
    sb_put(&out, "  \"proxy\": ");
    sb_escaped(&out, cfg->proxy);
    sb_put(&out, ",\n");

    /* providers before bar/saver: the loader resolves instances first, and
     * keeping the file in that order makes the dependency visible. */
    sb_put(&out, "  \"providers\": [\n");
    for (i = 0; i < cfg->provider_count; ++i)
        save_instance(&out, &cfg->providers[i],
                      i + 1 == cfg->provider_count);
    sb_put(&out, "  ],\n");

    save_bar(&out, &cfg->bar);
    save_saver(&out, &cfg->saver);
    sb_fmt(&out, "  \"battery\": {\n");
    sb_fmt(&out, "    \"enabled\": %s,\n", cfg->battery.enabled ? "true" : "false");
    sb_fmt(&out, "    \"refresh_seconds\": %d,\n", cfg->battery.refresh_seconds);
    sb_fmt(&out, "    \"hidden_refresh_seconds\": %d,\n", cfg->battery.hidden_refresh_seconds);
    sb_fmt(&out, "    \"tray_summary\": %s,\n", cfg->battery.tray_summary ? "true" : "false");
    sb_fmt(&out, "    \"autostart\": %s\n", cfg->battery.autostart ? "true" : "false");
    sb_put(&out, "  }\n");
    sb_put(&out, "}\n");

    /* B05: an empty secret string encrypts to a real enc: blob too, so any
     * enc_failed here means DPAPI/base64 failed -- do not write plaintext. */
    if (out.enc_failed) {
        log_line("config_save refused: a secret could not be encrypted");
        free(out.buf);
        return false;
    }

    path = config_file_path();
    ok = path && ccm_write_file_atomic(path, out.buf, out.len);
    { char *u8 = path ? ccm_wide_to_utf8(path) : NULL;
      log_line("config_save %s: %s", u8 ? u8 : "(null)",
               ok ? "ok" : "FAILED");
      free(u8); }
    free(path);
    free(out.buf);
    return ok;
}

void config_free(ccm_config *cfg)
{
    int i;
    if (!cfg) return;
    free(cfg->proxy);
    for (i = 0; i < CCM_SAVER_MONITOR_MAX; ++i)
        free(cfg->saver.monitors[i]);
    for (i = 0; i < cfg->provider_count; ++i) {
        free(cfg->bar.items[i]);
        free(cfg->saver.items[i]);
        provider_free_fields(&cfg->providers[i]);
    }
    /* Slots past provider_count are already zeroed by remove/migration, but
     * a partially built config could hold stragglers in the item arrays. */
    for (i = cfg->provider_count; i < CCM_PROVIDER_MAX; ++i) {
        free(cfg->bar.items[i]);
        free(cfg->saver.items[i]);
    }
    free(cfg);
}
