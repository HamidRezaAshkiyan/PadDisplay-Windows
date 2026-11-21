# iPad Safari

PadDisplay does not install anything on the iPad. The viewer is a page the Windows host serves.

Use iPadOS 17.4 or newer. That is the first release where Safari exposes WebCodecs HEVC. Older Safari builds can still work if they decode H.264: the page probes `VideoDecoder.isConfigSupported`, and if HEVC decode errors it reconnects without `hevc` so the host switches to H.264.

## Wi-Fi

1. Put the iPad on the same network as the PC.
2. On the PC, start PadDisplay. If the iPad cannot open the page, allow TCP 24752 (`docs/setup-windows.md`).
3. In Safari, open the LAN URL shown in the PadDisplay window, or scan the QR code.
4. Tap **Fill the screen**. Safari often ignores the Fullscreen API. **Share → Add to Home Screen**, then open PadDisplay from the home screen. That hides more of the browser chrome.
5. The page asks for a screen wake lock. If the iPad still sleeps, set Auto-Lock to Never while you use it.

Touch, drag, and the Apple Pencil are pointer events. They move the mouse on the PadDisplay monitor, not on the primary display, except in mirror mode. Two-finger scroll sends a wheel event.

The corner readout is `glass ms`, `rtt`, `fps`, and the codec. Glass is `rtt/2 + encode + decode` measured on the iPad.

## USB cable

A native USB forward (usbmux) would need a process listening on the iPad. That needs a developer-signed app, which this project does not use.

Cable mode is the iPad's USB tether:

1. Connect the iPad with a data-capable USB cable.
2. On the iPad, turn **Settings → Personal Hotspot** on and allow the USB prompt.
3. Windows should show an Apple Mobile Device Ethernet adapter, or an address in `172.20.10.0/24`.
4. Start (or restart) PadDisplay. The window prefers that tether URL over Wi-Fi.
5. On the iPad, open that URL in Safari. Traffic stays on the USB link, which is usually a lower RTT than Wi-Fi.

If both Wi-Fi and USB are up, use the USB URL. If the page does not load, allow inbound TCP 24752 with `scripts/allow-firewall.ps1` and confirm the host status says it is listening.

## If the picture never starts

- The page stays on "Waiting for the desktop" until the host sends a keyframe. Click **Start extended display**, or enable **Mirror primary**.
- "HEVC failed, asking for H.264" means Safari rejected the HEVC config. Leave the page open; it reconnects and the host switches codec. You can also check **Prefer H.264** on the PC.
- A stalled picture: tap the page again (that requests a keyframe on the next decode error) or toggle the stream off and on.
