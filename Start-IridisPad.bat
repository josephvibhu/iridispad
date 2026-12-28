@echo off
title IridisPad
cd /d "%~dp0"

if exist "dist\IridisPad\IridisPad.exe" (
    start "" "dist\IridisPad\IridisPad.exe"
) else (
    echo Compiled app not found yet. Building IridisPad.exe...
    call Build-App.bat
    start "" "dist\IridisPad\IridisPad.exe"
)
