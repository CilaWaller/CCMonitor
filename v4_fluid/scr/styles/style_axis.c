#include "style_selected.h"
static int background(unsigned *bits,int w,int h,const saver_state *s){(void)s;return paint_land(bits,w,h,NEON);}
static void render(saver_canvas *cv,const saver_state *s,int w,int h){selected(cv,s,w,h,NEON,background);}
const saver_style ccm_style_axis={L"axis",L"霓虹节拍",sc_init,sc_release,render,1};
