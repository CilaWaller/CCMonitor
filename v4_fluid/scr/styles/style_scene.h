/* Small shared colour, sizing and data helpers for the three illustrated faces. */
#ifndef CCM_STYLE_SCENE_H
#define CCM_STYLE_SCENE_H
#include "style_api.h"
#include <stdlib.h>

typedef struct { float r, g, b; } sc_rgb;
static inline sc_rgb sc_color(unsigned c)
{
    return (sc_rgb){ (c >> 16) & 255, (c >> 8) & 255, c & 255 };
}
static inline float sc_sat(float t) { return t < 0 ? 0 : (t > 1 ? 1 : t); }
static inline float sc_smooth(float t) { t = sc_sat(t); return t * t * (3.f - 2.f * t); }
static inline float sc_sq(float x) { return x * x; }
static inline float sc_soft(float x) { return 1.f / (1.f + x * x); }
static inline float sc_light(float x, float y)
{
    float d = 1.f + x*x + y*y;
    return 1.f / (d*d);
}
static inline sc_rgb sc_mix(sc_rgb a, sc_rgb b, float t)
{
    t = sc_sat(t);
    return (sc_rgb){ a.r + t*(b.r-a.r), a.g + t*(b.g-a.g), a.b + t*(b.b-a.b) };
}
static inline sc_rgb sc_add(sc_rgb a, sc_rgb b, float t)
{
    return (sc_rgb){ a.r + b.r*t, a.g + b.g*t, a.b + b.b*t };
}
static inline unsigned sc_byte(float v) { return v <= 0 ? 0 : v >= 255 ? 255 : (unsigned)(v + .5f); }
static inline unsigned sc_pack(sc_rgb a) { return 0xff000000u | (sc_byte(a.r)<<16) | (sc_byte(a.g)<<8) | sc_byte(a.b); }
static inline float sc_random(int x, int y)
{
    unsigned a = (unsigned)x * 0x4f9939f5u + (unsigned)y * 0x1ef1565bu;
    a ^= a >> 16; a *= 0x7feb352du; a ^= a >> 15; a *= 0x846ca68bu; a ^= a >> 16;
    return (a & 0xffffu) / 65535.f;
}
static inline float sc_noise(float x, float y)
{
    int i = (int)floorf(x), j = (int)floorf(y);
    float a = sc_smooth(x - i), b = sc_smooth(y - j);
    return (1.f-b) * ((1.f-a)*sc_random(i,j) + a*sc_random(i+1,j)) +
           b * ((1.f-a)*sc_random(i,j+1) + a*sc_random(i+1,j+1));
}
static inline float sc_scale(int w, int h) { return fminf(w/1920.f, h/1080.f); }
typedef struct { saver_canvas *cv; float k, dx, dy; unsigned accent; } sc_view;
static inline sc_view sc_start(saver_canvas *cv, int w, int h)
{
    float k = sc_scale(w,h);
    return (sc_view){cv,k,w*.5f-960*k,h*.5f-540*k,0};
}
static inline float sx(sc_view v,float x) { return v.dx+x*v.k; }
static inline float sy(sc_view v,float y) { return v.dy+y*v.k; }
static inline void sc_type(sc_view v,const wchar_t *txt,float x,float y,float size,
                           int face,int weight,int align,unsigned col,float alpha)
{
    cvs_text(v.cv,txt,sx(v,x),sy(v,y),v.k*size,face,weight,align,rgbhex(col,alpha));
}
static inline void sc_line(sc_view v,float x1,float y1,float x2,float y2,float sw,unsigned col,float a)
{
    cvs_line(v.cv,sx(v,x1),sy(v,y1),sx(v,x2),sy(v,y2),rgbhex(col,a),sw*v.k);
}
static inline void sc_init(const saver_state *s) { (void)s; }
static inline void sc_release(void) {}
static inline void sc_date(const saver_state *s, wchar_t *date)
{
    static const wchar_t *days[] = { L"日",L"一",L"二",L"三",L"四",L"五",L"六" };
    wsprintfW(date,L"%d月%d日    星期%s",s->now.wMonth,s->now.wDay,days[s->now.wDayOfWeek%7]);
}
static inline void sc_clock(const saver_state *s, wchar_t *clock)
{
    wsprintfW(clock,L"%02d:%02d",s->now.wHour,s->now.wMinute);
}
static inline int sc_count(const saver_state *s) { return s->sys.has_gpu && s->sys.has_cuda ? 4 : 2; }
static inline const wchar_t *sc_label(int i)
{
    static const wchar_t *lab[] = { L"CPU",L"RAM",L"CUDA",L"VRAM" };
    return lab[i];
}
static inline float sc_metric(const saver_state *s, int i, wchar_t *out)
{
    double data[] = { s->sys.cpu,s->sys.mem,s->sys.cuda,s->sys.vram };
    double n = data[i];
    if (!s->sampled || !isfinite(n) || n < 0 || n > 100) {
        lstrcpynW(out,L"—",16);
        return 0;
    }
    s_format_pct(out,16,n);
    return (float)n * .01f;
}

