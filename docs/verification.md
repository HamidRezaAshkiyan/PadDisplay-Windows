# Verification

## Measured on the development PC

Windows 11 Enterprise 26H2, Intel UHD 770, 1920×1080 desktop. The Windows Driver Kit is not installed here, so the driver was not compiled or plugged in. The host self-test mirrors the real desktop instead.

```text
dotnet run --project windows/host/PadDisplay.Host -c Release -- --selftest
```

Result (localhost, hardware HEVC, 4 second capture):

```text
page Lan http://10.31.9.230:24752/ ok=True bytes=945
page Loopback http://127.0.0.1:24752/ ok=True bytes=945
frames=97 keys=1 fps=24.3 codec=hev1.1.4.L123.9 encodeMs=8.0 rttMs=0.3 glassMs=8.2 hardware=True 1920x1080
pointer moved=True at=480,270 expected=480,270 near=True
```

H.264 fallback (`--selftest --avc`), same desktop:

```text
frames=138 keys=4 fps=34.5 codec=avc1.4D402A encodeMs=3.7 rttMs=0.4 glassMs=3.9 hardware=False 1920x1080
pointer moved=True at=483,269 expected=480,270 near=True
```

`glassMs` in those lines is RTT/2 + encode. It does not include Safari decode. The iPad overlay adds decode. Encode under 10 ms and a sub-millisecond local RTT leave headroom under a 100 ms glass-to-glass target once the link RTT stays small. A USB tether should be closer to this RTT than Wi-Fi. Wi-Fi RTT is whatever the network adds; the host still refuses to queue more than one unsent frame.

H.264 uses the software Media Foundation encoder. On this Intel UHD 770 the hardware H.264 encoder emits the opening IDR and then ignores later keyframe requests, so a client that connects after the stream has started would never get a decodable picture. HEVC stays on the hardware encoder.

The same runs confirmed:

- The host binds every IPv4 interface. During the same run the viewer page loaded from `http://10.31.9.230:24752/` and from localhost (945 bytes, PadDisplay markup). A URL reservation is not required. That check is from this PC to its own LAN address, not from an iPad.
- Media Foundation opened a hardware HEVC encoder and produced `hev1` parameter sets. The H.264 path produced `avc1`.
- A keyframe survived the one-frame send queue (an unsent IDR is not replaced by the next delta), and a client that joins after the first IDR is handed that IDR with the welcome.
- The probe received the Welcome codec string, video, and a sub-millisecond ping.
- The self-test moves the pointer to 25% of the mirrored monitor and reads it back.

`tools/LatencyProbe` uses that same client against a live host.

## Wi-Fi, on a real iPad

1. Start the host (`docs/setup-windows.md`). Allow TCP 24752 if Windows Firewall blocks the iPad.
2. Confirm the window lists a LAN URL, not only localhost.
3. Open it in iPad Safari 17.4 or newer.
4. Start the extended display, or mirror, and confirm the desktop appears.
5. Touch the page and confirm the pointer moves on that monitor.
6. Read the corner numbers. If glass time is high, move to 5 GHz or the USB hotspot, or pick a smaller mode.

## USB Personal Hotspot

1. Plug in the iPad and enable Personal Hotspot over USB.
2. Restart the host so it notices the tether adapter.
3. Open the tether URL on the iPad (the QR code should already be that URL).
4. Compare the corner RTT with the Wi-Fi number. The picture path is the same page.

No usbmux port forward is involved. If hotspot is off, Windows will not get an address and the host will not advertise a tether URL.

## Driver, on a machine with the WDK

1. `scripts/build-driver.ps1` (Release|x64).
2. `scripts/install-driver.ps1` from an elevated prompt, reboot if it enables test signing, run it again.
3. Device Manager should show the PadDisplay display device (`Root\PadDisplay`).
4. In the host, leave mirror off, start 1920×1080, and confirm Windows Display Settings shows a second monitor.
5. Open the viewer and confirm the picture is that second desktop, not the primary. Touch should land on the second monitor only.
6. Stop and confirm the monitor leaves Display Settings.
