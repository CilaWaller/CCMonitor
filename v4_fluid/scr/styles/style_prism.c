#include "style_selected.h"
static int background(unsigned *bits,int w,int h,const saver_state *s){(void)s;return paint_land(bits,w,h,INK);}
static void render(saver_canvas *cv,const saver_state *s,int w,int h){selected(cv,s,w,h,INK,background);}
const saver_style ccm_style_prism={L"prism",L"水墨山岚",sc_init,sc_release,render,1};
