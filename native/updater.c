/* Standalone launcher updater for the Peaceful Eco Launcher.
 *
 * This program is deliberately NOT a copy of the launcher. It is a small,
 * independent Win32 binary with one job: take a package that the launcher
 * already downloaded and verified, wait for the running launcher to leave,
 * replace the executable with bounded retries, confirm that the new build
 * reports healthy, and roll back to the previous build when it does not.
 *
 *   PELUpdater.exe --apply-update <target> <staged> <pid> <marker>
 *                  [--sha256=<hex>] [--size=<bytes>] [--version=<a.b.c>]
 *                  [--log=<file>] [--elevated] [--quiet] [--no-elevate]
 *                  [--wait-ms=<ms>] [--health-ms=<ms>] [--poll-ms=<ms>]
 *
 * Exit codes: 0 applied and healthy, 10 bad usage, 11 already applying,
 * 20 target missing, 21 package missing, 22 package invalid, 23 permission
 * denied (elevation needed), 24 backup unrecoverable, 25 old launcher would
 * not exit, 26 replace failed and rolled back, 27 replace failed and rollback
 * failed (package kept), 28 new build unhealthy and rolled back, 29 new build
 * did not start and rolled back, 30 internal error, 31 redirected into an
 * elevated instance (no changes made here).
 */
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>
#include <string.h>
#include <stdarg.h>

#define CP_UTF8 65001
#ifndef ERROR_SHARING_VIOLATION
#define ERROR_SHARING_VIOLATION 32
#endif
#ifndef ERROR_LOCK_VIOLATION
#define ERROR_LOCK_VIOLATION 33
#endif
#ifndef ERROR_USER_MAPPED_FILE
#define ERROR_USER_MAPPED_FILE 1224
#endif
#ifndef ERROR_DEVICE_BUSY
#define ERROR_DEVICE_BUSY 170
#endif
#ifndef ERROR_ELEVATION_REQUIRED
#define ERROR_ELEVATION_REQUIRED 740
#endif
#ifndef PROCESS_QUERY_LIMITED_INFORMATION
#define PROCESS_QUERY_LIMITED_INFORMATION 0x1000
#endif

WINBASEAPI int WINAPI MultiByteToWideChar(UINT,DWORD,LPCSTR,int,LPWSTR,int);
WINBASEAPI int WINAPI WideCharToMultiByte(UINT,DWORD,LPCWSTR,int,LPSTR,int,LPCSTR,LPBOOL);
static void logText(const WCHAR* level,const WCHAR* line);

typedef struct {
    DWORD size; ULONG mask; HWND hwnd; LPCWSTR verb, file, parameters, directory;
    int show; HINSTANCE instance; void* idlist; LPCWSTR className; HKEY classKey;
    DWORD hotkey; HANDLE icon, process;
} SHELL_INFO;
typedef struct { DWORD dwFileVersionMS, dwFileVersionLS, dwProductVersionMS, dwProductVersionLS;
                 DWORD dwFileFlagsMask, dwFileFlags, dwFileOS, dwFileType, dwFileSubtype; } PEL_FIXED_FILE_INFO;

#define API(module,result,name,args) typedef result (WINAPI *T_##name) args; static T_##name p##name
API(a,BOOL,OpenProcessToken,(HANDLE,DWORD,HANDLE*));
API(a,BOOL,GetTokenInformation,(HANDLE,int,void*,DWORD,DWORD*));
API(a,BOOL,CreateProcessWithTokenW,(HANDLE,DWORD,LPCWSTR,LPWSTR,DWORD,LPVOID,LPCWSTR,LPSTARTUPINFOW,LPPROCESS_INFORMATION));
API(a,BOOL,CreateProcessAsUserW,(HANDLE,LPCWSTR,LPWSTR,LPSECURITY_ATTRIBUTES,LPSECURITY_ATTRIBUTES,BOOL,DWORD,LPVOID,LPCWSTR,LPSTARTUPINFOW,LPPROCESS_INFORMATION));
API(a,BOOL,CryptAcquireContextW,(HANDLE*,LPCWSTR,LPCWSTR,DWORD,DWORD));
API(a,BOOL,CryptCreateHash,(HANDLE,DWORD,DWORD,DWORD,HANDLE*));
API(a,BOOL,CryptHashData,(HANDLE,BYTE*,DWORD,DWORD));
API(a,BOOL,CryptGetHashParam,(HANDLE,DWORD,BYTE*,DWORD*,DWORD));
API(a,BOOL,CryptDestroyHash,(HANDLE));
API(a,BOOL,CryptReleaseContext,(HANDLE,DWORD));
API(s,BOOL,ShellExecuteExW,(SHELL_INFO*));
API(s,LPWSTR*,CommandLineToArgvW,(LPCWSTR,int*));
API(v,DWORD,GetFileVersionInfoSizeW,(LPCWSTR,DWORD*));
API(v,BOOL,GetFileVersionInfoW,(LPCWSTR,DWORD,DWORD,LPVOID));
API(v,BOOL,VerQueryValueW,(LPCVOID,LPCWSTR,LPVOID*,UINT*));
API(k,BOOL,QueryFullProcessImageNameW,(HANDLE,DWORD,LPWSTR,DWORD*));

