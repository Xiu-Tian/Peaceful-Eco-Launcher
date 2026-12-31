@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
set "launcher=%~dp0PeacefulEcoLauncher.exe"
if not exist "%launcher%" goto missing
if not defined PEL_LOG_DIR set "PEL_LOG_DIR=%~dp0Launcher\logs"
if not exist "%PEL_LOG_DIR%\startup" mkdir "%PEL_LOG_DIR%\startup"
rem Windows starts the launcher at the lower of the token level and this EXE label.
rem A Low label blocks file access, and a Medium label caps an administrator token at
rem Medium, where WebView2 cannot start its browser process. High is the neutral
rem repair target: a standard user still starts at Medium, an admin token keeps High.
"%SystemRoot%\System32\icacls.exe" "%launcher%" /setintegritylevel H >>"%PEL_LOG_DIR%\startup\repair-details.log" 2>&1
if not errorlevel 1 goto repaired
rem Only an elevated helper may assign a higher label. A non-elevated run cannot do
rem better than Medium, which still restores file access for a Low-labeled launcher.
"%SystemRoot%\System32\icacls.exe" "%launcher%" /setintegritylevel M >>"%PEL_LOG_DIR%\startup\repair-details.log" 2>&1
if errorlevel 1 goto failed
echo 已把启动器完整性标签恢复为中等完整性（当前权限无法提升到高完整性）。
goto launch
:repaired
echo 已恢复启动器的完整性标签（高完整性；普通用户仍以中等完整性启动）。
:launch
if "%PEL_AUTO_REPAIR_PROBE%"=="1" goto autoProbe
if "%PEL_AUTO_REPAIR%"=="1" goto autoStart
if /I "%~1"=="--probe" goto probe
start "" "%launcher%"
exit /b 0
:probe
"%launcher%" --bootstrap-runtime-probe
exit /b %errorlevel%
:autoProbe
"%launcher%" --bootstrap-runtime-probe --pel-repair-attempted
if errorlevel 1 goto failed
goto autoDone
:autoStart
start "" "%launcher%" --pel-repair-attempted
if errorlevel 1 goto failed
:autoDone
>"%PEL_LOG_DIR%\repair-result.txt" echo 0
(goto) 2>nul & del /q "%~f0" & exit /b 0
:missing
echo 请将本脚本与 PeacefulEcoLauncher.exe 放在同一个文件夹。
goto finishError
:failed
echo 修复失败。请从普通 Windows 桌面打开本脚本，不要从沙箱或受限终端运行。
:finishError
if "%PEL_AUTO_REPAIR%"=="1" goto autoFailed
if /I not "%~1"=="--probe" pause
exit /b 1
:autoFailed
>"%PEL_LOG_DIR%\repair-result.txt" echo 1
(goto) 2>nul & del /q "%~f0" & exit /b 1
