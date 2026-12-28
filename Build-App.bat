@echo off
title Building IridisPad Desktop App
cd /d "%~dp0"

echo [1/2] Building Frontend (Dashboard, Mobile PWA & 4P Test Arena)...
call npm.cmd run build --prefix src\PadSync.Web
if errorlevel 1 exit /b 1

echo [2/2] Publishing Native Windows Desktop App to dist\IridisPad\IridisPad.exe ...
dotnet publish src\PadSync.Hub\PadSync.Hub.csproj -c Release -r win-x64 --self-contained false -o dist\IridisPad
if errorlevel 1 exit /b 1

echo.
echo ============================================================
echo   BUILD COMPLETE: dist\IridisPad\IridisPad.exe
echo   Double-click IridisPad.exe (or Start-IridisPad.bat) to launch!
echo ============================================================
