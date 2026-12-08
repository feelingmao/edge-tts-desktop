@echo off
chcp 65001 >nul
setlocal
set "SCRIPT=%~dp0tts.ps1"
where pwsh >nul 2>nul
if %errorlevel%==0 (
    pwsh -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
    exit /b %errorlevel%
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
