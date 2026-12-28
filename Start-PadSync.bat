@echo off
title PadSync Hub
cd /d "%~dp0"

if exist "dist\PadSync\PadSync.exe" (
    start "" "dist\PadSync\PadSync.exe"
) else (
    echo Compiled app not found yet. Building PadSync.exe...
    call Build-App.bat
    start "" "dist\PadSync\PadSync.exe"
)
