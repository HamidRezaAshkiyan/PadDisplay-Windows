const screen = document.getElementById("screen");
const cursor = document.getElementById("cursor");
const gate = document.getElementById("gate");
const headline = document.getElementById("headline");
const detail = document.getElementById("detail");
const latency = document.getElementById("latency");
const ctx = screen.getContext("2d");
const cursorCtx = cursor.getContext("2d");

let socket;
let decoder;
let welcome;
let cursorImage;
let cursorPos = { x: 0, y: 0, hotX: 0, hotY: 0, visible: false };
let decodeMs = 0;
let rttMs = 0;
let stats = {};
let hevcFailed = false;

function resize() {
  const dpr = window.devicePixelRatio || 1;
  for (const canvas of [screen, cursor]) {
    canvas.width = Math.round(window.innerWidth * dpr);
    canvas.height = Math.round(window.innerHeight * dpr);
  }
}
window.addEventListener("resize", () => { resize(); drawCursor(); });
resize();

document.getElementById("full").addEventListener("click", async () => {
  try { await document.documentElement.requestFullscreen(); } catch { /* iPad Safari often ignores this */ }
  try { await navigator.wakeLock?.request("screen"); } catch { /* optional */ }
});

async function codecSupport() {
  const codecs = [];
  if (typeof VideoDecoder === "undefined") return codecs;
  const checks = [
    ["hevc", "hev1.1.6.L120.B0"],
    ["avc", "avc1.640028"]
  ];
  for (const [name, codec] of checks) {
    try {
      const support = await VideoDecoder.isConfigSupported({
        codec,
        codedWidth: 16,
        codedHeight: 16,
        optimizeForLatency: true,
        hardwareAcceleration: "prefer-hardware"
      });
      if (support.supported) codecs.push(name);
    } catch { /* probe failed */ }
  }
  if (!codecs.includes("hevc") && !hevcFailed) codecs.push("hevc");
  if (!codecs.includes("avc")) codecs.push("avc");
  return codecs;
}

function connect() {
  const proto = location.protocol === "https:" ? "wss" : "ws";
  socket = new WebSocket(`${proto}://${location.host}/ws`);
  socket.binaryType = "arraybuffer";
  socket.onopen = async () => {
    const codecs = (await codecSupport()).filter(c => !(hevcFailed && c === "hevc"));
    const hello = {
      viewportWidth: window.innerWidth,
      viewportHeight: window.innerHeight,
      devicePixelRatio: window.devicePixelRatio || 1,
      maxFps: 60,
      codecs,
      client: "safari"
    };
    send(1, new TextEncoder().encode(JSON.stringify(hello)));
    ping();
  };
  socket.onmessage = (ev) => onMessage(new Uint8Array(ev.data));
  socket.onclose = () => {
    headline.textContent = "Reconnecting";
    setTimeout(connect, 1000);
  };
}

function send(type, payload) {
  const bytes = new Uint8Array(1 + (payload?.length || 0));
  bytes[0] = type;
  if (payload) bytes.set(payload, 1);
  socket.send(bytes);
}

function ping() {
  if (!socket || socket.readyState !== WebSocket.OPEN) return;
  const ticks = BigInt(Date.now());
  const payload = new Uint8Array(8);
  new DataView(payload.buffer).setBigInt64(0, ticks, true);
  send(8, payload);
  setTimeout(ping, 1000);
}

function onMessage(bytes) {
  const type = bytes[0];
  const payload = bytes.subarray(1);
  if (type === 2) onWelcome(JSON.parse(new TextDecoder().decode(payload)));
  else if (type === 3) onVideo(payload);
  else if (type === 4) onCursor(payload);
  else if (type === 7) onStats(JSON.parse(new TextDecoder().decode(payload)));
  else if (type === 9 && payload.length >= 8) {
    const sent = Number(new DataView(payload.buffer, payload.byteOffset, 8).getBigInt64(0, true));
    rttMs = Math.max(0, Date.now() - sent);
    paintLatency();
  }
}

async function onWelcome(message) {
  welcome = message;
  if (decoder) {
    try { decoder.close(); } catch { /* already closed */ }
  }
  const description = message.description ? b64(message.description) : undefined;
  decoder = new VideoDecoder({
    output: (frame) => {
      const end = performance.now();
      ctx.drawImage(frame, 0, 0, screen.width, screen.height);
      frame.close();
      decodeMs = performance.now() - end;
      document.body.classList.add("live");
      paintLatency();
    },
    error: () => {
      if (message.codecFamily === "hevc" && !hevcFailed) {
        hevcFailed = true;
        headline.textContent = "HEVC failed, asking for H.264";
        socket.close();
      }
    }
  });
  const config = {
    codec: message.codec,
    codedWidth: message.width,
    codedHeight: message.height,
    optimizeForLatency: true,
    hardwareAcceleration: "prefer-hardware"
  };
  if (description) config.description = description;
  decoder.configure(config);
  headline.textContent = `${message.width}×${message.height}`;
}

