/*
 * style_poster.c — theme "poster" (满幅海报)
 *
 * 设计基准：proposals/d_poster/spec.md（1920x1080 原生，4K 整数 x2）。
 * 时间即画面：巨号时钟为唯一视觉主体，无卡片 / 边框 / 圆角容器 / 进度环 / 图标；
 * 全幅仅 3 条直线（1 条中性灰基线 + 2 条配额电蓝细行），单强调色 #3D7BFF。
 * 坐标按 1080p 基准推导，k = H/1080 等比缩放；4K 下主字自动约 1860px。
 */
#include "style_api.h"
#include "theme_api.h"

/* ---- palette (spec §3) ---- */
#define P_FG   0xF2F3F5  /* 霜白 主文字 */
#define P_MUT  0x8A8F98  /* 次级灰 */
#define P_FNT  0x565B63  /* 弱化灰 */
#define P_RULE 0x26292F  /* 基线中性灰 */
#define P_ACC  0x3D7BFF  /* 电蓝（唯一强调色） */

/* 时钟基础字号（1080p 基准，k 等比）；按全局墨迹 626–670px 实测标定 */
#define CLOCK_BASE_SIZE 890.0f

static int g_inited;
static int g_last_min;
static double g_min_t;
static float g_clock_size;   /* 首帧量宽后缓存，后续帧不重复测量巨号字 */
static int g_clock_w;        /* 缓存对应的画布尺寸；换分辨率必须重算字号 */
static int g_clock_h;
static float g_w_hh;         /* 两段数字宽度缓存（首帧量一次） */
static float g_w_mm;

static const wchar_t *WD_ZH[7] = { L"星期日", L"星期一", L"星期二", L"星期三",
                                   L"星期四", L"星期五", L"星期六" };
static const wchar_t *WD_EN[7] = { L"SUNDAY", L"MONDAY", L"TUESDAY", L"WEDNESDAY",
                                   L"THURSDAY", L"FRIDAY", L"SATURDAY" };
static const wchar_t *MO_EN[12] = { L"JAN", L"FEB", L"MAR", L"APR", L"MAY", L"JUN",
                                    L"JUL", L"AUG", L"SEP", L"OCT", L"NOV", L"DEC" };

/* 指标条：label / 取值 / 是否可用 */
typedef struct { const wchar_t *label; double v; int ok; } metric_item;

static void po_init(const saver_state *st)
{
    (void)st;
    g_inited = 0;
    g_last_min = -1;
    g_min_t = -100.0;
    g_clock_size = 0.0f;
    g_clock_w = 0;
    g_clock_h = 0;
    g_w_hh = 0.0f;
    g_w_mm = 0.0f;
}

static void po_release(void) { }

/* 背景：极轻径向渐变（spec §3，明度差 ±3% 内） */
static void po_background(saver_canvas *c, int W, int H)
{
    float fw = (float)W, fh = (float)H;
    cvs_clear(c, rgbhex(0x060709, 1.0f));
    cvs_radial(c, fw * 0.28f, fh * 0.18f, fw * 0.75f, fh * 0.55f,
               rgbhex(0x0C0E12, 1.0f), rgbhex(0x060709, 1.0f), 0.52f,
               rgbhex(0x08090B, 1.0f));
}

/* 左缘竖排品牌：canvas 无 90° 旋转变换原语，退化为逐字竖排堆叠（见 deviations.md） */
static void po_brand(saver_canvas *c, int H, float k)
{
    static const wchar_t *brand = L"CCMONITOR";
    float x = 26.0f * k;
    float line = 13.0f * k * 1.35f;
    float y0 = (float)H * 0.5f - (float)(wcslen(brand) - 1) * line * 0.5f;
    size_t i;
    for (i = 0; brand[i]; ++i) {
        wchar_t ch[2] = { brand[i], 0 };
        cvs_text(c, ch, x, y0 + (float)i * line, 13.0f * k, SF_UI, 400, SA_CENTER,
                 rgbhex(P_FNT, 1.0f));
    }
}

