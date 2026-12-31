@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
set "launcher=%~dp0PeacefulEcoLauncher.exe"
if not exist "%launcher%" goto failed
if not defined PEL_LOG_DIR set "PEL_LOG_DIR=%~dp0Launcher\logs"
if not exist "%PEL_LOG_DIR%" mkdir "%PEL_LOG_DIR%"
start "" "%launcher%" --pel-normal-relaunch-attempted
if errorlevel 1 goto failed
>"%PEL_LOG_DIR%\normal-launch-result.txt" echo 0
(goto) 2>nul & del /q "%~f0" & exit /b 0
:failed
if not defined PEL_LOG_DIR set "PEL_LOG_DIR=%~dp0Launcher\logs"
if not exist "%PEL_LOG_DIR%" mkdir "%PEL_LOG_DIR%"
>"%PEL_LOG_DIR%\normal-launch-result.txt" echo 1
(goto) 2>nul & del /q "%~f0" & exit /b 1
