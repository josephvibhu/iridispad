@echo off
title Building Self-Contained Portable IridisPad Bundle
cd /d "%~dp0"

echo [1/3] Building Frontend (Dashboard, Symmetrical Mobile PWA & 4P Test Arena)...
call npm.cmd run build --prefix src\PadSync.Web
if errorlevel 1 exit /b 1

echo [2/3] Publishing Self-Contained Windows x64 App (no .NET runtime required on target PC)...
dotnet publish src\PadSync.Hub\PadSync.Hub.csproj -c Release -r win-x64 --self-contained true -o dist\IridisPad-Portable
if errorlevel 1 exit /b 1

copy /y Fix-Bluetooth-Power.ps1 dist\IridisPad-Portable\Fix-Bluetooth-Power.ps1 >nul
copy /y installer\Install-IridisPad.ps1 dist\IridisPad-Portable\Install-IridisPad.ps1 >nul
copy /y installer\Install-IridisPad-To-PC.bat dist\IridisPad-Portable\Install-IridisPad-To-PC.bat >nul

if exist "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" (
    echo [2.5/3] Building Windows Installer IridisPad-Setup.exe with Inno Setup...
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\IridisPad.iss
)

echo [3/3] Creating Portable ZIP Archive...
powershell -NoProfile -Command "$ProgressPreference='SilentlyContinue'; Add-Type -AssemblyName System.IO.Compression.FileSystem; Remove-Item 'dist\IridisPad-Portable-win-x64.zip' -Force -ErrorAction SilentlyContinue; [System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path 'dist\IridisPad-Portable'), (Join-Path (Resolve-Path 'dist') 'IridisPad-Portable-win-x64.zip'), [System.IO.Compression.CompressionLevel]::Optimal, $false)"

echo.
echo ============================================================
echo   PORTABLE PACKAGE READY:
echo   Folder : dist\IridisPad-Portable\
echo   ZIP    : dist\IridisPad-Portable-win-x64.zip
echo ============================================================