/* 右上退出提示（常驻边缘） */
static void po_exit(saver_canvas *c, int W, float k)
{
    cvs_text(c, L"移动鼠标或键盘退出", (float)W - 67.0f * k, 47.0f * k,
             17.0f * k, SF_UI, 400, SA_RIGHT, rgbhex(P_FNT, 1.0f));
}

/* 左下日期块：英文小标 + 中文日期；中文日期在时钟/配额关闭时放大一档补位 */
static void po_date(saver_canvas *c, const saver_state *st, float k,
                    int date_big)
{
    wchar_t en[64], zh[64];
    int wd = st->now.wDayOfWeek;
    if (wd < 0 || wd > 6) wd = 0;

    wsprintfW(en, L"%s · %02d %s %04d", WD_EN[wd], (int)st->now.wDay,
              MO_EN[st->now.wMonth - 1], (int)st->now.wYear);
    wsprintfW(zh, L"%d年%d月%d日 · %s", (int)st->now.wYear, (int)st->now.wMonth,
              (int)st->now.wDay, WD_ZH[wd]);

    cvs_text(c, en, 67.0f * k, 816.0f * k, 17.0f * k, SF_UI, 400, SA_LEFT,
             rgbhex(P_MUT, 1.0f));
    cvs_text(c, zh, 67.0f * k, 840.0f * k, (date_big ? 22.0f : 18.0f) * k,
             SF_UI, 400, SA_LEFT, rgbhex(P_FG, 1.0f));
}

/* 底部指标条；无 GPU/CUDA 时只留 CPU/RAM，间距在剩余项间重分配 */
static void po_metrics(saver_canvas *c, const saver_state *st, int H,
                       float k, int main_type)
{
    metric_item items[4];
    int n = 0, i;
    float x = 67.0f * k;
    float y = main_type ? (float)H * 0.5f : (float)H - 57.0f * k;
    float size = main_type ? 26.0f * k : 18.0f * k;
    float gap;

    items[n].label = L"CPU";  items[n].v = st->sampled ? st->sys.cpu : -1;
    items[n].ok = items[n].v >= 0; ++n;
    items[n].label = L"RAM";  items[n].v = st->sampled ? st->sys.mem : -1;
    items[n].ok = items[n].v >= 0; ++n;
    if (st->sys.has_cuda) {
        items[n].label = L"CUDA"; items[n].v = st->sampled ? st->sys.cuda : -1;
        items[n].ok = items[n].v >= 0; ++n;
        items[n].label = L"VRAM"; items[n].v = st->sampled ? st->sys.vram : -1;
        items[n].ok = items[n].v >= 0; ++n;
    }
    gap = main_type ? 96.0f * k : (n == 2 ? 80.0f * k : 53.0f * k);

    for (i = 0; i < n; ++i) {
        wchar_t val[16];
        float lw, vw;
        if (items[i].ok) s_format_pct(val, 16, items[i].v);
        else lstrcpynW(val, L"—", 16);

        cvs_text(c, items[i].label, x, y, size, SF_UI, 400, SA_LEFT,
                 rgbhex(P_MUT, 1.0f));
        lw = cvs_text_w(c, items[i].label, size, SF_UI, 400);
        vw = cvs_text_w(c, val, size, SF_SEMI, 600);
        cvs_text(c, val, x + lw + 8.0f * k, y, size, SF_SEMI, 600, SA_LEFT,
                 rgbhex(P_FG, 1.0f));
        x += lw + vw + 8.0f * k + gap;
    }
}

