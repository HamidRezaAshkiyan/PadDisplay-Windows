# Windows setup

You need Windows 11 x64 and the .NET 8 SDK. The host project is `net8.0-windows`.

```powershell
dotnet run --project windows/host/PadDisplay.Host -c Release
```

Check the pipeline without a driver:

```powershell
dotnet run --project windows/host/PadDisplay.Host -c Release -- --selftest
```

Exit 0 means a keyframe and at least five video frames were received on localhost. `tools/LatencyProbe` prints the same numbers against an already running host:

```powershell
dotnet run --project tools/LatencyProbe -c Release -- ws://127.0.0.1:24752/ws 5
```

## Listen on the LAN

The host listens on every IPv4 interface at port 24752, so the iPad can open the LAN or USB-hotspot address without a URL reservation. If Windows Firewall blocks the iPad, allow the port from an elevated PowerShell:

```powershell
.\scripts\allow-firewall.ps1
```

Restart the host after adding the firewall rule. The window should list a LAN address and, when an iPad is tethered, a USB-hotspot address. The QR code uses the tether address when both exist.

The host also announces `_paddisplay._tcp` on mDNS. Safari will not open that by itself; the QR code and the printed URL are the way in.

## Indirect display driver

The driver is a UMDF IddCx driver (`IddCx0104`) with hardware id `Root\PadDisplay`. The host plugs the monitor by IOCTL. Device interface `{A7E5C3B1-4D2F-4A18-9C61-7B0E5D11A4C2}`:

| IOCTL | Function | Body |
| --- | --- | --- |
| `IOCTL_PADDISPLAY_SET_MODE` | 0x800 | `Width`, `Height`, `RefreshHz` (each `UINT32`) |
| `IOCTL_PADDISPLAY_ARRIVE` | 0x801 | same struct, then the monitor arrives |
| `IOCTL_PADDISPLAY_DEPART` | 0x802 | none |
| `IOCTL_PADDISPLAY_STATUS` | 0x803 | returns connected, size, refresh, adapter-ready |

Codes are `CTL_CODE(FILE_DEVICE_UNKNOWN, function, METHOD_BUFFERED, FILE_ANY_ACCESS)`.

The driver does not encode. It creates the monitor and releases swapchain buffers immediately so Desktop Duplication on the host sees a normal desktop. Capture, HEVC/H.264, and the web server stay in the user-mode host.

### Build and install

Install Visual Studio with the Windows Driver Kit, then from an elevated PowerShell:

```powershell
.\scripts\build-driver.ps1
.\scripts\install-driver.ps1
```

`build-driver.ps1` exits 2 when `C:\Program Files (x86)\Windows Kits\10\Include` is missing. `install-driver.ps1` creates a `CN=PadDisplay Test` code-signing certificate, catalogs and signs the package, and turns on test signing. The first time test signing is enabled the script exits 3 and you reboot, then run it again. It installs with `devcon` when the WDK provides it, otherwise `pnputil`.

This is a test signature, not a WHQL signature. Secure Boot machines must allow test signing.

After the device is installed, choose a resolution in PadDisplay and click **Start extended display**. Windows should show a second monitor named PadDisplay. Starting again with a different size unplugs and replugs that monitor. Stop unplugs it.

**Mirror primary** captures the real desktop so you can test encode and the viewer before the driver is installed.

## Encoder

The host asks Media Foundation for a hardware HEVC encoder. H.264 uses the software encoder, because the Intel hardware H.264 encoder will not emit an IDR for a client that joins later. B-frames are set to 0, GOP size to 60, and the low-latency attribute is set. **Prefer H.264** in the window forces H.264 even when HEVC is available. A viewer that drops HEVC from its hello also switches the host to H.264.

A GPU video processor converts BGRA to NV12 when it can. Otherwise the host maps the frame and converts on the CPU.
