/* Native prerequisite host; uses only Windows system DLLs, never the CLR. */
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>
#include <string.h>
#include "bootstrap_config.h"
#define CP_UTF8 65001
#ifndef ERROR_ELEVATION_REQUIRED
#define ERROR_ELEVATION_REQUIRED 740
#endif
WINBASEAPI int WINAPI MultiByteToWideChar(UINT,DWORD,LPCSTR,int,LPWSTR,int);
WINBASEAPI int WINAPI WideCharToMultiByte(UINT,DWORD,LPCWSTR,int,LPSTR,int,LPCSTR,LPBOOL);

#define WM_UPDATE (WM_APP+1)
#define WM_DONE (WM_APP+2)
#define ID_INSTALL 101
#define ID_CANCEL 102
typedef void* HINTERNET;
typedef struct { DWORD size; LPCWSTR path; HANDLE file; GUID* known; } TRUST_FILE;
typedef struct { DWORD size; void *policy,*sip; DWORD ui,revoke,choice; TRUST_FILE* file; DWORD action; HANDLE state; LPWSTR url; DWORD flags,context; void* signature; } TRUST_DATA;
typedef struct { DWORD size; void* cert; } PROVIDER_CERT;
typedef struct { DWORD size; FILETIME time; DWORD count; PROVIDER_CERT* chain; } PROVIDER_SIGNER;
typedef struct { HANDLE LinkedToken; } PEL_TOKEN_LINKED_TOKEN;
typedef struct { DWORD size; ULONG mask; HWND hwnd; LPCWSTR verb,file,parameters,directory; int show; HINSTANCE instance; void* idlist; LPCWSTR className; HKEY classKey; DWORD hotkey; HANDLE icon,process; } SHELL_INFO;
typedef struct { ULONG size; DWORD major,minor,build,platform; WCHAR service[128]; } OS_VERSION;

static HINSTANCE instance;
static HWND window, installButton,cancelButton;
static HFONT font,heading;
static HBRUSH canvas,mint;
static HANDLE worker;
static volatile LONG cancelRequested,busy,installing;
static CRITICAL_SECTION guard;
static WCHAR root[MAX_PATH],logPath[MAX_PATH],workDir[MAX_PATH];
static WCHAR userDataRoot[MAX_PATH],appDataDir[MAX_PATH],cacheRoot[MAX_PATH],stagingRoot[MAX_PATH];
static WCHAR runtimeRoot[MAX_PATH],logsRoot[MAX_PATH],startupLogsRoot[MAX_PATH],modulesRoot[MAX_PATH],updatesRoot[MAX_PATH];
static WCHAR recoveryRoot[MAX_PATH],javaRoot[MAX_PATH],webViewRoot[MAX_PATH],runtimeConfigRoot[MAX_PATH],tempRoot[MAX_PATH];
static WCHAR statusText[1200],detailText[1200];
static int percent=-1;
static BOOL needNet,needWeb,restartRequired;
static BOOL logWarningShown,updateHelperMode;
static DWORD osBuild;
static const WCHAR* NET_URL=L"https://go.microsoft.com/fwlink/?linkid=2088631";
static const WCHAR* WEB_URL=L"https://go.microsoft.com/fwlink/p/?LinkId=2124703";

/* Resolve secondary Windows APIs from System32, not the working directory. */
static HMODULE systemDll(const WCHAR* name) {
    WCHAR path[MAX_PATH]; GetSystemDirectoryW(path,MAX_PATH); wcscat(path,L"\\"); wcscat(path,name); return LoadLibraryW(path);
}
#define API(module,result,name,args) typedef result (WINAPI *T_##name) args; static T_##name p##name
API(a,BOOL,OpenProcessToken,(HANDLE,DWORD,HANDLE*));
API(a,BOOL,GetTokenInformation,(HANDLE,int,void*,DWORD,DWORD*));
API(a,BOOL,EqualSid,(void*,void*));
API(a,PUCHAR,GetSidSubAuthorityCount,(void*));
API(a,PDWORD,GetSidSubAuthority,(void*,DWORD));
API(k,BOOL,ProcessIdToSessionId,(DWORD,DWORD*));
API(a,BOOL,CreateProcessWithTokenW,(HANDLE,DWORD,LPCWSTR,LPWSTR,DWORD,LPVOID,LPCWSTR,LPSTARTUPINFOW,LPPROCESS_INFORMATION));
API(a,BOOL,CreateProcessAsUserW,(HANDLE,LPCWSTR,LPWSTR,LPSECURITY_ATTRIBUTES,LPSECURITY_ATTRIBUTES,BOOL,DWORD,LPVOID,LPCWSTR,LPSTARTUPINFOW,LPPROCESS_INFORMATION));
API(a,LONG,RegOpenKeyExW,(HKEY,LPCWSTR,DWORD,REGSAM,PHKEY));
API(a,LONG,RegQueryValueExW,(HKEY,LPCWSTR,LPDWORD,LPDWORD,LPBYTE,LPDWORD));
API(a,LONG,RegCloseKey,(HKEY));
API(a,BOOL,ConvertStringSecurityDescriptorToSecurityDescriptorW,(LPCWSTR,DWORD,void**,PULONG));
API(a,DWORD,SetNamedSecurityInfoW,(LPWSTR,int,DWORD,void*,void*,void*,void*));
API(a,DWORD,SetSecurityInfo,(HANDLE,int,DWORD,void*,void*,void*,void*));
API(s,HRESULT,SHGetFolderPathW,(HWND,int,HANDLE,DWORD,LPWSTR));
API(a,BOOL,GetSecurityDescriptorSacl,(void*,LPBOOL,void**,LPBOOL));
API(h,HINTERNET,WinHttpOpen,(LPCWSTR,DWORD,LPCWSTR,LPCWSTR,DWORD));
API(h,HINTERNET,WinHttpConnect,(HINTERNET,LPCWSTR,WORD,DWORD));
API(h,HINTERNET,WinHttpOpenRequest,(HINTERNET,LPCWSTR,LPCWSTR,LPCWSTR,LPCWSTR,LPCWSTR*,DWORD));
API(h,BOOL,WinHttpSendRequest,(HINTERNET,LPCWSTR,DWORD,LPVOID,DWORD,DWORD,DWORD_PTR));
API(h,BOOL,WinHttpReceiveResponse,(HINTERNET,LPVOID));
API(h,BOOL,WinHttpQueryHeaders,(HINTERNET,DWORD,LPCWSTR,LPVOID,LPDWORD,LPDWORD));
API(h,BOOL,WinHttpReadData,(HINTERNET,LPVOID,DWORD,LPDWORD));
API(h,BOOL,WinHttpSetOption,(HINTERNET,DWORD,LPVOID,DWORD));
API(h,BOOL,WinHttpSetTimeouts,(HINTERNET,int,int,int,int));
API(h,BOOL,WinHttpCloseHandle,(HINTERNET));
API(t,LONG,WinVerifyTrust,(HWND,GUID*,void*));
API(t,void*,WTHelperProvDataFromStateData,(HANDLE));
API(t,PROVIDER_SIGNER*,WTHelperGetProvSignerFromChain,(void*,DWORD,BOOL,DWORD));
API(c,DWORD,CertGetNameStringW,(void*,DWORD,DWORD,void*,LPWSTR,DWORD));
API(c,BOOL,CryptBinaryToStringW,(const BYTE*,DWORD,DWORD,LPWSTR,DWORD*));
API(s,BOOL,ShellExecuteExW,(SHELL_INFO*));
API(s,LPWSTR*,CommandLineToArgvW,(LPCWSTR,int*));
#define LOAD(m,n) p##n=(T_##n)GetProcAddress(m,#n); if(!p##n)return FALSE
static BOOL loadApis(void) {
    HMODULE a=systemDll(L"advapi32.dll"), h=systemDll(L"winhttp.dll"),t=systemDll(L"wintrust.dll"),c=systemDll(L"crypt32.dll"),s=systemDll(L"shell32.dll"),k=GetModuleHandleW(L"kernel32.dll");
    LOAD(a,OpenProcessToken); LOAD(a,GetTokenInformation); LOAD(a,EqualSid); LOAD(a,GetSidSubAuthorityCount); LOAD(a,GetSidSubAuthority);
    LOAD(k,ProcessIdToSessionId);
    LOAD(a,CreateProcessWithTokenW); LOAD(a,CreateProcessAsUserW);
    LOAD(a,RegOpenKeyExW); LOAD(a,RegQueryValueExW); LOAD(a,RegCloseKey);
    LOAD(a,ConvertStringSecurityDescriptorToSecurityDescriptorW); LOAD(a,SetNamedSecurityInfoW); LOAD(a,SetSecurityInfo); LOAD(s,SHGetFolderPathW); LOAD(a,GetSecurityDescriptorSacl);
    LOAD(h,WinHttpOpen); LOAD(h,WinHttpConnect); LOAD(h,WinHttpOpenRequest); LOAD(h,WinHttpSendRequest); LOAD(h,WinHttpReceiveResponse);
    LOAD(h,WinHttpQueryHeaders); LOAD(h,WinHttpReadData); LOAD(h,WinHttpSetOption); LOAD(h,WinHttpSetTimeouts); LOAD(h,WinHttpCloseHandle);
    LOAD(t,WinVerifyTrust); LOAD(t,WTHelperProvDataFromStateData); LOAD(t,WTHelperGetProvSignerFromChain); LOAD(c,CertGetNameStringW); LOAD(c,CryptBinaryToStringW); LOAD(s,ShellExecuteExW); LOAD(s,CommandLineToArgvW); return TRUE;
}
static void utf(const char* source,WCHAR* target,int size) { MultiByteToWideChar(CP_UTF8,0,source,-1,target,size); }
static void text(HWND target,const char* value) { WCHAR b[1200]; utf(value,b,1200); SetWindowTextW(target,b); }
static BOOL dirs(WCHAR* path) {
    WCHAR copy[MAX_PATH]; unsigned i; DWORD error,attributes;
    if(wcslen(path)>=MAX_PATH){SetLastError(ERROR_FILENAME_EXCED_RANGE);return FALSE;}
    wcscpy(copy,path);
    for(i=3;;i++) {
        if(copy[i]==L'\\'||copy[i]==0) {
            WCHAR saved=copy[i];copy[i]=0;
            if(!CreateDirectoryW(copy,NULL)) {
                error=GetLastError();attributes=GetFileAttributesW(copy);
                if(attributes==INVALID_FILE_ATTRIBUTES || !(attributes&FILE_ATTRIBUTE_DIRECTORY)) {SetLastError(error);return FALSE;}
            }
            copy[i]=saved;if(!saved)break;
        }
    }
    return TRUE;
}
static BOOL joinRuntimePath(WCHAR* target,const WCHAR* base,const WCHAR* suffix) {
    if(!*base || wcslen(base)+wcslen(suffix)+1>=MAX_PATH){SetLastError(ERROR_FILENAME_EXCED_RANGE);return FALSE;}
    wcscpy(target,base);wcscat(target,suffix);return TRUE;
}
static BOOL absoluteEnvironmentPath(const WCHAR* name,WCHAR* target) {
    DWORD length=GetEnvironmentVariableW(name,target,MAX_PATH);
    if(!length||length>=MAX_PATH)return FALSE;
    return (wcslen(target)>=3&&target[1]==L':'&&(target[2]==L'\\'||target[2]==L'/'))
        ||(target[0]==L'\\'&&target[1]==L'\\');
}
static BOOL writableDirectory(const WCHAR* path) {
    WCHAR probe[MAX_PATH];HANDLE file;DWORD error;
    if(!dirs((WCHAR*)path))return FALSE;
    if(wcslen(path)+48>=MAX_PATH){SetLastError(ERROR_FILENAME_EXCED_RANGE);return FALSE;}
    if(swprintf(probe,L"%ls\\.pel-write-%lu-%lu",path,GetCurrentProcessId(),GetTickCount())<0)return FALSE;
    file=CreateFileW(probe,GENERIC_WRITE,0,NULL,CREATE_NEW,FILE_ATTRIBUTE_TEMPORARY,NULL);
    if(file==INVALID_HANDLE_VALUE)return FALSE;
    CloseHandle(file);DeleteFileW(probe);error=GetLastError();SetLastError(error);return TRUE;
}
static const WCHAR* dataPathStep;
static BOOL selectWritableDirectory(WCHAR* selected,const WCHAR* overrideName,
    const WCHAR* preferredBase,const WCHAR* preferredSuffix,
    const WCHAR* fallbackBase,const WCHAR* fallbackSuffix) {
    WCHAR preferred[MAX_PATH],fallback[MAX_PATH];DWORD error=ERROR_ACCESS_DENIED;
    dataPathStep=overrideName?overrideName:L"临时目录";
    if(overrideName&&absoluteEnvironmentPath(overrideName,selected)) {
        if(writableDirectory(selected))return TRUE;
        error=GetLastError();
    }
    if(joinRuntimePath(preferred,preferredBase,preferredSuffix)
        && writableDirectory(preferred)){wcscpy(selected,preferred);return TRUE;}
    error=GetLastError();
    if(fallbackBase&&fallbackSuffix) {
        if(!joinRuntimePath(fallback,fallbackBase,fallbackSuffix))return FALSE;
        if(writableDirectory(fallback)){wcscpy(selected,fallback);return TRUE;}
        error=GetLastError();
    }
    SetLastError(error);return FALSE;
}
static BOOL hasAppData(const WCHAR* base) {
    WCHAR path[MAX_PATH];DWORD attr;
    if(!joinRuntimePath(path,base,L"\\PEL"))return FALSE;
    attr=GetFileAttributesW(path);
    if(attr!=INVALID_FILE_ATTRIBUTES&&(attr&FILE_ATTRIBUTE_DIRECTORY))return TRUE;
    if(!joinRuntimePath(path,base,L"\\Launcher"))return FALSE;
    attr=GetFileAttributesW(path);
    return attr!=INVALID_FILE_ATTRIBUTES&&(attr&FILE_ATTRIBUTE_DIRECTORY);
}
static BOOL configureDataPaths(void) {
    WCHAR local[MAX_PATH],pel[MAX_PATH],mcl[MAX_PATH],temp[MAX_PATH],launcherPath[MAX_PATH];
    HRESULT hr;DWORD tempLength;BOOL localIsTemp=FALSE,userRootOverride=FALSE;
    dataPathStep=L"用户数据根目录";
    local[0]=0;
    hr=pSHGetFolderPathW(NULL,0x1c,NULL,0,local);
    userRootOverride=absoluteEnvironmentPath(L"PEL_USER_DATA_ROOT",userDataRoot);
    if(!userRootOverride&&(hr<0||!local[0])) {
            tempLength=GetTempPathW(MAX_PATH,temp);
            if(!tempLength||tempLength>=MAX_PATH)return FALSE;
            while(tempLength>0&&(temp[tempLength-1]==L'\\'||temp[tempLength-1]==L'/'))temp[--tempLength]=0;
            if(!joinRuntimePath(userDataRoot,temp,L"\\PEL"))return FALSE;
            wcscpy(local,temp);localIsTemp=TRUE;
    } else if(userRootOverride&&(hr<0||!local[0])) {
            tempLength=GetTempPathW(MAX_PATH,temp);
            if(!tempLength||tempLength>=MAX_PATH)return FALSE;
            while(tempLength>0&&(temp[tempLength-1]==L'\\'||temp[tempLength-1]==L'/'))temp[--tempLength]=0;
            wcscpy(local,temp);localIsTemp=TRUE;
    }
    if(!userRootOverride&&hr>=0&&local[0]) {
        if(!joinRuntimePath(pel,local,L"\\PEL")||!joinRuntimePath(mcl,local,L"\\MCL"))return FALSE;
        if(!hasAppData(pel)&&hasAppData(mcl))wcscpy(userDataRoot,mcl);
        else wcscpy(userDataRoot,pel);
    }
    if(!writableDirectory(userDataRoot)) {
            tempLength=GetTempPathW(MAX_PATH,temp);
            if(!tempLength||tempLength>=MAX_PATH)return FALSE;
            while(tempLength>0&&(temp[tempLength-1]==L'\\'||temp[tempLength-1]==L'/'))temp[--tempLength]=0;
            if(!joinRuntimePath(userDataRoot,temp,L"\\PEL")||!writableDirectory(userDataRoot))return FALSE;
            wcscpy(local,temp);localIsTemp=TRUE;
    }
    tempLength=GetTempPathW(MAX_PATH,temp);
    if(!tempLength||tempLength>=MAX_PATH)return FALSE;
    while(tempLength>0&&(temp[tempLength-1]==L'\\'||temp[tempLength-1]==L'/'))temp[--tempLength]=0;
    if(!selectWritableDirectory(tempRoot,NULL,local,localIsTemp?L"\\PEL":L"\\Temp\\PEL",temp,L"\\PEL"))return FALSE;
    // Prefer settings beside the executable. If that directory is protected (for
    // example Program Files), fall back instead of aborting the whole launcher.
    // A restart from the old update helper inherits its resolved default paths.
    // Don't let that recreate Launcher; explicit custom paths still take precedence.
    if(GetEnvironmentVariableW(L"PEL_DISTRIBUTION_ROOT",NULL,0)
        &&absoluteEnvironmentPath(L"PEL_APP_DIR",appDataDir)
        &&((joinRuntimePath(launcherPath,root,L"\\Launcher")&&!_wcsicmp(launcherPath,appDataDir))
        ||(joinRuntimePath(launcherPath,userDataRoot,L"\\Launcher")&&!_wcsicmp(launcherPath,appDataDir))))
        SetEnvironmentVariableW(L"PEL_APP_DIR",NULL);
    if(!selectWritableDirectory(appDataDir,L"PEL_APP_DIR",root,L"\\PEL",userDataRoot,L"\\PEL"))return FALSE;
    if(!selectWritableDirectory(cacheRoot,L"PEL_CACHE_DIR",tempRoot,L"\\Cache",tempRoot,L"\\Cache")
        ||!selectWritableDirectory(stagingRoot,L"PEL_STAGING_DIR",tempRoot,L"\\Staging",tempRoot,L"\\Staging")
        ||!selectWritableDirectory(runtimeRoot,L"PEL_RUNTIME_DIR",userDataRoot,L"\\Runtime",userDataRoot,L"\\Runtime")
        ||!selectWritableDirectory(logsRoot,L"PEL_LOG_DIR",userDataRoot,L"\\Logs",userDataRoot,L"\\Logs")
        ||!selectWritableDirectory(modulesRoot,L"PEL_MODULES_DIR",userDataRoot,L"\\Modules",userDataRoot,L"\\Modules")
        ||!selectWritableDirectory(updatesRoot,L"PEL_UPDATES_DIR",userDataRoot,L"\\Updates",userDataRoot,L"\\Updates")
        ||!selectWritableDirectory(recoveryRoot,L"PEL_RECOVERY_DIR",userDataRoot,L"\\Recovery",userDataRoot,L"\\Recovery")
        ||!selectWritableDirectory(javaRoot,L"PEL_JAVA_DIR",userDataRoot,L"\\Java",userDataRoot,L"\\Java")
        ||!selectWritableDirectory(webViewRoot,L"PEL_WEBVIEW_DIR",userDataRoot,L"\\WebView2",userDataRoot,L"\\WebView2")
        ||!selectWritableDirectory(runtimeConfigRoot,L"PEL_RUNTIME_CONFIG_DIR",userDataRoot,L"\\RuntimeConfig",userDataRoot,L"\\RuntimeConfig"))return FALSE;
    dataPathStep=L"数据目录复核";
    if(!writableDirectory(userDataRoot)||!dirs(appDataDir)||!dirs(cacheRoot)||!dirs(stagingRoot)||!dirs(runtimeRoot)
        ||!dirs(logsRoot)||!dirs(modulesRoot)||!dirs(updatesRoot)||!dirs(recoveryRoot)||!dirs(javaRoot)
        ||!dirs(webViewRoot)||!dirs(runtimeConfigRoot))return FALSE;
    if(!joinRuntimePath(startupLogsRoot,logsRoot,L"\\startup")||!dirs(startupLogsRoot))return FALSE;
    SetEnvironmentVariableW(L"PEL_USER_DATA_ROOT",userDataRoot);
    SetEnvironmentVariableW(L"PEL_APP_DIR",appDataDir);
    SetEnvironmentVariableW(L"PEL_CACHE_DIR",cacheRoot);
    SetEnvironmentVariableW(L"PEL_STAGING_DIR",stagingRoot);
    SetEnvironmentVariableW(L"PEL_RUNTIME_DIR",runtimeRoot);
    SetEnvironmentVariableW(L"PEL_LOG_DIR",logsRoot);
    SetEnvironmentVariableW(L"PEL_MODULES_DIR",modulesRoot);
    SetEnvironmentVariableW(L"PEL_UPDATES_DIR",updatesRoot);
    SetEnvironmentVariableW(L"PEL_RECOVERY_DIR",recoveryRoot);
    SetEnvironmentVariableW(L"PEL_JAVA_DIR",javaRoot);
    SetEnvironmentVariableW(L"PEL_WEBVIEW_DIR",webViewRoot);
    SetEnvironmentVariableW(L"PEL_RUNTIME_CONFIG_DIR",runtimeConfigRoot);
    return TRUE;
}
static DWORD processIntegrity(void);
static void showDataPathFailure(void) {
    WCHAR message[512];DWORD error=GetLastError();
    swprintf(message,L"无法准备 PEL 数据目录。\n失败阶段：%ls\nWindows 错误码：%lu\n进程完整性级别（RID）：%lu",dataPathStep?dataPathStep:L"未知",error,processIntegrity());
    MessageBoxW(NULL,message,L"Peaceful Eco Launcher",MB_ICONERROR);
}
/* Mandatory integrity label ("level" is an SDDL abbreviation: LW/ME/HI/SI).

   Windows starts a process at the lower of the token level and the image file
   label. Forcing the managed payload to a fixed level is therefore dangerous:
   a Medium label applied under an elevated token leaves the launcher running
   with admin rights capped at Medium, and WebView2 refuses to start its browser
   process in that state (CreateCoreWebView2ControllerAsync fails with
   0x80070005 E_ACCESSDENIED or 0x80010108 RPC_E_DISCONNECTED). The payload must
   inherit the level of the token that started the launcher: High when the
   bootstrap itself is elevated, Medium for a standard user. */
