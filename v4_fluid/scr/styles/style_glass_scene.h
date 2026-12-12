#pragma once
#include "style_scene.h"

static inline int pr_bound(int i,int limit) { return i<0 ? 0 : (i>=limit ? limit-1 : i); }
static float pr_box(const unsigned *sum, int stride, int x,int y,int r)
{
    int a=x-r,b=x+r+1,u=(y-r)*stride,v=(y+r+1)*stride;
    return (float)(sum[v+b]-sum[v+a]-sum[u+b]+sum[u+a])/(255.f*(2*r+1)*(2*r+1));
}

static int pr_clock(unsigned *dst,int w,int h,const saver_state *s,float cy)
{
    wchar_t txt[12];
    float k=sc_scale(w,h);
    int mw=(int)(1250*k),mh=(int)(466*k),ok=0;
    if(mw<24||mh<20) return 0;
    unsigned *mask=NULL,*sum=NULL,*soft=NULL,*source=NULL;
    BITMAPINFO info={0};
    info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth=mw; info.bmiHeader.biHeight=-mh;
    info.bmiHeader.biBitCount=32; info.bmiHeader.biCompression=BI_RGB;
    info.bmiHeader.biPlanes=1;
    HDC dc=CreateCompatibleDC(NULL);
    if(!dc) return 0;
    HBITMAP bitmap=CreateDIBSection(dc,&info,DIB_RGB_COLORS,(void **)&mask,NULL,0);
    HFONT font=CreateFontW(-(int)(361*k),0,0,0,700,FALSE,FALSE,FALSE,DEFAULT_CHARSET,
        OUT_DEFAULT_PRECIS,CLIP_DEFAULT_PRECIS,ANTIALIASED_QUALITY,DEFAULT_PITCH,L"Segoe UI");
    HGDIOBJ oldbitmap=NULL,oldfont=NULL;
    if(!bitmap || !font || !mask) goto cleanup;
    oldbitmap=SelectObject(dc,bitmap); oldfont=SelectObject(dc,font);
    memset(mask,0,(size_t)mw*mh*4);
    SetBkMode(dc,TRANSPARENT); SetTextColor(dc,RGB(255,255,255));
    sc_clock(s,txt);
    SIZE ext={0};
    GetTextExtentPoint32W(dc,txt,lstrlenW(txt),&ext);
    TextOutW(dc,(mw-ext.cx)/2,(mh-ext.cy)/2,txt,lstrlenW(txt));
    GdiFlush();
    int stride=mw+1;
    sum=calloc((size_t)stride*(mh+1),sizeof(unsigned));
    source=malloc((size_t)mw*mh*sizeof(unsigned));
    soft=calloc((size_t)stride*(mh+1),sizeof(unsigned));
    if (!sum || !soft || !source) goto cleanup;
    int x0=mw,x1=0,y0=mh,y1=0;
    for(int j=0;j<mh;++j) {
        unsigned row=0;
        for(int i=0;i<mw;++i) {
            unsigned px=mask[j*mw+i]&255;
            if(px>12) {
                if(i<x0) x0=i;
                if(i>x1) x1=i;
                if(j<y0) y0=j;
                if(j>y1) y1=j;
            }
            row+=px;
            sum[(j+1)*stride+i+1]=sum[j*stride+i+1]+row;
        }
    }
    if(x0>=x1 || y0>=y1) goto cleanup;
    int ox=(w-x1-x0)/2,oy=(int)(h*.5f+(cy-540)*k)-(y1+y0)/2;
    int r=(int)fmaxf(2.f,16.f*k),d=(int)fmaxf(1.f,3.5f*k);
    int radius=(int)fmaxf(1.f,10.f*k);
    /* A second box convolution gives a soft slope field without sharp
     * square corners in the displaced reflection. Keep the first sum for
     * the narrow outer edge. */
    for(int j=0;j<mh;j++) {
        unsigned row=0;
        for(int i=0;i<mw;i++) {
            if(i>=radius && i<mw-radius && j>=radius && j<mh-radius)
                row+=(unsigned)(pr_box(sum,stride,i,j,radius)*255.f+.5f);
            soft[(j+1)*stride+i+1]=soft[j*stride+i+1]+row;
        }
    }
    for(int j=0;j<mh;j++) {
        int y=pr_bound(oy+j,h);
        for(int i=0;i<mw;i++) source[j*mw+i]=dst[y*w+pr_bound(ox+i,w)];
    }
    int pad=r+4*d+2;
    for(int j=pad;j<mh-pad;j++) {
        int y=oy+j;
        if(y<0||y>=h)continue;
        for(int i=pad;i<mw-pad;i++) {
            int x=ox+i;
            if(x<0||x>=w) continue;
            float a=(mask[j*mw+i]&255)/255.f;
            float shadow=pr_box(soft,stride,i-d,j-4*d,r);
            sc_rgb under=sc_color(source[j*mw+i]);
            sc_rgb col=sc_mix(under,sc_color(0x102058),shadow*.38f);
            if(a>0) {
                float bx=(pr_box(soft,stride,i+d,j,r)-pr_box(soft,stride,i-d,j,r))*r/d;
                float by=(pr_box(soft,stride,i,j+d,r)-pr_box(soft,stride,i,j-d,r))*r/d;
                float beam=.48f*bx+.88f*by;
                float edge=1-pr_box(soft,stride,i,j,r);
                float lip=1-pr_box(sum,stride,i,j,d);
                float dy=(j-y0)/(float)(y1-y0);
                float shine=sc_soft((dy-.23f+.10f*(i/(float)mw))*8.f);
                int rx=pr_bound(i+(int)(bx*k*88),mw);
                int ry=pr_bound(j+(int)(by*k*84-19*k),mh);
                sc_rgb glass=sc_color(source[ry*mw+rx]);
                glass=sc_mix(glass,sc_color(0xEAFAFF),.30f+.18f*dy+.13f*shine);
                glass=sc_add(glass,sc_color(0xB6D8FF),beam*.184f);
                glass=sc_add(glass,sc_color(0xE2F8FF),lip*1.09f+sc_sq(beam)*edge*.67f);
                glass=sc_mix(glass,sc_color(0xFFFFFF),sc_smooth((lip-.05f)*3.4f)*.89f);
                col=sc_mix(col,glass,a);
            }
            dst[(size_t)y*w+x]=sc_pack(col);
        }
    }
    ok=1;
cleanup:
    free(source); free(sum); free(soft);
    if(oldfont) SelectObject(dc,oldfont);
    if(oldbitmap) SelectObject(dc,oldbitmap);
    if(font) DeleteObject(font);
    if(bitmap) DeleteObject(bitmap);
    DeleteDC(dc);
    return ok;
}

