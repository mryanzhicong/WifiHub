@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File "%~dp0scripts\build.ps1"
set "result=%errorlevel%"
if /i not "%~1"=="--no-pause" pause
exit /b %result%