static BOOL setIntegrityLevel(const WCHAR* path,const WCHAR* level) {
    void* descriptor=NULL; void* sacl=NULL; ULONG length=0; BOOL present,defaulted; DWORD error; WCHAR sddl[40];
    swprintf(sddl,L"S:(ML;;NW;;;%ls)",level);
    if(!pConvertStringSecurityDescriptorToSecurityDescriptorW(sddl,1,&descriptor,&length))return FALSE;
    if(!pGetSecurityDescriptorSacl(descriptor,&present,&sacl,&defaulted)){error=GetLastError();LocalFree((HLOCAL)descriptor);SetLastError(error);return FALSE;}
    error=pSetNamedSecurityInfoW((LPWSTR)path,1,0x00000010,NULL,NULL,NULL,sacl);
    if(error) {
        // Handle-based security avoids named-object path resolution differences.
        HANDLE handle=CreateFileW(path,0x000a0000,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,NULL,OPEN_EXISTING,0x02000000,NULL);
        if(handle!=INVALID_HANDLE_VALUE){error=pSetSecurityInfo(handle,1,0x00000010,NULL,NULL,NULL,sacl);CloseHandle(handle);}
        else error=GetLastError();
    }
    LocalFree((HLOCAL)descriptor);SetLastError(error);return error==0;
}
/* TokenElevation, unlike TokenIntegrityLevel, is not capped by the image label. */
static BOOL tokenElevated(void) {
    HANDLE token;DWORD value=0,needed=0;BOOL elevated=FALSE;
    if(pOpenProcessToken(GetCurrentProcess(),8,&token)) {
        if(pGetTokenInformation(token,20,&value,sizeof(value),&needed))elevated=value!=0;
        CloseHandle(token);
    }
    return elevated;
}
static BOOL unifiedLogPath(WCHAR* path) {
    WCHAR dir[MAX_PATH], name[64]; SYSTEMTIME now;
    if(!joinRuntimePath(dir,logsRoot,L"\\launcher"))return FALSE;
    dirs(dir); GetLocalTime(&now);
    swprintf(name,L"\\launcher-%04u%02u%02u.log",now.wYear,now.wMonth,now.wDay);
    return joinRuntimePath(path,dir,name);
}
static void logLine(const WCHAR* line) {
    HANDLE f; DWORD n,error,written; SYSTEMTIME now; WCHAR b[1800]; char out[6000];
    if(!logPath[0])return;
    GetLocalTime(&now); swprintf(b,L"%04u-%02u-%02u %02u:%02u:%02u %ls\r\n",now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond,line);
    n=WideCharToMultiByte(CP_UTF8,0,b,-1,out,sizeof(out),NULL,NULL)-1;
    f=CreateFileW(logPath,FILE_APPEND_DATA,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_ALWAYS,FILE_ATTRIBUTE_NORMAL,NULL);
    if(f!=INVALID_HANDLE_VALUE){
        BOOL ok=WriteFile(f,out,n,&written,NULL);
        error=ok?ERROR_WRITE_FAULT:GetLastError();CloseHandle(f);
        if(ok&&written==n)return;
    }else error=GetLastError();
    // Updating must finish or roll back even if a diagnostic log is locked.
    // Actual update errors still use their own user-facing messages.
    if(updateHelperMode){OutputDebugStringW(b);return;}
    if(!logWarningShown){WCHAR warning[900];logWarningShown=TRUE;swprintf(warning,L"PEL cannot write its startup log.\nWin32 error: %lu\nPath: %ls",error,logPath);MessageBoxW(NULL,warning,L"PEL startup diagnostics",MB_ICONWARNING);}
}
static void update(const char* status,const char* detail,int value) {
    EnterCriticalSection(&guard); utf(status,statusText,1200); utf(detail,detailText,1200); percent=value; LeaveCriticalSection(&guard);
    if(window)PostMessageW(window,WM_UPDATE,0,0);
}
static BOOL regValue(HKEY hive,const WCHAR* key,const WCHAR* name,DWORD view,DWORD expected,void* value,DWORD bytes) {
    HKEY k; DWORD type=0; LONG result;
    if(pRegOpenKeyExW(hive,key,0,KEY_READ|view,&k)!=ERROR_SUCCESS)return FALSE;
    result=pRegQueryValueExW(k,name,NULL,&type,value,&bytes); pRegCloseKey(k); return result==ERROR_SUCCESS && type==expected;
}
static BOOL netInstalled(void) {
    DWORD v=0; const WCHAR* k=L"SOFTWARE\\Microsoft\\NET Framework Setup\\NDP\\v4\\Full";
    return (regValue(HKEY_LOCAL_MACHINE,k,L"Release",KEY_WOW64_32KEY,REG_DWORD,&v,sizeof(v))&&v>=528040) ||
        (regValue(HKEY_LOCAL_MACHINE,k,L"Release",KEY_WOW64_64KEY,REG_DWORD,&v,sizeof(v))&&v>=528040);
}
static BOOL validVersion(const WCHAR* version) { unsigned a,b,c,d; WCHAR extra; return swscanf(version,L"%u.%u.%u.%u%lc",&a,&b,&c,&d,&extra)==4 && (a||b||c||d); }
static BOOL webInstalled(void) {
    const WCHAR* key=L"SOFTWARE\\Microsoft\\EdgeUpdate\\Clients\\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
    WCHAR value[128]; int i,j; HKEY hives[2]={HKEY_LOCAL_MACHINE,HKEY_CURRENT_USER}; DWORD views[2]={KEY_WOW64_32KEY,KEY_WOW64_64KEY};
    for(i=0;i<2;i++)for(j=0;j<2;j++){ZeroMemory(value,sizeof(value));if(regValue(hives[i],key,L"pv",views[j],REG_SZ,value,sizeof(value)-sizeof(WCHAR))&&validVersion(value))return TRUE;} return FALSE;
}
static void detect(void) { needNet=!netInstalled(); needWeb=!webInstalled(); }
static BOOL supported(void) {
    SYSTEM_INFO system;
    OS_VERSION v; typedef LONG(WINAPI* VERSION)(OS_VERSION*); VERSION get=(VERSION)GetProcAddress(GetModuleHandleW(L"ntdll.dll"),"RtlGetVersion");
    ZeroMemory(&v,sizeof(v));v.size=sizeof(v);if(!get||get(&v))return FALSE;osBuild=v.build;
    {typedef void(WINAPI* GET_SYSTEM)(LPSYSTEM_INFO); GET_SYSTEM native=(GET_SYSTEM)GetProcAddress(GetModuleHandleW(L"kernel32.dll"),"GetNativeSystemInfo");if(!native)return FALSE;native(&system);}
    return v.major>=10 && (system.wProcessorArchitecture==PROCESSOR_ARCHITECTURE_INTEL || system.wProcessorArchitecture==PROCESSOR_ARCHITECTURE_AMD64);
}
static BOOL microsoftSignature(const WCHAR* path) {
    GUID action={0xaac56b,0xcd44,0x11d0,{0x8c,0xc2,0,0xc0,0x4f,0xc2,0x95,0xee}};
    TRUST_FILE file; TRUST_DATA data; LONG result; BOOL valid=FALSE; WCHAR org[256]; PROVIDER_SIGNER* signer;
    ZeroMemory(&file,sizeof(file));file.size=sizeof(file);file.path=path;
    ZeroMemory(&data,sizeof(data));data.size=sizeof(data);data.ui=2;data.revoke=1;data.choice=1;data.file=&file;data.action=1;data.flags=0x80;
    result=pWinVerifyTrust((HWND)INVALID_HANDLE_VALUE,&action,&data);
    if(result==0) {
        signer=pWTHelperGetProvSignerFromChain(pWTHelperProvDataFromStateData(data.state),0,FALSE,0);
        if(signer && signer->count && signer->chain && signer->chain[0].cert) {
            ZeroMemory(org,sizeof(org));
            pCertGetNameStringW(signer->chain[0].cert,3,0,"2.5.4.10",org,256);
            valid=wcscmp(org,L"Microsoft Corporation")==0;
        }
    }
    data.action=2;pWinVerifyTrust((HWND)INVALID_HANDLE_VALUE,&action,&data);
    logLine(valid?L"Authenticode chain and Microsoft Corporation signer verified":L"Signature rejected: invalid trust chain or non-Microsoft signer");return valid;
}
/* WinHTTP handles proxy discovery, system certificates and HTTPS redirects.
   Redirect policy explicitly forbids HTTPS -> HTTP. No certificate bypass flags. */