static float pr_y(const saver_state *s)
{
    return (s->show_quota?0:99)+(s->show_metrics?0:49);
}
static void pr_glass(sc_view v,float x,float y,float w,float h,float r,int dusk)
{
    grad_stop surface[]={
        {0,rgbhex(0xECFFFF,.26f)}, {.25f,rgbhex(0xDBE9FF,.13f)},
        {.69f,rgbhex(0xCBD4FA,.076f)}, {1,rgbhex(0xF7FCFF,.19f)} };
    float k=v.k;
    x=sx(v,x);y=sy(v,y);w*=k;h*=k;r*=k;
    for(int i=0;i<4;i++)
        cvs_stroke_round(v.cv,x,y+4*k,w,h,r,rgbhex(0x061747,.035f),(5+4*i)*k);
    cvs_fill_round(v.cv,x,y,w,h,r,dusk ? rgbhex(0x0B2034,.60f) : rgbhex(0x0C2253,.34f));
    cvs_linear_round(v.cv,x,y,w,h,r,x,y,x+w*.79f,y+h,surface,4);
    cvs_stroke_round(v.cv,x,y,w,h,r,rgbhex(0xDCEEFF,.66f),1.5f*k);
    cvs_stroke_round(v.cv,x+2*k,y+2*k,w-4*k,h-4*k,r-2*k,rgbhex(0xC1F2FF,.12f),3*k);
    cvs_arc(v.cv,x+r,y+r,r,182,270,rgbhex(0xFFFFFF,.72f),2*k);
    cvs_arc(v.cv,x+w-r,y+h-r,r,0,87,rgbhex(0xFFFFFF,.46f),2*k);
}

