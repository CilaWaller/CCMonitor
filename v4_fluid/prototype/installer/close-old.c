#include <windows.h>
#include <tlhelp32.h>
#include <wchar.h>
static BOOL CALLBACK notify(HWND window, LPARAM pid) {
    DWORD owner=0;
    WCHAR cls[128];
    GetWindowThreadProcessId(window,&owner);
    if(owner==(DWORD)pid && GetClassNameW(window,cls,128)) {
        if(!wcscmp(cls,L"CCMonitorTraySink")) PostMessageW(window,WM_APP+415,0,0);
        else if(IsWindowVisible(window)) PostMessageW(window,WM_CLOSE,0,0);
    }
    return TRUE;
}
int wmain(int argc,wchar_t **argv) {
    if(argc!=3) return 2;
    HANDLE snap=CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0);
    if(snap==INVALID_HANDLE_VALUE) return 2;
    PROCESSENTRY32W entry={.dwSize=sizeof(entry)};
    int result=0;
    if(!Process32FirstW(snap,&entry)) { CloseHandle(snap); return 2; }
    do {
        if(_wcsicmp(entry.szExeFile,L"CCMonitor.V4.Prototype.exe")) continue;
        BOOL force=!wcscmp(argv[2],L"confirmed");
        HANDLE proc=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE|(force?PROCESS_TERMINATE:0),FALSE,entry.th32ProcessID);
        if(!proc) continue;
        WCHAR path[32768]; DWORD size=32768;
        if(QueryFullProcessImageNameW(proc,0,path,&size) && !_wcsicmp(path,argv[1])) {
            if(force) TerminateProcess(proc,0);
            else EnumWindows(notify,entry.th32ProcessID);
            if(WaitForSingleObject(proc,6000)!=WAIT_OBJECT_0) result=force?2:1;
        }
        CloseHandle(proc);
    } while(Process32NextW(snap,&entry));
    CloseHandle(snap);
    if(result==0) {
        HANDLE file=CreateFileW(argv[1],GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_DELETE,NULL,OPEN_EXISTING,0,NULL);
        if(file==INVALID_HANDLE_VALUE && GetLastError()==ERROR_SHARING_VIOLATION) return 2;
        if(file!=INVALID_HANDLE_VALUE) CloseHandle(file);
    }
    return result;
}
