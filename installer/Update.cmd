@echo off
setlocal
rem Usage: Update.cmd [options]
rem   Update.cmd                                      update an existing Super Decoder app install only
rem   Update.cmd -Quiet [-InstallRoot "D:\Temp\Test"] quiet update, optional isolated test root
rem   Update.cmd -AllowDowngrade                      allow downgrading to an older app version
rem   Update.cmd -DesktopShortcut
rem   Update.cmd -Help
set "quiet="
set "appOnly="
set "updateOnly="
for %%A in (%*) do (
    if /I "%%~A"=="-Quiet" set "quiet=1"
    if /I "%%~A"=="-AppOnly" set "appOnly=1"
    if /I "%%~A"=="-UpdateOnly" set "updateOnly=1"
)
if not defined appOnly set "appOnly=-AppOnly"
if not defined updateOnly set "updateOnly=-UpdateOnly"
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0Install.ps1" %appOnly% %updateOnly% %*
set "code=%errorlevel%"
if not "%code%"=="0" if not defined quiet pause
endlocal & exit /b %code%
