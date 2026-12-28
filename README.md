<p align="center">
  <a href="https://josephvibhu.github.io/iridispad/">
    <img src="docs/assets/iridispad-banner.svg" alt="IridisPad — Turn Any Phone Into a Zero-Lag PC Gamepad via QR Code" width="100%" />
  </a>
</p>

<p align="center">
  <a href="https://josephvibhu.github.io/iridispad/"><img src="https://img.shields.io/badge/Website-josephvibhu.github.io%2Firidispad-00E600?style=flat-square" alt="Website" /></a>
  <a href="https://github.com/josephvibhu/iridispad/releases/latest"><img src="https://img.shields.io/github/v/release/josephvibhu/iridispad?style=flat-square&color=0EA5E9" alt="Latest Release" /></a>
  <a href="https://github.com/josephvibhu/iridispad/releases"><img src="https://img.shields.io/github/downloads/josephvibhu/iridispad/total?style=flat-square&color=A855F7" alt="Downloads" /></a>
  <a href="https://github.com/josephvibhu/iridispad/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/josephvibhu/iridispad/ci.yml?style=flat-square&label=Windows%20CI" alt="CI Status" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-22C55E?style=flat-square" alt="MIT License" /></a>
</p>

<h2 align="center">Scan a QR Code → Turn Any Phone Into a Zero-Lag PC Gamepad</h2>

<p align="center">
  <strong>Zero phone app install. Zero ads. 100% Free &amp; Open Source.</strong><br />
  Free open-source alternative to Monect PC Remote &amp; DroidJoy — built with <strong>WebRTC UDP</strong>, <strong>~1ms USB ADB mode</strong>, <strong>dual-motor PWM haptics</strong>, <strong>automatic player slots alongside PS4 controllers</strong>, and <strong>automatic Windows PS4 Bluetooth repair</strong>.
</p>

<p align="center">
  <a href="https://github.com/josephvibhu/iridispad/releases/download/v1.5.0/IridisPad-Setup-v1.5.0-win-x64.exe"><strong>⬇ Download Windows Installer (61.8 MB)</strong></a>
  &nbsp;•&nbsp;
  <a href="https://github.com/josephvibhu/iridispad/releases/download/v1.5.0/IridisPad-Portable-win-x64.zip"><strong>⬇ Portable ZIP (88.1 MB)</strong></a>
  &nbsp;•&nbsp;
  <a href="https://josephvibhu.github.io/iridispad/"><strong>🌐 Landing Page &amp; FAQ</strong></a>
  &nbsp;•&nbsp;
  <a href="https://github.com/josephvibhu/iridispad/discussions"><strong>💬 Share Feedback</strong></a>
</p>

---

## Hero Feature: Instant QR-Code Mobile Gamepad (No APK / No App Store)

Need an extra controller for **EA Sports FC 26**, **Steam**, **Epic Games**, or **4-player couch co-op**? Don't make your friends install ad-filled phone apps or manually configure controller slots:

1. **Open `IridisPad.exe`** on Windows — it shows a local Wi-Fi QR code with a 6-digit PIN.
2. **Scan the QR code** with any Android or iPhone camera.
3. **Play immediately in fullscreen landscape** — big symmetrical Xbox 360 (`A B X Y / LT RT`) or PlayStation (`✕ ○ □ △ / L2 R2`) layout, live glowing player lightbar, and zero browser bars.

### Why It Feels Faster Than Typical Mobile Gamepad Apps
- **Bidirectional WebRTC Unordered UDP**: Eliminates Wi-Fi TCP head-of-line blocking for *both* inputs and game rumble return.
- **1-Click `~1ms` Wired USB Phone Mode**: Click **Download Official ADB** inside IridisPad to fetch Google's `adb.exe` automatically and tunnel over USB (`adb reverse tcp:7777 tcp:7777`) — sub-millisecond wired input with zero APK.
- **Zero-Config Auto-Slot Detection**: Already have 2 PS4 controllers connected (`P1` Blue, `P2` Red)? Scanning a phone automatically assigns **`P3` Green** and **`P4` Pink** (with persistent pre-plugged slots for EA FC 26 so reconnects never drop slots).
- **Dual-Motor PWM & Tactile Haptics**: Synthesizes real game `smallMotor` + `largeMotor` rumble on a 64ms PWM loop, plus distinct trigger/bumper/face envelopes and analog outer-rim ticks (`Light` / `Medium` / `Strong` / `Max`).

---

## IridisPad vs. PC Remote, DroidJoy & DS4Windows

