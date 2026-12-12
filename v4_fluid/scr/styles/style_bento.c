#include "style_selected.h"
static void render(saver_canvas *cv,const saver_state *s,int w,int h){selected(cv,s,w,h,WINDOWS4,NULL);}
const saver_style ccm_style_bento={L"bento",L"四窗",sc_init,sc_release,render,1};
