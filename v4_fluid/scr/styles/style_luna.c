/* 月相 — an illuminated satellite over a quiet star field. */
#include "style_scene.h"

static int luna_art(unsigned *dst, int w, int h, const saver_state *s)
{
    (void)s;
    float k=sc_scale(w,h);
    for (int j=0;j<h;++j) {
        float y=(j-h*.5f)/k+540, v=(y-401)/308;
        for (int i=0;i<w;++i) {
            float x=(i-w*.5f)/k+960, u=(x-1390)/308;
            float rad=sqrtf(u*u+v*v), rim=rad-1;
            float grain=sc_random(i,j)-.5f;
            sc_rgb col=sc_mix(sc_color(0x050A19),sc_color(0x090D20),sc_smooth(y/850));
            float neb=sc_light((x-1440)/830,(y-365)/602);
            col=sc_add(col,sc_color(0x3C337C),neb);
            col=sc_add(col,sc_color(0x183962),sc_light((x-830)/990,(y-30)/280));
            if (rad <= 1) {
                float z=sqrtf(fmaxf(0,1-u*u-v*v));
                /* Surface noise follows the sphere instead of the display plane. */
                float a=3*u+1.7f*z, b=2.4f*v-2.2f*z;
                float rock=.43f*sc_noise(a,b)+.26f*sc_noise(2.2f*a,2.2f*b)
                          +.16f*sc_noise(5*a,5*b)+.09f*sc_noise(13*a,13*b)
                          +.06f*sc_noise(43*a,43*b);
                float fine=sc_noise(102*a,102*b)-.5f;
                float sun=(-.79f*u-.59f*v-.52f*z)+(rock-.5f)*.17f+fine*.038f;
                float light=sc_smooth((sun+.27f)*.94f);
                float mist=sc_soft((sun+.07f)*4.f);
                sc_rgb shadow=sc_mix(sc_color(0x06091A),sc_color(0x282251),.08f+rock*.21f+mist*.41f);
                sc_rgb star=sc_mix(sc_color(0x494ECB),sc_color(0xCED8FF),light);
                star=sc_mix(star,sc_color(0xBB77F0),sc_smooth((v+.65f)*.89f)*.76f);
                col=sc_mix(shadow,star,light*(.65f+.72f*rock+fine*.18f));
                col=sc_add(col,sc_color(0x8364D6),mist*.18f);
                col=sc_add(col,sc_color(0x8DABFF),sc_soft(rim*35)*(.15f+.85f*light));
                col=sc_add(col,sc_color(0xADC6FF),sc_soft(rim*222)*(.26f+.68f*light));
                col=sc_add(col,sc_color(0xFFFFFF),grain*(.014f+.055f*light));
            } else {
                float lit=sc_sat(.4f-.48f*u-.48f*v);
                col=sc_add(col,sc_color(0x516AD0),sc_soft(rim*3)*(.10f+.28f*lit));
                col=sc_add(col,sc_color(0xABBAFF),sc_soft(rim*28)*(.07f+.32f*lit));
                col=sc_add(col,sc_color(0xCADFFF),sc_soft(rim*250)*(.22f+.52f*lit));
                col=sc_add(col,sc_color(0xFFFFFF),grain*.011f);
                if (grain>.4991f) col=sc_add(col,sc_color(0xABBBDB),sc_random(j+77,i+31)*.56f);
            }
            dst[(size_t)j*w+i]=sc_pack(col);
        }
    }
    return 1;
}

