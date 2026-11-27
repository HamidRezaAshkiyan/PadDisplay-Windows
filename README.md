# PadDisplay for Windows

Turn your iPad into a real Windows extended monitor over **Wi-Fi** or **USB cable** using **Safari** — **no iOS app and no Apple Developer account required**.

Feature-matched companion to [PadDisplay (macOS)](https://github.com/HamidRezaAshkiyan/PadDisplay).

## Features

- **Dual-Mode Streaming (Works Out-of-the-Box on iPad Safari):**
  - **Instant HTTP (`:8080`)**: Zero-setup JPEG streaming that works immediately on any iPad over LAN/USB.
  - **60fps HTTPS (`:8443`)**: Built-in pure-.NET Local Root CA + 1-tap `.mobileconfig` profile so iPad Safari unlocks hardware **HEVC (H.265) / H.264 WebCodecs** at 60 FPS.
- **Security:** 4-digit PIN authentication + 1-click **Allow / Deny** approval prompts on your PC.
- **Auto-Match iPad Resolution & Rotation:** Dynamically adapts virtual display resolution and orientation when your iPad connects or rotates, plus 5 named presets (`iPad Pro 13"`, `11"`, `Air 10.9"`, `mini 8.3"`, `1080p`), Portrait/Landscape toggle, and HiDPI (2×).
- **Adaptive Latency Profiles:** `Auto` (automatic congestion throttling), `Low Latency`, and `Quality`, with on-demand encoding (zero encoding overhead when no iPad is connected).
- **Safari PWA Viewer:** Zero-copy WebGL2 renderer, auto-hiding glassmorphic HUD (3-finger tap to toggle), Fit/Fill, Touch toggle, long-press & 2-finger tap right-click, 2-finger smooth horizontal & vertical scroll, and Apple Pencil support.
- **Modern Dark Tray UI:** Live Wi-Fi & USB Personal Hotspot detection (auto-switches when plugged in), QR code, stable `.local` URL toggle, live telemetry (`enc + net + dec ms • Mbps • drop`), and 1-click Firewall rule setup.
- **Mirror Mode Fallback:** Test or mirror your primary monitor immediately even without installing the virtual display driver.

## Quick Start

### Option 1 — Download Prebuilt Release
Download `PadDisplay-Windows-v*-win-x64.zip` from [GitHub Releases](https://github.com/HamidRezaAshkiyan/PadDisplay-Windows/releases), extract it, and run `PadDisplay.Host.exe`.

### Option 2 — Build from Source
```powershell
dotnet run --project windows/host/PadDisplay.Host -c Release
```

1. Click **Allow Firewall** (or run `scripts/allow-firewall.ps1` as Administrator to open TCP `8080` and `8443`).
2. Click **Start** (enable **Mirror primary** if you haven't installed the IddCx driver yet).
3. Scan the QR code on your iPad in Safari.
4. For 60fps hardware HEVC/H.264, tap **Upgrade to 60fps HTTPS** in the iPad HUD and install the 1-tap Local CA profile once.

## Virtual Display Driver (Extended Monitor)

Extended display mode uses a test-signed UMDF [Indirect Display (IddCx)](https://learn.microsoft.com/windows-hardware/drivers/display/indirect-display-driver-model-overview) driver in `windows/driver/PadDisplayIdd`. Building requires Visual Studio + Windows Driver Kit (WDK); see `docs/setup-windows.md` and `scripts/build-driver.ps1` / `scripts/install-driver.ps1`.

## Layout

| Path | Role |
| --- | --- |
| `windows/driver/PadDisplayIdd` | UMDF IddCx virtual display driver |
| `windows/host/PadDisplay.Core` | DXGI capture, Media Foundation HEVC/H.264 + JPEG encoders, pure-.NET `CertManager`, dual HTTP/HTTPS `ViewerServer`, PIN/approval auth, `PointerInjector` |
| `windows/host/PadDisplay.Host` | Dark-mode Windows tray UI (`MainForm`) & `--selftest` |
| `windows/host/PadDisplay.Web` | Safari PWA viewer (WebGL2 renderer, floating HUD, touch/Pencil gestures) |
| `tests/PadDisplay.Core.Tests` | xUnit unit & end-to-end HTTP/HTTPS/TLS/WebSocket auth tests |
| `tools/LatencyProbe` | CLI probe measuring FPS, RTT, and encode latency |