static HMODULE systemDll(const WCHAR* name) {
    WCHAR path[MAX_PATH]; GetSystemDirectoryW(path,MAX_PATH); wcscat(path,L"\\"); wcscat(path,name); return LoadLibraryW(path);
}
#define LOAD(m,n) p##n=(T_##n)GetProcAddress(m,#n); if(!p##n){ logText(L"error",L"missing API: " #n); return FALSE; }
static BOOL loadApis(void) {
    HMODULE a=systemDll(L"advapi32.dll"), s=systemDll(L"shell32.dll"), v=systemDll(L"version.dll"), k=GetModuleHandleW(L"kernel32.dll");
    LOAD(a,OpenProcessToken); LOAD(a,GetTokenInformation); LOAD(a,CreateProcessWithTokenW); LOAD(a,CreateProcessAsUserW);
    LOAD(a,CryptAcquireContextW); LOAD(a,CryptCreateHash); LOAD(a,CryptHashData); LOAD(a,CryptGetHashParam); LOAD(a,CryptDestroyHash); LOAD(a,CryptReleaseContext);
    LOAD(s,ShellExecuteExW); LOAD(s,CommandLineToArgvW);
    LOAD(v,GetFileVersionInfoSizeW); LOAD(v,GetFileVersionInfoW); LOAD(v,VerQueryValueW);
    LOAD(k,QueryFullProcessImageNameW);
    return TRUE;
}

/* ---- settings ---- */
#define RETRY_MAX_MS 1500

static WCHAR selfPath[MAX_PATH];
static WCHAR target[MAX_PATH], staged[MAX_PATH], marker[MAX_PATH], logPath[MAX_PATH];
static WCHAR expectedHash[80], expectedVersion[40];
static ULONGLONG expectedSize;
static DWORD oldPid, waitMs=30000, healthMs=180000, pollMs=400;
static DWORD retryBase=200;
static int maxAttempts=14;
static BOOL quiet, elevatedRun, allowElevate=TRUE, applying;
static HANDLE single;

