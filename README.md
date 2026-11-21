# PadDisplay

PadDisplay turns an iPad into a real Windows extended monitor. A test-signed [Indirect Display](https://learn.microsoft.com/windows-hardware/drivers/display/indirect-display-driver-model-overview) driver adds the monitor. The Windows host captures that monitor, encodes it as H.265 (H.264 if the iPad cannot decode HEVC), and serves a Safari page. Touch on the page moves the pointer on that monitor.

There is no iOS app and no Apple Developer account. The iPad only needs Safari.

## What you run

```powershell
dotnet run --project windows/host/PadDisplay.Host -c Release
```

The tray window shows the viewer URL and a QR code. On the iPad, open that URL in Safari. Use **Add to Home Screen** if you want it without the Safari toolbar.

`--selftest` mirrors the primary monitor for a few seconds and exits 0 when HEVC frames and a keyframe arrive. That path does not need the driver.

## Layout

| Path | Role |
| --- | --- |
| `windows/driver/PadDisplayIdd` | UMDF IddCx driver. Plugs and unplugs the monitor. It does not encode. |
| `windows/host/PadDisplay.Core` | DXGI capture, Media Foundation encode, HTTP/WebSocket, input injection |
| `windows/host/PadDisplay.Host` | Tray UI |
| `windows/host/PadDisplay.Web` | Safari viewer (copied into the host output as `wwwroot`) |
| `tools/LatencyProbe` | Connects to a running host and prints frame, RTT, and encode numbers |
| `docs` | Protocol, Windows setup, iPad setup, verification |

## Network

The host listens on port **24752**.

- Same Wi-Fi: open `http://<pc-lan-ip>:24752/`.
- USB cable: turn on **Personal Hotspot** over USB on the iPad, then open the host URL on the tether adapter (often `172.20.10.x` or an Apple Mobile Device Ethernet adapter). The host prefers that address when it is present.
- The host listens on every interface at port 24752. No URL reservation is required. If the iPad cannot connect, allow inbound TCP 24752 with `scripts/allow-firewall.ps1` from an elevated prompt.

Set `PADDISPLAY_PORT` to move the port.

## Latency

Hardware HEVC first (Quick Sync, NVENC, or AMF). H.264 uses the software encoder so a client that opens the page after the stream has started still receives an IDR. The encoder is low-latency, with B-frames off and a short GOP. Each client keeps at most one unsent frame, and an unsent keyframe is not replaced by a delta. A new client is sent the latest IDR with its welcome. The cursor is a separate message, so it can move while the desktop is idle.

On a localhost mirror of a 1920×1080 desktop (Intel UHD 770, Windows 11), `--selftest` measured hardware HEVC at about 6 ms encode and 0.3 ms RTT. The H.264 fallback is the software encoder (about 4 ms on this PC) because the Intel hardware H.264 encoder does not emit a later IDR for a client that joins after the stream starts. The iPad overlay adds decode time on top of RTT/2 + encode. See `docs/verification.md`.

## Driver

Building the driver needs Visual Studio plus the Windows Driver Kit. This machine did not have the WDK, so the driver is source plus `scripts/build-driver.ps1` and `scripts/install-driver.ps1`. Install is test-signed only. Steps are in `docs/setup-windows.md`.

The driver is derived from Microsoft's [Indirect Display sample](https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay), which is MIT licensed. See `NOTICE.md`.