static BOOL download(const WCHAR* path,BOOL net) {
    HINTERNET session=NULL,connection=NULL,request=NULL; HANDLE file=INVALID_HANDLE_VALUE;
    DWORD flags=0x800,policy=1,code=0,size=sizeof(DWORD),got,written,total=0,tick=GetTickCount(),last=tick;
    ULONGLONG done=0; BYTE bytes[65536]; BOOL ok=FALSE; char state[256];
    const WCHAR* resource=net?L"/fwlink/?linkid=2088631":L"/fwlink/p/?LinkId=2124703";
    session=pWinHttpOpen(L"PEL Bootstrap/1.0",4,NULL,NULL,0); if(!session)session=pWinHttpOpen(L"PEL Bootstrap/1.0",0,NULL,NULL,0); if(!session)goto end;
    pWinHttpSetTimeouts(session,15000,15000,30000,30000);
    connection=pWinHttpConnect(session,L"go.microsoft.com",443,0); if(!connection)goto end;
    request=pWinHttpOpenRequest(connection,L"GET",resource,NULL,NULL,NULL,0x800000);if(!request)goto end;
    if(!pWinHttpSetOption(request,88,&policy,sizeof(policy)))goto end;
    pWinHttpSetOption(request,84,&flags,sizeof(flags)); /* TLS 1.2; no obsolete TLS fallback */
    if(!pWinHttpSendRequest(request,NULL,0,NULL,0,0,0)||!pWinHttpReceiveResponse(request,NULL))goto end;
    if(!pWinHttpQueryHeaders(request,19|0x20000000,NULL,&code,&size,NULL)||code!=200)goto end;
    size=sizeof(total);pWinHttpQueryHeaders(request,5|0x20000000,NULL,&total,&size,NULL);
    file=CreateFileW(path,GENERIC_WRITE,0,NULL,CREATE_NEW,FILE_ATTRIBUTE_NORMAL,NULL);if(file==INVALID_HANDLE_VALUE)goto end;
    while(!InterlockedCompareExchange(&cancelRequested,0,0)) {
        if(!pWinHttpReadData(request,bytes,sizeof(bytes),&got))goto end;
        if(!got){ok=done>0 && (!total||done==total);break;}
        if(done+got>300ULL*1024*1024)goto end;
        if(!WriteFile(file,bytes,got,&written,NULL)||written!=got)goto end;done+=got;
        if(GetTickCount()-last>120){
            double seconds=(GetTickCount()-tick)/1000.0;if(seconds<.01)seconds=.01;
            if(total)sprintf(state,"%.2f / %.2f MB · %.0f KB/s",done/1048576.0,total/1048576.0,done/1024.0/seconds);
            else sprintf(state,"%.2f MB · %.0f KB/s（服务器未提供总大小）",done/1048576.0,done/1024.0/seconds);
            update(net?"正在下载 .NET Framework 4.8":"正在下载 WebView2 官方安装器",state,total?(int)(done*100/total):-1);last=GetTickCount();
        }
    }
end:
    if(!ok){WCHAR line[128];swprintf(line,L"Download failed/cancelled; HTTP=%lu Win32=%lu",code,GetLastError());logLine(line);}
    if(file!=INVALID_HANDLE_VALUE)CloseHandle(file);if(request)pWinHttpCloseHandle(request);if(connection)pWinHttpCloseHandle(connection);if(session)pWinHttpCloseHandle(session);
    if(!ok)DeleteFileW(path);return ok;
}
static DWORD runInstaller(const WCHAR* path,BOOL net) {
    SHELL_INFO info; DWORD code=1; WCHAR line[128]; ZeroMemory(&info,sizeof(info));info.size=sizeof(info);info.mask=0x40|0x100;info.hwnd=window;
    info.verb=net?L"runas":L"open";info.file=path;info.parameters=net?L"/passive /norestart":L"/silent /install";info.directory=workDir;info.show=SW_SHOWNORMAL;
    InterlockedExchange(&installing,1); update(net?"正在安装 .NET Framework 4.8":"正在安装 WebView2 Runtime","官方安装器正在运行；安装进度由安装器管理，请勿关闭电脑。",-1);
    if(!pShellExecuteExW(&info) && !net && GetLastError()==ERROR_ELEVATION_REQUIRED){info.verb=L"runas";pShellExecuteExW(&info);}
    if(info.process){WaitForSingleObject(info.process,INFINITE);GetExitCodeProcess(info.process,&code);CloseHandle(info.process);}else code=GetLastError();
    InterlockedExchange(&installing,0);swprintf(line,L"%ls installer exit code=%lu",net?L".NET":L"WebView2",code);logLine(line);return code;
}
static DWORD WINAPI installWorker(void* ignored) {
    int component; BOOL ok=TRUE;
    for(component=0;component<2;component++) {
        WCHAR path[MAX_PATH];DWORD code;HANDLE verified;
        detect();if(component==0?!needNet:!needWeb)continue;
        if(cancelRequested){ok=FALSE;break;}
        swprintf(path,L"%ls\\%ls.exe",workDir,component==0?L"dotnet48":L"webview2");DeleteFileW(path);
        update(component==0?"正在连接微软下载服务（.NET）":"正在连接微软下载服务（WebView2）","下载仅在本次确认后进行，可取消。",-1);
        if(!download(path,component==0)){update(cancelRequested?"已取消下载":"下载失败","请检查网络、代理及磁盘空间，然后重试。",0);ok=FALSE;break;}
        update("正在验证微软数字签名","正在验证文件完整性、签名者与 Windows 证书信任链…",-1);
        /* Hold a read-only sharing lock from verification until installer exit. */
        verified=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ,NULL,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,NULL);
        if(verified==INVALID_HANDLE_VALUE){update("无法锁定下载文件","文件正在被其他程序使用，请稍后重试。",0);ok=FALSE;break;}
        if(cancelRequested){ok=FALSE;CloseHandle(verified);DeleteFileW(path);break;}
        if(!microsoftSignature(path)){CloseHandle(verified);DeleteFileW(path);update("安装程序签名验证失败","已阻止执行。请检查系统时间、网络和证书更新，然后重试。",0);ok=FALSE;break;}
        if(cancelRequested){ok=FALSE;CloseHandle(verified);DeleteFileW(path);break;}
        code=runInstaller(path,component==0);CloseHandle(verified);DeleteFileW(path);
        if(code==3010||code==1641){restartRequired=TRUE;break;}
        if(code!=0){update(code==1223||code==1602?"用户取消了安装":"官方安装程序返回失败","可重试；具体退出码已写入安装日志。",0);ok=FALSE;break;}
        detect();if(component==0?needNet:needWeb){update("安装完成但运行环境仍未被检测到","请重启系统后再试，或查看安装日志。",0);ok=FALSE;break;}
        if(cancelRequested){ok=FALSE;break;}
    }
    if(restartRequired)update("需要重启 Windows","请保存工作并手动重启电脑，然后再次打开 PEL。不会自动重启。",100);
    else if(ok){detect();ok=!needNet&&!needWeb;}
    if(!ok && cancelRequested)update("已取消","未终止正在进行的系统安装；已停止后续步骤。",0);
    PostMessageW(window,WM_DONE,ok&&!restartRequired,0);return 0;
}
static BOOL sameFile(const WCHAR* path,const BYTE* bytes,DWORD size) {
    HANDLE f=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ,NULL,OPEN_EXISTING,0,NULL);BYTE b[65536];DWORD got,pos=0;
    if(f==INVALID_HANDLE_VALUE)return FALSE;if(GetFileSize(f,NULL)!=size){CloseHandle(f);return FALSE;}
    while(pos<size){DWORD want=size-pos;if(want>sizeof(b))want=sizeof(b);if(!ReadFile(f,b,want,&got,NULL)||got!=want||memcmp(b,bytes+pos,want)){CloseHandle(f);return FALSE;}pos+=want;}CloseHandle(f);return TRUE;
}
static DWORD processIntegrity(void) {
    HANDLE token;BYTE buffer[512];DWORD required,rid=0xffffffff;void* sid;
    if(!pOpenProcessToken(GetCurrentProcess(),8,&token))return rid;
    if(pGetTokenInformation(token,25,buffer,sizeof(buffer),&required)) {
        sid=*(void**)buffer;
        if(sid){BYTE count=*pGetSidSubAuthorityCount(sid);if(count)rid=*pGetSidSubAuthority(sid,count-1);}
    }
    CloseHandle(token);return rid;
}
static BOOL extractRepairScript(const WCHAR* self,WCHAR* destination) {
    HRSRC resource=FindResourceW(instance,MAKEINTRESOURCEW(202),RT_RCDATA);HGLOBAL data;DWORD size,written,error;HANDLE file;
    char *script,*marker;char utfPath[2048],escaped[4096];unsigned i,j=0;WCHAR temp[MAX_PATH];BOOL ok=FALSE;
    const char* original="set \"launcher=%~dp0PeacefulEcoLauncher.exe\"";
    if(!resource){SetLastError(ERROR_RESOURCE_DATA_NOT_FOUND);return FALSE;}
    data=LoadResource(instance,resource);size=SizeofResource(instance,resource);
    if(!data||!size||size>65536)return FALSE;
    script=(char*)malloc(size+1);if(!script)return FALSE;memcpy(script,LockResource(data),size);script[size]=0;
    marker=strstr(script,original);if(!marker){free(script);SetLastError(ERROR_INVALID_DATA);return FALSE;}
    if(!WideCharToMultiByte(CP_UTF8,0,self,-1,utfPath,sizeof(utfPath),NULL,NULL)){free(script);return FALSE;}
    // Batch expands percent signs in its source; escape only literal filename data.
    for(i=0;utfPath[i]&&j+3<sizeof(escaped);i++){if(utfPath[i]=='%')escaped[j++]='%';escaped[j++]=utfPath[i];}escaped[j]=0;
    if(!joinRuntimePath(destination,root,L"\\Repair-Launcher.cmd")){free(script);return FALSE;}
    if(!GetTempFileNameW(root,L"pel",0,temp)){free(script);return FALSE;}
    file=CreateFileW(temp,GENERIC_WRITE,0,NULL,TRUNCATE_EXISTING,FILE_ATTRIBUTE_NORMAL,NULL);
    if(file!=INVALID_HANDLE_VALUE) {
        DWORD prefix=(DWORD)(marker-script);char replacement[4200];
        sprintf(replacement,"set \"launcher=%s\"\r\nset \"PEL_AUTO_REPAIR=1\"\r\nset \"PEL_AUTO_REPAIR_PROBE=%s\"",escaped,
            (strstr(GetCommandLineA(),"--bootstrap-auto-repair-probe")||strstr(GetCommandLineA(),"--bootstrap-export-repair-probe"))?"1":"");
        ok=WriteFile(file,script,prefix,&written,NULL)&&written==prefix;
        if(ok)ok=WriteFile(file,replacement,(DWORD)strlen(replacement),&written,NULL)&&written==strlen(replacement);
        if(ok){DWORD rest=size-prefix-(DWORD)strlen(original);ok=WriteFile(file,marker+strlen(original),rest,&written,NULL)&&written==rest;}
        if(ok)FlushFileBuffers(file);error=GetLastError();CloseHandle(file);
        if(ok){ok=MoveFileExW(temp,destination,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH);error=GetLastError();}
    } else error=GetLastError();
    if(!ok)DeleteFileW(temp);free(script);SetLastError(error);return ok;
}
static BOOL autoRepairFromDesktop(const WCHAR* self) {
    WCHAR runner[MAX_PATH],repairLogs[MAX_PATH],quoted[2*MAX_PATH],quotedLogs[2*MAX_PATH],script[5000],encoded[14000],args[14500],line[700];
    SHELL_INFO info;DWORD size=14000,i,j=0,k=0,exitCode=1;
    // The Low process may not write a CMD beside the EXE. Run the same icacls
    // action only after Windows consent; encode literal paths outside cmd syntax.
    // High (not Medium) is the neutral repair target: Windows still starts the
    // launcher at Medium for a standard user, while an elevated token keeps High
    // and can therefore initialize WebView2 (a Medium cap breaks it).
    for(i=0;self[i]&&j+2<2*MAX_PATH;i++){quoted[j++]=self[i];if(self[i]==L'\'')quoted[j++]=L'\'';}quoted[j]=0;
    if(startupLogsRoot[0])wcscpy(repairLogs,startupLogsRoot);
    else if(!joinRuntimePath(repairLogs,logsRoot,L"\\startup"))repairLogs[0]=0;
    for(i=0;repairLogs[i]&&k+2<2*MAX_PATH;i++){quotedLogs[k++]=repairLogs[i];if(repairLogs[i]==L'\'')quotedLogs[k++]=L'\'';}quotedLogs[k]=0;
    swprintf(script,L"$ErrorActionPreference='Stop'; $p='%ls'; $d='%ls'; "
        L"try { "
        L"$details=& ($env:SystemRoot+'\\System32\\icacls.exe') $p /setintegritylevel H 2>&1; "
        L"if($LASTEXITCODE -ne 0){throw ('icacls exit '+$LASTEXITCODE)}; "
        L"try { if($d){[IO.Directory]::CreateDirectory($d)|Out-Null; $details|Out-File (Join-Path $d 'repair-details.log') -Append} } catch {}; "
        L"Start-Process -FilePath $p -ArgumentList '--pel-repair-attempted' -WorkingDirectory ([IO.Path]::GetDirectoryName($p)) -ErrorAction Stop; "
        L"exit 0 } catch { "
        L"try { if($d){$_|Out-File (Join-Path $d 'repair-details.log') -Append} } catch {}; exit 1 }",quoted,quotedLogs);
    if(!pCryptBinaryToStringW((const BYTE*)script,(DWORD)(wcslen(script)*sizeof(WCHAR)),0x40000001,encoded,&size))return FALSE;
    swprintf(args,L"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand %ls",encoded);
    GetSystemDirectoryW(runner,MAX_PATH);wcscat(runner,L"\\WindowsPowerShell\\v1.0\\powershell.exe");
    logLine(L"Low integrity repair: requesting consent for an independent repair process; no script extraction or Explorer subprocess.");
    ZeroMemory(&info,sizeof(info));info.size=sizeof(info);info.mask=0x40;
    info.verb=L"runas";info.file=runner;info.parameters=args;info.directory=root;info.show=SW_HIDE;
    if(!pShellExecuteExW(&info)) {
        swprintf(line,L"Automatic repair consent/start failed (Windows error %lu); script removed.",GetLastError());logLine(line);
        return FALSE;
    }
    if(info.process) {
        DWORD wait=WaitForSingleObject(info.process,30000);
        if(wait==WAIT_OBJECT_0)GetExitCodeProcess(info.process,&exitCode);
        CloseHandle(info.process);
        if(wait!=WAIT_OBJECT_0){logLine(L"Automatic repair did not finish within 30 seconds.");return FALSE;}
    }
    if(exitCode==0){logLine(L"Automatic integrity repair succeeded.");return TRUE;}
    logLine(L"Automatic integrity repair failed; script removed.");return FALSE;
}
static BOOL extractNormalLaunchScript(const WCHAR* self,WCHAR* destination) {
    HRSRC resource=FindResourceW(instance,MAKEINTRESOURCEW(203),RT_RCDATA);HGLOBAL data;DWORD size,written,error;HANDLE file;
    char *script,*marker;char utfPath[2048],escaped[4096];unsigned i,j=0;WCHAR temp[MAX_PATH];BOOL ok=FALSE;
    const char* original="set \"launcher=%~dp0PeacefulEcoLauncher.exe\"";
    if(!resource){SetLastError(ERROR_RESOURCE_DATA_NOT_FOUND);return FALSE;}
    data=LoadResource(instance,resource);size=SizeofResource(instance,resource);
    if(!data||!size||size>65536)return FALSE;
    script=(char*)malloc(size+1);if(!script)return FALSE;memcpy(script,LockResource(data),size);script[size]=0;
    marker=strstr(script,original);if(!marker){free(script);SetLastError(ERROR_INVALID_DATA);return FALSE;}
    if(!WideCharToMultiByte(CP_UTF8,0,self,-1,utfPath,sizeof(utfPath),NULL,NULL)){free(script);return FALSE;}
    // Batch expands percent signs in source; quote the path and double literal percent signs.
    for(i=0;utfPath[i]&&j+3<sizeof(escaped);i++){if(utfPath[i]=='%')escaped[j++]='%';escaped[j++]=utfPath[i];}escaped[j]=0;
    if(!joinRuntimePath(destination,root,L"\\Run-Launcher-Normal.cmd")){free(script);return FALSE;}
    if(!GetTempFileNameW(root,L"pel",0,temp)){free(script);return FALSE;}
    file=CreateFileW(temp,GENERIC_WRITE,0,NULL,TRUNCATE_EXISTING,FILE_ATTRIBUTE_NORMAL,NULL);
    if(file!=INVALID_HANDLE_VALUE) {
        DWORD prefix=(DWORD)(marker-script);char replacement[4200];
        sprintf(replacement,"set \"launcher=%s\"\r\n",escaped);
        ok=WriteFile(file,script,prefix,&written,NULL)&&written==prefix;
        if(ok)ok=WriteFile(file,replacement,(DWORD)strlen(replacement),&written,NULL)&&written==strlen(replacement);
        if(ok){DWORD rest=size-prefix-(DWORD)strlen(original);ok=WriteFile(file,marker+strlen(original),rest,&written,NULL)&&written==rest;}
        if(ok)FlushFileBuffers(file);error=GetLastError();CloseHandle(file);
        if(ok){ok=MoveFileExW(temp,destination,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH);error=GetLastError();}
    } else error=GetLastError();
    if(!ok)DeleteFileW(temp);free(script);SetLastError(error);return ok;
}
static BOOL autoLaunchNormal(const WCHAR* self) {
    WCHAR script[MAX_PATH],result[MAX_PATH],explorer[MAX_PATH],args[2*MAX_PATH],line[700];
    SHELL_INFO info;DWORD start;HANDLE file;char status[8];DWORD got;BOOL desktopStarted;
    if(!extractNormalLaunchScript(self,script))return FALSE;
    if(!joinRuntimePath(result,startupLogsRoot,L"\\normal-launch-result.txt")){DeleteFileW(script);return FALSE;}
    DeleteFileW(result);GetWindowsDirectoryW(explorer,MAX_PATH);wcscat(explorer,L"\\explorer.exe");
    swprintf(args,L"\"%ls\"",script);
    ZeroMemory(&info,sizeof(info));info.size=sizeof(info);info.verb=L"open";info.file=explorer;
    info.parameters=args;info.directory=root;info.show=SW_HIDE;
    logLine(L"High integrity detected; requesting a standard-user launch from Windows Explorer.");
    desktopStarted=pShellExecuteExW(&info);
    if(!desktopStarted){swprintf(line,L"Explorer standard-user launch request failed (Windows error %lu).",GetLastError());logLine(line);}
    start=GetTickCount();
    while(desktopStarted&&GetTickCount()-start<5000) {
        file=CreateFileW(result,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_EXISTING,0,NULL);
        if(file!=INVALID_HANDLE_VALUE){got=0;ReadFile(file,status,sizeof(status),&got,NULL);CloseHandle(file);
            if(got){BOOL ok=status[0]=='0';DeleteFileW(result);DeleteFileW(script);
                logLine(ok?L"Standard-user launcher started; elevated bootstrap is exiting.":L"Standard-user launch script could not start the launcher.");
                return ok;}}
        Sleep(200);
    }
    DeleteFileW(result);DeleteFileW(script);logLine(L"Standard-user launch did not report success within 5 seconds.");return FALSE;
}
typedef struct { void* sid; DWORD attributes; } PEL_SID_AND_ATTRIBUTES;
typedef struct { PEL_SID_AND_ATTRIBUTES user; } PEL_TOKEN_USER;
// GUI launches detach. Only --selftest must wait across both token handoff
// and managed startup so the calling script receives the diagnostic result.
static BOOL selfTestMode;
static DWORD selfTestExit;
static void finishLauncherStart(PROCESS_INFORMATION* child) {
    CloseHandle(child->hThread);
    if(selfTestMode && (WaitForSingleObject(child->hProcess,INFINITE)!=WAIT_OBJECT_0 ||
        !GetExitCodeProcess(child->hProcess,&selfTestExit)))selfTestExit=1;
    CloseHandle(child->hProcess);
}
static BOOL launchWithShellToken(const WCHAR* self) {
    HWND shellWindow;DWORD shellPid=0,callerSession=0,shellSession=0,needed=0,rid=0xffffffff,elevated=1,error=0;
    HANDLE shellProcess=NULL,shellToken=NULL,callerToken=NULL;BYTE integrity[512],shellUserBuffer[512],callerUserBuffer[512];
    PEL_TOKEN_USER* shellUser=(PEL_TOKEN_USER*)shellUserBuffer;PEL_TOKEN_USER* callerUser=(PEL_TOKEN_USER*)callerUserBuffer;
    STARTUPINFOW startup;PROCESS_INFORMATION process;WCHAR command[32768],line[600];WCHAR* arguments=GetCommandLineW();BOOL created=FALSE;
    shellWindow=GetShellWindow();
    if(!shellWindow){SetLastError(ERROR_NOT_FOUND);goto failed;}
    if(!GetWindowThreadProcessId(shellWindow,&shellPid)||!shellPid){if(!GetLastError())SetLastError(ERROR_NOT_FOUND);goto failed;}
    if(!pProcessIdToSessionId(GetCurrentProcessId(),&callerSession)||!pProcessIdToSessionId(shellPid,&shellSession))goto failed;
    if(callerSession!=shellSession){SetLastError(ERROR_ACCESS_DENIED);goto failed;}
    shellProcess=OpenProcess(0x1000,FALSE,shellPid); // PROCESS_QUERY_LIMITED_INFORMATION
    if(!shellProcess)goto failed;
    if(!pOpenProcessToken(shellProcess,0x000b,&shellToken))goto failed; // QUERY | DUPLICATE | ASSIGN_PRIMARY
    if(!pOpenProcessToken(GetCurrentProcess(),0x0008,&callerToken))goto failed;
    if(!pGetTokenInformation(shellToken,1,shellUserBuffer,sizeof(shellUserBuffer),&needed))goto failed; // TokenUser
    if(!pGetTokenInformation(callerToken,1,callerUserBuffer,sizeof(callerUserBuffer),&needed))goto failed;
    if(!shellUser->user.sid||!callerUser->user.sid||!pEqualSid(shellUser->user.sid,callerUser->user.sid)){SetLastError(ERROR_ACCESS_DENIED);goto failed;}
    if(!pGetTokenInformation(shellToken,25,integrity,sizeof(integrity),&needed))goto failed; // TokenIntegrityLevel
    {
        void* sid=*(void**)integrity;BYTE count=sid?*pGetSidSubAuthorityCount(sid):0;
        rid=count?*pGetSidSubAuthority(sid,count-1):0xffffffff;
    }
    if(!pGetTokenInformation(shellToken,20,&elevated,sizeof(elevated),&needed))goto failed; // TokenElevation
    swprintf(line,L"Desktop shell token: RID=%lu; elevated=%lu; same-session user verified.",rid,elevated);logLine(line);
    if(rid<8192||rid>=12288||elevated){SetLastError(ERROR_ACCESS_DENIED);goto failed;}
    if(*arguments==L'"'){arguments++;while(*arguments&&*arguments!=L'"')arguments++;if(*arguments)arguments++;}else while(*arguments&&*arguments>L' ')arguments++;
    if(wcslen(self)+wcslen(arguments)+120>=32768){SetLastError(ERROR_FILENAME_EXCED_RANGE);goto failed;}
    swprintf(command,L"\"%ls\" %ls --pel-shell-token-relaunch-attempted",self,arguments);
    ZeroMemory(&startup,sizeof(startup));startup.cb=sizeof(startup);ZeroMemory(&process,sizeof(process));
    created=pCreateProcessWithTokenW(shellToken,0,self,command,0,NULL,root,&startup,&process);
    if(!created){error=GetLastError();swprintf(line,L"Desktop-token CreateProcessWithTokenW failed (Windows error %lu); trying CreateProcessAsUserW.",error);logLine(line);
        ZeroMemory(&process,sizeof(process));created=pCreateProcessAsUserW(shellToken,self,command,NULL,NULL,FALSE,0,NULL,root,&startup,&process);}
    if(!created)goto failed;
    finishLauncherStart(&process);
    logLine(L"Launcher started with the verified standard-user desktop token.");
    CloseHandle(callerToken);CloseHandle(shellToken);CloseHandle(shellProcess);return TRUE;
failed:
    error=GetLastError();swprintf(line,L"Desktop standard-token launch unavailable (Windows error %lu).",error);logLine(line);
    if(callerToken)CloseHandle(callerToken);if(shellToken)CloseHandle(shellToken);if(shellProcess)CloseHandle(shellProcess);
    SetLastError(error);return FALSE;
}
static BOOL launchWithLinkedToken(const WCHAR* self) {
    HANDLE source=NULL,linked=NULL;PEL_TOKEN_LINKED_TOKEN link;BYTE integrity[512];DWORD needed=0,elevated=1,error;
    STARTUPINFOW startup;PROCESS_INFORMATION process;WCHAR command[32768],line[500];WCHAR* arguments=GetCommandLineW();BOOL created;
    if(!pOpenProcessToken(GetCurrentProcess(),0x0008,&source))goto failed;
    ZeroMemory(&link,sizeof(link));
    if(!pGetTokenInformation(source,19 /* TokenLinkedToken */,&link,sizeof(link),&needed))goto failed;
    linked=link.LinkedToken;
    if(!linked||!pGetTokenInformation(linked,25 /* TokenIntegrityLevel */,integrity,sizeof(integrity),&needed))goto failed;
    {
        void* sid=*(void**)integrity;BYTE count=sid?*pGetSidSubAuthorityCount(sid):0;
        DWORD rid=count?*pGetSidSubAuthority(sid,count-1):0xffffffff;
        if(rid<8192||rid>=12288){SetLastError(ERROR_ACCESS_DENIED);goto failed;}
    }
    if(!pGetTokenInformation(linked,20 /* TokenElevation */,&elevated,sizeof(elevated),&needed)||elevated){SetLastError(ERROR_ACCESS_DENIED);goto failed;}
    if(*arguments==L'"'){arguments++;while(*arguments&&*arguments!=L'"')arguments++;if(*arguments)arguments++;}else while(*arguments&&*arguments>L' ')arguments++;
    if(wcslen(self)+wcslen(arguments)+100>=32768){SetLastError(ERROR_FILENAME_EXCED_RANGE);goto failed;}
    swprintf(command,L"\"%ls\" %ls --pel-linked-relaunch-attempted",self,arguments);
    ZeroMemory(&startup,sizeof(startup));startup.cb=sizeof(startup);ZeroMemory(&process,sizeof(process));
    created=pCreateProcessWithTokenW(linked,0,self,command,0,NULL,root,&startup,&process);
    if(!created){
        error=GetLastError();swprintf(line,L"Linked-token CreateProcessWithTokenW failed (Windows error %lu); trying CreateProcessAsUserW.",error);logLine(line);
        ZeroMemory(&process,sizeof(process));created=pCreateProcessAsUserW(linked,self,command,NULL,NULL,FALSE,0,NULL,root,&startup,&process);
    }
    if(!created)goto failed;
    finishLauncherStart(&process);
    logLine(L"Launcher started with Windows' genuine linked standard token.");
    CloseHandle(source);CloseHandle(linked);return TRUE;
failed:
    error=GetLastError();swprintf(line,L"A genuine linked standard token was unavailable or could not start PEL (Windows error %lu).",error);logLine(line);
    if(source)CloseHandle(source);if(linked)CloseHandle(linked);SetLastError(error);return FALSE;
}
static void runtimeError(const WCHAR* stage,const WCHAR* path,DWORD error) {
    WCHAR line[900];swprintf(line,L"Runtime %ls failed (Windows error %lu); path=%ls",stage,error,path);logLine(line);
}
typedef struct { WCHAR name[25]; FILETIME modified; } RuntimePayloadEntry;
static BOOL isRuntimePayloadId(const WCHAR* name) {
    unsigned i;
    if(wcslen(name)!=24)return FALSE;
    for(i=0;i<24;i++)if(!((name[i]>=L'0'&&name[i]<=L'9')||(name[i]>=L'a'&&name[i]<=L'f')||(name[i]>=L'A'&&name[i]<=L'F')))return FALSE;
    return TRUE;
}
/* Only prune a hashed cache folder when its sole content is our staged EXE.
   Legacy folders may also contain .minecraft data and are deliberately kept. */