| Feature | **IridisPad** | Monect PC Remote | DroidJoy | DS4Windows |
|---|:---:|:---:|:---:|:---:|
| **Zero Phone App Install (Scan QR → Browser PWA)** | ✅ Android & iOS | ❌ App required | ❌ App required | ❌ N/A |
| **100% Free, Ad-Free & Open Source (MIT)** | ✅ Yes | ❌ Ads / VIP | ❌ Paid Pro | ✅ Yes |
| **Auto-Slots Phones After Physical PS4/Xbox Pads** | ✅ Automatic | ❌ Manual | ❌ Manual | ❌ N/A |
| **WebRTC Unordered UDP + 1-Click ~1ms USB ADB** | ✅ Built-in | Wi-Fi / USB | Wi-Fi / BT | ❌ N/A |
| **PS4 Bluetooth Zombie Auto-Repair + Fast-Blink Pair** | ✅ Built-in | ❌ No | ❌ No | ❌ Manual BT |
| **EA FC 26 / EA AntiCheat Friendly (No HidHide)** | ✅ Native HID + Pre-Plug | Virtual X360 | Virtual X360 | Often needs HidHide |
| **Gaming-Time Footprint (System Tray)** | **~29 MB / 0% GPU** | Higher | Medium | Medium |

---

## Bonus Superpowers Built In

### Automatic Dual-Mode PS4 & 3rd-Party Bluetooth Fix
- Automatically heals **slow-blinking (`PS` button)** reconnects and auto-pairs **fast-blinking (`SHARE + PS`)** PS4 controllers while purging Windows ghost *"Wireless Controller"* zombie records — **never open Windows Bluetooth Settings again**.
- **Anti-Lag BT Polling**: Automatically uses `4ms (250Hz)` for 1–2 wireless PS4s and throttles to `8ms (125Hz)` when 3–4 PS4s share one Bluetooth radio.
- **Sticky Player Slots & Calibrated PS4 Lightbars**: Gamma-calibrated Sony RGB (`P1` Blue, `P2` Pure Red, `P3` Green, `P4` Pink) synced across physical PS4 pads and phones — prevents mid-match wireless P1↔P2 swaps.

### Ultra-Light Gaming Runtime (~29 MB RAM / 0% GPU)
- Closing to tray (`X`) **completely unloads WebView2 Chromium** (reclaiming ~150 MB RAM & 0% GPU).
- Zero-allocation Win32 `CreateToolhelp32Snapshot` auto-detects EA FC 26 launch, freezes background BT/HID polling, and switches .NET GC to `SustainedLowLatency`.
- **Live Latency / Jitter Sparkline**, **Bluetooth Health Monitor**, **4-Player Football Test Arena** (`/arena.html`), **Audio Chimes**, and **Useful-Only Windows Notifications** (pair ready, low battery `≤ 15%`, mobile join/drop, BT congestion).

---

## Quick Start

> **Prerequisite:** Install **[ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)** once on Windows to enable virtual Xbox 360 / DualShock 4 mobile controllers. *(Already installed if you've used DS4Windows or PC Remote.)*

1. Download **[`IridisPad-Setup-v1.5.0-win-x64.exe`](https://github.com/josephvibhu/iridispad/releases/download/v1.5.0/IridisPad-Setup-v1.5.0-win-x64.exe)** (or unzip **[`IridisPad-Portable-win-x64.zip`](https://github.com/josephvibhu/iridispad/releases/download/v1.5.0/IridisPad-Portable-win-x64.zip)**).
2. Run **`IridisPad.exe`** (optional CLI flags: `--tray` for silent 0%-GPU boot, `--headless` for server-only mode).
3. **Scan the QR code** on your phone (same Wi-Fi) — or hold `SHARE + PS` on any PS4 controller to auto-pair.
4. Close the window (`X`) into the System Tray before launching your game.

---

## Feedback, Bug Reports & Setup Reports Welcome!
Trying IridisPad on your PC? We'd love to hear how it performs with your setup:
- 💬 **[Share your setup, phone ping & ideas in Discussions](https://github.com/josephvibhu/iridispad/discussions)**
- 🐛 **[Report a bug or controller compatibility issue](https://github.com/josephvibhu/iridispad/issues/new/choose)**

---

## Build From Source (Developers)

Requires Windows 10/11 x64, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), and [Node.js 20+](https://nodejs.org/).

```powershell
cd src/PadSync.Web && npm ci && npm run build
cd ../..
dotnet run --project src/PadSync.Hub/PadSync.Hub.csproj -c Release
# Or build full portable ZIP + Inno Setup installer:
.\Build-Portable.bat
```

## Open-Source Credits & License
Powered by **[Nefarius.ViGEm.Client](https://github.com/nefarius/ViGEm.NET)**, **[ViGEmBus](https://github.com/nefarius/ViGEmBus)**, **[HidSharp](https://www.zer7.com/software/hidsharp)**, **[32feet.NET](https://github.com/inthehand/32feet)**, **[SIPSorcery](https://github.com/sipsorcery-org/sipsorcery)**, and **[QRCoder](https://github.com/codebude/QRCoder)**.
Named after **Iris**, Greek goddess of the rainbow & swift messenger. Released under the **[MIT License](LICENSE)**.
