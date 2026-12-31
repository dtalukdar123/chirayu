@echo off
setlocal EnableExtensions
title Sanjeevani HMIS - update from GitHub and install

rem =====================================================================
rem  Sanjeevani HMIS: get the latest version from GitHub and install it.
rem  Double-click this file. It
rem    1. asks for Administrator rights (IIS and SQL Server need them),
rem    2. runs "git pull" in this folder to fetch the newest code,
rem    3. runs Deploy-HMIS.bat: build, back up, update the database, install.
rem
rem  One-time set-up on the server (needs Git for Windows):
rem    git clone https://github.com/dtalukdar123/chirayu.git "D:\HMIS JECRC\hmis-git"
rem  then always run Update-HMIS.bat from that folder.
rem  The settings and keys in C:\HMIS\config are never touched by this.
rem =====================================================================

net session >nul 2>&1
if errorlevel 1 (
    echo Asking for Administrator rights...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

cd /d "%~dp0"

where git >nul 2>&1
if errorlevel 1 (
    echo.
    echo  *** Git is not installed. Install "Git for Windows" from https://git-scm.com/download/win and run this again. ***
    goto end
)
if not exist ".git" (
    echo.
    echo  *** This folder was not made with "git clone", so it cannot update itself.
    echo      Run once:  git clone https://github.com/dtalukdar123/chirayu.git "D:\HMIS JECRC\hmis-git"
    echo      then use Update-HMIS.bat from the new folder. ***
    goto end
)

rem Administrator runs git as another user: trust this folder so git does not refuse it.
git config --global --add safe.directory "%CD:\=/%" >nul 2>&1

echo.
echo  [1/2] Fetching the latest version from GitHub...
git pull --ff-only
if errorlevel 1 (
    echo.
    echo  *** Could not update from GitHub. Check the internet connection and the GitHub sign-in.
    echo      If it says files were changed here, those edits block the update: ask IT before discarding them. ***
    goto end
)
for /f "delims=" %%C in ('git log -1 --format^="%%h  %%ad  %%s" --date^=format:"%%d %%b %%Y %%H:%%M"') do echo  Now at: %%C

echo.
echo  [2/2] Building and installing...
call "%~dp0Deploy-HMIS.bat"
exit /b

:end
echo.
pause