static BOOL isPayloadOnlyFolder(const WCHAR* folder,WCHAR* executable) {
    WCHAR pattern[MAX_PATH];WIN32_FIND_DATAW entry;HANDLE search;BOOL hasPayload=FALSE,safe=TRUE;
    if(!joinRuntimePath(executable,folder,L"\\PEL.Managed.exe")||!joinRuntimePath(pattern,folder,L"\\*"))return FALSE;
    search=FindFirstFileW(pattern,&entry);if(search==INVALID_HANDLE_VALUE)return FALSE;
    do {
        if(!wcscmp(entry.cFileName,L".")||!wcscmp(entry.cFileName,L".."))continue;
        if((entry.dwFileAttributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT))
            ||_wcsicmp(entry.cFileName,L"PEL.Managed.exe")){safe=FALSE;break;}
        hasPayload=TRUE;
    } while(FindNextFileW(search,&entry));
    FindClose(search);
    if(!safe||!hasPayload)return FALSE;
    {DWORD attributes=GetFileAttributesW(executable);if(attributes==INVALID_FILE_ATTRIBUTES
        ||(attributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT)))return FALSE;}
    return TRUE;
}
static BOOL isEmptyRuntimeFolder(const WCHAR* folder) {
    WCHAR pattern[MAX_PATH];WIN32_FIND_DATAW entry;HANDLE search;BOOL empty=TRUE;
    if(!joinRuntimePath(pattern,folder,L"\\*"))return FALSE;
    search=FindFirstFileW(pattern,&entry);if(search==INVALID_HANDLE_VALUE)return FALSE;
    do {
        if(!wcscmp(entry.cFileName,L".")||!wcscmp(entry.cFileName,L".."))continue;
        empty=FALSE;break;
    } while(FindNextFileW(search,&entry));
    FindClose(search);return empty;
}
static void pruneStaleRuntimePayloads(const WCHAR* runtimeRoot,const WCHAR* currentId) {
    WCHAR pattern[MAX_PATH],folder[MAX_PATH],executable[MAX_PATH],line[180];
    WIN32_FIND_DATAW entry;HANDLE search;DWORD rootAttributes;int newestCount=0,removed=0,i;RuntimePayloadEntry newest[2];
    rootAttributes=GetFileAttributesW(runtimeRoot);
    if(rootAttributes==INVALID_FILE_ATTRIBUTES||!(rootAttributes&FILE_ATTRIBUTE_DIRECTORY)
        ||(rootAttributes&FILE_ATTRIBUTE_REPARSE_POINT)||!joinRuntimePath(pattern,runtimeRoot,L"\\*"))return;
    search=FindFirstFileW(pattern,&entry);if(search==INVALID_HANDLE_VALUE)return;
    do {
        if(!(entry.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)||(entry.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT)
            ||!isRuntimePayloadId(entry.cFileName)||!_wcsicmp(entry.cFileName,currentId))continue;
        if(newestCount==0) {
            wcscpy(newest[0].name,entry.cFileName);newest[0].modified=entry.ftLastWriteTime;newestCount=1;
        } else if(newestCount==1) {
            if(CompareFileTime(&entry.ftLastWriteTime,&newest[0].modified)>0) {
                newest[1]=newest[0];wcscpy(newest[0].name,entry.cFileName);newest[0].modified=entry.ftLastWriteTime;
            } else {wcscpy(newest[1].name,entry.cFileName);newest[1].modified=entry.ftLastWriteTime;}
            newestCount=2;
        } else if(CompareFileTime(&entry.ftLastWriteTime,&newest[0].modified)>0) {
            newest[1]=newest[0];wcscpy(newest[0].name,entry.cFileName);newest[0].modified=entry.ftLastWriteTime;
        } else if(CompareFileTime(&entry.ftLastWriteTime,&newest[1].modified)>0) {
            wcscpy(newest[1].name,entry.cFileName);newest[1].modified=entry.ftLastWriteTime;
        }
    } while(FindNextFileW(search,&entry));
    FindClose(search);
    search=FindFirstFileW(pattern,&entry);if(search==INVALID_HANDLE_VALUE)return;
    do {
        BOOL keep=FALSE;
        if(!(entry.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)||(entry.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT)
            ||!isRuntimePayloadId(entry.cFileName)||!_wcsicmp(entry.cFileName,currentId))continue;
        for(i=0;i<newestCount;i++)if(!_wcsicmp(entry.cFileName,newest[i].name)){keep=TRUE;break;}
        if(keep)continue;
        if(!joinRuntimePath(folder,runtimeRoot,L"\\")||wcslen(folder)+wcslen(entry.cFileName)+1>=MAX_PATH)continue;
        wcscat(folder,entry.cFileName);
        if(isPayloadOnlyFolder(folder,executable)&&DeleteFileW(executable))removed++;
    } while(FindNextFileW(search,&entry));
    FindClose(search);
    // Remove empty directories only after closing the parent enumeration handle.
    search=FindFirstFileW(pattern,&entry);if(search==INVALID_HANDLE_VALUE)return;
    do {
        BOOL keep=FALSE;
        if(!(entry.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)||(entry.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT)
            ||!isRuntimePayloadId(entry.cFileName)||!_wcsicmp(entry.cFileName,currentId))continue;
        for(i=0;i<newestCount;i++)if(!_wcsicmp(entry.cFileName,newest[i].name)){keep=TRUE;break;}
        if(keep||!joinRuntimePath(folder,runtimeRoot,L"\\")||wcslen(folder)+wcslen(entry.cFileName)+1>=MAX_PATH)continue;
        wcscat(folder,entry.cFileName);
        if(isEmptyRuntimeFolder(folder))RemoveDirectoryW(folder);
    } while(FindNextFileW(search,&entry));
    FindClose(search);
    if(removed>0){swprintf(line,L"Removed %d stale managed runtime payload(s).",removed);logLine(line);}
}
static BOOL launchPayload(void) {
    HRSRC resource=FindResourceW(instance,MAKEINTRESOURCEW(201),RT_RCDATA);HGLOBAL data;BYTE* bytes;DWORD size,written,error;int attempt;
    WCHAR base[MAX_PATH],dir[MAX_PATH],path[MAX_PATH],temp[MAX_PATH],cmd[32768],line[900],payloadRoot[MAX_PATH];HANDLE file;
    STARTUPINFOW startup;PROCESS_INFORMATION process;WCHAR* arguments=GetCommandLineW();
    /* Never cap the payload below the token it inherits: see setIntegrityLevel. */
    const WCHAR* payloadLevel=tokenElevated()?L"HI":L"ME";
    if(!resource){runtimeError(L"resource lookup",root,GetLastError());return FALSE;}
    data=LoadResource(instance,resource);bytes=LockResource(data);size=SizeofResource(instance,resource);
    if(!bytes||!size){runtimeError(L"resource read",root,GetLastError());return FALSE;}
    SetEnvironmentVariableW(L"PEL_DISTRIBUTION_ROOT",root);
    {WCHAR self[MAX_PATH];GetModuleFileNameW(NULL,self,MAX_PATH);SetEnvironmentVariableW(L"PEL_DISTRIBUTION_EXE",self);}
    if(*arguments==L'"'){arguments++;while(*arguments&&*arguments!=L'"')arguments++;if(*arguments)arguments++;}else while(*arguments&&*arguments>L' ')arguments++;
    for(attempt=0;attempt<3;attempt++) {
        if(attempt==0) {
            if(!joinRuntimePath(dir,runtimeRoot,L"\\" PAYLOAD_ID)){runtimeError(L"runtime path construction",runtimeRoot,GetLastError());continue;}
        } else if(attempt==1) {
            if(!joinRuntimePath(base,tempRoot,L"\\Runtime")||!joinRuntimePath(dir,base,L"\\" PAYLOAD_ID)){runtimeError(L"temporary runtime path construction",tempRoot,GetLastError());continue;}
        } else {
            if(!joinRuntimePath(base,root,L"\\Launcher\\runtime")||!joinRuntimePath(dir,base,L"\\" PAYLOAD_ID)){runtimeError(L"install-folder runtime fallback",root,GetLastError());continue;}
        }
        if(!dirs(dir)){runtimeError(L"directory creation",dir,GetLastError());continue;}
        /* Keep the runtime directory at Medium: both an elevated and a standard-user
           payload can write there, and it never caps the EXE itself. A failure here is
           not fatal - the payload label below is what decides the process level. */
        if(!setIntegrityLevel(dir,L"ME")) {
            error=GetLastError();swprintf(line,L"Runtime directory integrity label left unchanged (Windows error %lu); path=%ls",error,dir);logLine(line);
        }
        swprintf(path,L"%ls\\PEL.Managed.exe",dir);
        if(!sameFile(path,bytes,size)) {
            if(!GetTempFileNameW(dir,L"pel",0,temp)){runtimeError(L"staging creation",dir,GetLastError());continue;}
            if(!setIntegrityLevel(temp,payloadLevel)) {
                error=GetLastError();swprintf(line,L"Staging file integrity label left unchanged (Windows error %lu); path=%ls",error,temp);logLine(line);
            }
            file=CreateFileW(temp,GENERIC_WRITE,0,NULL,TRUNCATE_EXISTING,FILE_ATTRIBUTE_NORMAL,NULL);
            if(file==INVALID_HANDLE_VALUE){error=GetLastError();DeleteFileW(temp);runtimeError(L"staging open",temp,error);continue;}
            if(!WriteFile(file,bytes,size,&written,NULL)||written!=size){error=GetLastError();CloseHandle(file);DeleteFileW(temp);runtimeError(L"payload write",temp,error);continue;}
            FlushFileBuffers(file);CloseHandle(file);
            if(!MoveFileExW(temp,path,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH)){error=GetLastError();DeleteFileW(temp);if(!sameFile(path,bytes,size)){runtimeError(L"payload commit",path,error);continue;}}
        }
        /* A standard user cannot set labels (no SeSecurityPrivilege), so this is
           best effort: an existing High label never caps a Medium token. */
        if(!setIntegrityLevel(path,payloadLevel)) {
            error=GetLastError();swprintf(line,L"Payload integrity label left unchanged (Windows error %lu); path=%ls",error,path);logLine(line);
        }
        if(strstr(GetCommandLineA(),"--bootstrap-runtime-probe")){logLine(L"Runtime extraction and integrity probe passed");return TRUE;}
        if(wcslen(arguments)+wcslen(path)+4>=32768){runtimeError(L"command construction",path,ERROR_FILENAME_EXCED_RANGE);return FALSE;}
        swprintf(cmd,L"\"%ls\" %ls",path,arguments);
        ZeroMemory(&startup,sizeof(startup));startup.cb=sizeof(startup);ZeroMemory(&process,sizeof(process));
        if(!CreateProcessW(path,cmd,NULL,NULL,FALSE,0,NULL,root,&startup,&process)){runtimeError(L"process creation",path,GetLastError());continue;}
        {WCHAR line[900];swprintf(line,L"Managed PEL launched; PID=%lu; cache=%d; path=%ls",process.dwProcessId,attempt,path);logLine(line);}
        finishLauncherStart(&process);
        if(wcslen(dir)>wcslen(PAYLOAD_ID)+1) {
            wcscpy(payloadRoot,dir);payloadRoot[wcslen(payloadRoot)-wcslen(PAYLOAD_ID)-1]=0;
            pruneStaleRuntimePayloads(payloadRoot,PAYLOAD_ID);
        }
        return TRUE;
    }
    logLine(L"All runtime locations failed. See the stage, path and error details above.");return FALSE;
}