function onVideo(payload) {
  if (!decoder || decoder.state !== "configured") return;
  const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  const key = (payload[0] & 1) === 1;
  const timestamp = Number(view.getBigInt64(1, true));
  const annex = payload.subarray(9);
  const data = welcome?.description ? lengthPrefixed(annex) : annex;
  const started = performance.now();
  try {
    decoder.decode(new EncodedVideoChunk({
      type: key ? "key" : "delta",
      timestamp: timestamp * 1000,
      data
    }));
  } catch {
    send(6, new Uint8Array());
  }
  decodeMs = performance.now() - started;
}

function onCursor(payload) {
  const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  cursorPos = {
    x: view.getUint16(0, true),
    y: view.getUint16(2, true),
    hotX: view.getInt16(4, true),
    hotY: view.getInt16(6, true),
    visible: payload[8] === 1
  };
  if (payload[9] === 1 && payload.length > 13) {
    const w = view.getUint16(10, true);
    const h = view.getUint16(12, true);
    const pixels = payload.subarray(14);
    const image = new ImageData(new Uint8ClampedArray(pixels), w, h);
    cursorImage = { image, w, h };
  }
  drawCursor();
}

function drawCursor() {
  cursorCtx.clearRect(0, 0, cursor.width, cursor.height);
  if (!cursorPos.visible || !welcome || !cursorImage) return;
  const sx = cursor.width / welcome.width;
  const sy = cursor.height / welcome.height;
  cursorCtx.putImageData(cursorImage.image, 0, 0);
  const bitmapW = cursorImage.w;
  const bitmapH = cursorImage.h;
  const snap = cursorCtx.getImageData(0, 0, bitmapW, bitmapH);
  cursorCtx.clearRect(0, 0, cursor.width, cursor.height);
  const x = cursorPos.x * sx - cursorPos.hotX * sx;
  const y = cursorPos.y * sy - cursorPos.hotY * sy;
  const temp = document.createElement("canvas");
  temp.width = bitmapW;
  temp.height = bitmapH;
  temp.getContext("2d").putImageData(snap, 0, 0);
  cursorCtx.drawImage(temp, x, y, bitmapW * sx, bitmapH * sy);
}

function onStats(message) {
  stats = message;
  paintLatency();
}

function paintLatency() {
  const encode = stats.encodeMs || 0;
  const glass = (rttMs / 2) + encode + decodeMs;
  latency.hidden = false;
  latency.textContent = `${glass.toFixed(0)} ms  ${rttMs.toFixed(0)} rtt  ${(stats.fps || 0).toFixed(0)} fps  ${stats.codec || welcome?.codecFamily || ""}`;
}

function lengthPrefixed(annex) {
  const nals = splitAnnex(annex);
  let size = 0;
  for (const nal of nals) size += 4 + nal.length;
  const out = new Uint8Array(size);
  let o = 0;
  for (const nal of nals) {
    const view = new DataView(out.buffer);
    view.setUint32(o, nal.length);
    o += 4;
    out.set(nal, o);
    o += nal.length;
  }
  return out;
}

function splitAnnex(bytes) {
  const starts = [];
  for (let i = 0; i + 3 < bytes.length; i++) {
    if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 0 && bytes[i + 3] === 1) {
      starts.push([i, 4]);
      i += 3;
    } else if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 1) {
      starts.push([i, 3]);
      i += 2;
    }
  }
  const nals = [];
  for (let i = 0; i < starts.length; i++) {
    const begin = starts[i][0] + starts[i][1];
    const end = i + 1 < starts.length ? starts[i + 1][0] : bytes.length;
    if (end > begin) nals.push(bytes.subarray(begin, end));
  }
  return nals;
}

function b64(value) {
  const raw = atob(value);
  const bytes = new Uint8Array(raw.length);
  for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
  return bytes;
}

function pointer(phase, ev) {
  if (!socket || socket.readyState !== WebSocket.OPEN || !welcome) return;
  const rect = screen.getBoundingClientRect();
  const message = {
    kind: "pointer",
    phase,
    pointerType: ev.pointerType || "touch",
    x: (ev.clientX - rect.left) / rect.width,
    y: (ev.clientY - rect.top) / rect.height,
    pressure: ev.pressure || 0,
    buttons: ev.buttons || 0,
    tiltX: ev.tiltX || 0,
    tiltY: ev.tiltY || 0,
    wheel: ev.deltaY || 0
  };
  send(5, new TextEncoder().encode(JSON.stringify(message)));
}

screen.addEventListener("pointerdown", (ev) => { screen.setPointerCapture(ev.pointerId); pointer("down", ev); ev.preventDefault(); });
screen.addEventListener("pointermove", (ev) => { if (ev.buttons || ev.pointerType === "pen") pointer("move", ev); });
screen.addEventListener("pointerup", (ev) => pointer("up", ev));
screen.addEventListener("pointercancel", (ev) => pointer("cancel", ev));
screen.addEventListener("wheel", (ev) => { pointer("wheel", ev); ev.preventDefault(); }, { passive: false });

connect();
detail.textContent = "Safari 17.4 or newer. Add to Home Screen for fewer browser controls.";
