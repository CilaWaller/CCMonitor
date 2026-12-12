/*
 * style_api.h — shared contract for the CCMonitor 4.3.5 screensaver style pack.
 *
 * The host owns the Win32/.scr lifecycle, core data, per-monitor windows and
 * double buffering.  Each style is a single C file that exports `g_style`
 * and paints one frame into the shared Direct2D canvas.
 */
#ifndef CCM_SAVER_STYLE_API_H
#define CCM_SAVER_STYLE_API_H

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d2d1.h>
#include <dwrite.h>
#include <math.h>
#include <string.h>
#include <time.h>

/* ---- data mirrored from the 4.3.5 host ---- */

typedef struct saver_row {
    char level[24];
    double used;
    long long reset_ms;
    char extra[96];
} saver_row;

typedef struct saver_provider {
    char id[256]; /* Host account ids can exceed the core ABI limit. */
    char name[128];
    int count;
    int status;
    char error[160];
    saver_row rows[8];
} saver_provider;

typedef struct ccm_sysmon_sample_v1 {
    unsigned int struct_size;
    double cpu;
    double mem;
    double cuda;
    double vram;
    unsigned char has_gpu;
    unsigned char has_cuda;
    unsigned char reserved[6];
} ccm_sysmon_sample_v1;

typedef struct saver_state {
    unsigned accent;
    int show_clock;
    int show_quota;
    int show_metrics;
    int preview;
    int monitor_index;
    int provider_count;
    saver_provider providers[8];
    ccm_sysmon_sample_v1 sys;
    int sampled;
    double t;              /* seconds since the saver started */
    SYSTEMTIME now;
} saver_state;

/* ---- colors ---- */

static inline D2D1_COLOR_F rgba(float r, float g, float b, float a)
{
    D2D1_COLOR_F c;
    c.r = r; c.g = g; c.b = b; c.a = a;
    return c;
}

static inline D2D1_COLOR_F rgbhex(unsigned int hex, float a)
{
    return rgba((float)((hex >> 16) & 0xFF) / 255.0f,
                (float)((hex >> 8) & 0xFF) / 255.0f,
                (float)(hex & 0xFF) / 255.0f, a);
}

/* ---- canvas ---- */

typedef struct saver_canvas saver_canvas;

typedef struct grad_stop {
    float pos;
    D2D1_COLOR_F color;
} grad_stop;

enum { SA_LEFT = 0, SA_CENTER = 1, SA_RIGHT = 2 };
enum { SF_UI = 0, SF_MONO = 1, SF_LIGHT = 2, SF_SEMI = 3, SF_DISPLAY = 4,
       SF_NARROW = 5, SF_NARROW_BOLD = 6, SF_SERIF = 7 };
/* SF_NARROW / SF_NARROW_BOLD: Bahnschrift 窄体（Windows 10+ 自带可变字体）。
 * 巨号时间要同时满足「高」和「不裁切」，Segoe UI 的宽数字做不到，必须用窄体。
 * canvas.c 内建回退链：族名缺失时自动退到 Bahnschrift / Segoe UI。 */

saver_canvas *cvs_create(HDC dc, int w, int h, ID2D1Factory *d2d, IDWriteFactory *dwrite);
void cvs_destroy(saver_canvas *c);
int  cvs_size_w(saver_canvas *c);
int  cvs_size_h(saver_canvas *c);
int  cvs_begin(saver_canvas *c);
int  cvs_end(saver_canvas *c);

/* Opaque, procedurally drawn BGRA artwork. Cached per render target and generation. */
typedef int (*saver_paint_bg)(unsigned *pixels, int width, int height, const saver_state *st);
int cvs_backdrop(saver_canvas *c, saver_paint_bg paint, unsigned generation, const saver_state *st);

void cvs_clear(saver_canvas *c, D2D1_COLOR_F color);
void cvs_fill_rect(saver_canvas *c, float x, float y, float w, float h, D2D1_COLOR_F color);
void cvs_fill_round(saver_canvas *c, float x, float y, float w, float h, float radius, D2D1_COLOR_F color);
void cvs_stroke_round(saver_canvas *c, float x, float y, float w, float h, float radius,
                      D2D1_COLOR_F color, float stroke);
void cvs_fill_circle(saver_canvas *c, float cx, float cy, float r, D2D1_COLOR_F color);
void cvs_stroke_circle(saver_canvas *c, float cx, float cy, float r, D2D1_COLOR_F color, float stroke);
void cvs_line(saver_canvas *c, float x1, float y1, float x2, float y2,
              D2D1_COLOR_F color, float stroke);
void cvs_arc(saver_canvas *c, float cx, float cy, float r, float a0, float a1,
             D2D1_COLOR_F color, float stroke);

void cvs_radial(saver_canvas *c, float cx, float cy, float rx, float ry,
                D2D1_COLOR_F inner, D2D1_COLOR_F outer, float mid_pos, D2D1_COLOR_F mid);
void cvs_linear_rect(saver_canvas *c, float x, float y, float w, float h,
                     float x1, float y1, float x2, float y2,
                     const grad_stop *stops, int count);
void cvs_linear_round(saver_canvas *c, float x, float y, float w, float h, float radius,
                      float x1, float y1, float x2, float y2,
                      const grad_stop *stops, int count);

void cvs_text(saver_canvas *c, const wchar_t *text, float x, float baseline_y,
              float size, int face, int weight, int align, D2D1_COLOR_F color);
float cvs_text_w(saver_canvas *c, const wchar_t *text, float size, int face, int weight);
void cvs_text_fit(saver_canvas *c, wchar_t *buf, int cap, float max_w,
                  float size, int face, int weight);

void cvs_clip_push(saver_canvas *c, float x, float y, float w, float h);
void cvs_clip_pop(saver_canvas *c);
void cvs_transform_scale_y(saver_canvas *c, float cy, float sy);
void cvs_transform_reset(saver_canvas *c);

/* ---- formatting helpers shared by all styles ---- */

static inline double s_remain(const saver_row *r)
{
    if (r->used < -900 || r->used > 100) return -1.0;
    return 100.0 - r->used;
}

static inline int s_level_rank(const char *level)
{
    if (!strcmp(level, "rolling") || !strcmp(level, "primary_window")) return 1;
    if (!strcmp(level, "session")) return 0;
    if (!strcmp(level, "secondary_window") || !strcmp(level, "weekly")) return 2;
    if (!strcmp(level, "monthly")) return 3;
    if (!strcmp(level, "code_review")) return 4;
    return 5;
}

const wchar_t *s_level_label(const char *level);
const wchar_t *s_level_label_en(const char *level);
int  s_is_balance(const char *level);
void s_reset_text(wchar_t *buf, int cap, long long reset_ms);
void s_utf8_to_wide(const char *src, wchar_t *dst, int cap);
void s_format_pct(wchar_t *buf, int cap, double v);

/* ---- one exported style per binary ---- */

typedef struct saver_style {
    const wchar_t *id;
    const wchar_t *name;
    void (*init)(const saver_state *st);
    void (*release)(void);
    void (*render)(saver_canvas *c, const saver_state *st, int W, int H);
    /* 1 = 该主题需要连续帧（冒号呼吸 / 分钟淡入这类 ≤2 处动效）；
     * 0 = 纯静态帧，宿主「内容没变就不重画」，把空闲 CPU 压到几乎为零。
     * 本轮新增的末尾字段，四个主题的初始化列表按位置补 0/1。 */
    int anim;
} saver_style;

extern const saver_style g_style;

#endif
