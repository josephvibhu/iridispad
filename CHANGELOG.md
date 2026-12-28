# Changelog

All notable changes to **IridisPad** are documented here.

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
