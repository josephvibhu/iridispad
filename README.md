<p align="center">
  <img src="docs/assets/iridispad-banner.svg" alt="IridisPad — Ultra-Light PS4 Bluetooth Auto-Repair, Lightbar Sync & UDP Mobile Gamepad" width="100%" />
</p>

<p align="center">
  <a href="https://github.com/josephvibhu/iridispad/releases/latest"><img src="https://img.shields.io/github/v/release/josephvibhu/iridispad?style=flat-square&color=0EA5E9" alt="Latest Release" /></a>
  <a href="https://github.com/josephvibhu/iridispad/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/josephvibhu/iridispad/ci.yml?style=flat-square&label=Windows%20CI" alt="CI Status" /></a>
  <img src="https://img.shields.io/badge/Windows-10%2F11%20x64-0078D6?style=flat-square&logo=windows" alt="Windows x64" />
  <img src="https://img.shields.io/badge/.NET-8.0%20ReadyToRun-512BD4?style=flat-square&logo=dotnet" alt=".NET 8" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-22C55E?style=flat-square" alt="MIT License" /></a>
</p>

> **Named after *Iris*** — Greek goddess of the **rainbow** (calibrated PS4 RGB lightbars) and **swift messenger of Olympus** (1ms USB / WebRTC UDP wireless relay).

**IridisPad** is an ultra-light Windows PC controller hub built for **EA Sports FC 26**, **Steam**, **Epic Games**, and **local couch multiplayer** — combining **zero-settings PS4 Bluetooth auto-repair**, **calibrated PS4 lightbar sync**, and **zero-install fullscreen mobile gamepads** in a native app that drops to **~29 MB RAM & 0% GPU** while you play.

---

## Download (Ready to Run)

