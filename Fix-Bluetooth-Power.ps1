#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Deep Windows Bluetooth, USB Selective Suspend, HID Idle & Firewall Low-Latency Optimizer
    for PS4 controllers and PadSync Hub (TCP 7777 + WebRTC UDP LAN).
#>

Write-Host "=== PadSync: Deep Windows PS4 Bluetooth & USB Low-Latency Fix ===" -ForegroundColor Cyan

# 1. Disable USB Selective Suspend & USBXHCI / HidUsb Idle Timeouts in Registry (stops 20ms+ BT/USB micro-stutters!)
Write-Host "[1/5] Disabling Windows USB Selective Suspend & USBXHCI/HidUsb idle sleep..." -ForegroundColor Yellow
$regTweaks = @(
    @{ Path = "HKLM:\SYSTEM\CurrentControlSet\Services\USB"; Name = "DisableSelectiveSuspend"; Val = 1 },
    @{ Path = "HKLM:\SYSTEM\CurrentControlSet\Services\USBXHCI\Parameters"; Name = "IdleInterval"; Val = 0 },
    @{ Path = "HKLM:\SYSTEM\CurrentControlSet\Services\USBXHCI\Parameters"; Name = "IdleTimeout"; Val = 0 },
    @{ Path = "HKLM:\SYSTEM\CurrentControlSet\Services\HidUsb\Parameters"; Name = "IdleUsbSelectiveSuspendTimeout"; Val = 0 }
)
foreach ($t in $regTweaks) {
    try {
        if (-not (Test-Path $t.Path)) { New-Item -Path $t.Path -Force | Out-Null }
        Set-ItemProperty -Path $t.Path -Name $t.Name -Value $t.Val -Type DWord -ErrorAction SilentlyContinue
        Write-Host "  - Applied $($t.Path)\$($t.Name) = $($t.Val)" -ForegroundColor Green
    } catch {}
}

# 2. Disable Selective Suspend on all Bluetooth PnP adapters
Write-Host "[2/5] Disabling power saving on Bluetooth adapters..." -ForegroundColor Yellow
$btDevices = Get-PnpDevice -Class Bluetooth -Status OK -ErrorAction SilentlyContinue
foreach ($dev in $btDevices) {
    $regPath = "HKLM:\SYSTEM\CurrentControlSet\Enum\$($dev.InstanceId)\Device Parameters"
    if (Test-Path $regPath) {
        try {
            Set-ItemProperty -Path $regPath -Name "DeviceSelectiveSuspended" -Value 0 -Type DWord -ErrorAction SilentlyContinue
            Set-ItemProperty -Path $regPath -Name "SelectiveSuspendEnabled" -Value 0 -Type DWord -ErrorAction SilentlyContinue
            Write-Host "  - Disabled selective suspend for: $($dev.FriendlyName)" -ForegroundColor Green
        } catch {}
    }
}

# 3. Disable Device Manager "Allow the computer to turn off this device" for Bluetooth & USB Root Hubs
Write-Host "[3/5] Disabling WMI power-off on Bluetooth & USB hubs..." -ForegroundColor Yellow
try {
    $powerDevices = Get-CimInstance -Namespace root\wmi -ClassName MSPower_DeviceEnable -ErrorAction SilentlyContinue
    foreach ($p in $powerDevices) {
        if ($p.InstanceName -match "BTH|Bluetooth|USB\\ROOT_HUB|USB\\VID_") {
            $p.Enable = $false
            Set-CimInstance -InputObject $p -ErrorAction SilentlyContinue
        }
    }
    Write-Host "  - Updated WMI power flags for Bluetooth & USB hubs." -ForegroundColor Green
} catch {
    Write-Host "  - Skipped WMI power flags (unsupported on this controller)." -ForegroundColor DarkGray
}

# 4. Disable USB Selective Suspend in active Windows Power Plan
Write-Host "[4/5] Disabling USB Selective Suspend in active Windows Power Plan..." -ForegroundColor Yellow
try {
    # Subgroup: USB settings (2a737441-1930-4402-8d77-b2bebba308a3), Setting: USB selective suspend (48e6b7a6-50f5-4782-a5d4-53bb8f07e226) -> 0 (Disabled)
    powercfg /SETACVALUEINDEX SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0 | Out-Null
    powercfg /SETDCVALUEINDEX SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0 | Out-Null
    powercfg /SETACTIVE SCHEME_CURRENT | Out-Null
    Write-Host "  - Power plan USB selective suspend disabled." -ForegroundColor Green
} catch {}

# 5. Open Windows Firewall for PadSync Hub (TCP 7777 + WebRTC UDP LAN for PadSync.exe)
Write-Host "[5/5] Adding Windows Firewall rules for PadSync Hub (TCP 7777 + WebRTC UDP, Private LAN)..." -ForegroundColor Yellow
$tcpRule = "PadSync Hub (LAN Mobile Controllers TCP)"
Remove-NetFirewallRule -DisplayName $tcpRule -ErrorAction SilentlyContinue
New-NetFirewallRule `
    -DisplayName $tcpRule `
    -Direction Inbound `
    -Protocol TCP `
    -LocalPort 7777 `
    -Action Allow `
    -Profile Private | Out-Null

$exePath = Join-Path $PSScriptRoot "PadSync.exe"
if (Test-Path $exePath) {
    $udpRule = "PadSync Hub (LAN WebRTC UDP)"
    Remove-NetFirewallRule -DisplayName $udpRule -ErrorAction SilentlyContinue
    New-NetFirewallRule `
        -DisplayName $udpRule `
        -Direction Inbound `
        -Program $exePath `
        -Protocol UDP `
        -Action Allow `
        -Profile Private | Out-Null
    Write-Host "  - Allowed WebRTC UDP LAN for $exePath" -ForegroundColor Green
}

Write-Host ""
Write-Host "ALL DONE! Restart your PC once for USBXHCI/HidUsb registry tweaks to take full effect." -ForegroundColor Green
Read-Host "Press Enter to exit"