/* A pair of providers at a time. Each turn covers two usage rows plus the
 * balance in the heading. Cycle additional providers and levels without
 * silently dropping them. No quota reads or account data are cached in art. */
static inline int sc_providers(const saver_state *s, int *start, int *turn)
{
    int n = s->provider_count > 8 ? 8 : s->provider_count;
    int pairs = (n+1)/2;
    int page = (int)(s->t/18.);
    if (pairs <= 0 || !s->show_quota) { *start = *turn = 0; return 0; }
    *start = (page % pairs)*2;
    *turn = page / pairs;
    return (n-*start > 1) ? 2 : 1;
}
static inline void sc_quota(sc_view v, const saver_provider *p, int turn,
                             float x, float top, float w, unsigned ink, unsigned accent, int skin)
{
    if(v.accent)accent=v.accent;
    wchar_t name[128], amount[96] = L"", val[24], reset[32];
    int rows[8], n = 0;
    s_utf8_to_wide(p->name,name,128);
    if (!name[0]) s_utf8_to_wide(p->id,name,128);
    for (int i=0; i<p->count && i<8; ++i) {
        const saver_row *row = &p->rows[i];
        if (s_is_balance(row->level)) {
            s_utf8_to_wide(row->extra,amount,96);
            if (!amount[0]) lstrcpynW(amount,L"—",96);
        } else rows[n++] = i;
    }
    cvs_text_fit(v.cv,name,128,(w-218)*v.k,25*v.k,SF_UI,600);
    sc_type(v,name,x,top,25,SF_UI,600,SA_LEFT,ink,1);
    if (amount[0]) {
        cvs_text_fit(v.cv,amount,96,146*v.k,21*v.k,SF_SEMI,600);
        sc_type(v,amount,x+w,top,21,SF_SEMI,600,SA_RIGHT,accent,1);
        sc_type(v,L"余额",x+w-cvs_text_w(v.cv,amount,21*v.k,SF_SEMI,600)/v.k-12,top-1,16,SF_UI,400,SA_RIGHT,ink,.75f);
    }
    if (!n) {
        if (!amount[0]) sc_type(v,L"暂无读数",x,top+51,18,SF_UI,400,SA_LEFT,ink,.74f);
        return;
    }
    int first=(turn%((n+1)/2))*2;
    for (int j=0; j<2 && first+j<n; ++j) {
        const saver_row *r=&p->rows[rows[first+j]];
        float y=top+46+42*j;
        double left=s_remain(r);
        if (!isfinite(left) || left<0 || left>100) { lstrcpynW(val,L"—",24); left=0; }
        else s_format_pct(val,24,left);
        const wchar_t *level = !strcmp(r->level,"code_review") ? L"审查" : s_level_label(r->level);
        sc_type(v,level,x,y,18,SF_UI,400,SA_LEFT,ink,.91f);
        float a=x+79, b=x+w-162;
        float end=a+(b-a)*(float)(left/100);
        sc_line(v,a,y-7,b,y-7,skin==0?7:3,ink,.18f);
        if (end>a) sc_line(v,a,y-7,end,y-7,skin==0?7:3,accent,.98f);
        if (skin==1 && end>a) cvs_fill_circle(v.cv,sx(v,end),sy(v,y-7),v.k*4,rgbhex(accent,1));
        sc_type(v,val,x+w-96,y,22,SF_SEMI,600,SA_RIGHT,ink,1);
        s_reset_text(reset,32,r->reset_ms);
        cvs_text_fit(v.cv,reset,32,82*v.k,17*v.k,SF_UI,400);
        sc_type(v,reset,x+w,y,17,SF_UI,400,SA_RIGHT,ink,.73f);
    }
}
#endif