/* ---- formatting helpers (no CRT variadic dependency) ---- */
static void logText(const WCHAR* level, const WCHAR* line) {
    WCHAR stamp[32], text[1400]; SYSTEMTIME now; GetLocalTime(&now);
    wsprintfW(stamp,L"%04d-%02d-%02d %02d:%02d:%02d",now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond);
    wsprintfW(text,L"%s [%s] %s\r\n",stamp,level,line);
    OutputDebugStringW(text);
    if (logPath[0]) {
        HANDLE file = CreateFileW(logPath, FILE_APPEND_DATA, FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,
                                  NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
        if (file != INVALID_HANDLE_VALUE) {
            char buffer[5600];
            int size = WideCharToMultiByte(CP_UTF8,0,text,-1,buffer,sizeof(buffer)-1,NULL,NULL);
            if (size > 1) { DWORD written=0; WriteFile(file,buffer,(DWORD)size-1,&written,NULL); }
            CloseHandle(file);
        }
    }
}
/* Minimal printf for the log: %s %c %d %u %lu %x %% with optional 0-padded width.
   The CRT and user32 formatters both behaved differently across Windows builds, so
   the updater formats its own lines to stay independent of either. */
static void putCh(WCHAR* out,int cap,int* n,WCHAR ch){ if(*n<cap-1) out[(*n)++]=ch; }
static void putPad(WCHAR* out,int cap,int* n,int count,WCHAR pad){ while(count-->0) putCh(out,cap,n,pad); }
static void putText(WCHAR* out,int cap,int* n,const WCHAR* text,int width,WCHAR pad){
    int len=0,i=0; if(text){ while(text[len]) len++; }
    putPad(out,cap,n,width-len,pad);
    if(text){ while(text[i]) putCh(out,cap,n,text[i++]); }
}
static void putNumber(WCHAR* out,int cap,int* n,unsigned long value,int base,int width,WCHAR pad){
    WCHAR digits[26]; int count=0; const WCHAR* alphabet=L"0123456789abcdef";
    if(!value) digits[count++]=L'0';
    while(value){ digits[count++]=alphabet[value%base]; value/=base; }
    putPad(out,cap,n,width-count,pad);
    while(count>0) putCh(out,cap,n,digits[--count]);
}
static void formatLine(WCHAR* out,int cap,const WCHAR* fmt,va_list ap){
    int n=0;
    if(cap<=0) return;
    while(fmt && *fmt){
        if(*fmt!=L'%'){ putCh(out,cap,&n,*fmt++); continue; }
        fmt++;
        { WCHAR pad=L' '; int width=0,isLong=0;
          if(*fmt==L'0'){ pad=L'0'; fmt++; }
          while(*fmt>=L'0' && *fmt<=L'9'){ width=width*10+(*fmt-L'0'); fmt++; }
          while(*fmt==L'l'){ isLong=1; fmt++; }
          if(*fmt==L's'){ putText(out,cap,&n,va_arg(ap,const WCHAR*),width,pad); fmt++; }
          else if(*fmt==L'c'){ putCh(out,cap,&n,(WCHAR)va_arg(ap,int)); fmt++; }
          else if(*fmt==L'd' || *fmt==L'i'){ long v=isLong?va_arg(ap,long):(long)va_arg(ap,int);
                                             unsigned long mag=v<0?0UL-(unsigned long)v:(unsigned long)v;
                                             if(v<0) putCh(out,cap,&n,L'-');
                                             putNumber(out,cap,&n,mag,10,width,pad); fmt++; }
          else if(*fmt==L'u'){ unsigned long v=isLong?va_arg(ap,unsigned long):(unsigned long)va_arg(ap,unsigned int);
                               putNumber(out,cap,&n,v,10,width,pad); fmt++; }
          else if(*fmt==L'x'){ unsigned long v=isLong?va_arg(ap,unsigned long):(unsigned long)va_arg(ap,unsigned int);
                               putNumber(out,cap,&n,v,16,width,pad); fmt++; }
          else if(*fmt==L'%'){ putCh(out,cap,&n,L'%'); fmt++; }
          else { putCh(out,cap,&n,L'%'); if(*fmt) putCh(out,cap,&n,*fmt++); }
        }
    }
    out[n]=0;
}
static void logFormatted(const WCHAR* level,const WCHAR* fmt,va_list ap){ WCHAR l[1200]; formatLine(l,1200,fmt,ap); logText(level,l); }
static void info(const WCHAR* fmt, ...) { va_list ap; va_start(ap,fmt); logFormatted(L"info",fmt,ap); va_end(ap); }
static void warn(const WCHAR* fmt, ...) { va_list ap; va_start(ap,fmt); logFormatted(L"warn",fmt,ap); va_end(ap); }
static void fail(const WCHAR* fmt, ...) { va_list ap; va_start(ap,fmt); logFormatted(L"error",fmt,ap); va_end(ap); }
static void info0(const WCHAR* text) { logText(L"info",text); }
static void warn0(const WCHAR* text) { logText(L"warn",text); }
static void fail0(const WCHAR* text) { logText(L"error",text); }
#define INFO(text) info0(text)
#define WARN(text) warn0(text)
#define FAILTEXT(text) fail0(text)

/* ---- paths ---- */
static void dirOf(const WCHAR* path, WCHAR* out, int size) {
    wcsncpy(out,path,size-1); out[size-1]=0;
    { WCHAR* slash=wcsrchr(out,L'\\'); if(slash) *slash=0; }
}
static BOOL fileExists(const WCHAR* path) {
    DWORD attributes=GetFileAttributesW(path);
    return attributes!=INVALID_FILE_ATTRIBUTES && !(attributes&FILE_ATTRIBUTE_DIRECTORY);
}
static ULONGLONG fileSize(const WCHAR* path) {
    WIN32_FILE_ATTRIBUTE_DATA data;
    if (!GetFileAttributesExW(path,GetFileExInfoStandard,&data)) return 0;
    return ((ULONGLONG)data.nFileSizeHigh<<32)|data.nFileSizeLow;
}
static BOOL ensureParent(const WCHAR* path) {
    WCHAR dir[MAX_PATH]; dirOf(path,dir,MAX_PATH);
    if (dir[0] && !CreateDirectoryW(dir,NULL) && GetLastError()!=ERROR_ALREADY_EXISTS) return FALSE;
    return TRUE;
}
static DWORD pathHash(const WCHAR* path) {
    DWORD hash=2166136261u; int i;
    for (i=0; path[i] && i<300; ++i) { WCHAR c=path[i]; if(c>=L'A'&&c<=L'Z') c+=32; hash=(hash^c)*16777619u; }
    return hash;
}
static BOOL retryable(DWORD error) {
    return error==ERROR_SHARING_VIOLATION || error==ERROR_LOCK_VIOLATION || error==ERROR_ACCESS_DENIED
        || error==ERROR_USER_MAPPED_FILE || error==ERROR_BUSY || error==ERROR_DEVICE_BUSY
        || error==ERROR_NOT_READY || error==ERROR_ELEVATION_REQUIRED;
}
static DWORD retryDelay(int attempt) {
    DWORD delay = retryBase * (DWORD)(1 + attempt/3);
    return delay > RETRY_MAX_MS ? RETRY_MAX_MS : delay;
}

/* ---- file operations with bounded retries ---- */
static BOOL copyRetry(const WCHAR* from,const WCHAR* to,const WCHAR* label) {
    int attempt;
    for (attempt=0; attempt<maxAttempts; ++attempt) {
        if (CopyFileW(from,to,FALSE)) { info(L"%s: copied after %d attempt(s)",label,attempt+1); return TRUE; }
        DWORD error=GetLastError();
        if (!retryable(error) || attempt==maxAttempts-1) { fail(L"%s: copy failed (error %u) after %d attempt(s)",label,error,attempt+1); return FALSE; }
        warn(L"%s: copy blocked (error %u), retrying",label,error);
        Sleep(retryDelay(attempt));
    }
    return FALSE;
}
static BOOL moveRetry(const WCHAR* from,const WCHAR* to,DWORD flags,const WCHAR* label) {
    int attempt;
    for (attempt=0; attempt<maxAttempts; ++attempt) {
        if (MoveFileExW(from,to,flags)) { info(L"%s: moved after %d attempt(s)",label,attempt+1); return TRUE; }
        DWORD error=GetLastError();
        if (!retryable(error) || attempt==maxAttempts-1) { fail(L"%s: move failed (error %u) after %d attempt(s)",label,error,attempt+1); return FALSE; }
        warn(L"%s: move blocked (error %u), retrying",label,error);
        Sleep(retryDelay(attempt));
    }
    return FALSE;
}
static BOOL deleteRetry(const WCHAR* path,const WCHAR* label) {
    int attempt;
    if (!path[0]) return TRUE;
    for (attempt=0; attempt<6; ++attempt) {
        if (DeleteFileW(path)) { info(L"%s: deleted",label); return TRUE; }
        DWORD error=GetLastError();
        if (error==ERROR_FILE_NOT_FOUND || error==ERROR_PATH_NOT_FOUND) return TRUE;
        if (!retryable(error) || attempt==5) { warn(L"%s: delete failed (error %u)",label,error); return FALSE; }
        Sleep(retryDelay(attempt));
    }
    return FALSE;
}

/* ---- verification ---- */
static BOOL sha256(const WCHAR* path, WCHAR* out, int size) {
    static const WCHAR* hex=L"0123456789abcdef";
    HANDLE provider=0; HANDLE hash=0; BOOL ok=FALSE;
    HANDLE file=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,NULL,OPEN_EXISTING,
                            FILE_ATTRIBUTE_NORMAL|FILE_FLAG_SEQUENTIAL_SCAN,NULL);
    (void)size;
    if (file==INVALID_HANDLE_VALUE) { fail(L"sha256: cannot open %s (error %u)",path,GetLastError()); return FALSE; }
    if (pCryptAcquireContextW(&provider,NULL,NULL,24,0xF0000000) && pCryptCreateHash(provider,0x800c,0,0,&hash)) {
        BYTE* buffer=(BYTE*)malloc(1<<16); DWORD read=0; DWORD total=0; BOOL good=buffer!=NULL;
        while (good && ReadFile(file,buffer,1<<16,&read,NULL) && read) {
            total+=read;
            if (total>268435456UL) { warn0(L"sha256: file exceeds the 256 MB launcher bound"); good=FALSE; break; }
            if (!pCryptHashData(hash,buffer,read,0)) good=FALSE;
        }
        if (good) {
            BYTE digest[32]; DWORD digestSize=32; DWORD index;
            if (pCryptGetHashParam(hash,2,digest,&digestSize,0)) {
                for (index=0; index<digestSize; ++index) { out[index*2]=hex[digest[index]>>4]; out[index*2+1]=hex[digest[index]&15]; }
                out[digestSize*2]=0; ok=TRUE;
            }
        }
        if (buffer) free(buffer);
        if (hash) pCryptDestroyHash(hash);
    } else fail0(L"sha256: crypto provider unavailable");
    if (provider) pCryptReleaseContext(provider,0);
    CloseHandle(file);
    return ok;
}
static BOOL sameText(const WCHAR* a,const WCHAR* b) { return _wcsicmp(a,b)==0; }
static ULONGLONG number(const WCHAR* text) {
    ULONGLONG value=0;
    while (*text>=L'0' && *text<=L'9') { value=value*10+(ULONGLONG)(*text-L'0'); ++text; }
    return value;
}
static BOOL parseVersion(const WCHAR* text,int* major,int* minor,int* patch) {
    ULONGLONG parts[3]={0,0,0}; int index=0; const WCHAR* read=text;
    while (*read && index<3) {
        if (*read>=L'0' && *read<=L'9') parts[index]=parts[index]*10+(ULONGLONG)(*read-L'0');
        else if (*read==L'.') { if (index==2) break; ++index; }
        else break;
        ++read;
    }
    if (index!=2) return FALSE;
    *major=(int)parts[0]; *minor=(int)parts[1]; *patch=(int)parts[2];
    return TRUE;
}
static BOOL readFixedVersion(const WCHAR* path,int* major,int* minor,int* patch) {
    DWORD ignored=0, size=pGetFileVersionInfoSizeW(path,&ignored);
    void* block; BOOL ok=FALSE;
    if (!size) return FALSE;
    block=malloc(size); if(!block) return FALSE;
    if (pGetFileVersionInfoW(path,0,size,block)) {
        PEL_FIXED_FILE_INFO* fixedInfo=NULL; UINT length=0;
        if (pVerQueryValueW(block,L"\\",(void**)&fixedInfo,&length) && fixedInfo && length>=sizeof(PEL_FIXED_FILE_INFO)) {
            *major=(int)(fixedInfo->dwFileVersionMS>>16);
            *minor=(int)(fixedInfo->dwFileVersionMS&0xffff);
            *patch=(int)(fixedInfo->dwFileVersionLS>>16);
            ok=TRUE;
        }
    }
    free(block);
    return ok;
}
static int validatePackage(void) {
    ULONGLONG size;
    if (!fileExists(staged)) { fail(L"package missing: %s",staged); return 21; }
    size=fileSize(staged);
    if (!size) { fail(L"package is empty or unreadable: %s",staged); return 21; }
    if (size>268435456ULL) { fail(L"package too large: %lu bytes",(unsigned long)size); return 22; }
    if (expectedSize && size!=expectedSize) { fail(L"package size mismatch: expected %lu, found %lu",(unsigned long)expectedSize,(unsigned long)size); return 22; }
    if (expectedHash[0]) {
        WCHAR digest[80];
        if (!sha256(staged,digest,80)) return 22;
        if (!sameText(digest,expectedHash)) { fail(L"package hash mismatch: expected %s, found %s",expectedHash,digest); return 22; }
        info(L"package hash confirmed: %s",digest);
    } else warn0(L"no hash supplied with the package; continuing without a hash check");
    if (expectedVersion[0]) {
        int major=0,minor=0,patch=0,wantMajor=0,wantMinor=0,wantPatch=0;
        if (!readFixedVersion(staged,&major,&minor,&patch)) { fail0(L"package carries no version resource"); return 22; }
        if (!parseVersion(expectedVersion,&wantMajor,&wantMinor,&wantPatch)) { fail(L"expected version is malformed: %s",expectedVersion); return 22; }
        if (major!=wantMajor || minor!=wantMinor || patch!=wantPatch) {
            fail(L"package version mismatch: expected %d.%d.%d, found %d.%d.%d",wantMajor,wantMinor,wantPatch,major,minor,patch);
            return 22;
        }
        info(L"package version confirmed: %d.%d.%d",major,minor,patch);
    }
    return 0;
}

