@echo off
rem Sets the AI service and key for the consultation scribe, in the server's settings only (not in the project).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0deploy\set-ai-key.ps1" %*
echo.
pause
