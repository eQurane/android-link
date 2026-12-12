@echo off
setlocal
title Android Link - scrcpy
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scrcpy-wireless.ps1"
if errorlevel 1 (
    pause
    exit /b 1
)
