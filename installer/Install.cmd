@echo off
setlocal
rem Usage: Install.cmd [options]
rem   Install.cmd                                      interactive install (app + Super Decoder Connector plugin)
rem   Install.cmd -SdrSharp "C:\SDRSharp\SDRSharp.exe"
rem   Install.cmd -AppOnly -Quiet [-InstallRoot "D:\Temp\Test"]
rem   Install.cmd -Uninstall
rem   Install.cmd -Help
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0Install.ps1" %*
set "code=%errorlevel%"
set "quiet="
for %%A in (%*) do (
    if /I "%%~A"=="-Quiet" set "quiet=1"
)
if not "%code%"=="0" if not defined quiet pause
endlocal & exit /b %code%
