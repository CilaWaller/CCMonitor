#include "style_selected.h"
static int background(unsigned *bits,int w,int h,const saver_state *s){(void)s;return paint_land(bits,w,h,BAY);}
static void render(saver_canvas *cv,const saver_state *s,int w,int h){selected(cv,s,w,h,BAY,background);}
const saver_style ccm_style_dusk={L"dusk",L"暮湾",sc_init,sc_release,render,1};