static void pr_render_scene(saver_canvas *cv,const saver_state *s,int w,int h,
                            int (*art)(unsigned *,int,int,const saver_state *),int dusk)
{
    sc_view v=sc_start(cv,w,h);
    float off=pr_y(s);
    unsigned key=(s->show_clock?1+s->now.wHour*60+s->now.wMinute:0)+
        (s->show_quota?2048:0)+(s->show_metrics?4096:0);
    if(!cvs_backdrop(cv,art,key+(dusk?8192:0),s)) {
        cvs_clear(cv,rgbhex(0x213485,1));
        if(s->show_clock) {
            wchar_t clock[16];sc_clock(s,clock);
            sc_type(v,clock,960,458+off,335,SF_SEMI,700,SA_CENTER,0xE1EFFF,1);
        }
    }
    float t=(float)s->t;
    float dx=sinf(t*.035f)*74,dy=cosf(t*.05f)*48;
    if(dusk) {
        cvs_radial(cv,sx(v,1500+dx*.25f),sy(v,494+dy*.2f),325*v.k,179*v.k,
            rgbhex(0xFFCD86,.17f),rgbhex(0xFFAE64,0),.47f,rgbhex(0xFFAA61,.045f));
    } else {
        cvs_radial(cv,sx(v,170+dx),sy(v,373+dy),455*v.k,373*v.k,
            rgbhex(0x61FFEB,.29f),rgbhex(0x44ECE4,0),.51f,rgbhex(0x4EEBF0,.14f));
        cvs_radial(cv,sx(v,1710-dx),sy(v,448-dy),464*v.k,347*v.k,
            rgbhex(0xECAAFF,.32f),rgbhex(0xCF85FA,0),.47f,rgbhex(0xD17BFF,.14f));
    }
    if (s->show_clock) {
        wchar_t date[64]; sc_date(s,date);
        sc_type(v,date,960,162+off,35,SF_UI,500,SA_CENTER,0xF0FAFF,.99f);
    }
    if (s->show_metrics) {
        int n=sc_count(s);
        float y=(s->show_clock?564:312)+off;
        float step=211;
        pr_glass(v,960-step*n/2,y,step*n,86,43,dusk);
        for(int i=0;i<n;i++) {
            wchar_t value[16];sc_metric(s,i,value);
            float x=960+step*(i-.5f*n);
            if(i) sc_line(v,x,y+26,x,y+60,1,0xFFFFFF,.33f);
            sc_type(v,sc_label(i),x+37,y+51,20,SF_SEMI,500,SA_LEFT,0xE0F2FC,.92f);
            sc_type(v,value,x+step-34,y+54,32,SF_SEMI,600,SA_RIGHT,0xFFFFFF,1);
        }
    }
    if(s->show_quota) {
        int first,turn,n=sc_providers(s,&first,&turn);
        float y=!s->show_clock?(s->show_metrics?491:426):s->show_metrics?745:694;
        if(!n) sc_type(v,L"暂无配额数据",960,y+77,22,SF_UI,400,SA_CENTER,0xF3FCFF,.87f);
        for(int i=0;i<n;i++){
            float x=n==1?624:268+i*712;
            pr_glass(v,x,y,672,186,39,dusk);
            sc_quota(v,&s->providers[first+i],turn,x+38,y+55,596,0xFFFFFF,dusk ? (i?0xFFDBB0:0xABE8F2) : (i?0xE7CFFF:0x9CFFEC),0);
        }
    }
}
