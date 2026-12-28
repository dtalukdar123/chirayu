@echo off
setlocal EnableExtensions
title Sanjeevani - publish the demo to MonsterASP.NET

rem =====================================================================
rem  Builds the HMIS and uploads it to https://chirayudemo.runasp.net
rem  Double-click this file. No Administrator rights needed.
rem
rem    Deploy-MonsterASP.bat               build and upload (Web Deploy)
rem    Deploy-MonsterASP.bat zip           only make a ZIP to upload in the Control Panel
rem    Deploy-MonsterASP.bat newsettings   enter the connection string and admin password again
rem
rem  Secrets (connection string, keys, publish profile) stay in
rem  %USERPROFILE%\.chirayu\monsterasp\ - never in this project folder.
rem =====================================================================

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "OPT="
if /i "%~1"=="zip" set "OPT=-ZipOnly"
if /i "%~1"=="newsettings" set "OPT=-NewSettings"

cd /d "%ROOT%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\deploy\publish-monsterasp.ps1" %OPT%
if errorlevel 1 (
    echo.
    echo  *** Publish FAILED. Read the messages above. ***
)
echo.
pause
endlocal
