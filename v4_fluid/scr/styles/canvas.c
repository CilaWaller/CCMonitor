/*
 * canvas.c — small Direct2D/DirectWrite wrapper shared by the four styles.
 * All coordinates are pixels at 96 DPI; the host owns the memory DC and
 * presents the result with one BitBlt (no per-frame GDI flicker).
 */
#include "style_api.h"
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

typedef struct fmt_slot {
    IDWriteTextFormat *fmt;
    float size;
    int face;
    int weight;
} fmt_slot;

struct saver_canvas {
    HDC dc;
    int w;
    int h;
    int open;
    ID2D1Factory *d2d;
    ID2D1DCRenderTarget *rt;
    ID2D1RenderTarget *r;
    ID2D1SolidColorBrush *brush;
    ID2D1StrokeStyle *round_stroke;
    IDWriteFactory *dwrite;
    fmt_slot fmts[48];
    int fmt_count;
    int clip_depth;
    ID2D1Bitmap *art;
    saver_paint_bg art_source;
    unsigned art_generation;
    /* 文本布局缓存：每帧都重建 IDWriteTextLayout 是本机软件光栅下最大的开销
     * （1080p 满帧实测 ~25ms/每屏，其中布局创建占大头）。
     * 静态标签、巨号时间的字符串在帧间不变，键 = 文本 + 字号 + 字面 + 字重。 */
    struct {
        wchar_t text[48];
        float size;
        int face;
        int weight;
        IDWriteTextLayout *layout;
    } layouts[48];
    int layout_count;
    int layout_next;
};

static void rel(IUnknown *o)
{
    if (o) o->lpVtbl->Release(o);
}

static const wchar_t *face_name(int face)
{
    switch (face) {
    case SF_SERIF: return L"Georgia";
    case SF_MONO:        return L"Consolas";
    case SF_LIGHT:       return L"Segoe UI Light";
    case SF_SEMI:        return L"Segoe UI Semibold";
    case SF_DISPLAY:     return L"Segoe UI Light";
    /* Bahnschrift 是可变的单一族：「SemiCondensed」这类名字 DWrite 的 FindFamilyName
     * 不认（实测返回 0），只能靠族名 Bahnschrift + stretch 选宽度实例。 */
    case SF_NARROW:      return L"Bahnschrift";
    case SF_NARROW_BOLD: return L"Bahnschrift";
    default:             return L"Microsoft YaHei UI";
    }
}

/* 宽度轴：窄体走 CONDENSED（Bahnschrift 注册的窄实例）。
 * 设计稿 D 的「23:47」是 4 个字形塞进 1690px 宽 / 660px 高的墨迹 —— 每字形约 0.46em，
 * SemiCondensed（≈0.5em）铺不满，必须用 Condensed 才能同时满足「高」和「不裁切」。 */
static DWRITE_FONT_STRETCH face_stretch(int face)
{
    if (face == SF_NARROW_BOLD) return DWRITE_FONT_STRETCH_CONDENSED;
    return (face == SF_NARROW) ? DWRITE_FONT_STRETCH_SEMI_CONDENSED : DWRITE_FONT_STRETCH_NORMAL;
}

/* 族名回退链：窄体族不存在时退到同族常规宽度，再退到系统默认（NULL），
 * 保证任何机器上都不会因为缺字体而整段不画。
 * 注意：DWrite 的 CreateTextFormat 对不存在的族名也返回 S_OK（静默落到默认族），
 * 所以这条链只在 FT_FAIL 时才起作用 —— 真正保证「窄体不存在也不崩」的是 stretch 参数。 */
static const wchar_t *face_fallback(int face) { (void)face; return NULL; }

