<#
.SYNOPSIS
    1-Click Native Windows Installer for PadSync Hub (no Inno Setup required on target PC).
    Installs PadSync into %LOCALAPPDATA%\Programs\PadSync, creates Start Menu & Desktop shortcuts,
    registers Windows Apps & Features uninstaller, and optionally configures Windows startup & firewall.
#>
param(
    [switch]$Uninstall
)

$AppName = "PadSync Hub"
$Version = "1.4.0"
$InstallDir = Join-Path $env:LOCALAPPDATA "Programs\PadSync"
$StartMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\PadSync Hub"
$DesktopShortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "PadSync Hub.lnk"
$UninstallRegKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PadSyncHub"
$RunRegKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"

if ($Uninstall) {
    Write-Host "Uninstalling $AppName..." -ForegroundColor Yellow
    Get-Process -Name "PadSync" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    Remove-Item $DesktopShortcut -Force -ErrorAction SilentlyContinue
    Remove-Item $StartMenuDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $UninstallRegKey -Recurse -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $RunRegKey -Name "PadSyncHub" -ErrorAction SilentlyContinue
    if (Test-Path $InstallDir) {
        Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host "$AppName has been uninstalled cleanly." -ForegroundColor Green
    Read-Host "Press Enter to exit"
    exit 0
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Installing $AppName v$Version" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

$SourceDir = $PSScriptRoot
if (-not (Test-Path (Join-Path $SourceDir "PadSync.exe"))) {
    $fallback = Join-Path $PSScriptRoot "..\dist\PadSync-Portable"
    if (Test-Path (Join-Path $fallback "PadSync.exe")) { $SourceDir = (Resolve-Path $fallback).Path }
}

if (-not (Test-Path (Join-Path $SourceDir "PadSync.exe"))) {
    Write-Host "ERROR: PadSync.exe not found in $SourceDir" -ForegroundColor Red
    Read-Host "Press Enter to exit"
    exit 1
}

# Stop running instance before overwriting
Get-Process -Name "PadSync" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

Write-Host "[1/4] Copying PadSync files to $InstallDir ..." -ForegroundColor Yellow
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
Copy-Item -Path (Join-Path $SourceDir "*") -Destination $InstallDir -Recurse -Force

$ExePath = Join-Path $InstallDir "PadSync.exe"
$IconPath = Join-Path $InstallDir "padsync.ico"
$UninstScript = Join-Path $InstallDir "Install-PadSync.ps1"

Write-Host "[2/4] Creating Desktop & Start Menu shortcuts..." -ForegroundColor Yellow
$wsh = New-Object -ComObject WScript.Shell
New-Item -ItemType Directory -Path $StartMenuDir -Force | Out-Null

foreach ($lnkPath in @($DesktopShortcut, (Join-Path $StartMenuDir "PadSync Hub.lnk"))) {
    $sc = $wsh.CreateShortcut($lnkPath)
    $sc.TargetPath = $ExePath
    $sc.WorkingDirectory = $InstallDir
    if (Test-Path $IconPath) { $sc.IconLocation = $IconPath }
    $sc.Description = "PadSync Hub — PS4 Bluetooth Auto-Repair & Mobile Gamepad Engine"
    $sc.Save()
}

Write-Host "[3/4] Registering in Windows Installed Apps..." -ForegroundColor Yellow
New-Item -Path $UninstallRegKey -Force | Out-Null
Set-ItemProperty -Path $UninstallRegKey -Name "DisplayName" -Value $AppName
Set-ItemProperty -Path $UninstallRegKey -Name "DisplayVersion" -Value $Version
Set-ItemProperty -Path $UninstallRegKey -Name "Publisher" -Value "PadSync Open-Source"
Set-ItemProperty -Path $UninstallRegKey -Name "DisplayIcon" -Value $ExePath
Set-ItemProperty -Path $UninstallRegKey -Name "InstallLocation" -Value $InstallDir
Set-ItemProperty -Path $UninstallRegKey -Name "UninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$UninstScript`" -Uninstall"

$autoStart = Read-Host "Start PadSync Hub silently in System Tray when Windows boots? (Y/N) [N]"
if ($autoStart -match "^[Yy]") {
    Set-ItemProperty -Path $RunRegKey -Name "PadSyncHub" -Value "`"$ExePath`" --tray"
    Write-Host "  - Added to Windows Startup (--tray ultra-light mode)." -ForegroundColor Green
}

Write-Host "[4/4] Applying Windows USB/Bluetooth Low-Latency & Firewall rules (Admin UAC)..." -ForegroundColor Yellow
$fixScript = Join-Path $InstallDir "Fix-Bluetooth-Power.ps1"
if (Test-Path $fixScript) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$fixScript`"" -Wait
}

Write-Host ""
Write-Host "Installed successfully! Launching PadSync Hub..." -ForegroundColor Green
Start-Process -FilePath $ExePath -WorkingDirectory $InstallDir
