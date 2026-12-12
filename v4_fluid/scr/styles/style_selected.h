/* Selected faces share the same 1600 x 900 data layout. Old keys remain stable. */
#pragma once
#include "style_scene.h"
enum face_id { MORNING, WINDOWS4, INK, NEON, BAY };
static inline sc_rgb blend(unsigned a,unsigned b,float t){
    return sc_mix(sc_color(a),sc_color(b),sc_sat(t));
}
static inline int paint_land(unsigned *dst,int w,int h,int mode){
    float k=fminf(w/1600.f,h/900.f);
    for(int i=0;i<w;i++){
        float x=(i-w*.5f)/k+800, ridge[5];
        for(int n=0;n<5;n++){
            float noise=5*(sc_noise(x*.18f,n)-.5f)+4*sinf(x/21+n);
            ridge[n]=mode==INK ? 395+n*60+45*sinf(x/182+n*2)+15*sinf(x/59+n)+noise-163*sc_sq((x-800)/800)
                : 490-fmaxf(0,1-x/970)*(180-n*34+38*sinf(x/96+n)+19*sinf(x/40)+noise)
                  -fmaxf(0,(x-1250)/350)*(115-n*30+14*sinf(x/35)+noise);
        }
        for(int j=0;j<h;j++){
            float y=(j-h*.5f)/k+450;
            sc_rgb c;
            if(mode==INK){
                static const unsigned hues[]={0xafc2bd,0x8faeaa,0x678b88,0x3e696b,0x23484e};
                c=blend(0xe2eae7,0xf8f6ed,y/450);
                if(sc_sq(x-1205)+sc_sq(y-242)<7225)c=sc_color(0xdf9377);
                for(int n=0;n<5;n++)if(y>=ridge[n])c=blend(hues[n],0xeff3ed,sc_smooth((y-ridge[n]+35)/180));
                c=sc_mix(c,sc_color(0xf2f5ee),sc_smooth((y-510)/115));
            }else if(mode==BAY){
                if(y<490){
                    static const unsigned mountains[]={0x77586b,0x493f5c,0x222e47};
                    c=y<260?blend(0x253455,0xa36b80,y/260):blend(0xa36b80,0xffbf88,(y-260)/230);
                    float d=sc_sq(x-1160)+sc_sq(y-406);
                    c=sc_add(c,sc_color(0xff9748),.39f/(1+d/18000));
                    if(d<4356)c=sc_color(0xfff2c3);
                    for(int n=0;n<3;n++)if(y>=ridge[n])c=sc_color(mountains[n]);
                }else{
                    float z=y-490, wave=sc_noise(x/28,y*.58f);
                    c=blend(0xd48e7b,0x101c32,sc_smooth(z/225));
                    c=sc_add(c,sc_color(0xffdfad),sc_sat(1-z/270)*((wave-.6f)*.4f+sc_soft((x-1160)/(48+z*.45f))*wave*wave));
                }
            }else{
                c=y<500?blend(0x080822,0x772561,y/500):blend(0x361352,0x08091e,(y-500)/185);
                if(y<500){
                    c=sc_add(c,sc_color(0xff563b),.68f/(1+sc_sq((x-800)/345)+sc_sq((y-397)/143)));
                    if(sc_random(i,j)>.9996f)c=sc_color(0xe0d6ff);
                    if(sc_sq(x-800)+sc_sq(y-201)<12769 && y<236 && (y<148 || fmodf(y-148,13)<11-(y-148)*.056f))
                        c=blend(0xffdc87,0xff5381,(y-88)/153);
                }else{
                    float z=y-500, pitch=34+z*.565f;
                    if(fabsf(remainderf(x-800,pitch))<1.2f || (z>4 && fabsf(remainderf(logf(z/5)/logf(1.36f),1))*z<3))
                        c=sc_mix(c,sc_color(0xce7fff),.35f*sc_sat(1-z/320));
                }
            }
            dst[(size_t)j*w+i]=sc_pack(c);
        }
    }
    return 1;
}
static inline void box(sc_view v,float x,float y,float w,float h,float r,unsigned color,float a){
    cvs_fill_round(v.cv,sx(v,x),sy(v,y),w*v.k,h*v.k,r*v.k,rgbhex(color,a));
}
static inline void synth(sc_view v,const saver_state *s){
    for(int j=0;j<2;j++)for(int i=0;i<38;i++){
        float x=j?1590-i*11:i*11;
        float h=(.55f+.34f*sinf(i*.31f+.8f+j)+.16f*cosf(i*.72f))*(188-i*3.7f)+14;
        h*=.87f+.21f*sinf((float)s->t*3.8f+i*.63f+j)+.09f*sinf((float)s->t*6+i*.29f);
        grad_stop stops[]={{0,rgbhex(0xff739d,1)},{.5f,rgbhex(0xcb73ff,1)},{1,rgbhex(0x64eeff,1)}};
        cvs_linear_rect(v.cv,sx(v,x),sy(v,496-h),7*v.k,h*v.k,0,sy(v,496-h),0,sy(v,496),stops,3);
    }
    sc_line(v,0,500,1600,500,2,0xff72ac,1);
    if(!s->show_clock)return;
    int digits[]={s->now.wHour/10,s->now.wHour%10,s->now.wMinute/10,s->now.wMinute%10};
    static const int mask[]={63,6,91,79,102,109,125,7,127,111};
    static const int seg[][4]={{14,10,104,10},{108,22,108,91},{108,121,108,190},{14,202,104,202},{10,121,10,190},{10,22,10,91},{14,106,104,106}};
    for(int d=0;d<4;d++)for(int n=0;n<7;n++){
        float x=494+d*142+(d>=2?94:0);
        const int *a=seg[n];
        sc_line(v,x+a[0]-a[1]*.12f,247+a[1],x+a[2]-a[3]*.12f,247+a[3],18,0xfff4df,(mask[digits[d]%10]&(1<<n))?1:.055f);
    }
    for(int i=0;i<2;i++)cvs_fill_circle(v.cv,sx(v,800-i*10),sy(v,311+i*83),12*v.k,rgbhex(0xfff4df,s->now.wSecond%2?.5f:1));
}
static inline void selected(saver_canvas *cv,const saver_state *s,int w,int h,int mode,saver_paint_bg art){
    sc_view v=sc_start(cv,w,h);v.k*=1.2f;v.accent=s->accent;
    int ed=mode==MORNING,b=mode==WINDOWS4,ink=mode==INK,ne=mode==NEON,bay=mode==BAY;
    unsigned fg=ed?0x274939:ink?0x244343:0xfffaf5;
    wchar_t clock[24],date[64],val[24];
    sc_date(s,date);sc_clock(s,clock);
    int start,turn,n=sc_providers(s,&start,&turn);
    cvs_clear(cv,rgbhex(ed?0xf5f2e9:ink?0xe2eae7:0x141921,1));
    if(art)cvs_backdrop(cv,art,0,s);
    if(ed && (n||s->show_metrics))cvs_fill_rect(cv,sx(v,960),0,w,h,rgbhex(0xe2e8df,1));
    if(ne)synth(v,s);
    if(ink)for(int j=0;j<3;j++){
        float x=1050+j*39,y=j==1?234:264+j*5,r=22-j*4;
        sc_line(v,x-r,y-8,x,y,2,fg,.88f);sc_line(v,x,y,x+r,y-12,2,fg,.88f);
    }
    if(s->show_clock){
        if(ed){
            wchar_t month[24],day[24];
            GetDateFormatW(0x409,0,&s->now,L"MMMM",month,24);
            GetDateFormatW(0x409,0,&s->now,L"dd  /  ddd",day,24);
            CharUpperBuffW(month,lstrlenW(month));CharUpperBuffW(day,lstrlenW(day));
            sc_type(v,month,108,175,27,SF_UI,600,SA_LEFT,fg,1);
            sc_type(v,day,850,175,25,SF_UI,500,SA_RIGHT,fg,1);
            sc_line(v,108,207,850,207,2,fg,1);sc_line(v,108,600,850,600,1,fg,.5f);
            wsprintfW(date,L"%d 年 %d 月 %d 日",s->now.wYear,s->now.wMonth,s->now.wDay);
            sc_type(v,date,108,680,28,SF_UI,400,SA_LEFT,fg,1);
            sc_date(s,date);sc_type(v,date+lstrlenW(date)-3,850,680,28,SF_UI,400,SA_RIGHT,fg,1);
            sc_type(v,clock,475,509,259,SF_SERIF,400,SA_CENTER,fg,1);
        }else{
            float x=b?(s->show_metrics?502:800):bay?120:800;
            if(b)box(v,103,112,s->show_metrics?798:1394,395,46,0xaddbd5,1);
            unsigned col=b?0x192d43:fg;
            sc_type(v,date,x,b?438:bay?142:ne?62:125,26,SF_UI,400,bay?SA_LEFT:SA_CENTER,col,1);
            if(!ne)sc_type(v,clock,x,b?354:bay?356:322,bay?240:222,b?SF_UI:SF_LIGHT,b?400:300,bay?SA_LEFT:SA_CENTER,col,1);
        }
    }
    if(s->show_metrics){
        int count=sc_count(s);
        if(b)box(v,s->show_clock?921:103,112,s->show_clock?576:1394,395,46,0x262f3b,1);
        if(bay)box(v,100,382,625,73,36,0x19223c,.72f);
        for(int i=0;i<count;i++){
            float f=sc_metric(s,i,val);
            if(b){
                float x=(s->show_clock?1209:800)+(i-(count-1)*.5f)*(s->show_clock?128:242);
                unsigned a=i<2?0x9ce6d7:0xbbc4ff;
                cvs_stroke_circle(cv,sx(v,x),sy(v,280),49*v.k,rgbhex(a,.16f),9*v.k);
                if(f>=1)cvs_stroke_circle(cv,sx(v,x),sy(v,280),49*v.k,rgbhex(a,1),9*v.k);
                else if(f>0)cvs_arc(cv,sx(v,x),sy(v,280),49*v.k,-1.570796f,6.283185f*f-1.570796f,rgbhex(a,1),9*v.k);
                sc_type(v,val,x,289,25,SF_UI,600,SA_CENTER,fg,1);
                sc_type(v,sc_label(i),x,382,21,SF_UI,500,SA_CENTER,fg,.87f);
            }else if(ed){
                float x=1040+i*504/count;
                sc_type(v,sc_label(i),x,666,18,SF_UI,400,SA_LEFT,fg,.8f);
                sc_type(v,val,x,718,33,SF_UI,500,SA_LEFT,fg,1);
            }else{
                float x=(ne?338:bay?128:515)+(i+(4-count)*.5f)*(ne?250:147),y=ne?603:bay?427:586;
                sc_type(v,sc_label(i),x,y,19,SF_UI,500,SA_LEFT,fg,.86f);
                sc_type(v,val,x+(ne?171:133),y,23,SF_UI,600,SA_RIGHT,fg,1);
                if(ne)for(int j=0;j<22;j++)box(v,x+j*8,620,6,11,1,j+.5f<f*22?(i<2?0x61f5ee:0xff72ac):0x43375e,1);
            }
        }
    }
    if(n&&ink)sc_line(v,155,622,1445,622,1,fg,.25f);
    if(n&&ed)sc_line(v,1040,596,1520,596,1,fg,.24f);
    for(int i=0;i<n;i++){
        float width=ed?480:b?561:ne?525:560;
        float x=ed?1040:n==1?800-width/2:b?166+i*707:ne?194+i*687:ink?155+i*730:125+i*790;
        float y=ed?215+i*218:b?620:ne?727:700;
        if(b)box(v,x-63,527,687,260,46,0x242d37,1);
        unsigned a=ed?0x438069:ink?0x39837d:bay?0xffc99d:b?(i?0xbbc4ff:0x9ce6d7):(i?0xff72ac:0x61f5ee);
        sc_quota(v,&s->providers[start+i],turn,x,y,width,fg,a,0);
    }
}