/* 右下配额块：标题 + 最多两个供应商细行；电蓝仅用于百分比与两条 180px 细行 */
static void po_quota(saver_canvas *c, const saver_state *st, int W, int H,
                     float k, int bottom_43)
{
    float M = 67.0f * k;
    float L = (float)W - M - 672.0f * k;
    float block_bottom = (bottom_43 ? 43.0f : 106.0f) * k;
    float row2 = (float)H - block_bottom - 18.0f * k;
    float row1 = row2 - 60.0f * k;
    float title = row1 - 53.0f * k;
    int i;

    cvs_text(c, L"配额监控 · 剩余比例", L, title, 13.0f * k, SF_UI, 400, SA_LEFT,
             rgbhex(P_FNT, 1.0f));

    if (st->provider_count == 0) {
        cvs_text(c, L"未配置供应商", L, row1, 17.0f * k, SF_UI, 400, SA_LEFT,
                 rgbhex(P_FNT, 1.0f));
        return;
    }

    for (i = 0; i < st->provider_count && i < 2; ++i) {
        const saver_provider *p = &st->providers[i];
        wchar_t name[128];
        float py = (i == 0) ? row1 : row2;
        int k2;
        int cell = 0;
        float col_x[3] = { L + 156.0f * k, L + 300.0f * k, L + 430.0f * k };

        s_utf8_to_wide(p->name, name, 128);
        cvs_text_fit(c, name, 128, 156.0f * k, 17.0f * k, SF_SEMI, 600);
        cvs_text(c, name, L, py, 17.0f * k, SF_SEMI, 600, SA_LEFT,
                 rgbhex(P_FG, 1.0f));

        if (p->count == 0) {
            const wchar_t *state = (p->error[0] == 0 || strcmp(p->error, "无数据") == 0)
                                       ? L"正在查询…"
                                       : (p->status == 2 ? L"凭据失效"
                                                         : (p->status == 3 ? L"未验证" : L"查询失败"));
            cvs_text(c, state, col_x[0], py, 17.0f * k, SF_UI, 400, SA_LEFT,
                     rgbhex(P_FNT, 1.0f));
            continue;
        }

        for (k2 = 0; k2 < p->count && k2 < 3; ++k2) {
            const saver_row *r = &p->rows[k2];
            double remain = s_remain(r);

            if (s_is_balance(r->level)) {
                wchar_t amount[96];
                s_utf8_to_wide(r->extra, amount, 96);
                cvs_text(c, L"余额", col_x[2], py, 17.0f * k, SF_UI, 400, SA_LEFT,
                         rgbhex(P_MUT, 1.0f));
                cvs_text(c, amount[0] ? amount : L"—", col_x[2] + 56.0f * k, py,
                         17.0f * k, SF_SEMI, 600, SA_LEFT, rgbhex(P_FG, 1.0f));
                cvs_text(c, L"按量计费", (float)W - M, py, 17.0f * k, SF_UI, 400,
                         SA_RIGHT, rgbhex(P_FNT, 1.0f));
                continue;
            }

            if (cell > 1) continue;
            {
                wchar_t pct[32];
                float cx0 = col_x[cell];
                cvs_text(c, s_level_label(r->level), cx0, py, 17.0f * k, SF_UI, 400,
                         SA_LEFT, rgbhex(P_MUT, 1.0f));
                if (remain >= 0) {
                    s_format_pct(pct, 32, remain);
                    cvs_text(c, pct, cx0 + 72.0f * k, py, 17.0f * k, SF_SEMI, 700,
                             SA_LEFT, rgbhex(st->accent ? st->accent : P_ACC, 1.0f));
                } else {
                    cvs_text(c, L"—", cx0 + 72.0f * k, py, 17.0f * k, SF_SEMI, 700,
                             SA_LEFT, rgbhex(P_FNT, 1.0f));
                }
                ++cell;
            }
        }

        /* 配额电蓝细行（3 条直线中的第 2、3 条） */
        cvs_line(c, L, py + 7.0f * k, L + 180.0f * k, py + 7.0f * k,
                 rgbhex(st->accent ? st->accent : P_ACC, 1.0f), 1.0f);
    }
}

