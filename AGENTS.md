# AGENTS.md — PadDisplay-Windows

## Overview
**PadDisplay-Windows** turns an iPad into a Windows extended monitor over Wi-Fi or USB Personal Hotspot using Safari (no iOS app required). It mirrors the architecture and UX of the macOS `PadDisplay` app:
- Dual-port server: **Instant HTTP (`:8080`)** with JPEG fallback + **60fps HTTPS (`:8443`)** with pure-.NET Local Root CA (`CertManager`) and 1-tap `.mobileconfig` profile for iPadOS WebCodecs.
- DXGI Desktop Duplication capture (`DesktopPump`) + Media Foundation hardware HEVC/H.264 (`VideoEncoder`, with Intel-only H.264 software fallback) + GDI+ JPEG fallback (`JpegEncoder`).
- 4-digit PIN + 1-click Allow/Deny approval auth, auto-match iPad resolution/rotation, adaptive performance profiles, and Win32 `SendInput` touch/Pencil/right-click/2D-scroll injection.

## Tech Stack
- **Host & Core:** C# / .NET 8 (`net8.0-windows`, `EnableWindowsTargeting=true` for macOS cross-compilation), WinForms dark-mode tray UI, `Vortice.Direct3D11`, `Vortice.MediaFoundation`, `System.Drawing.Common`, `QRCoder`.
- **Web Client:** Vanilla HTML/CSS/JS PWA (`windows/host/PadDisplay.Web/`) with zero-copy WebGL2 renderer and WebCodecs `VideoDecoder`.
- **Driver:** C++ UMDF IddCx driver (`windows/driver/PadDisplayIdd/`).
- **Tests:** xUnit (`tests/PadDisplay.Core.Tests/`).

## Build & Test Commands
```bash
# Build (works on both Windows and macOS via EnableWindowsTargeting)
dotnet build windows/host/PadDisplay.Host/PadDisplay.Host.csproj -c Release
dotnet build tests/PadDisplay.Core.Tests/PadDisplay.Core.Tests.csproj -c Release

# Run unit & end-to-end server/TLS/auth tests (Windows)
dotnet test tests/PadDisplay.Core.Tests/PadDisplay.Core.Tests.csproj -c Release
```

## Ports & Environment
- `PADDISPLAY_HTTP_PORT` (or `PADDISPLAY_PORT`): HTTP/WS port, default `8080`.
- `PADDISPLAY_HTTPS_PORT`: HTTPS/WSS port, default `8443`.
- Certs are persisted under `%LOCALAPPDATA%\PadDisplay\certs`.
