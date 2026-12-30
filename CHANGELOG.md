# Changelog

All notable changes to **IridisPad** are documented here.

## [1.6.0] — PS5 DualSense Support, iOS Safari Polish & Free Online Gamepad Tester
- **PS5 DualSense & DualSense Edge Support**: Native USB (`0x02`) & Bluetooth (`0x31` with CRC-32) lightbar RGB, Player Indicator LEDs (1–4), battery `%` reporting, USB Feature Report `0x09` hardware MAC extraction + deduplication, Scan & Pair, and 1-click wireless Power Off.
- **First-Class iOS / iPhone Safari Polish**: Auto WebAudio micro-click tactile fallback where iOS Safari blocks `navigator.vibrate`, clean iPhone Add-to-Home-Screen fullscreen guide, and no stuck fullscreen overlay on Safari.
- **Couch-Party Share Loop**: Subtle non-intrusive share footer on the mobile connect screen (hidden during gameplay).
- **Standalone Online Gamepad Tester**: Free browser Stick-Drift, Circularity Error `%`, Polling Rate (`Hz`), Trigger & Vibration diagnostic live at https://josephvibhu.github.io/iridispad/gamepad-tester.html.
- **Package Managers**: Official Scoop bucket (`scoop bucket add iridispad https://github.com/josephvibhu/scoop-iridispad && scoop install iridispad/iridispad`) and `winget` manifest submission.

## [1.5.2] — Explicit Scan Mode, Win11 HID Binder, MAC Gamer-Tags & Wireless Power Off
- **Explicit Scan Mode Only**: Removed always-on background Bluetooth auto-pairing so new controllers can *only* pair when you click **Start Scan & Pair PS4** (cancelable anytime with **Stop Scan**).
- **Windows 11 HID Driver Binder**: Fixes the Windows 11 `(Ghost Connected)` pairing stub by binding `HumanInterfaceDeviceServiceClass_UUID` on the real local Bluetooth radio handle (`hRadio` + `BluetoothGetDeviceInfo` + `DISABLE → ENABLE` kick when needed).
- **1-Click Wireless PS4 Power Off**: Added per-controller **Power Off** and **Power Off All Wireless** buttons using native `IOCTL_BTH_DISCONNECT_DEVICE` (`0x41000C`) — powers off PS4 controllers in `<0.5s` without unpairing.
- **Persistent MAC → Unique Gamer-Tag Usernames + USB/BT Deduplication**: Reads hardware Bluetooth MAC over both Bluetooth and Wired USB (Feature Report `0x12` & `0x81`), assigns memorable deterministic gamer-tags (e.g. `ShadowRaptor`, `MagmaBison`), and collapses simultaneous USB + Bluetooth connections of the same physical controller into a single slot.
- **Zero BT Lightbar Timeouts & Reliable Wireless Battery `%`**: Sends exact 78-byte BT Report `0x11` via `HidD_SetOutputReport`, wakes full BT mode with Feature Report `0x05`, and retries post-handshake battery reads automatically.

## [1.5.1] — New Official Iris-Wheel Logo, Banner & SEO/AEO Website
- **New Official Brand Identity**: Updated Windows `.ico` (16–256px), Desktop App/Tray icon, Android/iOS PWA icons (`192×192`, `512×512`, `favicon.png`), dashboard 8-color Iris accent bar, GitHub hero banner (Sora typography), and `1200×630` OpenGraph card.
- **Official Landing Page**: Live at https://josephvibhu.github.io/iridispad/ with QR-first mobile gamepad showcase, comparison matrix, FAQ, Schema.org JSON-LD, and `llms.txt`.

## [1.5.0] — Official Rebrand to IridisPad & Custom Brand Identity
- **New Name & Identity — IridisPad**: Named after *Iris* (Greek goddess of the rainbow and swift messenger of Olympus), uniting calibrated PS4 RGB lightbars and lightning-fast wireless controller relaying.
- **Custom Prismatic Winged Emblem & Icons**: New multi-resolution Windows `.ico` (16–256px), Android/iOS PWA icons (`192×192`, `512×512`, `favicon.png`), prismatic Iris topbar accent in the dashboard, and vector GitHub hero banner.
- **Seamless Upgrade Path**: Automatically migrates saved configuration from legacy `%LOCALAPPDATA%\PadSync\config.json` into `%LOCALAPPDATA%\IridisPad\config.json` on first launch.
- **Updated Installers & Releases**: `IridisPad-Setup-v1.5.0-win-x64.exe` and `IridisPad-Portable-win-x64.zip`.

## [1.4.0] — Ultra-Light Runtime & Smart Windows Notifications
- **Workstation GC + `CreateSlimBuilder` + `SustainedLowLatency` Game Mode**: Cuts idle private RAM by 39% (`44.6 MB → 27.1 MB`) and active threads by 30% (`36 → 25`).
- **Full WebView2 Unload in Tray & `--tray` Startup Flag**: Closing to tray disposes Chromium processes completely (`~29.4 MB` total private RAM, `0%` GPU while gaming).
- **Zero-Allocation Win32 `CreateToolhelp32Snapshot` Game Scanner**: `<0.2ms` native EA FC 26 process detection.
- **Decoupled `/api/qr.svg` & Immutable Asset Caching**: Shrinks live `/api/state` & WebSocket pushes by **74%** (`19.8 KB → 5.1 KB`).
- **Bidirectional WebRTC UDP Rumble Return + Mobile Idle Dedupe**: Game rumble returns directly over unordered UDP.
- **Useful-Only Windows Notifications** (Focus Assist friendly, toggleable): PS4 auto-pair ready, low battery (`≤ 15%`), mobile join/mid-game drop, and BT congestion auto-fix.

## [1.3.0] — Upgraded Mobile Haptics, 1-Click ADB & Live Telemetry
- Dual-Motor PWM & tactile mobile haptic engine + 4 strength tiers + test showcase.
- 1-Click Official Google ADB Downloader (`~1ms` Wired USB Phone Mode).
- Live latency/jitter sparkline, Bluetooth Health monitor, and audio chimes + PS4 pair haptic confirmation.

## [1.2.0] — Dual-Mode Fast-Blink Auto-Pair, WebRTC UDP & Anti-Lag
- Continuous WinRT fast-blink (`SHARE + PS`) auto-pairing + zombie BT cleanup, WebRTC UDP DataChannel, sticky slot memory, and calibrated Sony DS4 lightbars + battery curve.

## [1.0.0] — Initial Release
- Native Windows `.NET 8` + WebView2 desktop hub, shared non-exclusive DS4 HID lightbars, ViGEmBus virtual controllers, fullscreen mobile PWA, and 4P Football Test Arena.