static BOOL startUpdateTarget(const WCHAR* target,const WCHAR* directory) {
    STARTUPINFOW si;PROCESS_INFORMATION pi;WCHAR cmd[32768];
    if(wcslen(target)+4>=32768)return FALSE;
    swprintf(cmd,L"\"%ls\"",target);ZeroMemory(&si,sizeof(si));si.cb=sizeof(si);ZeroMemory(&pi,sizeof(pi));
    if(!CreateProcessW(target,cmd,NULL,NULL,FALSE,0,NULL,directory,&si,&pi))return FALSE;
    CloseHandle(pi.hThread);CloseHandle(pi.hProcess);return TRUE;
}
static DWORD managedPidAfter(const WCHAR* path,DWORD offset) {
    static const char needle[]="Managed PEL launched; PID=";
    HANDLE f=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_EXISTING,0,NULL);
    DWORD size,got,want;char data[16385];char* p,*last=NULL;DWORD pid=0;
    if(f==INVALID_HANDLE_VALUE)return 0;size=GetFileSize(f,NULL);if(size==INVALID_FILE_SIZE||size<=offset){CloseHandle(f);return 0;}
    if(size-offset>16384)offset=size-16384;SetFilePointer(f,(LONG)offset,NULL,FILE_BEGIN);want=size-offset;
    if(!ReadFile(f,data,want,&got,NULL)||!got){CloseHandle(f);return 0;}CloseHandle(f);data[got]=0;
    p=data;while((p=strstr(p,needle))!=NULL){last=p;p++;}
    if(last){p=last+sizeof(needle)-1;while(*p>='0'&&*p<='9'){pid=pid*10+(DWORD)(*p-'0');p++;}}
    return pid;
}
static BOOL hasSameUserConsentToken(void) {
    HANDLE token=NULL;DWORD type=0,needed=0;BOOL result=FALSE;
    // TOKEN_ELEVATION_TYPE_LIMITED (3) means this account has its own linked
    // administrator token. Avoid credential prompts that could switch the
    // update to another Windows user's profile.
    if(pOpenProcessToken(GetCurrentProcess(),0x0008,&token)) {
        if(pGetTokenInformation(token,18 /* TokenElevationType */,&type,sizeof(type),&needed))result=type==3;
        CloseHandle(token);
    }
    return result;
}
static BOOL updateLogWritable(void) {
    HANDLE f=CreateFileW(logPath,FILE_APPEND_DATA,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_ALWAYS,FILE_ATTRIBUTE_NORMAL,NULL);
    if(f==INVALID_HANDLE_VALUE)return FALSE;CloseHandle(f);return TRUE;
}
static BOOL requestElevatedUpdate(const WCHAR* target,const WCHAR* stage,const WCHAR* marker,const WCHAR* targetDir,const WCHAR* hash) {
    DWORD rid=processIntegrity(),error;WCHAR self[MAX_PATH],parameters[32768],line[1000];SHELL_INFO info;
    // Only request consent for this same user's linked admin token. Never
    // credential-prompt a standard user or recurse from an elevated helper.
    if(rid<8192||rid>=12288){swprintf(line,L"Update elevation retry unavailable for integrity RID=%lu; target=%ls",rid,target);logLine(line);return FALSE;}
    if(!hasSameUserConsentToken()){swprintf(line,L"Update elevation retry unavailable: current account has no same-user linked administrator token; target=%ls",target);logLine(line);return FALSE;}
    if(!GetModuleFileNameW(NULL,self,MAX_PATH)){error=GetLastError();swprintf(line,L"Could not locate update helper for elevation (Windows error %lu)",error);logLine(line);return FALSE;}
    // The old PEL process has already exited and was waited on by this helper;
    // don't wait on its PID a second time (the OS could have reused that PID).
    if(swprintf(parameters,L"--apply-update \"%ls\" \"%ls\" 0 \"%ls\" --elevated %ls%ls",target,stage,marker,
        *hash?L"--sha256=":L"",hash)<0){logLine(L"Could not build elevated update command line");return FALSE;}
    ZeroMemory(&info,sizeof(info));info.size=sizeof(info);info.mask=0x40; /* SEE_MASK_NOCLOSEPROCESS */
    info.verb=L"runas";info.file=self;info.parameters=parameters;info.directory=targetDir;info.show=SW_SHOWNORMAL;
    if(!pShellExecuteExW(&info)){
        error=GetLastError();
        if(error==ERROR_CANCELLED){
            logLine(L"User cancelled UAC for update; target and staged files were left unchanged");
            MessageBoxW(NULL,L"更新需要写入启动器所在目录，但你取消了 Windows 权限确认。启动器文件未更改；可重新检查更新，或将启动器移到当前用户有写入权限的目录。",L"Peaceful Eco Launcher",MB_ICONINFORMATION);
            return TRUE;
        }
        swprintf(line,L"Could not start elevated update helper (Windows error %lu); target=%ls",error,target);logLine(line);return FALSE;
    }
    if(info.process)CloseHandle(info.process);
    swprintf(line,L"Access denied replacing target; elevated retry started after Windows consent; target=%ls",target);logLine(line);
    return TRUE;
}
static void updateCandidateDirectory(const WCHAR* targetDir,WCHAR* output) {
    WCHAR helper[MAX_PATH],helperVolume[MAX_PATH],targetVolume[MAX_PATH],*slash;DWORD length;
    typedef BOOL (WINAPI *VOLUME_PATH)(LPCWSTR,LPWSTR,DWORD);
    VOLUME_PATH volumePath=(VOLUME_PATH)GetProcAddress(GetModuleHandleW(L"kernel32.dll"),"GetVolumePathNameW");
    wcscpy(output,targetDir);
    length=GetModuleFileNameW(NULL,helper,MAX_PATH);
    if(!volumePath||!length||length>=MAX_PATH)return;
    slash=wcsrchr(helper,L'\\');
    if(!slash)return;
    if(slash==helper+2)slash[1]=0;else *slash=0;
    // The neutral helper directory avoids inheriting a Low label from the
    // installation directory. Use it only when rename stays on this volume.
    if(volumePath(helper,helperVolume,MAX_PATH)&&volumePath(targetDir,targetVolume,MAX_PATH)
       &&_wcsicmp(helperVolume,targetVolume)==0)wcscpy(output,helper);
}
static HANDLE verifyUpdateFile(const WCHAR* path,const WCHAR* expected) {
    HMODULE a=systemDll(L"advapi32.dll");
    typedef BOOL (WINAPI *Acquire)(ULONG_PTR*,LPCWSTR,LPCWSTR,DWORD,DWORD);
    typedef BOOL (WINAPI *Create)(ULONG_PTR,DWORD,ULONG_PTR,DWORD,ULONG_PTR*);
    typedef BOOL (WINAPI *Add)(ULONG_PTR,const BYTE*,DWORD,DWORD);
    typedef BOOL (WINAPI *Get)(ULONG_PTR,DWORD,BYTE*,DWORD*,DWORD);
    typedef BOOL (WINAPI *Destroy)(ULONG_PTR);
    typedef BOOL (WINAPI *Release)(ULONG_PTR,DWORD);
    Acquire acquire=(Acquire)GetProcAddress(a,"CryptAcquireContextW");
    Create create=(Create)GetProcAddress(a,"CryptCreateHash");
    Add add=(Add)GetProcAddress(a,"CryptHashData");
    Get get=(Get)GetProcAddress(a,"CryptGetHashParam");
    Destroy destroy=(Destroy)GetProcAddress(a,"CryptDestroyHash");
    Release release=(Release)GetProcAddress(a,"CryptReleaseContext");
    ULONG_PTR provider=0,hash=0;
    HANDLE file=INVALID_HANDLE_VALUE;
    BYTE buf[65536],digest[32];
    DWORD count,size=sizeof(digest),total=0,i;
    BOOL ok=FALSE;
    const WCHAR* hex=L"0123456789abcdef";
    if(!acquire||!create||!add||!get||!destroy||!release)goto done;
    file=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_DELETE,NULL,OPEN_EXISTING,FILE_FLAG_SEQUENTIAL_SCAN|FILE_FLAG_OPEN_REPARSE_POINT,NULL);
    if(file==INVALID_HANDLE_VALUE)goto done;
    {BY_HANDLE_FILE_INFORMATION info;if(!GetFileInformationByHandle(file,&info)||
        (info.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT))goto done;}
    if(!acquire(&provider,NULL,NULL,24,0xF0000000)||!create(provider,0x800c,0,0,&hash))goto done;
    for(;;){
        if(!ReadFile(file,buf,sizeof(buf),&count,NULL))goto done;
        if(!count)break;
        total+=count;if(total>256u*1024u*1024u||!add(hash,buf,count,0))goto done;
    }
    if(!total||!get(hash,2,digest,&size,0)||size!=32)goto done;
    for(i=0;i<32;i++)if(expected[2*i]!=hex[digest[i]>>4]||expected[2*i+1]!=hex[digest[i]&15])goto done;
    ok=TRUE;