static void luna_render(saver_canvas *cv,const saver_state *s,int w,int h)
{
    sc_view v=sc_start(cv,w,h);v.accent=s->accent;
    if (!cvs_backdrop(cv,luna_art,1,s)) cvs_clear(cv,rgbhex(0x090C20,1));
    for (int i=0;i<240;i++) {
        float x=sc_random(82,i)*1920, y=sc_random(i,711)*1020;
        if (sc_sq(x-1390)+sc_sq(y-401)<311*311) continue;
        if (i%19==0 && (y>752 || (x<779 && y>140 && y<706))) continue;
        float a=.54f+.20f*sinf((float)s->t*.24f+i*16.93f);
        float r=(i%19==0?2.0f:.45f+sc_random(i,534)*.85f)*v.k;
        cvs_fill_circle(cv,sx(v,x),sy(v,y),r,rgbhex(0xE0E7FF,a));
        if (i%19==0) {
            cvs_radial(cv,sx(v,x),sy(v,y),r*12,r*12,rgbhex(0xB9C9FF,.42f),rgbhex(0xA3A9FA,0),.26f,rgbhex(0x97B4FF,.09f));
            sc_line(v,x-5,y,x+5,y,.7f,0xD7DFFF,a);
            sc_line(v,x,y-7,x,y+7,.7f,0xD7DFFF,a);
        }
    }
    /* Inclined orbit. The far half disappears behind the moon. */
    float lastx=0,lasty=0;
    for(int i=0;i<=230;++i) {
        float a=(float)i*.0273182f;
        float x=1390+490*cosf(a)+33*sinf(a), y=401-162*cosf(a)+99*sinf(a);
        if(i>0 && (sinf(a)>0 || sc_sq(x-1390)+sc_sq(y-401)>312*312))
            sc_line(v,lastx,lasty,x,y,1.05f,0xD5D7FF,sinf(a)>0?.41f:.15f);
        lastx=x; lasty=y;
    }
    float phase=2.78f+.22f*sinf((float)s->t*.012f);
    float mx=1390+490*cosf(phase)+33*sinf(phase),my=401-162*cosf(phase)+99*sinf(phase);
    cvs_radial(cv,sx(v,mx),sy(v,my),34*v.k,34*v.k,rgbhex(0xF4D5FF,.98f),rgbhex(0xB896F2,0),.32f,rgbhex(0xBDA4FF,.22f));
    cvs_fill_circle(cv,sx(v,mx),sy(v,my),5*v.k,rgbhex(0xFFF0FF,1));

    if (s->show_clock) {
        wchar_t clock[12],date[64];
        sc_clock(s,clock); sc_date(s,date);
        float lift=s->show_metrics?0:85;
        sc_type(v,date,151,192+lift,29,SF_UI,400,SA_LEFT,0xD8E1FF,.92f);
        sc_type(v,clock,127,431+lift,256,SF_LIGHT,200,SA_LEFT,0xF6F8FF,1);
    }
    if (s->show_metrics) {
        unsigned accents[] = {0x9DE7FF,0x96B1FF,0xC7A5FC,0xEBC7F9};
        int n=sc_count(s);
        float y=s->show_clock?591:423;
        for (int i=0;i<n;i++) {
            float x=208+i*164, r=52;
            wchar_t buf[16]; float value=sc_metric(s,i,buf);
            cvs_stroke_circle(cv,sx(v,x),sy(v,y),r*v.k,rgbhex(0xD8DDFF,.16f),4*v.k);
            if (value>0) cvs_arc(cv,sx(v,x),sy(v,y),r*v.k,-90,-90+360*value,rgbhex(accents[i],1),5*v.k);
            sc_type(v,buf,x,y+9,26,SF_SEMI,600,SA_CENTER,0xFAFBFF,1);
            sc_type(v,sc_label(i),x,y+93,18,SF_SEMI,500,SA_CENTER,0xC4CBE7,.96f);
        }
    }
    if (s->show_quota) {
        int first,turn,n=sc_providers(s,&first,&turn);
        sc_line(v,150,781,1770,781,1,0xD9DBFB,.25f);
        if(!n) sc_type(v,L"暂无配额数据",150,853,20,SF_UI,400,SA_LEFT,0xD6D8F5,.76f);
        for(int i=0;i<n;++i) {
            float x=n==1?610:151+882*i;
            sc_quota(v,&s->providers[first+i],turn,x,850,731,0xEDF0FF,i?0xC3AFF7:0x8BDCFB,1);
        }
    }
}
const saver_style ccm_style_luna={L"luna",L"月相",sc_init,sc_release,luna_render,1};