Grab the latest build from the **[Releases](https://github.com/josephvibhu/iridispad/releases/latest)** page:

| Package | Best For | What's Inside |
|---|---|---|
| **`IridisPad-Setup-v1.5.0-win-x64.exe`** | Most users | Full Windows installer with Desktop/Start Menu shortcuts, optional `--tray` startup, Bluetooth/Firewall setup & clean uninstall |
| **`IridisPad-Portable-win-x64.zip`** | USB stick / gaming PCs | Self-contained portable folder (no `.NET` runtime needed) + 1-click `Install-IridisPad-To-PC.bat` |

> **Prerequisite:** Install **[ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)** once on your PC if you plan to use mobile phones as virtual Xbox 360 / DualShock 4 controllers. *(If you already use DS4Windows or PC Remote, you likely already have it.)*

---

## Why IridisPad?

### 1. Fixes PS4 & 3rd-Party Controller Bluetooth Forever
- **Slow-blink reconnect (`PS` button)** & **Fast-blink pairing (`SHARE + PS`)** both work **automatically** — no more opening Windows Bluetooth Settings to forget broken `"Wireless Controller"` zombie records.
- **Sticky Player Slots** prevent wireless P1↔P2 swaps mid-match.
- **Anti-Lag Bluetooth Polling**: Runs at `4ms (250Hz)` for 1–2 wireless PS4s and automatically throttles to `8ms (125Hz)` when 3–4 PS4s share one Bluetooth radio to eliminate wireless stutter.
- **Native Stock PS4 Passthrough**: Uses shared non-exclusive HID (no HidHide, no EA AntiCheat conflict). Works cleanly with **EA FC 26 on Steam (Steam Input OFF)**.

### 2. Zero-Install Fullscreen Mobile Gamepad (Android & iOS)
- **Scan QR → Play**: Opens as a true fullscreen landscape PWA (symmetrical big-button Xbox or PlayStation layout) with **zero APK sideloading**.
- **Auto-Slot Detection & FC 26 Pre-Plug**: Reserves persistent virtual slots before FC 26 launches and spawns phones straight into the next open slot (`P1` Blue → `P2` Red → `P3` Green → `P4` Pink).
- **Bidirectional WebRTC Unordered UDP**: Eliminates TCP head-of-line Wi-Fi stutter for both inputs *and* game rumble return.
- **Dual-Motor PWM & Tactile Haptics**: Distinct trigger/bumper/face feel, analog outer-rim boundary ticks, continuous 64ms dual-motor PWM game rumble synthesis, and 4 strength levels (`Light` / `Medium` / `Strong` / `Max`).
- **1-Click `~1ms` Wired USB Phone Mode**: Click **Download Official ADB** inside the dashboard to fetch Google's official `adb.exe` automatically and tunnel over USB (`adb reverse tcp:7777 tcp:7777`).

### 3. Calibrated PS4 Lightbars, Live Telemetry & Useful-Only Alerts
- Gamma-calibrated Sony RGB lightbars (`P1` Blue, `P2` Pure Red, `P3` Green, `P4` Pink) with automatic assignment + per-slot manual override, synced live to mobile pads.
- **Live Latency / Jitter Sparkline & Bluetooth Health Monitor** in both the Dashboard and the built-in **4-Player Football Test Arena** (`/arena.html`).
- **Audio Chimes & Useful-Only Windows Notifications** (Focus Assist friendly): Notifies *only* when a PS4 auto-pairs, battery drops `≤ 15%`, a mobile pad joins/drops mid-game, or Bluetooth congestion auto-throttling activates.

---

## Ultra-Light Performance Benchmarks

| Mode | Private RAM | Active Threads | GPU Usage |
|---|---|---|---|
| **Running in System Tray during FC 26** (`X` to tray or `--tray`) | **~29 MB** | **27** | **0%** (WebView2 unloaded) |
| **Headless Server (`--headless`)** | **~27 MB** | **25** | **0%** |

- **Workstation GC + `SustainedLowLatency`** during Game Mode prevents Gen2 GC stutters mid-match.
- **Zero-Allocation Win32 `CreateToolhelp32Snapshot`** detects EA FC 26 launch in `<0.2ms` and auto-engages Zero-Lag Game Mode (freezes background HID/BT polling).
- **Live Dashboard Payload**: `~5 KB` per update (QR SVG served separately via `/api/qr.svg` with immutable caching on `/assets/*`).

---

## Quick Start (End Users)

1. Download **`IridisPad-Setup-v1.5.0-win-x64.exe`** (or unzip **`IridisPad-Portable-win-x64.zip`**) from **[Releases](https://github.com/josephvibhu/iridispad/releases/latest)**.
2. Run **`IridisPad.exe`** *(or double-click `Install-IridisPad-To-PC.bat` inside the portable ZIP to install shortcuts & apply Windows Bluetooth power/firewall rules)*.
3. Hold **`SHARE + PS`** on any PS4 controller to auto-pair, or scan the QR code on your phone (same Wi-Fi).
4. Close the window (`X`) before launching EA FC 26 — IridisPad unloads the UI into the System Tray (`~29 MB RAM / 0% GPU`) while keeping every controller live!

### Optional CLI Flags
- `IridisPad.exe --tray` — Starts silently in the System Tray with 0 Chromium processes until opened.
- `IridisPad.exe --headless` — Runs the HTTP/WebSocket/WebRTC hub without any desktop window.

---

## Build From Source (Developers)

**Requirements:** Windows 10/11 x64, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), [Node.js 20+](https://nodejs.org/).

```powershell
# 1. Build frontend (Dashboard, Mobile PWA & 4P Test Arena)
cd src/PadSync.Web
npm ci
npm run build

# 2. Run locally
cd ../..
dotnet run --project src/PadSync.Hub/PadSync.Hub.csproj -c Release

# 3. Build self-contained portable folder + ZIP (+ IridisPad-Setup.exe if Inno Setup 6 is installed)
.\Build-Portable.bat
```

### Creating a New GitHub Release
Tagging and pushing any `v*` tag triggers [`.github/workflows/release.yml`](.github/workflows/release.yml), which automatically builds and attaches both `IridisPad-Portable-win-x64.zip` and `IridisPad-Setup-vX.Y.Z-win-x64.exe` to the GitHub Release:

```bash
git tag v1.5.0
git push origin v1.5.0
```

---

## Open-Source Stack & Credits
- **[Nefarius.ViGEm.Client](https://github.com/nefarius/ViGEm.NET)** & **[ViGEmBus](https://github.com/nefarius/ViGEmBus)** — Virtual Xbox 360 & DualShock 4 kernel emulation
- **[HidSharp](https://www.zer7.com/software/hidsharp)** — Shared-access USB/Bluetooth DualShock 4 HID lightbars & battery telemetry
- **[32feet.NET (`InTheHand.Net.Bluetooth`)](https://github.com/inthehand/32feet)** + WinRT/Win32 Bluetooth APIs — Dual-mode PS4 pairing & ghost-record cleanup
- **[SIPSorcery](https://github.com/sipsorcery-org/sipsorcery)** — Pure-LAN bidirectional WebRTC unordered UDP DataChannel
- **[QRCoder](https://github.com/codebude/QRCoder)** — Local LAN SVG QR code generation
- **ASP.NET Core 8 Minimal API + React 18 + Vite + TypeScript + Edge WebView2**

## License
Released under the [MIT License](LICENSE).