done:
    if(hash)destroy(hash);if(provider)release(provider,0);if(a)FreeLibrary(a);
    if(!ok&&file!=INVALID_HANDLE_VALUE){CloseHandle(file);file=INVALID_HANDLE_VALUE;}
    return file;
}
static int applyUpdateCommand(void) {
    int argc=0;LPWSTR* argv=NULL;WCHAR target[MAX_PATH],stage[MAX_PATH],marker[MAX_PATH],backup[MAX_PATH],targetDir[MAX_PATH],logDir[MAX_PATH],bootLog[MAX_PATH],cmd[32768],detail[900];
    WCHAR expected[65]={0}, candidate[MAX_PATH]={0}; HANDLE verified=INVALID_HANDLE_VALUE;
    DWORD pid=0,logStart=0,i;HANDLE oldProcess=INVALID_HANDLE_VALUE,newProcess;STARTUPINFOW si;PROCESS_INFORMATION pi;BOOL movedOld=FALSE,noElevation=FALSE;
    typedef HLOCAL (WINAPI *LOCALFREE)(HLOCAL);LOCALFREE localFree=(LOCALFREE)GetProcAddress(GetModuleHandleW(L"kernel32.dll"),"LocalFree");
    argv=pCommandLineToArgvW(GetCommandLineW(),&argc);
    if(!argv||argc<6||wcscmp(argv[1],L"--apply-update")!=0){if(argv&&localFree)localFree(argv);MessageBoxW(NULL,L"更新参数无效，未更改启动器。",L"Peaceful Eco Launcher",MB_ICONERROR);return 20;}
    if(wcslen(argv[2])>=MAX_PATH||wcslen(argv[3])>=MAX_PATH||wcslen(argv[5])>=MAX_PATH){if(localFree)localFree(argv);MessageBoxW(NULL,L"更新路径过长，未更改启动器。",L"Peaceful Eco Launcher",MB_ICONERROR);return 21;}
    noElevation=argc>6&&(wcscmp(argv[6],L"--no-elevation")==0||wcscmp(argv[6],L"--elevated")==0);
    wcscpy(target,argv[2]);wcscpy(stage,argv[3]);wcscpy(marker,argv[5]);pid=(DWORD)_wtoi(argv[4]);
    for(i=6;i<(DWORD)argc;i++)if(wcsncmp(argv[i],L"--sha256=",9)==0){
        if(wcslen(argv[i]+9)!=64||wcsspn(argv[i]+9,L"0123456789abcdef")!=64){if(localFree)localFree(argv);return 20;}
        wcscpy(expected,argv[i]+9);
    }
    if(localFree)localFree(argv);
    wcscpy(targetDir,target);{WCHAR* slash=wcsrchr(targetDir,L'\\');if(!slash){MessageBoxW(NULL,L"无法解析启动器目录。",L"Peaceful Eco Launcher",MB_ICONERROR);return 22;}if(slash==targetDir+2)slash[1]=0;else *slash=0;}
    if(wcslen(target)+wcslen(L".pel-previous")>=MAX_PATH){
        MessageBoxW(NULL,L"更新目录过长，旧版未更改。",L"Peaceful Eco Launcher",MB_ICONERROR);return 21;
    }
    wcscpy(root,targetDir);
    if(!configureDataPaths()) { showDataPathFailure();return 21; }
    wcscpy(logDir,startupLogsRoot);
    if(!unifiedLogPath(logPath))return 21;
    wcscpy(bootLog,logPath);SetEnvironmentVariableW(L"PEL_BOOTSTRAP_LOG",bootLog);
    if(!updateLogWritable()){
        WCHAR temp[MAX_PATH];DWORD length=GetTempPathW(MAX_PATH,temp);
        if(length&&length<MAX_PATH){while(length>0&&(temp[length-1]==L'\\'||temp[length-1]==L'/'))temp[--length]=0;
            if(joinRuntimePath(logDir,temp,L"\\PEL\\Logs\\launcher")){SYSTEMTIME now;dirs(logDir);GetLocalTime(&now);
                swprintf(logPath,L"%ls\\launcher-%04u%02u%02u.log",logDir,now.wYear,now.wMonth,now.wDay);
                if(updateLogWritable()){wcscpy(bootLog,logPath);SetEnvironmentVariableW(L"PEL_BOOTSTRAP_LOG",bootLog);logLine(L"Configured diagnostic log is not writable; update log redirected to temporary user data.");}}}
    }
    swprintf(backup,L"%ls.pel-previous",target);
    logLine(L"Native update helper started");
    if(GetFileAttributesW(target)==INVALID_FILE_ATTRIBUTES||GetFileAttributesW(stage)==INVALID_FILE_ATTRIBUTES){logLine(L"Update target or staged package is missing");MessageBoxW(NULL,L"更新文件缺失，启动器文件未更改。请重新检查并下载更新。",L"Peaceful Eco Launcher",MB_ICONERROR);return 23;}
    if(GetFileAttributesW(backup)!=INVALID_FILE_ATTRIBUTES){logLine(L"Previous recovery file already exists; refusing to overwrite it");MessageBoxW(NULL,L"检测到已有更新恢复文件，已停止本次更新以保护旧版本。请先检查启动器目录。",L"Peaceful Eco Launcher",MB_ICONWARNING);return 24;}
    if(pid){oldProcess=OpenProcess(SYNCHRONIZE,FALSE,pid);if(oldProcess!=INVALID_HANDLE_VALUE){if(WaitForSingleObject(oldProcess,90000)!=WAIT_OBJECT_0){CloseHandle(oldProcess);logLine(L"Timed out waiting for current launcher to exit");MessageBoxW(NULL,L"等待启动器关闭超时，未替换文件。请手动关闭 PEL 后重试。",L"Peaceful Eco Launcher",MB_ICONWARNING);return 25;}CloseHandle(oldProcess);}}
    {HANDLE f=CreateFileW(bootLog,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_EXISTING,0,NULL);if(f!=INVALID_HANDLE_VALUE){logStart=GetFileSize(f,NULL);CloseHandle(f);}}
    if(*expected){
        WCHAR candidateDir[MAX_PATH];updateCandidateDirectory(targetDir,candidateDir);
        if(!GetTempFileNameW(candidateDir,L"pel",0,candidate)||!CopyFileW(stage,candidate,FALSE)){
            DWORD error=GetLastError();if(*candidate)DeleteFileW(candidate);
            if(error==ERROR_ACCESS_DENIED&&!noElevation&&requestElevatedUpdate(target,stage,marker,targetDir,expected))return 31;
            logLine(L"Could not create update candidate; original EXE untouched");startUpdateTarget(target,targetDir);return 27;
        }
        verified=verifyUpdateFile(candidate,expected);
        if(verified==INVALID_HANDLE_VALUE){DeleteFileW(candidate);logLine(L"Update candidate failed SHA-256; original untouched");
            startUpdateTarget(target,targetDir);MessageBoxW(NULL,L"更新包 SHA-256 校验失败，旧版未更改。",L"Peaceful Eco Launcher",MB_ICONERROR);return 27;}
    }
    if(!MoveFileExW(target,backup,MOVEFILE_WRITE_THROUGH)){
        DWORD error=GetLastError(),attributes=GetFileAttributesW(target);WCHAR line[1200];
        swprintf(line,L"Could not back up launcher; Windows error=%lu target=%ls backup=%ls attributes=0x%08lX integrityRID=%lu noElevation=%d",error,target,backup,attributes,processIntegrity(),noElevation);logLine(line);
        if(verified!=INVALID_HANDLE_VALUE){CloseHandle(verified);DeleteFileW(candidate);}
        if(error==ERROR_ACCESS_DENIED&&!noElevation&&requestElevatedUpdate(target,stage,marker,targetDir,expected))return 31;
        swprintf(detail,L"无法备份当前启动器（Windows 错误 %lu）。旧版和更新包均未替换。请检查目标目录权限、只读属性或安全软件占用，或把启动器放在当前账号可写的目录后再更新。",error);
        logLine(detail);MessageBoxW(NULL,detail,L"Peaceful Eco Launcher",MB_ICONERROR);startUpdateTarget(target,targetDir);return 26;
    }movedOld=TRUE;
    if(!MoveFileExW(*expected?candidate:stage,target,MOVEFILE_WRITE_THROUGH)){DWORD error=GetLastError();
        if(verified!=INVALID_HANDLE_VALUE){CloseHandle(verified);DeleteFileW(candidate);}
        if(MoveFileExW(backup,target,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH))startUpdateTarget(target,targetDir);swprintf(detail,L"无法放置新版本（Windows 错误 %lu），已尝试恢复旧版本。",error);logLine(detail);MessageBoxW(NULL,detail,L"Peaceful Eco Launcher",MB_ICONERROR);return 27;}
    if(verified!=INVALID_HANDLE_VALUE)CloseHandle(verified);
    DeleteFileW(marker);SetEnvironmentVariableW(L"PEL_UPDATE_HEALTH_MARKER",marker);
    swprintf(cmd,L"\"%ls\"",target);ZeroMemory(&si,sizeof(si));si.cb=sizeof(si);ZeroMemory(&pi,sizeof(pi));
    if(!CreateProcessW(target,cmd,NULL,NULL,FALSE,0,NULL,targetDir,&si,&pi)){
        DWORD error=GetLastError();BOOL restored;
        SetEnvironmentVariableW(L"PEL_UPDATE_HEALTH_MARKER",NULL);
        if(!*expected)MoveFileExW(target,stage,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH);
        restored=MoveFileExW(backup,target,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH);
        if(restored)startUpdateTarget(target,targetDir);
        swprintf(detail,L"新版本无法启动（Windows 错误 %lu），%ls。",error,restored?L"已恢复旧版本":L"自动恢复失败，旧版备份已保留");
        logLine(detail);MessageBoxW(NULL,detail,L"Peaceful Eco Launcher",MB_ICONERROR);return 28;
    }
    CloseHandle(pi.hThread);logLine(L"New launcher started; waiting for first-screen health marker");
    for(i=0;i<240;i++){if(GetFileAttributesW(marker)!=INVALID_FILE_ATTRIBUTES){CloseHandle(pi.hProcess);DeleteFileW(backup);DeleteFileW(marker);if(*expected)DeleteFileW(stage);logLine(L"Update confirmed healthy; previous executable removed");return 0;}Sleep(500);}
    // If bootstrap itself hung (for example in a startup dialog), its image
    // still locks the new EXE. Stop only the exact child started above.
    if(WaitForSingleObject(pi.hProcess,0)==WAIT_TIMEOUT){TerminateProcess(pi.hProcess,1);WaitForSingleObject(pi.hProcess,5000);}
    CloseHandle(pi.hProcess);
    {DWORD managed=managedPidAfter(bootLog,logStart);if(managed){HANDLE p=OpenProcess(PROCESS_TERMINATE|SYNCHRONIZE,FALSE,managed);if(p){TerminateProcess(p,1);WaitForSingleObject(p,5000);CloseHandle(p);}}}
    if(movedOld&&MoveFileExW(backup,target,MOVEFILE_REPLACE_EXISTING|MOVEFILE_WRITE_THROUGH)){
        DeleteFileW(marker);SetEnvironmentVariableW(L"PEL_UPDATE_HEALTH_MARKER",NULL);
        startUpdateTarget(target,targetDir);logLine(L"Health check timed out; rolled back to previous executable");
        MessageBoxW(NULL,L"新版本在 120 秒内没有完成首屏初始化，已自动恢复旧版并重新打开。请查看 PEL 用户数据目录下 Logs\\launcher\\launcher-日期.log。",L"Peaceful Eco Launcher",MB_ICONWARNING);return 29;
    }
    logLine(L"Health check timed out and automatic rollback failed; recovery executable was preserved");
    MessageBoxW(NULL,L"更新后的启动器未能完成初始化，自动回滚失败。旧版恢复文件仍保留在原目录（.pel-previous），请勿删除。",L"Peaceful Eco Launcher",MB_ICONERROR);return 30;
}
static BOOL firstArgumentIs(const WCHAR* value) {
    int argc=0;LPWSTR* argv=pCommandLineToArgvW(GetCommandLineW(),&argc);BOOL result=argv&&argc>1&&wcscmp(argv[1],value)==0;
    typedef HLOCAL (WINAPI *LOCALFREE)(HLOCAL);LOCALFREE localFree=(LOCALFREE)GetProcAddress(GetModuleHandleW(L"kernel32.dll"),"LocalFree");
    if(argv&&localFree)localFree(argv);return result;
}
static BOOL isUpdateHelperCommand(void) { return firstArgumentIs(L"--apply-update"); }
static void drawTextU(HDC dc,const char* value,RECT r,HFONT f,COLORREF color) { WCHAR b[1400];utf(value,b,1400);SelectObject(dc,f);SetTextColor(dc,color);DrawTextW(dc,b,-1,&r,DT_LEFT|DT_WORDBREAK|DT_NOPREFIX); }
static LRESULT CALLBACK wndProc(HWND hwnd,UINT msg,WPARAM wp,LPARAM lp) {
    switch(msg) {
    case WM_COMMAND:
#ifdef PEL_BOOTSTRAP_UI_TEST
        if(LOWORD(wp)==ID_INSTALL){update("测试：安装失败，可重试","此测试窗口不会下载、安装或更改系统环境。",0);text(installButton,"重试");return 0;}
#endif
        if(LOWORD(wp)==ID_INSTALL&&!busy&&!restartRequired){InterlockedExchange(&cancelRequested,0);InterlockedExchange(&busy,1);EnableWindow(installButton,FALSE);if(worker)CloseHandle(worker);worker=CreateThread(NULL,0,installWorker,NULL,0,NULL);if(!worker){InterlockedExchange(&busy,0);EnableWindow(installButton,TRUE);update("无法启动安装任务","请重新打开 PEL 后重试。",0);}}
        if(LOWORD(wp)==ID_CANCEL)SendMessageW(hwnd,WM_CLOSE,0,0);return 0;
    case WM_CLOSE:
        if(busy){InterlockedExchange(&cancelRequested,1);update(installing?"正在等待官方安装器退出":"正在取消下载",installing?"为保护系统，不能强制终止安装器。可在官方安装器中取消；结束后不再继续。":"正在停止网络请求，最多等待当前请求超时。",-1);return 0;}
        DestroyWindow(hwnd);return 0;
    case WM_DONE:
        InterlockedExchange(&busy,0);if(worker){CloseHandle(worker);worker=NULL;}
        if(wp){if(launchPayload()){DestroyWindow(hwnd);return 0;}update("环境就绪，但 PEL 启动失败","请检查目录写入权限并重新打开程序；日志已保存。",0);}
        EnableWindow(installButton,!restartRequired);text(installButton,"重试");text(cancelButton,restartRequired?"关闭":"取消");InvalidateRect(hwnd,NULL,TRUE);return 0;
    case WM_UPDATE:InvalidateRect(hwnd,NULL,FALSE);return 0;
    case WM_CTLCOLORSTATIC:SetBkColor((HDC)wp,RGB(247,251,248));return (LRESULT)canvas;
    case WM_DRAWITEM: {
        DRAWITEMSTRUCT* d=(DRAWITEMSTRUCT*)lp;RECT r=d->rcItem;HBRUSH brush=CreateSolidBrush(d->CtlID==ID_INSTALL?RGB(217,240,226):RGB(235,242,238));
        SelectObject(d->hDC,brush);SelectObject(d->hDC,GetStockObject(NULL_PEN));RoundRect(d->hDC,r.left,r.top,r.right,r.bottom,12,12);DeleteObject(brush);SetBkMode(d->hDC,TRANSPARENT);SelectObject(d->hDC,font);SetTextColor(d->hDC,d->itemState&ODS_DISABLED?RGB(130,145,136):RGB(39,107,77));
        {WCHAR value[80];GetWindowTextW(d->hwndItem,value,80);DrawTextW(d->hDC,value,-1,&r,DT_CENTER|DT_VCENTER|DT_SINGLELINE);}if(d->itemState&ODS_FOCUS)DrawFocusRect(d->hDC,&r);return TRUE;
    }
    case WM_PAINT: {
        PAINTSTRUCT paint;HDC dc=BeginPaint(hwnd,&paint);RECT client,r;WCHAR state[1200],detail[1200];int p;char missing[256];GetClientRect(hwnd,&client);FillRect(dc,&client,canvas);SetBkMode(dc,TRANSPARENT);
        r.left=28;r.top=24;r.right=550;r.bottom=62;drawTextU(dc,"Peaceful Eco Launcher",r,heading,RGB(33,57,45));
        r.top=72;r.bottom=124;sprintf(missing,"运行环境准备   ·   .NET Framework 4.8%s   ·   WebView2%s",needNet?" 缺失":" 已就绪",needWeb?" 缺失":" 已就绪");drawTextU(dc,missing,r,font,RGB(74,100,85));
        EnterCriticalSection(&guard);wcscpy(state,statusText);wcscpy(detail,detailText);p=percent;LeaveCriticalSection(&guard);
        r.top=135;r.bottom=192;SelectObject(dc,font);SetTextColor(dc,RGB(39,107,77));DrawTextW(dc,state,-1,&r,DT_WORDBREAK|DT_NOPREFIX);
        r.top=200;r.bottom=212;FillRect(dc,&r,mint);if(p>=0){r.right=r.left+(522*p/100);HBRUSH fill=CreateSolidBrush(RGB(82,170,126));FillRect(dc,&r,fill);DeleteObject(fill);}
        r.left=28;r.right=550;r.top=226;r.bottom=294;SetTextColor(dc,RGB(88,112,98));DrawTextW(dc,detail,-1,&r,DT_WORDBREAK|DT_NOPREFIX);
        EndPaint(hwnd,&paint);return 0;
    }
    case WM_DESTROY:PostQuitMessage(0);return 0;
    }return DefWindowProcW(hwnd,msg,wp,lp);
}
int WINAPI WinMain(HINSTANCE app,HINSTANCE previous,LPSTR command,int show) {
    { WCHAR tick[32]; swprintf(tick,L"%lu",GetTickCount()); SetEnvironmentVariableW(L"PEL_START_TICK",tick); }
    WCHAR self[MAX_PATH],dir[MAX_PATH];HANDLE mutex;WNDCLASSW cls;MSG message;int x,y;DWORD release=0,rid;BOOL haveNet,haveWeb;
    instance=app;InitializeCriticalSection(&guard);GetModuleFileNameW(NULL,self,MAX_PATH);wcscpy(root,self);*wcsrchr(root,L'\\')=0;
    if(!loadApis()){MessageBoxW(NULL,L"Windows system APIs unavailable.",L"PEL",MB_ICONERROR);return 1;}
    if(isUpdateHelperCommand()){updateHelperMode=TRUE;return applyUpdateCommand();}
    selfTestMode=firstArgumentIs(L"--selftest");
    if(selfTestMode)selfTestExit=1;
    rid=processIntegrity();
    // Low integrity can block writes to all normal storage roots. Repair
    // first; the diagnostic log must not be a prerequisite for recovery.
    if(rid<8192) {
        WCHAR local[MAX_PATH],line[160];
        HANDLE log;
        if(!absoluteEnvironmentPath(L"PEL_LOG_DIR",logsRoot)) {
            logsRoot[0]=0;local[0]=0;
            if(pSHGetFolderPathW(NULL,0x1c,NULL,0,local)>=0)
                joinRuntimePath(logsRoot,local,L"\\PEL\\Logs");
        }
        if(unifiedLogPath(logPath)) {
            log=CreateFileW(logPath,FILE_APPEND_DATA,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_ALWAYS,FILE_ATTRIBUTE_NORMAL,NULL);
            if(log==INVALID_HANDLE_VALUE)logPath[0]=0;
            else CloseHandle(log);
        }
        swprintf(line,L"Low integrity detected before data directory setup; RID=%lu",rid);logLine(line);
        if(strstr(command,"--bootstrap-export-repair-probe")) {
            WCHAR repair[MAX_PATH];return extractRepairScript(self,repair)?0:7;
        }
        // The repair handoff does not preserve a test's arguments or private
        // data roots. Never turn an isolated test into a normal desktop launch.
        if(strstr(command,"-selftest") || strstr(command,"--screenshot")) {
            logLine(L"Isolated tool launch stopped: automatic repair would discard test parameters.");
            return 7;
        }
        if(!strstr(command,"--pel-repair-attempted") && autoRepairFromDesktop(self))return 0;
        logLine(L"Automatic integrity-label repair unavailable or already attempted; refusing a restart loop.");
        if(!strstr(command,"--bootstrap-runtime-probe") && !strstr(command,"--bootstrap-auto-repair-probe")) {
            MessageBoxW(NULL,L"检测到启动器以低完整性运行，自动修复未能完成。请从普通 Windows 桌面重新下载启动器到可写目录并运行。",L"Peaceful Eco Launcher",MB_ICONINFORMATION);
        }
        return 7;
    }
    if(!configureDataPaths()) { showDataPathFailure();return 4; }
    if(!unifiedLogPath(dir)){MessageBoxW(NULL,L"启动日志路径过长。",L"PEL",MB_ICONERROR);return 4;}
    wcscpy(logPath,dir);
    {HANDLE f=CreateFileW(logPath,FILE_APPEND_DATA,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,OPEN_ALWAYS,FILE_ATTRIBUTE_NORMAL,NULL);if(f!=INVALID_HANDLE_VALUE)CloseHandle(f);}
    SetEnvironmentVariableW(L"PEL_BOOTSTRAP_LOG",logPath);
    logLine(L"Bootstrap start; native host revision=20261106.4");
    {
        WCHAR line[256];BOOL elevated=tokenElevated();
        swprintf(line,L"Process integrity RID=%lu; tokenElevated=%d",rid,elevated?1:0);logLine(line);
        if(rid>=12288&&rid<0xffffffff) {
            BOOL alreadyRelaunched=command&&(strstr(command,"--pel-shell-token-relaunch-attempted")
                ||strstr(command,"--pel-linked-relaunch-attempted")||strstr(command,"--pel-normal-relaunch-attempted"));
            if(!alreadyRelaunched) {
                if(launchWithShellToken(self))return selfTestExit;
                if(launchWithLinkedToken(self))return selfTestExit;
            }
            /* Preserve the original token and continue without a privilege prompt.
               Do not fabricate a token by disabling the Administrators SID. */
            logLine(L"No standard-token handoff completed; continuing the launcher with the current token.");
        }
    }
    if(strstr(command,"--bootstrap-runtime-probe"))return launchPayload()?0:3;
    { WCHAR identity[900]; swprintf(identity,L"Native build payload=%ls; executable=%ls; log=%ls",PAYLOAD_ID,self,logPath);logLine(identity); }
    if(wcslen(root)>170){MessageBoxW(NULL,L"PEL directory path is too long. Move the EXE to a shorter directory.",L"PEL",MB_ICONWARNING);return 6;}
    if(strstr(command,"--bootstrap-probe")) {
        WCHAR report[MAX_PATH],line[256];HANDLE f;DWORD n;char json[256];
        haveNet=netInstalled();haveWeb=webInstalled();supported();
        sprintf(json,"{\"native\":true,\"net48\":%s,\"webview2\":%s,\"windowsBuild\":%lu}",haveNet?"true":"false",haveWeb?"true":"false",osBuild);
        swprintf(report,L"%ls\\bootstrap-probe.json",root);f=CreateFileW(report,GENERIC_WRITE,FILE_SHARE_READ,NULL,CREATE_ALWAYS,0,NULL);if(f!=INVALID_HANDLE_VALUE){WriteFile(f,json,strlen(json),&n,NULL);CloseHandle(f);}return 0;
    }
    if(!supported()){WCHAR b[400];utf("当前系统或架构不受支持。自动环境安装支持 x86/x64 Windows 10/11；不会为旧 Windows 或 ARM64 下载不兼容的运行环境。",b,400);MessageBoxW(NULL,b,L"Peaceful Eco Launcher",MB_ICONWARNING);return 2;}
    detect();
#ifdef PEL_BOOTSTRAP_UI_TEST
    needNet=TRUE;needWeb=TRUE;
#endif
    if(!needNet&&!needWeb){if(launchPayload())return selfTestExit;MessageBoxW(NULL,L"Unable to extract or launch PEL. See Logs\\launcher\\launcher-日期.log in the PEL user-data directory.",L"PEL",MB_ICONERROR);return 3;}
    if(selfTestMode){logLine(L"Self-test requires .NET and WebView2.");return 4;}
    mutex=CreateMutexW(NULL,FALSE,L"Local\\PEL-Prerequisite-Install");if(!mutex)return 4;
    if(WaitForSingleObject(mutex,0)!=WAIT_OBJECT_0){MessageBoxW(NULL,L"PEL environment setup is already running.",L"PEL",MB_ICONINFORMATION);CloseHandle(mutex);return 0;}
    GetTempPathW(MAX_PATH,dir);if(!GetTempFileNameW(dir,L"PEL",0,workDir)){CloseHandle(mutex);return 5;}DeleteFileW(workDir);if(!CreateDirectoryW(workDir,NULL)){CloseHandle(mutex);return 5;}
    canvas=CreateSolidBrush(RGB(247,251,248));mint=CreateSolidBrush(RGB(217,240,226));font=CreateFontW(-16,0,0,0,FW_NORMAL,FALSE,FALSE,FALSE,DEFAULT_CHARSET,0,0,CLEARTYPE_QUALITY,0,L"Microsoft YaHei UI");heading=CreateFontW(-23,0,0,0,FW_SEMIBOLD,FALSE,FALSE,FALSE,DEFAULT_CHARSET,0,0,CLEARTYPE_QUALITY,0,L"Segoe UI");
    ZeroMemory(&cls,sizeof(cls));cls.lpfnWndProc=wndProc;cls.hInstance=app;cls.hCursor=LoadCursor(NULL,IDC_ARROW);cls.hbrBackground=canvas;cls.lpszClassName=L"PEL.Native.Setup";cls.hIcon=LoadIconW(app,MAKEINTRESOURCEW(1));RegisterClassW(&cls);
    x=(GetSystemMetrics(SM_CXSCREEN)-594)/2;y=(GetSystemMetrics(SM_CYSCREEN)-408)/2;
    window=CreateWindowExW(0,cls.lpszClassName,L"PEL · 运行环境准备",WS_OVERLAPPED|WS_CAPTION|WS_SYSMENU|WS_MINIMIZEBOX,x,y,594,408,NULL,NULL,app,NULL);
    installButton=CreateWindowW(L"BUTTON",L"",WS_CHILD|WS_VISIBLE|WS_TABSTOP|BS_OWNERDRAW,286,316,150,40,window,(HMENU)ID_INSTALL,app,NULL);text(installButton,"下载并安装");
    cancelButton=CreateWindowW(L"BUTTON",L"",WS_CHILD|WS_VISIBLE|WS_TABSTOP|BS_OWNERDRAW,450,316,100,40,window,(HMENU)ID_CANCEL,app,NULL);text(cancelButton,"取消");
    update("首次运行需要补齐环境","确认后仅下载缺失组件。安装程序来自微软官方 HTTPS 地址，下载后验证微软签名；.NET 安装可能请求管理员权限。",0);
    ShowWindow(window,SW_SHOWNORMAL);UpdateWindow(window);
    while(GetMessageW(&message,NULL,0,0)>0){if(!IsDialogMessageW(window,&message)){TranslateMessage(&message);DispatchMessageW(&message);}}
    RemoveDirectoryW(workDir);ReleaseMutex(mutex);CloseHandle(mutex);DeleteObject(font);DeleteObject(heading);DeleteObject(canvas);DeleteObject(mint);DeleteCriticalSection(&guard);return 0;
}
