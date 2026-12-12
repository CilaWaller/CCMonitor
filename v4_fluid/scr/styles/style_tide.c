/* 潮汐 — layered cut-paper mountains and a warm, reflected setting sun. */
#include "style_scene.h"

static float tide_ridge(float x,int layer)
{
    float p = x/960.f;
    float rough = (sc_noise(p*4,layer*7.7f)-.5f)*89 + (sc_noise(p*9,11+layer)-.5f)*44
        + (sc_noise(p*22,7+layer)-.5f)*21 + (sc_noise(p*51,12+layer)-.5f)*11
        + (sc_noise(p*128,layer)-.5f)*5 + (sc_noise(p*330,layer)-.5f)*2;
    float q=fabsf((x-1113)/990);
    switch (layer) {
    case 0: return 515-163*q+rough-51*sc_soft((x-1590)/122);
    case 1: return 565-188*q+rough-47*sc_soft((x-560)/230);
    case 2: return 620-182*q+rough*.82f-54*sc_soft((x-1580)/190);
    case 3: return 662-210*q*q+rough*.77f-58*sc_soft((x-338)/197);
    default:return 711-195*q*q+rough*.53f-80*sc_soft((x-1789)/193);
    }
}

static int tide_art(unsigned *dst,int w,int h,const saver_state *s)
{
    (void)s;
    const unsigned hues[]={0xD98773,0xBE6761,0x954F59,0x653D52,0x392D44};
    float k=sc_scale(w,h);
    float ridges[5][1920];
    if (w>1920) return 0;
    for(int i=0;i<w;++i) {
        float x=(i-w*.5f)/k+960;
        for(int n=0;n<5;n++) ridges[n][i]=tide_ridge(x,n);
    }
    for(int j=0;j<h;++j) {
        float y=(j-h*.5f)/k+540;
        float r=(y-631)/449, wave=sc_random(j,776);
        for (int i=0;i<w;++i) {
            float x=(i-w*.5f)/k+960;
            float dx=x-1135,dy=y-416;
            float grain=sc_random(i,j)-.5f;
            float sunDist=sqrtf(dx*dx+dy*dy);
            sc_rgb col=sc_mix(sc_color(0xEBA999),sc_color(0xFFDBAB),sc_smooth((y+150)/610));
            col=sc_mix(col,sc_color(0xF8A470),sc_smooth((y-320)/310));
            col=sc_add(col,sc_color(0xFF9842),sc_light(dx/407,dy/288)*.125f);
            col=sc_mix(col,sc_color(0xFFFFE6),sc_sat((96-sunDist)*k+.5f));
            /* Thin bands of haze break up the flat sky. */
            col=sc_mix(col,sc_color(0xFFF2CE),sc_smooth((sc_noise(x/330,y/18)-.55f)*3)*
                sc_smooth(y/440)*.22f);
            if(y>=631) {
                float a=sc_noise(x/(23+50*r),(y-630)/(1.3f+r*2));
                float b=sc_noise(x/158.f, y/16.f);
                float ripple=(a-.5f)*.19f+(b-.5f)*.11f+(wave-.5f)*.05f;
                float beam=sc_soft((dx+(a-.5f)*144)/(61+173*r));
                col=sc_mix(sc_color(0xF9A772),sc_color(0x4B3250),sc_smooth(r*1.75f+.17f));
                col=sc_add(col,sc_color(0xFFE5AF),ripple+.14f*beam);
                col=sc_mix(col,sc_color(0xFFF1B3),sc_smooth((a+wave*.30f-.62f)*5)*beam*1.6f);
                col=sc_mix(col,sc_color(0x4E344A),sc_smooth((fabsf(dx)-314-466*r+ripple*255)/455)*.83f);
            }
            for(int n=0;n<5;n++) {
                float ridge=ridges[n][i];
                float waterline=631+n*9-fminf(0,ridge-630)*.09f;
                if(ridge>waterline || y<ridge-1/k) continue;
                if(y>waterline && (n<2 || y>waterline+47)) continue;
                float a=sc_sat((y-ridge)*k+.5f);
                if(y>waterline) {
                    float reach=fminf(47,waterline-ridge);
                    a*=.48f*sc_sat(1-(y-waterline)/fmaxf(1,reach))*(.64f+wave*.72f);
                }
                sc_rgb mountain=sc_color(hues[n]);
                float mist=sc_smooth((y-ridge)/160)*.32f + sc_light(dx/385,dy/282)*.58f;
                mountain=sc_mix(mountain,sc_color(0xFFC292),mist*(1-.13f*n));
                col=sc_mix(col,mountain,a);
            }
            col=sc_mix(col,sc_color(0x241C36),sc_smooth((y-650)/228)*.96f);
            col=sc_add(col,sc_color(0xFFFFFF),grain*.025f);
            dst[(size_t)j*w+i]=sc_pack(col);
        }
    }
    return 1;
}
static void tide_render(saver_canvas *cv,const saver_state *s,int w,int h)
{
    sc_view v=sc_start(cv,w,h);v.accent=s->accent;
    const unsigned ink=0x4B2736;
    if (!cvs_backdrop(cv,tide_art,1,s)) {
        grad_stop colors[]={{0,rgbhex(0xF5CDAF,1)},{.46f,rgbhex(0xE6A17C,1)},{.77f,rgbhex(0x281D33,1)}};
        cvs_linear_rect(cv,0,0,w,h,0,0,0,h,colors,3);
    }
    /* Three distant swifts. */
    for(int i=0;i<3;i++) {
        float x=1350+i*49,y=369-i*19-(i==1?15:0),u=(i==0?1:i==1?.73f:.56f);
        sc_line(v,x-13*u,y-5*u,x-6*u,y-4*u,1.2f,ink,.76f);
        sc_line(v,x-6*u,y-4*u,x,y,1.7f,ink,.82f);
        sc_line(v,x,y,x+5*u,y-7*u,1.7f,ink,.8f);
        sc_line(v,x+5*u,y-7*u,x+12*u,y-10*u,1.2f,ink,.71f);
    }
    for(int i=0;i<36;i++) {
        float x=1135+(sc_random(74,i)-.5f)*213;
        float y=639+sc_random(i,35)*87;
        float a=.34f+.30f*sinf((float)s->t*.25f+i*1.4f);
        sc_line(v,x,y,x+4+14*sc_random(i,43),y,1.3f,0xFFF6CF,a);
    }
    if (s->show_clock) {
        wchar_t buf[24],date[64],year[24]; sc_clock(s,buf); sc_date(s,date);
        wsprintfW(year,L"%04d",s->now.wYear);
        sc_type(v,buf,121,277,231,SF_NARROW,500,SA_LEFT,ink,1);
        sc_type(v,year,142,326,23,SF_NARROW,500,SA_LEFT,ink,.8f);
        sc_line(v,221,318,279,318,1.2f,ink,.57f);
        sc_type(v,date,305,327,24,SF_UI,400,SA_LEFT,ink,.98f);
    }
    if (s->show_metrics) {
        int n=sc_count(s);
        float x0=1780-152*n;
        sc_line(v,x0,131,1778,131,1.7f,ink,.61f);
        for(int i=0;i<n;i++) {
            float x=x0+i*152;
            wchar_t buf[16]; sc_metric(s,i,buf);
            sc_type(v,sc_label(i),x,179,20,SF_NARROW,500,SA_LEFT,ink,.77f);
            sc_type(v,buf,x,239,48,SF_NARROW,500,SA_LEFT,ink,.96f);
        }
    }
    if (s->show_quota) {
        int first,turn,n=sc_providers(s,&first,&turn);
        if (!n) sc_type(v,L"暂无配额数据",140,920,21,SF_UI,400,SA_LEFT,0xFFF1DA,.84f);
        for(int i=0;i<n;i++) {
            float x=n==1?597:143+i*909;
            sc_quota(v,&s->providers[first+i],turn,x,854,726,0xFFF0DE,0xFFB58C,2);
        }
        if(n==2) sc_line(v,960,834,960,944,1,0xFFD5B4,.28f);
    }
}
const saver_style ccm_style_tide={L"tide",L"潮汐",sc_init,sc_release,tide_render,1};
