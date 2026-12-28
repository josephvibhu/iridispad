# Changelog

All notable changes to **PadSync Hub** are documented here.

## [1.4.0] — Ultra-Light Runtime & Smart Windows Notifications
### Performance & Footprint
- **Workstation GC + `CreateSlimBuilder` + `SustainedLowLatency` Game Mode**: Cuts idle private RAM by 39% (`44.6 MB → 27.1 MB`) and active threads by 30% (`36 → 25`), preventing blocking Gen2 GC pauses mid-match.
- **Full WebView2 Unload in Tray & `--tray` Startup Flag**: Closing to tray disposes Chromium processes completely (`~29.4 MB` total private RAM, `0%` GPU while gaming) and reopens cleanly on click.
- **Zero-Allocation Win32 `CreateToolhelp32Snapshot` Game Scanner**: Replaces `Process.GetProcesses()` with `<0.2ms` native process scanning.
- **Decoupled `/api/qr.svg` & Immutable Asset Caching**: Shrinks live `/api/state` and WebSocket broadcasts by **74%** (`19.8 KB → 5.1 KB`), and caches hashed mobile JS/CSS immutably on phones.
- **Bidirectional WebRTC UDP Rumble Return + Mobile Idle Dedupe**: Sends FC 26 / XInput rumble feedback directly over the unordered UDP DataChannel and skips redundant resting frames to save phone battery.
- **Slimmer Portable Bundle**: Strips unused WPF assemblies (~28 MB) and 15+ unused localization folders (`268 MB → 214 MB` unzipped, `106 MB → 84.5 MB` ZIP).

### New Features
- **Useful-Only Windows Notifications** (Focus Assist friendly, toggleable): Alerts only on PS4 auto-pair ready (`P1–P4`), low battery (`≤ 15%`), mobile pad join/mid-game drop, and Bluetooth congestion auto-throttle.

## [1.3.0] — Upgraded Mobile Haptics, 1-Click ADB & Live Telemetry
- **Dual-Motor PWM & Tactile Mobile Haptic Engine**: Distinct trigger/bumper/face envelopes, stick outer-rim ticks (`≥ 96%`), 64ms dual-motor PWM game rumble synthesis, strength selector (`Light`/`Medium`/`Strong`/`Max`), and 1-click test showcase.
- **1-Click Official ADB Downloader**: Downloads Google Platform-Tools (`adb.exe`) on demand for `~1ms` Wired USB Phone Mode.
- **Live Latency / Jitter Sparkline & Bluetooth Health Monitor**: Real-time SVG sparkline in Dashboard & 4P Test Arena plus BT radio health rating (`Optimal`/`Moderate`/`Congested`).
- **Audio Chimes & Haptic Pair Confirmation**: In-memory PCM WAV chimes + 220ms PS4 rumble/white-flash on auto-pair and low battery.
- **Windows Installer & GitHub Releases Pipeline**: Added Inno Setup script (`PadSync.iss`), 1-click native Windows installer (`Install-PadSync-To-PC.bat`), and `.github/workflows/release.yml`.

## [1.2.0] — Dual-Mode Fast-Blink Auto-Pair, WebRTC UDP & Anti-Lag
- Continuous WinRT fast-blink (`SHARE + PS`) auto-pairing + automatic ghost-zombie Bluetooth record cleanup.
- Pure-LAN WebRTC Unordered UDP DataChannel (zero TCP head-of-line blocking) + zero-React-render `translate3d` sticks + `pointerrawupdate`.
- Automatic Game & Controller Mode detection with manual overrides + Auto Game Mode on EA FC 26 launch.
- Sticky slot memory (prevents wireless P1↔P2 swaps mid-match) & calibrated Sony DS4 RGB lightbars + accurate wireless battery curve.

## [1.0.0] — Initial Release
- Native Windows `.NET 8` + WebView2 Desktop App, shared non-exclusive DualShock 4 HID lightbars, ViGEmBus virtual Xbox 360 / DS4 slots, fullscreen symmetrical mobile PWA gamepad, and built-in 4-Player Football Test Arena.
