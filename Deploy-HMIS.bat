@echo off
setlocal EnableExtensions
title HMIS - publish and install

rem =====================================================================
rem  HMIS: build a release and install it on this PC's IIS, in one go.
rem  Double-click this file (or right-click > Run as administrator).
rem
rem    1. publish.ps1 builds the API and packs the front-end and database scripts
rem       into deploy\releases\HMIS-<date>-<time>\
rem    2. install.ps1 from that new folder backs up the site and database, runs any
rem       new numbered database scripts, copies the app and restarts the site.
rem
rem  Options:
rem    Deploy-HMIS.bat            publish, then install
rem    Deploy-HMIS.bat publish    only make the release (e.g. to copy to another server)
rem    Deploy-HMIS.bat install    only install the newest release already made
rem =====================================================================

rem ---- run as Administrator (IIS and SQL Server need it)
net session >nul 2>&1
if errorlevel 1 (
    echo Asking for Administrator rights...
    if "%~1"=="" (
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    ) else (
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%~1' -Verb RunAs"
    )
    exit /b
)

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "DEPLOY=%ROOT%\deploy"
set "MODE=%~1"
if "%MODE%"=="" set "MODE=all"

cd /d "%ROOT%"
echo.
echo  HMIS deploy  ^|  project: %ROOT%  ^|  mode: %MODE%
echo  ---------------------------------------------------------------

if /i "%MODE%"=="install" goto install

rem ---- 1. publish
echo.
echo  [1/2] Building the release...
powershell -NoProfile -ExecutionPolicy Bypass -File "%DEPLOY%\publish.ps1"
if errorlevel 1 (
    echo.
    echo  *** Publish FAILED. Nothing was installed. Read the errors above. ***
    goto end
)
if /i "%MODE%"=="publish" goto done

:install
rem ---- 2. find the newest release folder and install it
set "REL="
for /f "usebackq delims=" %%D in (`powershell -NoProfile -Command "(Get-ChildItem -LiteralPath '%DEPLOY%\releases' -Directory -Filter 'HMIS-*' | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName"`) do set "REL=%%D"
if not defined REL (
    echo.
    echo  *** No release found in %DEPLOY%\releases. Run without "install" first. ***
    goto end
)
if not exist "%REL%\install.ps1" (
    echo.
    echo  *** %REL% has no install.ps1: it is not a complete release. ***
    goto end
)
echo.
echo  [2/2] Installing %REL% ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REL%\install.ps1"
if errorlevel 1 (
    echo.
    echo  *** Install FAILED. Read the errors above; the backups made by the installer are in C:\HMIS\backups. ***
    goto end
)

:done
echo.
echo  ---------------------------------------------------------------
echo  Done. Open the HMIS in the browser and press Ctrl+F5 once to load the new version.

:end
echo.
pause
endlocal