/* ---- tokens / elevation ---- */
static BOOL tokenDword(HANDLE token,int kind,DWORD* value) {
    DWORD size=sizeof(DWORD);
    return pGetTokenInformation(token,kind,value,sizeof(DWORD),&size);
}
static BOOL tokenIsElevated(HANDLE token) { DWORD value=0; return tokenDword(token,20,&value) && value!=0; }
static BOOL canElevateByConsent(void) {
    HANDLE token=NULL; DWORD type=0; BOOL allowed=FALSE;
    if (!pOpenProcessToken(GetCurrentProcess(),0x0008,&token)) return FALSE;
    allowed = tokenDword(token,18,&type) && type==3;  /* TokenElevationTypeFull */
    CloseHandle(token);
    return allowed;
}
static void appendArgument(WCHAR* out,int size,const WCHAR* value) {
    WCHAR expanded[MAX_PATH*2]; const WCHAR* read=value; WCHAR* write=expanded;
    while (*read && write<expanded+MAX_PATH*2-2) { if(*read==L'"') *write++=L'\\'; *write++=*read++; }
    *write=0;
    wcsncat(out,L" \"",64);
    wcsncat(out,expanded,size);
    wcsncat(out,L"\"",2);
}
static BOOL requestElevation(void) {
    WCHAR parameters[1800]=L"--apply-update";
    appendArgument(parameters,1800,target);
    appendArgument(parameters,1800,staged);
    { WCHAR pidText[24]; wsprintfW(pidText,L" %u",oldPid); wcsncat(parameters,pidText,24); }
    appendArgument(parameters,1800,marker);
    if (expectedHash[0]) { WCHAR text[110]; wsprintfW(text,L" --sha256=%s",expectedHash); wcsncat(parameters,text,110); }
    if (expectedSize) { WCHAR text[50]; wsprintfW(text,L" --size=%lu",(unsigned long)expectedSize); wcsncat(parameters,text,50); }
    if (expectedVersion[0]) { WCHAR text[60]; wsprintfW(text,L" --version=%s",expectedVersion); wcsncat(parameters,text,60); }
    if (logPath[0]) { WCHAR text[MAX_PATH+16]; wsprintfW(text,L" --log=%s",logPath); appendArgument(parameters,1800,text); }
    wcsncat(parameters,L" --elevated",16);
    if (quiet) wcsncat(parameters,L" --quiet",10);
    { WCHAR text[70]; wsprintfW(text,L" --wait-ms=%lu --health-ms=%lu",(unsigned long)waitMs,(unsigned long)healthMs); wcsncat(parameters,text,70); }
    {
        SHELL_INFO shell={0};
        shell.size=sizeof(SHELL_INFO); shell.verb=L"runas"; shell.file=selfPath; shell.parameters=parameters;
        shell.show=1; shell.mask=0x00000040; /* SEE_MASK_NOCLOSEPROCESS */
        if (!pShellExecuteExW(&shell) || (INT_PTR)shell.instance<=32) {
            fail(L"elevation request failed (shell error %u)",GetLastError());
            return FALSE;
        }
        if (shell.process) CloseHandle(shell.process);
    }
    info0(L"elevation requested; the elevated instance will finish the update");
    return TRUE;
}
static BOOL launchUnelevated(const WCHAR* exe,const WCHAR* arguments,const WCHAR* tag) {
    HWND shell=(HWND)GetShellWindow();
    if (shell) {
        DWORD shellPid=0; HANDLE shellProcess; HANDLE shellToken=NULL;
        GetWindowThreadProcessId(shell,&shellPid);
        shellProcess=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,shellPid);
        if (shellProcess && pOpenProcessToken(shellProcess,0x0002|0x0008|0x0001,&shellToken)) {
            DWORD level=0, size=sizeof(level);
            BOOL medium = pGetTokenInformation(shellToken,25,&level,sizeof(level),&size) && level>=0x2000 && level<0x3000;
            if (medium && !tokenIsElevated(shellToken)) {
                STARTUPINFOW startup; PROCESS_INFORMATION process; WCHAR work[MAX_PATH]; WCHAR line[MAX_PATH*2];
                ZeroMemory(&startup,sizeof(startup)); ZeroMemory(&process,sizeof(process));
                startup.cb=sizeof(startup); startup.dwFlags=STARTF_USESHOWWINDOW; startup.wShowWindow=SW_SHOWNORMAL;
                dirOf(exe,work,MAX_PATH);
                wsprintfW(line,L"\"%s\" %s",exe,arguments?arguments:L"");
                if (pCreateProcessWithTokenW(shellToken,0,exe,line,0x00000400,NULL,work,&startup,&process)
                    || pCreateProcessAsUserW(shellToken,exe,line,NULL,NULL,FALSE,0x00000400,NULL,work,&startup,&process)) {
                    info(L"%s: relaunched through the shell token (pid %lu)",tag,(unsigned long)process.dwProcessId);
                    CloseHandle(process.hThread); CloseHandle(process.hProcess);
                    CloseHandle(shellToken); CloseHandle(shellProcess);
                    return TRUE;
                }
                warn(L"%s: shell token relaunch failed (error %lu)",tag,(unsigned long)GetLastError());
            }
        }
        if (shellToken) CloseHandle(shellToken);
        if (shellProcess) CloseHandle(shellProcess);
    }
    {
        /* explorer.exe always runs at the interactive user level; it is the
           fallback that keeps an elevated install from handing the app admin. */
        SHELL_INFO shell={0}; WCHAR work[MAX_PATH]; WCHAR parameters[MAX_PATH*2];
        dirOf(exe,work,MAX_PATH);
        wsprintfW(parameters,L"\"%s\"",exe);
        shell.size=sizeof(SHELL_INFO); shell.verb=L"open"; shell.file=L"explorer.exe";
        shell.parameters=parameters; shell.directory=work; shell.show=1;
        if (pShellExecuteExW(&shell) && (INT_PTR)shell.instance>32) {
            info(L"%s: relaunched through explorer.exe",tag);
            if (shell.process) CloseHandle(shell.process);
            return TRUE;
        }
    }
    return FALSE;
}
static HANDLE startProcess(const WCHAR* exe,const WCHAR* arguments,const WCHAR* tag,DWORD* pid) {
    STARTUPINFOW startup; PROCESS_INFORMATION process; WCHAR work[MAX_PATH]; WCHAR line[MAX_PATH*2];
    ZeroMemory(&startup,sizeof(startup)); ZeroMemory(&process,sizeof(process));
    startup.cb=sizeof(startup); startup.dwFlags=STARTF_USESHOWWINDOW; startup.wShowWindow=SW_SHOWNORMAL;
    dirOf(exe,work,MAX_PATH);
    wsprintfW(line,L"\"%s\" %s",exe,arguments?arguments:L"");
    if (!CreateProcessW(exe,line,NULL,NULL,FALSE,0,NULL,work,&startup,&process)) {
        fail(L"%s: CreateProcess failed (error %lu)",tag,(unsigned long)GetLastError());
        return NULL;
    }
    info(L"%s: started (pid %lu)",tag,(unsigned long)process.dwProcessId);
    if (pid) *pid=process.dwProcessId;
    CloseHandle(process.hThread);
    return process.hProcess;
}
static BOOL startLauncher(const WCHAR* arguments,const WCHAR* tag) {
    HANDLE process;
    if (elevatedRun && launchUnelevated(target,arguments,tag)) return TRUE;
    process=startProcess(target,arguments,tag,NULL);
    if (process) { CloseHandle(process); return TRUE; }
    if (launchUnelevated(target,arguments,tag)) return TRUE;
    return FALSE;
}

