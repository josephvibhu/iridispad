@echo off
title PadSync Hub Installer
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-PadSync.ps1"
