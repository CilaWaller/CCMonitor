#include "style_api.h"
static void init(const saver_state *state){(void)state;}
static void release(void){}
static void render(saver_canvas *c,const saver_state *s,int w,int h){
    wchar_t text[32];
    cvs_clear(c,rgbhex(0x101925,1));
    float size=fminf(w/4.f,h/3.f);
    if(s->show_clock){
        wsprintfW(text,L"%02d:%02d",s->now.wHour,s->now.wMinute);
        cvs_text(c,text,w*.5f,h*.54f,size,SF_LIGHT,300,SA_CENTER,rgbhex(0x78ead9,1));
    }
    if(s->show_metrics && s->sampled){
        wsprintfW(text,L"CPU  %d%%",(int)s->sys.cpu);
        cvs_text(c,text,w*.5f,h*.72f,size*.16f,SF_UI,500,SA_CENTER,rgbhex(0xffffff,1));
    }
    if(s->show_quota && s->provider_count>0){
        wchar_t name[128];
        s_utf8_to_wide(s->providers[0].name,name,128);
        cvs_text_fit(c,name,128,w*.8f,size*.12f,SF_UI,400);
        cvs_text(c,name,w*.5f,h*.82f,size*.12f,SF_UI,400,SA_CENTER,rgbhex(0xffffff,.8f));
    }
}
static const saver_style face={L"lagoon",L"Lagoon",init,release,render,0};
__declspec(dllexport) const saver_style *ccm_saver_v1(unsigned state,unsigned style){
    return state==sizeof(saver_state)&&style==sizeof(saver_style)?&face:NULL;
}