/* ---- waiting for the old launcher ---- */
typedef struct { DWORD pid; int count; } CLOSE_CONTEXT;
static BOOL CALLBACK closeWindow(HWND window,LPARAM value) {
    CLOSE_CONTEXT* context=(CLOSE_CONTEXT*)value; DWORD pid=0;
    GetWindowThreadProcessId(window,&pid);
    if (pid==context->pid && IsWindowVisible(window)) { PostMessageW(window,WM_CLOSE,0,0); context->count++; }
    return TRUE;
}
static BOOL waitForOldProcess(void) {
    HANDLE process; CLOSE_CONTEXT context; DWORD waited;
    WCHAR image[MAX_PATH*2]; DWORD imageSize=MAX_PATH*2;
    if (!oldPid || oldPid==GetCurrentProcessId()) { info0(L"no previous launcher PID supplied"); return TRUE; }
    process=OpenProcess(0x00100000|0x0001|PROCESS_QUERY_LIMITED_INFORMATION, FALSE, oldPid);
    if (!process) { info(L"previous launcher %lu already exited (open error %lu)",(unsigned long)oldPid,(unsigned long)GetLastError()); return TRUE; }
    image[0]=0;
    if (pQueryFullProcessImageNameW(process,0,image,&imageSize)) info(L"previous launcher %lu is %s",(unsigned long)oldPid,image);
    else info(L"previous launcher %lu is running",(unsigned long)oldPid);
    context.pid=oldPid; context.count=0;
    EnumWindows(closeWindow,(LPARAM)&context);
    if (context.count) info(L"asked %d window(s) of the previous launcher to close",context.count);
    waited=WaitForSingleObject(process,waitMs);
    if (waited==WAIT_OBJECT_0) {
        DWORD code=0; GetExitCodeProcess(process,&code);
        info(L"previous launcher exited (code %lu) after a graceful request",(unsigned long)code);
        CloseHandle(process);
        return TRUE;
    }
    warn(L"previous launcher still running after %lu ms; ending it",(unsigned long)waitMs);
    if (!TerminateProcess(process,0)) {
        fail(L"TerminateProcess failed (error %lu)",(unsigned long)GetLastError());
        CloseHandle(process);
        return FALSE;
    }
    waited=WaitForSingleObject(process,10000);
    CloseHandle(process);
    if (waited!=WAIT_OBJECT_0) { fail0(L"previous launcher did not exit even after termination"); return FALSE; }
    info0(L"previous launcher terminated");
    return TRUE;
}

