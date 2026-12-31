/* Test stub for scripts/check-updater-apply.ps1.
 *
 * Pretends to be the launcher: when started with --pel-update-health=<path> it
 * writes that marker file (like a launcher that booted fine) and keeps running;
 * PEL_STUB_CRASH makes it exit early like a build that dies during startup.
 * It is never shipped.
 */
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <wchar.h>

static WCHAR marker[MAX_PATH];
static DWORD sleepMs=20000, exitCode=0, crashAfter=0;
static BOOL crash;

static void parse(const WCHAR* command) {
    WCHAR buffer[4096]; int index=0; const WCHAR* read=command;
    crash = GetEnvironmentVariableW(L"PEL_STUB_CRASH",buffer,16)!=0;
    while (*read && index<4000) {
        WCHAR token[MAX_PATH*2]; int length=0; BOOL quoted=FALSE;
        while (*read && (*read==L' ' || *read==L'\t')) ++read;
        if (!*read) break;
        if (*read==L'"') { quoted=TRUE; ++read; }
        while (*read && length<MAX_PATH*2-1 && (quoted ? *read!=L'"' : (*read!=L' ' && *read!=L'\t'))) token[length++]=*read++;
        token[length]=0;
        if (quoted && *read==L'"') ++read;
        if (!wcsncmp(token,L"--pel-update-health=",20)) {
            const WCHAR* value=token+20; while (*value==L'"') ++value;
            wcsncpy(marker,value,MAX_PATH-1); marker[MAX_PATH-1]=0;
            { WCHAR* tail=wcsrchr(marker,L'"'); if(tail) *tail=0; }
        }
        else if (!wcsncmp(token,L"--sleep=",8)) sleepMs=(DWORD)wcstoul(token+8,NULL,10);
        else if (!wcsncmp(token,L"--exit-after=",13)) { crashAfter=(DWORD)wcstoul(token+13,NULL,10); crash=TRUE; }
        else if (!wcsncmp(token,L"--exit-code=",12)) exitCode=(DWORD)wcstoul(token+12,NULL,10);
        buffer[index]=0;
        ++index;
    }
}
int WINAPI WinMain(HINSTANCE h,HINSTANCE p,LPSTR c,int s) {
    (void)h;(void)p;(void)c;(void)s;
    parse(GetCommandLineW());
    if (crashAfter) { Sleep(crashAfter); return exitCode ? exitCode : 3; }
    if (crash) return exitCode ? exitCode : 3;
    if (marker[0]) {
        HANDLE file=CreateFileW(marker,GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,
                                NULL,CREATE_ALWAYS,FILE_ATTRIBUTE_NORMAL,NULL);
        if (file!=INVALID_HANDLE_VALUE) {
            DWORD written=0; WriteFile(file,"healthy",7,&written,NULL); CloseHandle(file);
        }
    }
    Sleep(sleepMs);
    return exitCode;
}
