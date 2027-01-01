@echo off
setlocal
title Sanjeevani HMIS - go-live reset (clears test entries, keeps masters)
net session >nul 2>&1
if errorlevel 1 (
    echo Asking for Administrator rights...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0deploy\golive-reset.ps1"
echo.
pause
