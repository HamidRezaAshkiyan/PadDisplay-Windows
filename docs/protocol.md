# PadDisplay stream protocol (v1)

The host serves the viewer at `http://<address>:24752/` and the stream at `ws://<address>:24752/ws`.

Every WebSocket message is binary. Byte 0 is the message type. Multi-byte integers are little-endian.

| Type | Name | Direction | Payload |
| --- | --- | --- | --- |
| 1 | Hello | viewer → host | UTF-8 JSON |
| 2 | Welcome | host → viewer | UTF-8 JSON |
| 3 | Video | host → viewer | flags, timestamp, Annex-B |
| 4 | Cursor | host → viewer | position and optional RGBA |
| 5 | Input | viewer → host | UTF-8 JSON |
| 6 | KeyframeRequest | viewer → host | empty |
| 7 | Stats | host → viewer | UTF-8 JSON |
| 8 | Ping | viewer → host | int64 ticks |
| 9 | Pong | host → viewer | the same int64, then int64 server unix ms |
| 10 | Bye | either | unused in v1 |

## Hello

```json
{
  "viewportWidth": 1180,
  "viewportHeight": 820,
  "devicePixelRatio": 2,
  "maxFps": 60,
  "codecs": ["hevc", "avc"],
  "client": "safari"
}
```

`codecs` is what the viewer can decode. If the running encoder is HEVC and the hello lists only `avc`, the host restarts the encoder as H.264 and sends a new Welcome after the next keyframe.

## Welcome

```json
{
  "codec": "hev1.1.4.L123.9",
  "codecFamily": "hevc",
  "width": 1920,
  "height": 1080,
  "description": "<base64 hvcC or avcC>",
  "hardware": true
}
```

`description` is the WebCodecs `VideoDecoderConfig.description` (HEVC hvcC or AVC avcC). The host waits until the first keyframe so that record exists. The viewer configures the decoder with `optimizeForLatency: true` and `hardwareAcceleration: "prefer-hardware"`.

## Video

Payload after the type byte:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 1 | flags, bit 0 set means keyframe |
| 1 | 8 | capture timestamp, unix milliseconds |
| 9 | rest | Annex-B access unit |

HEVC parameter sets (VPS/SPS/PPS) travel with the keyframe. When `description` was sent, the viewer converts Annex-B to 4-byte big-endian length-prefixed NALs before `VideoDecoder.decode`. A keyframe is an HEVC IRAP (NAL types 16–21) or an AVC IDR (NAL type 5).

The host keeps one unsent video message per client. A newer delta does not replace an unsent keyframe.

## Cursor

Desktop Duplication does not burn the hardware cursor into the frame, so the cursor is its own message.

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 2 | x |
| 2 | 2 | y |
| 4 | 2 | hotspot x (signed) |
| 6 | 2 | hotspot y (signed) |
| 8 | 1 | 1 if visible |
| 9 | 1 | 1 if an image follows |
| 10 | 2 | width, only when an image follows |
| 12 | 2 | height |
| 14 | rest | RGBA, top-down |

Offsets above are after the type byte has been stripped.

## Input

```json
{
  "kind": "pointer",
  "phase": "down",
  "pointerType": "touch",
  "x": 0.42,
  "y": 0.18,
  "pressure": 0.5,
  "buttons": 1,
  "tiltX": 0,
  "tiltY": 0,
  "wheel": 0
}
```

`x` and `y` are 0–1 across the video. `phase` is `down`, `move`, `up`, `cancel`, or `wheel`. The host injects an absolute virtual-desktop mouse click or move onto the PadDisplay monitor. Pressure and tilt are accepted on the wire; v1 does not inject a separate pen device.

## Stats

`encodeMs`, `captureMs`, `queueDepth`, `fps`, `codec`, `bitrateKbps`, `dropped`, `hardware`, `width`, `height`.

The viewer estimates glass-to-glass as `rtt/2 + encodeMs + decodeMs`. RTT is the ping it just sent. Decode time is local. This is not a clock-synced capture timestamp.
