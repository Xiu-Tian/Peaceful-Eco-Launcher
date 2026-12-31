/* Separate native test executable; never embedded in the shipping EXE.
   No registry writes, no elevation, no installer execution. */
#define WinMain PelProductionWinMain
#include "bootstrap.c"
#undef WinMain
#include <assert.h>
static DWORD fakeRelease;
static const WCHAR* fakeVersion;
static BOOL fakeUser;
static LONG WINAPI fakeOpen(HKEY hive,LPCWSTR key,DWORD options,REGSAM access,PHKEY out) {
    if(wcsstr(key,L"NDP")){*out=(HKEY)1;return 0;}
    if((fakeUser && hive==HKEY_CURRENT_USER)||(!fakeUser&&hive==HKEY_LOCAL_MACHINE)){*out=(HKEY)2;return 0;}return ERROR_FILE_NOT_FOUND;
}
static LONG WINAPI fakeQuery(HKEY key,LPCWSTR name,LPDWORD reserved,LPDWORD type,LPBYTE data,LPDWORD size) {
    if(key==(HKEY)1){*type=REG_DWORD;memcpy(data,&fakeRelease,4);return 0;}
    *type=REG_SZ;if(!fakeVersion)return ERROR_FILE_NOT_FOUND;wcscpy((WCHAR*)data,fakeVersion);return 0;
}
static LONG WINAPI fakeClose(HKEY key){return 0;}
static HINTERNET WINAPI offline(LPCWSTR agent,DWORD type,LPCWSTR proxy,LPCWSTR bypass,DWORD flags){SetLastError(12029);return NULL;}
static DWORD fakeExit;
static BOOL WINAPI fakeShell(SHELL_INFO* info){SetLastError(fakeExit);return FALSE;}
static int repairShellCalls,repairConsentCalls;
static BOOL repairConsent;
static BOOL repairExecute;
static BOOL WINAPI fakeRepairShell(SHELL_INFO* info) {
    WCHAR result[MAX_PATH];HANDLE file;DWORD n;char status;
    repairShellCalls++;
    if(!wcsstr(info->file,L"powershell.exe")||!wcsstr(info->parameters,L"-EncodedCommand ")){SetLastError(ERROR_INVALID_PARAMETER);return FALSE;}
    if(repairExecute) {
        WCHAR command[32768];STARTUPINFOW si;PROCESS_INFORMATION pi;
        swprintf(command,L"\"%ls\" %ls",info->file,info->parameters);
        ZeroMemory(&si,sizeof(si));si.cb=sizeof(si);ZeroMemory(&pi,sizeof(pi));
        if(!CreateProcessW(info->file,command,NULL,NULL,FALSE,0x08000000,NULL,info->directory,&si,&pi))return FALSE;
        CloseHandle(pi.hThread);info->process=pi.hProcess;return TRUE;
    }
    if(!wcscmp(info->verb,L"runas")) {
        repairConsentCalls++;
        if(!repairConsent){SetLastError(1223);return FALSE;}
        status='0';
    } else status='1';
    swprintf(result,L"%ls\\Launcher\\logs\\repair-result.txt",root);
    file=CreateFileW(result,GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,NULL,CREATE_ALWAYS,0,NULL);
    if(file==INVALID_HANDLE_VALUE)return FALSE;
    WriteFile(file,&status,1,&n,NULL);CloseHandle(file);info->process=NULL;return TRUE;
}
static int passed;
#define CHECK(condition,label) do { if(!(condition)){printf("FAIL: %s\n",label);return 1;}printf("PASS: %s\n",label);passed++; }while(0)
int main(int argc,char** argv) {
    WCHAR local[MAX_PATH];T_RegOpenKeyExW open;T_RegQueryValueExW query;T_RegCloseKey close;T_WinHttpOpen http;T_ShellExecuteExW shell;
    InitializeCriticalSection(&guard);CHECK(loadApis(),"system APIs load without CLR");
    if(argc==2&&!strcmp(argv[1],"--pel-repair-attempted")) {
        HANDLE f;DWORD n;char value[32];sprintf(value,"%lu",processIntegrity());
        f=CreateFileW(L"child-integrity.txt",GENERIC_WRITE,FILE_SHARE_READ,NULL,CREATE_ALWAYS,0,NULL);
        if(f==INVALID_HANDLE_VALUE)return 2;WriteFile(f,value,strlen(value),&n,NULL);CloseHandle(f);return 0;
    }
    GetTempPathW(MAX_PATH,local);swprintf(logPath,L"%lsPEL-bootstrap-tests.log",local);
    CHECK(supported(),"current x86/x64 Windows supported");
    CHECK(validVersion(L"153.0.1.2"),"WebView version parsed");CHECK(!validVersion(L"0.0.0.0"),"zero WebView version rejected");CHECK(!validVersion(L""),"empty WebView version rejected");CHECK(!validVersion(L"garbage"),"invalid WebView version rejected");
    open=pRegOpenKeyExW;query=pRegQueryValueExW;close=pRegCloseKey;pRegOpenKeyExW=fakeOpen;pRegQueryValueExW=fakeQuery;pRegCloseKey=fakeClose;
    fakeRelease=528039;CHECK(!netInstalled(),"pre-4.8 rejected");fakeRelease=528040;CHECK(netInstalled(),"4.8 minimum accepted");fakeRelease=533325;CHECK(netInstalled(),"4.8.1 compatible accepted");
    fakeVersion=NULL;CHECK(!webInstalled(),"missing WebView detected");fakeVersion=L"0.0.0.0";CHECK(!webInstalled(),"uninstalled WebView detected");fakeVersion=L"153.0.1.2";CHECK(webInstalled(),"machine WebView detected");fakeUser=TRUE;CHECK(webInstalled(),"per-user WebView detected");
    fakeRelease=0;fakeVersion=NULL;detect();CHECK(needNet&&needWeb,"both missing matrix");fakeRelease=528040;detect();CHECK(!needNet&&needWeb,"only WebView missing matrix");fakeRelease=0;fakeVersion=L"153.0.1.2";detect();CHECK(needNet&&!needWeb,"only .NET missing matrix");fakeRelease=528040;detect();CHECK(!needNet&&!needWeb,"both present fast path");
    pRegOpenKeyExW=open;pRegQueryValueExW=query;pRegCloseKey=close;
    http=pWinHttpOpen;pWinHttpOpen=offline;swprintf(local,L"%lsPEL-bootstrap-test-download.exe",L".\\");
    CHECK(!download(local,FALSE),"offline download fails safely");CHECK(GetFileAttributesW(local)==INVALID_FILE_ATTRIBUTES,"failed download leaves no installer");pWinHttpOpen=http;
    shell=pShellExecuteExW;pShellExecuteExW=fakeShell;fakeExit=1223;CHECK(runInstaller(L"nonexistent.exe",TRUE)==1223,"UAC cancellation is returned");fakeExit=1603;CHECK(runInstaller(L"nonexistent.exe",TRUE)==1603,"installer failure is returned");fakeExit=3010;CHECK(runInstaller(L"nonexistent.exe",TRUE)==3010,"restart-required exit is preserved");pShellExecuteExW=shell;
    CHECK(!microsoftSignature(L"build\\.compile\\bootstrap-tests.exe"),"unsigned executable rejected");
    if(argc>1){WCHAR signedPath[MAX_PATH];utf(argv[1],signedPath,MAX_PATH);CHECK(microsoftSignature(signedPath),"real Microsoft download signature accepted");}
    if(argc>2){CHECK(download(L"build\\.compile\\webview2-native-download.exe",FALSE),"real WinHTTP HTTPS download");CHECK(microsoftSignature(L"build\\.compile\\webview2-native-download.exe"),"native-downloaded Microsoft signature accepted");DeleteFileW(L"build\\.compile\\webview2-native-download.exe");}
    {
        WCHAR folder[MAX_PATH],target[MAX_PATH],script[MAX_PATH],logs[MAX_PATH],result[MAX_PATH];HMODULE resources;
        GetTempPathW(MAX_PATH,local);CHECK(GetTempFileNameW(local,L"pel",0,folder),"repair test directory allocated");
        DeleteFileW(folder);wcscat(folder,L"-' & %PATH%-测试");CreateDirectoryW(folder,NULL);wcscpy(root,folder);
        swprintf(logs,L"%ls\\Launcher\\logs\\startup",root);CHECK(dirs(logs),"repair test log directory created");
        wcscpy(startupLogsRoot,logs);wcscpy(logsRoot,logs);swprintf(logPath,L"%ls\\bootstrap.log",logs);swprintf(target,L"%ls\\PeacefulEcoLauncher.exe",root);
        swprintf(script,L"%ls\\Repair-Launcher.cmd",root);swprintf(result,L"%ls\\repair-result.txt",logs);
        resources=LoadLibraryExW(L"build\\PeacefulEcoLauncher.exe",NULL,2);CHECK(resources!=NULL,"embedded repair resources loaded without execution");instance=(HINSTANCE)resources;
        shell=pShellExecuteExW;pShellExecuteExW=fakeRepairShell;
        repairConsent=FALSE;repairShellCalls=repairConsentCalls=0;
        CHECK(!autoRepairFromDesktop(target),"cancelled repair consent fails safely");
        CHECK(repairShellCalls==1&&repairConsentCalls==1,"repair requests consent directly without starting Explorer");
        CHECK(GetFileAttributesW(script)==INVALID_FILE_ATTRIBUTES,"cancelled repair removes CMD");
        repairConsent=TRUE;repairShellCalls=repairConsentCalls=0;
        CHECK(autoRepairFromDesktop(target),"consented repair completion recognized");
        CHECK(GetFileAttributesW(script)==INVALID_FILE_ATTRIBUTES,"completed repair removes CMD");
        {
            WCHAR me[MAX_PATH],child[MAX_PATH],details[MAX_PATH];void* sd=NULL;void* sacl=NULL;ULONG length;BOOL present,def;HANDLE f;DWORD n,start;char value[32]={0};
            GetModuleFileNameW(NULL,me,MAX_PATH);CHECK(CopyFileW(me,target,FALSE),"repair target fixture copied");
            CHECK(pConvertStringSecurityDescriptorToSecurityDescriptorW(L"S:(ML;;NW;;;LW)",1,&sd,&length),"Low label prepared");
            CHECK(pGetSecurityDescriptorSacl(sd,&present,&sacl,&def),"Low label read");
            CHECK(!pSetNamedSecurityInfoW(target,1,0x10,NULL,NULL,NULL,sacl),"fixture EXE marked Low");LocalFree(sd);
            repairExecute=TRUE;CHECK(autoRepairFromDesktop(target),"real encoded repair command repairs and restarts fixture");repairExecute=FALSE;
            swprintf(child,L"%ls\\child-integrity.txt",root);start=GetTickCount();
            while(GetFileAttributesW(child)==INVALID_FILE_ATTRIBUTES&&GetTickCount()-start<5000)Sleep(50);
            f=CreateFileW(child,GENERIC_READ,FILE_SHARE_READ,NULL,OPEN_EXISTING,0,NULL);CHECK(f!=INVALID_HANDLE_VALUE,"repaired child started without manual script");
            ReadFile(f,value,31,&n,NULL);CloseHandle(f);CHECK(!strcmp(value,"8192"),"repaired child runs at Medium integrity");
            DeleteFileW(child);DeleteFileW(target);swprintf(details,L"%ls\\repair-details.log",logs);DeleteFileW(details);
        }
        pShellExecuteExW=shell;FreeLibrary(resources);
        DeleteFileW(result);DeleteFileW(logPath);RemoveDirectoryW(logs);swprintf(logs,L"%ls\\Launcher\\logs",root);RemoveDirectoryW(logs);swprintf(logs,L"%ls\\Launcher",root);RemoveDirectoryW(logs);RemoveDirectoryW(root);
    }
    printf("%d native checks passed\n",passed);DeleteCriticalSection(&guard);return 0;
}