/* ---- install / rollback ---- */
static WCHAR backupPath[MAX_PATH], candidatePath[MAX_PATH];

static void buildPaths(void) {
    WCHAR dir[MAX_PATH];
    dirOf(target,dir,MAX_PATH);
    wsprintfW(backupPath,L"%s.pel-previous",target);
    wsprintfW(candidatePath,L"%s\\.pel-candidate-%lu.exe",dir,(unsigned long)GetCurrentProcessId());
}
static BOOL recoverLeftovers(void) {
    WCHAR stamp[32], stale[MAX_PATH]; SYSTEMTIME now;
    if (!fileExists(backupPath)) return TRUE;
    GetLocalTime(&now);
    wsprintfW(stamp,L"%04d%02d%02d-%02d%02d%02d",now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond);
    if (fileExists(target)) {
        /* A previous attempt left its backup behind. Preserve it instead of
           refusing every later update, which is what blocked users forever. */
        wsprintfW(stale,L"%s.%s",backupPath,stamp);
        warn0(L"found a stale backup; preserving it as a timestamped copy");
        if (!moveRetry(backupPath,stale,MOVEFILE_WRITE_THROUGH,L"stale backup")) {
            warn0(L"could not move the stale backup; deleting it instead");
            if (!deleteRetry(backupPath,L"stale backup")) return FALSE;
        }
        return TRUE;
    }
    warn0(L"launcher is missing but a backup exists; restoring the previous build");
    return moveRetry(backupPath,target,MOVEFILE_WRITE_THROUGH,L"restore missing launcher");
}
static int installPackage(void) {
    if (!moveRetry(target,backupPath,MOVEFILE_WRITE_THROUGH,L"detach current launcher")) return 26;
    if (!moveRetry(candidatePath,target,MOVEFILE_WRITE_THROUGH,L"place new launcher")) {
        if (!moveRetry(backupPath,target,MOVEFILE_WRITE_THROUGH,L"restore previous launcher")) {
            fail(L"rollback failed; the previous build is at %s",backupPath);
            return 27;
        }
        return 26;
    }
    info(L"new launcher placed at %s",target);
    return 0;
}
static BOOL restorePrevious(const WCHAR* reason) {
    info(L"rolling back: %s",reason);
    deleteRetry(target,L"remove failed launcher");
    if (!moveRetry(backupPath,target,MOVEFILE_WRITE_THROUGH,L"restore previous launcher")) {
        fail(L"rollback failed; the previous build is at %s",backupPath);
        return FALSE;
    }
    info0(L"previous launcher restored");
    return TRUE;
}
static int launchAndConfirm(void) {
    HANDLE process=NULL; DWORD waited=0; WCHAR arguments[MAX_PATH*2];
    wsprintfW(arguments,L"--pel-update-health=\"%s\"",marker);
    deleteRetry(marker,L"stale health marker");
    SetEnvironmentVariableW(L"PEL_UPDATE_HEALTH_MARKER",marker);
    if (elevatedRun) {
        if (!launchUnelevated(target,arguments,L"new launcher")) process=startProcess(target,arguments,L"new launcher",NULL);
    } else {
        process=startProcess(target,arguments,L"new launcher",NULL);
        if (!process) launchUnelevated(target,arguments,L"new launcher");
    }
    while (waited<healthMs) {
        if (fileExists(marker)) { info(L"new launcher reported healthy after %lu ms",(unsigned long)waited); if(process) CloseHandle(process); return 0; }
        if (process && WaitForSingleObject(process,0)==WAIT_OBJECT_0) {
            DWORD code=0; GetExitCodeProcess(process,&code);
            warn(L"new launcher exited during startup (code %lu)",(unsigned long)code);
            break;
        }
        Sleep(pollMs); waited+=pollMs;
    }
    if (fileExists(marker)) { info0(L"new launcher reported healthy"); if(process) CloseHandle(process); return 0; }
    fail(L"new launcher did not report healthy within %lu ms",(unsigned long)healthMs);
    if (process) {
        if (WaitForSingleObject(process,0)!=WAIT_OBJECT_0) { TerminateProcess(process,0); WaitForSingleObject(process,5000); }
        CloseHandle(process);
    }
    return 28;
}
static void cleanStaleBackups(void) {
    WCHAR pattern[MAX_PATH], path[MAX_PATH], dir[MAX_PATH]; WIN32_FIND_DATAW data; HANDLE find;
    wsprintfW(pattern,L"%s.pel-previous.*",target);
    dirOf(target,dir,MAX_PATH);
    find=FindFirstFileW(pattern,&data);
    if (find==INVALID_HANDLE_VALUE) return;
    do {
        if (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
        wsprintfW(path,L"%s\\%s",dir,data.cFileName);
        deleteRetry(path,L"old backup");
    } while (FindNextFileW(find,&data));
    FindClose(find);
}

/* ---- arguments ---- */
static BOOL parseArgs(int count,WCHAR** values) {
    int index;
    if (!count) return FALSE;
    for (index=1; index<count; ++index) {
        WCHAR* arg=values[index];
        if (!arg) break;
        if (!_wcsicmp(arg,L"--apply-update")) {
            applying=TRUE;
            if (index+4>=count) { fail0(L"--apply-update needs <target> <package> <pid> <marker>"); return FALSE; }
            wcsncpy(target,values[++index],MAX_PATH-1);
            wcsncpy(staged,values[++index],MAX_PATH-1);
            oldPid=(DWORD)number(values[++index]);
            wcsncpy(marker,values[++index],MAX_PATH-1);
        }
        else if (!_wcsicmp(arg,L"--elevated")) elevatedRun=TRUE;
        else if (!_wcsicmp(arg,L"--quiet")) quiet=TRUE;
        else if (!_wcsicmp(arg,L"--no-elevate")) allowElevate=FALSE;
        else if (!wcsncmp(arg,L"--sha256=",9)) wcsncpy(expectedHash,arg+9,79);
        else if (!wcsncmp(arg,L"--size=",7)) expectedSize=number(arg+7);
        else if (!wcsncmp(arg,L"--version=",10)) wcsncpy(expectedVersion,arg+10,39);
        else if (!wcsncmp(arg,L"--log=",6)) wcsncpy(logPath,arg+6,MAX_PATH-1);
        else if (!wcsncmp(arg,L"--wait-ms=",10)) waitMs=(DWORD)number(arg+10);
        else if (!wcsncmp(arg,L"--health-ms=",12)) healthMs=(DWORD)number(arg+12);
        else if (!wcsncmp(arg,L"--poll-ms=",10)) pollMs=(DWORD)number(arg+10);
        else if (!wcsncmp(arg,L"--retry-ms=",11)) retryBase=(DWORD)number(arg+11);
        else if (!wcsncmp(arg,L"--attempts=",11)) maxAttempts=(int)number(arg+11);
        else { fail(L"unknown argument: %s",arg); return FALSE; }
    }
    return applying && target[0] && staged[0] && marker[0];
}
static void defaultLogPath(void) {
    WCHAR base[MAX_PATH]; SYSTEMTIME now;
    DWORD size=GetEnvironmentVariableW(L"LOCALAPPDATA",base,MAX_PATH);
    if (!size || size>=MAX_PATH) return;
    GetLocalTime(&now);
    wsprintfW(logPath,L"%s\\PEL\\Logs\\launcher\\launcher-%04u%02u%02u.log",base,now.wYear,now.wMonth,now.wDay);
    { WCHAR dir[MAX_PATH]; wsprintfW(dir,L"%s\\PEL",base); CreateDirectoryW(dir,NULL); }
    { WCHAR dir[MAX_PATH]; wsprintfW(dir,L"%s\\PEL\\Logs",base); CreateDirectoryW(dir,NULL);
      wsprintfW(dir,L"%s\\PEL\\Logs\\launcher",base); CreateDirectoryW(dir,NULL); }
}

/* ---- main flow ---- */
static int apply(void) {
    int problem;
    buildPaths();
    info(L"updater %s starting (helper pid %lu, previous pid %lu, elevated %s, quiet %s)",
         selfPath,(unsigned long)GetCurrentProcessId(),(unsigned long)oldPid,elevatedRun?L"yes":L"no",quiet?L"yes":L"no");
    { WCHAR digest[80]; if (sha256(selfPath,digest,80)) info(L"updater hash: %s",digest); }
    if (!fileExists(target)) { fail(L"target launcher is missing: %s",target); return 20; }
    problem=validatePackage();
    if (problem) return problem;
    if (!recoverLeftovers()) return 24;
    deleteRetry(candidatePath,L"old candidate");
    if (!copyRetry(staged,candidatePath,L"stage candidate")) {
        if (allowElevate && !elevatedRun && canElevateByConsent() && requestElevation()) return 31;
        fail0(L"cannot write next to the launcher and no elevation is available");
        return 23;
    }
    if (expectedHash[0]) {
        WCHAR digest[80];
        if (!sha256(candidatePath,digest,80) || !sameText(digest,expectedHash)) {
            deleteRetry(candidatePath,L"candidate");
            fail0(L"staged candidate failed its hash check after copying");
            return 22;
        }
    }
    if (!waitForOldProcess()) { deleteRetry(candidatePath,L"candidate"); return 25; }
    problem=installPackage();
    if (problem==27) return 27;
    if (problem) { deleteRetry(candidatePath,L"candidate"); return problem; }
    problem=launchAndConfirm();
    if (problem==0) {
        deleteRetry(candidatePath,L"candidate");
        deleteRetry(backupPath,L"previous launcher");
        cleanStaleBackups();
        deleteRetry(staged,L"installed package");
        info0(L"update applied and confirmed healthy");
        return 0;
    }
    if (!restorePrevious(problem==28?L"the new launcher did not become healthy":L"the new launcher did not start")) return 27;
    startLauncher(L"",L"previous launcher");
    warn0(L"the verified package was kept so the update can be retried");
    return problem;
}
static void notifyFailure(int code) {
    const WCHAR* message;
    switch (code) {
        case 20: message=L"启动器文件不存在，更新已取消。"; break;
        case 21: message=L"更新包不存在或无法读取，请重新下载后重试。"; break;
        case 22: message=L"更新包校验失败，已放弃本次更新，当前版本保持可用。"; break;
        case 23: message=L"没有写入启动器所在位置的权限，请手动安装更新包。"; break;
        case 24: message=L"备份文件无法恢复，请运行修复脚本或重新安装。"; break;
        case 25: message=L"旧版启动器未能退出，更新已取消，当前版本保持可用。"; break;
        case 26: message=L"文件替换失败，已回退到当前版本。请关闭占用文件的程序后重试。"; break;
        case 27: message=L"替换失败且回退未完成。旧版本保存在备份文件中，新版本可用手动安装。"; break;
        case 28: case 29: message=L"新版启动失败，已回退到当前版本，更新包已保留。"; break;
        default: message=L"更新未能完成，当前版本保持可用。"; break;
    }
    {
        WCHAR text[900];
        wsprintfW(text,L"PEL 更新未完成（代码 %d）。\n\n%s\n\n日志：%s",code,message,logPath[0]?logPath:L"(未写入)");
        MessageBoxW(NULL,text,L"Peaceful Eco Launcher",MB_ICONWARNING|MB_OK);
    }
}

int WINAPI WinMain(HINSTANCE h,HINSTANCE p,LPSTR c,int s) {
    int result,argc=0; LPWSTR* argv; DWORD length=MAX_PATH;
    (void)h;(void)p;(void)c;(void)s;
    /* log lines are formatted in-process by formatLine */
    if (!loadApis()) return 30;
    if (!pQueryFullProcessImageNameW(GetCurrentProcess(),0,selfPath,&length)) wsprintfW(selfPath,L"PELUpdater.exe");
    argv=pCommandLineToArgvW(GetCommandLineW(),&argc);
    if (!argv) return 10;
    if (!parseArgs(argc,argv)) { LocalFree(argv); return 10; }
    LocalFree(argv);
    if (!logPath[0]) { defaultLogPath(); if (logPath[0]) ensureParent(logPath); }
    else ensureParent(logPath);

    {   /* One updater per launcher path, so two apply requests cannot race. */
        WCHAR name[64];
        wsprintfW(name,L"Local\\PEL-Update-%08lX",(unsigned long)pathHash(target));
        single=CreateMutexW(NULL,FALSE,name);
        if (single && GetLastError()==ERROR_ALREADY_EXISTS) {
            warn0(L"another updater is already applying a package for this launcher");
            CloseHandle(single);
            return 11;
        }
    }
    result=apply();
    if (result!=0 && result!=31 && !quiet) notifyFailure(result);
    if (single) { ReleaseMutex(single); CloseHandle(single); }
    return result;
}
