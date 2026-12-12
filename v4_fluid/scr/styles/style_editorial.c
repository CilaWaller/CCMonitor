#include "style_selected.h"
static void render(saver_canvas *cv,const saver_state *s,int w,int h){selected(cv,s,w,h,MORNING,NULL);}
const saver_style ccm_style_editorial={L"editorial",L"晨刊",sc_init,sc_release,render,1};