static IDWriteTextFormat *find_fmt(saver_canvas *c, float size, int face, int weight)
{
    int i;
    IDWriteTextFormat *f = NULL;
    for (i = 0; i < c->fmt_count; ++i) {
        if (c->fmts[i].face == face && c->fmts[i].weight == weight &&
            fabsf(c->fmts[i].size - size) < 0.25f)
            return c->fmts[i].fmt;
    }
    if (c->fmt_count >= (int)(sizeof(c->fmts) / sizeof(c->fmts[0]))) return NULL;

    {
        const wchar_t *names[4];
        int n = 0, pass;
        names[n++] = face_name(face);
        if (face_fallback(face)) names[n++] = face_fallback(face);
        names[n++] = NULL;                    /* 最后兜底：系统默认族 */
        for (pass = 0; pass < n; ++pass) {
            if (FAILED(c->dwrite->lpVtbl->CreateTextFormat(c->dwrite, names[pass], NULL,
                                                           (DWRITE_FONT_WEIGHT)weight,
                                                           DWRITE_FONT_STYLE_NORMAL,
                                                           face_stretch(face),
                                                           size, L"zh-CN", &f)) || !f)
                f = NULL;
            else
                break;
        }
        if (!f) return NULL;
    }
    f->lpVtbl->SetWordWrapping(f, DWRITE_WORD_WRAPPING_NO_WRAP);
    f->lpVtbl->SetParagraphAlignment(f, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
    f->lpVtbl->SetTextAlignment(f, DWRITE_TEXT_ALIGNMENT_LEADING);

    c->fmts[c->fmt_count].fmt = f;
    c->fmts[c->fmt_count].size = size;
    c->fmts[c->fmt_count].face = face;
    c->fmts[c->fmt_count].weight = weight;
    c->fmt_count++;
    return f;
}

saver_canvas *cvs_create(HDC dc, int w, int h, ID2D1Factory *d2d, IDWriteFactory *dwrite)
{
    saver_canvas *c;
    D2D1_RENDER_TARGET_PROPERTIES props;
    RECT rc;
    D2D1_STROKE_STYLE_PROPERTIES sp;
    D2D1_COLOR_F black = rgba(0, 0, 0, 1);

    if (!dc || w <= 0 || h <= 0 || !d2d || !dwrite) return NULL;
    c = (saver_canvas *)calloc(1, sizeof(*c));
    if (!c) return NULL;
    c->dc = dc;
    c->w = w;
    c->h = h;
    c->d2d = d2d;
    c->dwrite = dwrite;

    memset(&props, 0, sizeof(props));
    props.type = D2D1_RENDER_TARGET_TYPE_DEFAULT;
    props.pixelFormat.format = DXGI_FORMAT_B8G8R8A8_UNORM;
    props.pixelFormat.alphaMode = D2D1_ALPHA_MODE_IGNORE;
    props.dpiX = 96.0f;
    props.dpiY = 96.0f;
    props.usage = D2D1_RENDER_TARGET_USAGE_NONE;
    props.minLevel = D2D1_FEATURE_LEVEL_DEFAULT;

    if (FAILED(d2d->lpVtbl->CreateDCRenderTarget(d2d, &props, &c->rt)) || !c->rt) {
        free(c);
        return NULL;
    }
    c->r = (ID2D1RenderTarget *)c->rt;
    rc.left = 0; rc.top = 0; rc.right = w; rc.bottom = h;
    if (FAILED(c->rt->lpVtbl->BindDC(c->rt, dc, &rc))) {
        rel((IUnknown *)c->rt);
        free(c);
        return NULL;
    }

    c->r->lpVtbl->SetAntialiasMode(c->r, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
    c->r->lpVtbl->SetTextAntialiasMode(c->r, D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    c->r->lpVtbl->SetDpi(c->r, 96.0f, 96.0f);
    c->r->lpVtbl->CreateSolidColorBrush(c->r, &black, NULL, &c->brush);

    memset(&sp, 0, sizeof(sp));
    sp.startCap = D2D1_CAP_STYLE_ROUND;
    sp.endCap = D2D1_CAP_STYLE_ROUND;
    sp.dashCap = D2D1_CAP_STYLE_ROUND;
    sp.lineJoin = D2D1_LINE_JOIN_ROUND;
    sp.miterLimit = 1.0f;
    sp.dashStyle = D2D1_DASH_STYLE_SOLID;
    c->d2d->lpVtbl->CreateStrokeStyle(c->d2d, &sp, NULL, 0, &c->round_stroke);
    return c;
}

void cvs_destroy(saver_canvas *c)
{
    int i;
    if (!c) return;
    if (c->open) {
        c->r->lpVtbl->EndDraw(c->r, NULL, NULL);
        c->open = 0;
    }
    for (i = 0; i < c->fmt_count; ++i) rel((IUnknown *)c->fmts[i].fmt);
    for (i = 0; i < c->layout_count; ++i) rel((IUnknown *)c->layouts[i].layout);
    rel((IUnknown *)c->art);
    rel((IUnknown *)c->round_stroke);
    rel((IUnknown *)c->brush);
    rel((IUnknown *)c->rt);
    free(c);
}

int cvs_size_w(saver_canvas *c) { return c ? c->w : 0; }
int cvs_size_h(saver_canvas *c) { return c ? c->h : 0; }

int cvs_begin(saver_canvas *c)
{
    if (!c || c->open) return 0;
    c->r->lpVtbl->BeginDraw(c->r);
    c->open = 1;
    c->clip_depth = 0;
    {
        D2D1_MATRIX_3X2_F id;
        id._11 = 1; id._12 = 0; id._21 = 0;
        id._22 = 1; id._31 = 0; id._32 = 0;
        c->r->lpVtbl->SetTransform(c->r, &id);
    }
    return 1;
}

int cvs_end(saver_canvas *c)
{
    HRESULT hr;
    if (!c || !c->open) return 0;
    c->open = 0;
    while (c->clip_depth > 0) {
        c->r->lpVtbl->PopAxisAlignedClip(c->r);
        c->clip_depth--;
    }
    hr = c->r->lpVtbl->EndDraw(c->r, NULL, NULL);
    return SUCCEEDED(hr) ? 1 : 0;
}

/* A canvas is recreated after a resize or device loss. Its artwork must never
 * be shared with a different D2D target. Rasterise once, then just blit it.
 * Bound the backing store to 1920 x 1200 (or the portrait equivalent). */
int cvs_backdrop(saver_canvas *c, saver_paint_bg paint, unsigned generation, const saver_state *st)
{
    D2D1_RECT_F dst;
    if (!c || !c->open || !paint || !st) return 0;
    if (!c->art || c->art_source != paint || c->art_generation != generation) {
        const int wide = c->w >= c->h;
        float scale = fminf(1.0f, fminf((wide ? 1920.f : 1200.f) / c->w,
                                        (wide ? 1200.f : 1920.f) / c->h));
        D2D1_SIZE_U dim = { (UINT32)fmaxf(1, c->w * scale + .5f),
                            (UINT32)fmaxf(1, c->h * scale + .5f) };
        D2D1_BITMAP_PROPERTIES props = { { DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE }, 96, 96 };
        ID2D1Bitmap *new_art = NULL;
        unsigned *bits = (unsigned *)malloc((size_t)dim.width * dim.height * sizeof(*bits));
        HRESULT hr;
        if (!bits) return 0;
        if (!paint(bits, (int)dim.width, (int)dim.height, st)) {
            free(bits);
            return 0;
        }
        hr = c->r->lpVtbl->CreateBitmap(c->r, dim, bits, dim.width * 4, &props, &new_art);
        free(bits);
        if (FAILED(hr) || !new_art) return 0;
        rel((IUnknown *)c->art);
        c->art = new_art;
        c->art_source = paint;
        c->art_generation = generation;
    }
    dst.left = dst.top = 0;
    dst.right = (float)c->w; dst.bottom = (float)c->h;
    c->r->lpVtbl->DrawBitmap(c->r, c->art, &dst, 1.f, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, NULL);
    return 1;
}

static void set_brush(saver_canvas *c, D2D1_COLOR_F color)
{
    c->brush->lpVtbl->SetColor(c->brush, &color);
}

void cvs_clear(saver_canvas *c, D2D1_COLOR_F color)
{
    if (c && c->open) c->r->lpVtbl->Clear(c->r, &color);
}

void cvs_fill_rect(saver_canvas *c, float x, float y, float w, float h, D2D1_COLOR_F color)
{
    D2D1_RECT_F r;
    if (!c || !c->open || w <= 0 || h <= 0) return;
    r.left = x; r.top = y; r.right = x + w; r.bottom = y + h;
    set_brush(c, color);
    c->r->lpVtbl->FillRectangle(c->r, &r, (ID2D1Brush *)c->brush);
}

void cvs_fill_round(saver_canvas *c, float x, float y, float w, float h, float radius,
                    D2D1_COLOR_F color)
{
    D2D1_RECT_F r;
    D2D1_ROUNDED_RECT rr;
    if (!c || !c->open || w <= 0 || h <= 0) return;
    if (radius * 2 > h) radius = h / 2;
    if (radius * 2 > w) radius = w / 2;
    r.left = x; r.top = y; r.right = x + w; r.bottom = y + h;
    rr.rect = r; rr.radiusX = radius; rr.radiusY = radius;
    set_brush(c, color);
    c->r->lpVtbl->FillRoundedRectangle(c->r, &rr, (ID2D1Brush *)c->brush);
}

void cvs_stroke_round(saver_canvas *c, float x, float y, float w, float h, float radius,
                      D2D1_COLOR_F color, float stroke)
{
    D2D1_RECT_F r;
    D2D1_ROUNDED_RECT rr;
    if (!c || !c->open || w <= 0 || h <= 0) return;
    if (radius * 2 > h) radius = h / 2;
    if (radius * 2 > w) radius = w / 2;
    r.left = x; r.top = y; r.right = x + w; r.bottom = y + h;
    rr.rect = r; rr.radiusX = radius; rr.radiusY = radius;
    set_brush(c, color);
    c->r->lpVtbl->DrawRoundedRectangle(c->r, &rr, (ID2D1Brush *)c->brush, stroke,
                                       c->round_stroke);
}

void cvs_fill_circle(saver_canvas *c, float cx, float cy, float r, D2D1_COLOR_F color)
{
    D2D1_ELLIPSE e;
    if (!c || !c->open || r <= 0) return;
    e.point.x = cx; e.point.y = cy; e.radiusX = r; e.radiusY = r;
    set_brush(c, color);
    c->r->lpVtbl->FillEllipse(c->r, &e, (ID2D1Brush *)c->brush);
}

void cvs_stroke_circle(saver_canvas *c, float cx, float cy, float r,
                       D2D1_COLOR_F color, float stroke)
{
    D2D1_ELLIPSE e;
    if (!c || !c->open || r <= 0) return;
    e.point.x = cx; e.point.y = cy; e.radiusX = r; e.radiusY = r;
    set_brush(c, color);
    c->r->lpVtbl->DrawEllipse(c->r, &e, (ID2D1Brush *)c->brush, stroke, c->round_stroke);
}

void cvs_line(saver_canvas *c, float x1, float y1, float x2, float y2,
              D2D1_COLOR_F color, float stroke)
{
    D2D1_POINT_2F a, b;
    if (!c || !c->open) return;
    a.x = x1; a.y = y1; b.x = x2; b.y = y2;
    set_brush(c, color);
    c->r->lpVtbl->DrawLine(c->r, a, b, (ID2D1Brush *)c->brush, stroke, c->round_stroke);
}

void cvs_arc(saver_canvas *c, float cx, float cy, float radius, float a0, float a1,
             D2D1_COLOR_F color, float stroke)
{
    ID2D1PathGeometry *geo = NULL;
    ID2D1GeometrySink *sink = NULL;
    D2D1_ARC_SEGMENT seg;
    D2D1_POINT_2F p0;
    float sweep;
    if (!c || !c->open || radius <= 0) return;
    while (a1 < a0) a1 += 360.0f;
    sweep = a1 - a0;
    if (sweep >= 359.5f) {
        cvs_stroke_circle(c, cx, cy, radius, color, stroke);
        return;
    }
    if (sweep <= 0.2f) return;

    p0.x = cx + radius * (float)cos(a0 * 3.1415926535f / 180.0f);
    p0.y = cy + radius * (float)sin(a0 * 3.1415926535f / 180.0f);
    seg.point.x = cx + radius * (float)cos(a1 * 3.1415926535f / 180.0f);
    seg.point.y = cy + radius * (float)sin(a1 * 3.1415926535f / 180.0f);
    seg.size.width = radius;
    seg.size.height = radius;
    seg.rotationAngle = 0.0f;
    seg.sweepDirection = D2D1_SWEEP_DIRECTION_CLOCKWISE;
    seg.arcSize = sweep > 180.0f ? D2D1_ARC_SIZE_LARGE : D2D1_ARC_SIZE_SMALL;

    if (FAILED(c->d2d->lpVtbl->CreatePathGeometry(c->d2d, &geo)) || !geo) return;
    if (FAILED(geo->lpVtbl->Open(geo, &sink)) || !sink) { rel((IUnknown *)geo); return; }
    ID2D1SimplifiedGeometrySink_BeginFigure((ID2D1SimplifiedGeometrySink *)sink, p0, D2D1_FIGURE_BEGIN_HOLLOW);
    ID2D1GeometrySink_AddArc(sink, &seg);
    ID2D1SimplifiedGeometrySink_EndFigure((ID2D1SimplifiedGeometrySink *)sink, D2D1_FIGURE_END_OPEN);
    ID2D1SimplifiedGeometrySink_Close((ID2D1SimplifiedGeometrySink *)sink);
    set_brush(c, color);
    c->r->lpVtbl->DrawGeometry(c->r, (ID2D1Geometry *)geo, (ID2D1Brush *)c->brush, stroke,
                               c->round_stroke);
    rel((IUnknown *)sink);
    rel((IUnknown *)geo);
}

static ID2D1GradientStopCollection *make_gsc(saver_canvas *c, const grad_stop *stops, int count)
{
    D2D1_GRADIENT_STOP gs[8];
    ID2D1GradientStopCollection *gsc = NULL;
    int i;
    if (count <= 0) return NULL;
    if (count > 8) count = 8;
    for (i = 0; i < count; ++i) {
        gs[i].position = stops[i].pos;
        gs[i].color = stops[i].color;
    }
    if (FAILED(c->r->lpVtbl->CreateGradientStopCollection(c->r, gs, (UINT)count,
                                                          D2D1_GAMMA_2_2,
                                                          D2D1_EXTEND_MODE_CLAMP, &gsc)))
        return NULL;
    return gsc;
}

void cvs_radial(saver_canvas *c, float cx, float cy, float rx, float ry,
                D2D1_COLOR_F inner, D2D1_COLOR_F outer, float mid_pos, D2D1_COLOR_F mid)
{
    grad_stop stops[3];
    ID2D1GradientStopCollection *gsc;
    ID2D1RadialGradientBrush *br = NULL;
    D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES bp;
    D2D1_ELLIPSE e;
    if (!c || !c->open || rx <= 0 || ry <= 0) return;
    stops[0].pos = 0.0f; stops[0].color = inner;
    stops[1].pos = mid_pos <= 0 ? 0.5f : mid_pos; stops[1].color = mid;
    stops[2].pos = 1.0f; stops[2].color = outer;
    gsc = make_gsc(c, stops, 3);
    if (!gsc) return;
    bp.center.x = cx; bp.center.y = cy;
    bp.gradientOriginOffset.x = 0; bp.gradientOriginOffset.y = 0;
    bp.radiusX = rx; bp.radiusY = ry;
    if (SUCCEEDED(c->r->lpVtbl->CreateRadialGradientBrush(c->r, &bp, NULL, gsc, &br)) && br) {
        e.point.x = cx; e.point.y = cy; e.radiusX = rx; e.radiusY = ry;
        c->r->lpVtbl->FillEllipse(c->r, &e, (ID2D1Brush *)br);
        rel((IUnknown *)br);
    }
    rel((IUnknown *)gsc);
}

void cvs_linear_rect(saver_canvas *c, float x, float y, float w, float h,
                     float x1, float y1, float x2, float y2,
                     const grad_stop *stops, int count)
{
    ID2D1GradientStopCollection *gsc;
    ID2D1LinearGradientBrush *br = NULL;
    D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES bp;
    D2D1_RECT_F r;
    if (!c || !c->open || w <= 0 || h <= 0) return;
    gsc = make_gsc(c, stops, count);
    if (!gsc) return;
    bp.startPoint.x = x1; bp.startPoint.y = y1;
    bp.endPoint.x = x2; bp.endPoint.y = y2;
    if (SUCCEEDED(c->r->lpVtbl->CreateLinearGradientBrush(c->r, &bp, NULL, gsc, &br)) && br) {
        r.left = x; r.top = y; r.right = x + w; r.bottom = y + h;
        c->r->lpVtbl->FillRectangle(c->r, &r, (ID2D1Brush *)br);
        rel((IUnknown *)br);
    }
    rel((IUnknown *)gsc);
}

void cvs_linear_round(saver_canvas *c, float x, float y, float w, float h, float radius,
                      float x1, float y1, float x2, float y2,
                      const grad_stop *stops, int count)
{
    ID2D1GradientStopCollection *gsc;
    ID2D1LinearGradientBrush *br = NULL;
    D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES bp;
    D2D1_ROUNDED_RECT rr;
    D2D1_RECT_F r;
    if (!c || !c->open || w <= 0 || h <= 0) return;
    gsc = make_gsc(c, stops, count);
    if (!gsc) return;
    bp.startPoint.x = x1; bp.startPoint.y = y1;
    bp.endPoint.x = x2; bp.endPoint.y = y2;
    if (SUCCEEDED(c->r->lpVtbl->CreateLinearGradientBrush(c->r, &bp, NULL, gsc, &br)) && br) {
        if (radius * 2 > h) radius = h / 2;
        if (radius * 2 > w) radius = w / 2;
        r.left = x; r.top = y; r.right = x + w; r.bottom = y + h;
        rr.rect = r; rr.radiusX = radius; rr.radiusY = radius;
        c->r->lpVtbl->FillRoundedRectangle(c->r, &rr, (ID2D1Brush *)br);
        rel((IUnknown *)br);
    }
    rel((IUnknown *)gsc);
}

/* 取（或建）一份缓存的文本布局。文本过长（>=48 字符）不缓存，直接现建。 */
static IDWriteTextLayout *get_layout(saver_canvas *c, const wchar_t *text, float size,
                                     int face, int weight, IDWriteTextFormat *fmt)
{
    int i, len;
    IDWriteTextLayout *layout = NULL;
    if (!c || !fmt) return NULL;
    len = (int)wcslen(text);
    if (len >= (int)(sizeof(c->layouts[0].text) / sizeof(wchar_t))) {
        if (FAILED(c->dwrite->lpVtbl->CreateTextLayout(c->dwrite, text, (UINT32)len,
                                                       fmt, 200000.0f, 200000.0f, &layout)))
            return NULL;
        return layout;
    }
    for (i = 0; i < c->layout_count; ++i) {
        if (c->layouts[i].face == face && c->layouts[i].weight == weight &&
            fabsf(c->layouts[i].size - size) < 0.25f && !wcscmp(c->layouts[i].text, text))
            return c->layouts[i].layout;
    }
    if (FAILED(c->dwrite->lpVtbl->CreateTextLayout(c->dwrite, text, (UINT32)len,
                                                   fmt, 200000.0f, 200000.0f, &layout)) || !layout)
        return NULL;

    if (c->layout_count < (int)(sizeof(c->layouts) / sizeof(c->layouts[0]))) {
        i = c->layout_count++;
    } else {
        i = c->layout_next;
        c->layout_next = (c->layout_next + 1) % (int)(sizeof(c->layouts) / sizeof(c->layouts[0]));
        rel((IUnknown *)c->layouts[i].layout);
    }
    wcsncpy(c->layouts[i].text, text, sizeof(c->layouts[0].text) / sizeof(wchar_t) - 1);
    c->layouts[i].text[sizeof(c->layouts[0].text) / sizeof(wchar_t) - 1] = 0;
    c->layouts[i].size = size;
    c->layouts[i].face = face;
    c->layouts[i].weight = weight;
    c->layouts[i].layout = layout;
    return layout;
}

void cvs_text(saver_canvas *c, const wchar_t *text, float x, float baseline_y,
              float size, int face, int weight, int align, D2D1_COLOR_F color)
{
    IDWriteTextFormat *fmt;
    IDWriteTextLayout *layout = NULL;
    DWRITE_TEXT_METRICS m;
    DWRITE_LINE_METRICS lm;
    UINT line_count = 0;
    D2D1_POINT_2F origin;
    float off = 0.0f;

    if (!c || !c->open || !text || !*text || size <= 0) return;
    fmt = find_fmt(c, size, face, weight);
    if (!fmt) return;
    layout = get_layout(c, text, size, face, weight, fmt);
    if (!layout) return;
    if (FAILED(layout->lpVtbl->GetMetrics(layout, &m))) return;
    if (align == SA_CENTER) off = m.width * 0.5f;
    else if (align == SA_RIGHT) off = m.width;
    memset(&lm, 0, sizeof(lm));
    if (!(SUCCEEDED(layout->lpVtbl->GetLineMetrics(layout, &lm, 1, &line_count)) && line_count > 0))
        lm.baseline = size * 0.8f;
    origin.x = x - off - m.left;
    origin.y = baseline_y - m.top - lm.baseline;
    set_brush(c, color);
    c->r->lpVtbl->DrawTextLayout(c->r, origin, layout, (ID2D1Brush *)c->brush,
                                 D2D1_DRAW_TEXT_OPTIONS_NONE);
}

float cvs_text_w(saver_canvas *c, const wchar_t *text, float size, int face, int weight)
{
    IDWriteTextFormat *fmt;
    IDWriteTextLayout *layout = NULL;
    DWRITE_TEXT_METRICS m;
    if (!c || !text || !*text || size <= 0) return 0.0f;
    fmt = find_fmt(c, size, face, weight);
    if (!fmt) return 0.0f;
    layout = get_layout(c, text, size, face, weight, fmt);
    if (!layout) return 0.0f;
    if (FAILED(layout->lpVtbl->GetMetrics(layout, &m))) return 0.0f;
    return m.width;
}

void cvs_text_fit(saver_canvas *c, wchar_t *buf, int cap, float max_w,
                  float size, int face, int weight)
{
    int len;
    if (!c || !buf || cap < 2) return;
    len = (int)wcslen(buf);
    while (len > 1 && cvs_text_w(c, buf, size, face, weight) > max_w) {
        if (buf[len - 1] == L'…') {
            buf[len - 1] = 0;
            len--;
            continue;
        }
        buf[len - 1] = L'…';
        buf[len] = 0;
        len--;
        if (len < 1) break;
    }
}

void cvs_clip_push(saver_canvas *c, float x, float y, float w, float h)
{
    D2D1_RECT_F r;
    if (!c || !c->open) return;
    r.left = x; r.top = y; r.right = x + w; r.bottom = y + h;
    c->r->lpVtbl->PushAxisAlignedClip(c->r, &r, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
    c->clip_depth++;
}

void cvs_clip_pop(saver_canvas *c)
{
    if (!c || !c->open || c->clip_depth <= 0) return;
    c->r->lpVtbl->PopAxisAlignedClip(c->r);
    c->clip_depth--;
}

void cvs_transform_scale_y(saver_canvas *c, float cy, float sy)
{
    D2D1_MATRIX_3X2_F m;
    if (!c || !c->open) return;
    if (sy < 0.004f) sy = 0.004f;
    m._11 = 1; m._12 = 0;
    m._21 = 0; m._22 = sy;
    m._31 = 0; m._32 = cy * (1.0f - sy);
    c->r->lpVtbl->SetTransform(c->r, &m);
}

void cvs_transform_reset(saver_canvas *c)
{
    D2D1_MATRIX_3X2_F m;
    if (c && c->open) {
        m._11 = 1; m._12 = 0; m._21 = 0;
        m._22 = 1; m._31 = 0; m._32 = 0;
        c->r->lpVtbl->SetTransform(c->r, &m);
    }
}

/* ---- shared formatting helpers ---- */

const wchar_t *s_level_label(const char *level)
{
    if (!strcmp(level, "session")) return L"会话";
    if (!strcmp(level, "weekly") || !strcmp(level, "secondary_window")) return L"周";
    if (!strcmp(level, "monthly")) return L"月";
    if (!strcmp(level, "rolling") || !strcmp(level, "primary_window")) return L"5小时";
    if (!strcmp(level, "code_review")) return L"Code Review";
    if (!strcmp(level, "balance")) return L"余额";
    return L"额度";
}

const wchar_t *s_level_label_en(const char *level)
{
    if (!strcmp(level, "session")) return L"SESSION";
    if (!strcmp(level, "weekly") || !strcmp(level, "secondary_window")) return L"WEEK";
    if (!strcmp(level, "monthly")) return L"MONTH";
    if (!strcmp(level, "rolling") || !strcmp(level, "primary_window")) return L"5H";
    if (!strcmp(level, "code_review")) return L"CODE";
    if (!strcmp(level, "balance")) return L"BALANCE";
    return L"LIMIT";
}

int s_is_balance(const char *level)
{
    return !strcmp(level, "balance");
}

void s_utf8_to_wide(const char *src, wchar_t *dst, int cap)
{
    if (cap <= 0) return;
    dst[0] = 0;
    if (!src || !*src) return;
    MultiByteToWideChar(CP_UTF8, 0, src, -1, dst, cap);
}

void s_reset_text(wchar_t *buf, int cap, long long reset_ms)
{
    long long now_ms = (long long)time(NULL) * 1000LL;
    long long left = reset_ms - now_ms;
    int h, m;
    (void)cap;
    if (reset_ms <= 0) { lstrcpynW(buf, L"—", cap); return; }
    if (left < 0) left = 0;
    h = (int)(left / 3600000LL);
    m = (int)((left % 3600000LL) / 60000LL);
    if (h >= 24) wsprintfW(buf, L"%d天%dh", h / 24, h % 24);
    else if (h >= 1) wsprintfW(buf, L"%dh%dm", h, m);
    else wsprintfW(buf, L"%dm", m < 1 ? 1 : m);
}

void s_format_pct(wchar_t *buf, int cap, double v)
{
    if (v < -900) { lstrcpynW(buf, L"—", cap); return; }
    wsprintfW(buf, L"%d%%", (int)(v + 0.5));
}
