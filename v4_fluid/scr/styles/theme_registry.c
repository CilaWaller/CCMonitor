#include "theme_api.h"
/* Never unload a renderer while D2D holds a backdrop callback. */
typedef const saver_style *(*entry_fn)(unsigned,unsigned);
const saver_style *ccm_theme_pick(const char *id){
    static char last[32];
    static const saver_style *active;
    if(!id || !*id || strlen(id)>30 || id[strspn(id,"abcdefghijklmnopqrstuvwxyz0123456789_-")])return NULL;
    if(!strcmp(last,id))return active;
    WCHAR path[MAX_PATH+100];
    DWORD n=GetModuleFileNameW(NULL,path,MAX_PATH);
    if(!n || n>=MAX_PATH)return NULL;
    WCHAR *tail=wcsrchr(path,L'\\');
    if(!tail)return NULL;
    wsprintfW(tail,L"\\Plugins\\savers\\%S\\saver.dll",id);
    lstrcpynA(last,id,32);
    active=NULL;
    HMODULE mod=GetModuleHandleW(path);
    if(!mod)mod=LoadLibraryExW(path,NULL,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
    if(!mod)return NULL;
    entry_fn entry=(entry_fn)(void*)GetProcAddress(mod,"ccm_saver_v1");
    const saver_style *s=entry?entry(sizeof(saver_state),sizeof(saver_style)):NULL;
    WCHAR expected[32];
    MultiByteToWideChar(CP_UTF8,0,id,-1,expected,32);
    if(s && s->init && s->release && s->render && s->id && !lstrcmpW(s->id,expected))active=s;
    return active;
}