static void po_render(saver_canvas *c, const saver_state *st, int W, int H)
{
    float k = (float)H / 1080.0f;
    float M = 67.0f * k;
    int clock_on = st->show_clock != 0;
    int quota_on = st->show_quota != 0;
    int metrics_on = st->show_metrics != 0;

    po_background(c, W, H);
    po_exit(c, W, k);
    po_brand(c, H, k);

    /* ---- 巨号时钟 + 基线 ---- */
    if (clock_on) {
        wchar_t hh[4], mm[4];
        float size, w_hh, colon_x, colon_side, mm_x;
        float cap_h, center_y;
        D2D1_COLOR_F fg = rgbhex(P_FG, 1.0f);

        if (!g_inited) {
            g_last_min = st->now.wMinute;
            g_min_t = -100.0;
            g_inited = 1;
        }
        if (st->now.wMinute != g_last_min) {
            g_last_min = st->now.wMinute;
            g_min_t = st->t;
        }

        wsprintfW(hh, L"%02d", (int)st->now.wHour);
        wsprintfW(mm, L"%02d", (int)st->now.wMinute);

        /* 首帧量宽后复用；分辨率一旦变化必须重新量，否则从预览/1080p
         * 切到 4K 时沿用旧字号，时钟只按 1080p 大小画，看起来没有放大。 */
        size = (g_clock_size > 0.0f && g_clock_w == W && g_clock_h == H)
             ? g_clock_size
             : CLOCK_BASE_SIZE * k;
        if (g_clock_size <= 0.0f || g_clock_w != W || g_clock_h != H) {
            float w0 = cvs_text_w(c, hh, size, SF_NARROW_BOLD, 700);
            float w1 = cvs_text_w(c, mm, size, SF_NARROW_BOLD, 700);
            float total = w0 + w1 + size * 0.16f * 2.0f + size * 0.105f;
            float maxw = (float)W - 2.0f * 67.0f * k;
            if (total > maxw && total > 0.0f) size *= maxw / total;
            g_clock_size = size;
            g_clock_w = W;
            g_clock_h = H;
            g_w_hh = cvs_text_w(c, hh, size, SF_NARROW_BOLD, 700);
            g_w_mm = cvs_text_w(c, mm, size, SF_NARROW_BOLD, 700);
        }
        w_hh = g_w_hh;

        /* 分钟切换 120ms 淡入（动效 #2）；无变化时不触发重绘 */
        {
            double dt = st->t - g_min_t;
            if (dt < 0.12) fg.a = (float)(dt / 0.12);
            if (fg.a < 0.02f) fg.a = 0.02f;
        }

        colon_side = size * 0.105f;
        colon_x = M + w_hh + size * 0.16f;
        mm_x = colon_x + colon_side + size * 0.16f;
        cap_h = size * 0.71f;
        center_y = 774.0f * k - cap_h * 0.5f;

        cvs_text(c, hh, M, 774.0f * k, size, SF_NARROW_BOLD, 700, SA_LEFT, fg);
        cvs_text(c, mm, mm_x, 774.0f * k, size, SF_NARROW_BOLD, 700, SA_LEFT, fg);

        /* 方块冒号：两段数字之间两个矩形，不用字体字形冒号 */
        cvs_fill_rect(c, colon_x, center_y - cap_h * 0.25f - colon_side * 0.5f,
                      colon_side, colon_side, fg);
        cvs_fill_rect(c, colon_x, center_y + cap_h * 0.25f - colon_side * 0.5f,
                      colon_side, colon_side, fg);

        /* 基线细带（3 条直线中的第 1 条），与时间基线对齐 */
        cvs_line(c, M, 782.0f * k, (float)W - M, 782.0f * k,
                 rgbhex(P_RULE, 1.0f), 1.0f);
    }

    /* ---- 日期块 ---- */
    po_date(c, st, k, !clock_on || !quota_on);

    /* ---- 指标条 ---- */
    if (metrics_on) po_metrics(c, st, H, k, !clock_on);

    /* ---- 配额块 ---- */
    if (quota_on) po_quota(c, st, W, H, k, !metrics_on);
}

const saver_style ccm_style_poster = { L"poster", L"满幅海报", po_init, po_release, po_render, 1 };
