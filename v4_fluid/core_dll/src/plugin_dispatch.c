#include "plugin_gate.h"
extern IMAGE_DOS_HEADER __ImageBase;
static SRWLOCK gate=SRWLOCK_INIT;
static HMODULE modules[CCM_KIND_COUNT];
static HMODULE adapter(int kind){
    const ccm_provider_kind *k=provider_kind(kind);
    if(!k || !plugin_enabled(kind))return NULL;
    AcquireSRWLockExclusive(&gate);
    if(!modules[kind]){
        WCHAR path[MAX_PATH+160];
        DWORD length=GetModuleFileNameW((HMODULE)&__ImageBase,path,MAX_PATH);
        WCHAR *tail=length && length<MAX_PATH?wcsrchr(path,L'\\'):NULL;
        if(tail){
            wsprintfW(tail,L"\\Plugins\\providers\\%S\\provider.dll",k->slug);
            modules[kind]=LoadLibraryExW(path,NULL,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
        }
    }
    HMODULE mod=modules[kind];
    ReleaseSRWLockExclusive(&gate);
    return mod;
}
typedef int (*configured_fn)(const ccm_provider_cfg *);
static bool configured(const ccm_provider_cfg *cfg){
    HMODULE mod=adapter(cfg->kind);
    configured_fn fn=mod?(configured_fn)GetProcAddress(mod,"ccm_configured_v1"):NULL;
    return fn && fn(cfg);
}
static ccm_result dispatch(const ccm_provider_cfg *cfg,const char *proxy){
    ccm_result res={0};
    int kind=cfg->kind;
    ccm_result_set_error(&res,CCM_STATUS_ERROR,"provider plugin unavailable");
    HMODULE mod=adapter(kind);
    if(mod){
        ccm_query_fn fn=(ccm_query_fn)GetProcAddress(mod,"ccm_query_v1");
        if(fn && plugin_enabled(kind))res=fn(cfg,proxy);
    }
    return res;
}
#define query_volcengine dispatch
#define query_opencode dispatch
#define query_codex dispatch
#define query_deepseek dispatch
#include "host_registry.inc"
