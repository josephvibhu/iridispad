@echo off
title IridisPad Installer
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-IridisPad.ps1"
