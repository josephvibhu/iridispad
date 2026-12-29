<#
.SYNOPSIS
    1-Click Native Windows Installer for IridisPad (no Inno Setup required on target PC).
    Installs IridisPad into %LOCALAPPDATA%\Programs\IridisPad, creates Start Menu & Desktop shortcuts,
    registers Windows Apps & Features uninstaller, and optionally configures --tray Windows startup & firewall.
#>
param(
    [switch]$Uninstall
)

$AppName = "IridisPad"
$Version = "1.5.2"
$InstallDir = Join-Path $env:LOCALAPPDATA "Programs\IridisPad"
$StartMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\IridisPad"
$DesktopShortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "IridisPad.lnk"
$UninstallRegKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\IridisPad"
$RunRegKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"

if ($Uninstall) {
    Write-Host "Uninstalling $AppName..." -ForegroundColor Yellow
    Get-Process -Name "IridisPad" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    Remove-Item $DesktopShortcut -Force -ErrorAction SilentlyContinue
    Remove-Item $StartMenuDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $UninstallRegKey -Recurse -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $RunRegKey -Name "IridisPad" -ErrorAction SilentlyContinue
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
if (-not (Test-Path (Join-Path $SourceDir "IridisPad.exe"))) {
    $fallback = Join-Path $PSScriptRoot "..\dist\IridisPad-Portable"
    if (Test-Path (Join-Path $fallback "IridisPad.exe")) { $SourceDir = (Resolve-Path $fallback).Path }
}

if (-not (Test-Path (Join-Path $SourceDir "IridisPad.exe"))) {
    Write-Host "ERROR: IridisPad.exe not found in $SourceDir" -ForegroundColor Red
    Read-Host "Press Enter to exit"
    exit 1
}

# Stop any running instance (including legacy PadSync if upgrading)
Get-Process -Name "IridisPad","PadSync" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

Write-Host "[1/4] Copying IridisPad files to $InstallDir ..." -ForegroundColor Yellow
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
Copy-Item -Path (Join-Path $SourceDir "*") -Destination $InstallDir -Recurse -Force

$ExePath = Join-Path $InstallDir "IridisPad.exe"
$IconPath = Join-Path $InstallDir "iridispad.ico"
$UninstScript = Join-Path $InstallDir "Install-IridisPad.ps1"

Write-Host "[2/4] Creating Desktop & Start Menu shortcuts..." -ForegroundColor Yellow
$wsh = New-Object -ComObject WScript.Shell
New-Item -ItemType Directory -Path $StartMenuDir -Force | Out-Null

foreach ($lnkPath in @($DesktopShortcut, (Join-Path $StartMenuDir "IridisPad.lnk"))) {
    $sc = $wsh.CreateShortcut($lnkPath)
    $sc.TargetPath = $ExePath
    $sc.WorkingDirectory = $InstallDir
    if (Test-Path $IconPath) { $sc.IconLocation = $IconPath }
    $sc.Description = "IridisPad — PS4 Bluetooth Auto-Repair, Lightbar Sync & UDP Mobile Gamepad"
    $sc.Save()
}

Write-Host "[3/4] Registering in Windows Installed Apps..." -ForegroundColor Yellow
New-Item -Path $UninstallRegKey -Force | Out-Null
Set-ItemProperty -Path $UninstallRegKey -Name "DisplayName" -Value $AppName
Set-ItemProperty -Path $UninstallRegKey -Name "DisplayVersion" -Value $Version
Set-ItemProperty -Path $UninstallRegKey -Name "Publisher" -Value "IridisPad Open-Source"
Set-ItemProperty -Path $UninstallRegKey -Name "DisplayIcon" -Value $ExePath
Set-ItemProperty -Path $UninstallRegKey -Name "InstallLocation" -Value $InstallDir
Set-ItemProperty -Path $UninstallRegKey -Name "UninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$UninstScript`" -Uninstall"

$autoStart = Read-Host "Start IridisPad silently in System Tray when Windows boots? (Y/N) [N]"
if ($autoStart -match "^[Yy]") {
    Set-ItemProperty -Path $RunRegKey -Name "IridisPad" -Value "`"$ExePath`" --tray"
    Write-Host "  - Added to Windows Startup (--tray ultra-light mode)." -ForegroundColor Green
}

Write-Host "[4/4] Applying Windows USB/Bluetooth Low-Latency & Firewall rules (Admin UAC)..." -ForegroundColor Yellow
$fixScript = Join-Path $InstallDir "Fix-Bluetooth-Power.ps1"
if (Test-Path $fixScript) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$fixScript`"" -Wait
}

Write-Host ""
Write-Host "Installed successfully! Launching IridisPad..." -ForegroundColor Green
Start-Process -FilePath $ExePath -WorkingDirectory $InstallDir
