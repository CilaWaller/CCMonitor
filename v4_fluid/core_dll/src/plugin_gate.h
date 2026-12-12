#pragma once
#include <windows.h>
#include <shlobj.h>
#include "provider.h"
static inline int plugin_enabled(int kind){
    const ccm_provider_kind *k=provider_kind(kind);
    WCHAR root[MAX_PATH],file[MAX_PATH+128];
    if(!k || FAILED(SHGetFolderPathW(NULL,CSIDL_APPDATA,NULL,0,root)))return 0;
    wsprintfW(file,L"%s\\CCMonitor\\plugins\\disabled\\native-%S.off",root,k->slug);
    DWORD attr=GetFileAttributesW(file),err=GetLastError();
    return attr==INVALID_FILE_ATTRIBUTES && (err==ERROR_FILE_NOT_FOUND || err==ERROR_PATH_NOT_FOUND);
}
