(() => {
  'use strict';

  const canvas = document.getElementById('screen');
  const cursorCanvas = document.getElementById('cursor');
  const cursorCtx = cursorCanvas.getContext('2d');
  const connectingEl = document.getElementById('connecting');
  const connectingText = document.getElementById('connecting-text');
  const hudEl = document.getElementById('hud');
  const statusDot = document.getElementById('status-dot');
  const modeBadge = document.getElementById('mode-badge');
  const fpsBadge = document.getElementById('fps-badge');
  const telemetryBadge = document.getElementById('telemetry-badge');
  const btnUpgrade = document.getElementById('btn-upgrade');
  const btnTouch = document.getElementById('btn-touch');
  const btnFit = document.getElementById('btn-fit');
  const btnFullscreen = document.getElementById('btn-fullscreen');
  const btnHide = document.getElementById('btn-hide');
  const upgradeModal = document.getElementById('upgrade-modal');
  const openHttpsLink = document.getElementById('open-https-link');
  const btnCloseModal = document.getElementById('btn-close-modal');
  const authModal = document.getElementById('auth-modal');
  const pinInput = document.getElementById('pin-input');
  const btnPinSubmit = document.getElementById('btn-pin-submit');
  const btnRequestApproval = document.getElementById('btn-request-approval');
  const authStatus = document.getElementById('auth-status');

  // Binary message types matching PadDisplay.Core.MessageType
  const MSG_HELLO = 1;
  const MSG_WELCOME = 2;
  const MSG_VIDEO = 3;
  const MSG_CURSOR = 4;
  const MSG_STATS = 7;
  const MSG_JPEG = 11;

  // MARK: - Zero-Copy WebGL2 Renderer (with 2D fallback)

  let gl = null;
  let glTexture = null;
  let ctx2d = null;
  let cachedCanvasRect = null;

  function invalidateCanvasRect() {
    cachedCanvasRect = null;
  }

  function initRenderer() {
    const glOpts = {
      alpha: false,
      antialias: false,
      depth: false,
      stencil: false,
      desynchronized: true,
      powerPreference: 'high-performance',
      preserveDrawingBuffer: false
    };
    const context = canvas.getContext('webgl2', glOpts) || canvas.getContext('webgl', glOpts);
    if (!context) {
      ctx2d = canvas.getContext('2d', { alpha: false, desynchronized: true });
      return;
    }

    const vsSrc = `
      attribute vec2 aPos;
      varying vec2 vTex;
      void main() {
        gl_Position = vec4(aPos, 0.0, 1.0);
        vTex = vec2(aPos.x * 0.5 + 0.5, 0.5 - aPos.y * 0.5);
      }
    `;
    const fsSrc = `
      precision mediump float;
      varying vec2 vTex;
      uniform sampler2D uTex;
      void main() {
        gl_FragColor = texture2D(uTex, vTex);
      }
    `;

    const compile = (type, src) => {
      const sh = context.createShader(type);
      context.shaderSource(sh, src);
      context.compileShader(sh);
      return context.getShaderParameter(sh, context.COMPILE_STATUS) ? sh : null;
    };

    const vs = compile(context.VERTEX_SHADER, vsSrc);
    const fs = compile(context.FRAGMENT_SHADER, fsSrc);
    if (!vs || !fs) {
      ctx2d = canvas.getContext('2d', { alpha: false, desynchronized: true });
      return;
    }

    const prog = context.createProgram();
    context.attachShader(prog, vs);
    context.attachShader(prog, fs);
    context.linkProgram(prog);
    if (!context.getProgramParameter(prog, context.LINK_STATUS)) {
      ctx2d = canvas.getContext('2d', { alpha: false, desynchronized: true });
      return;
    }

    context.useProgram(prog);
    const buf = context.createBuffer();
    context.bindBuffer(context.ARRAY_BUFFER, buf);
    context.bufferData(context.ARRAY_BUFFER, new Float32Array([
      -1, -1, 1, -1, -1, 1,
      -1,  1, 1, -1,  1, 1
    ]), context.STATIC_DRAW);

    const aPos = context.getAttribLocation(prog, 'aPos');
    context.enableVertexAttribArray(aPos);
    context.vertexAttribPointer(aPos, 2, context.FLOAT, false, 0, 0);

    glTexture = context.createTexture();
    context.bindTexture(context.TEXTURE_2D, glTexture);
    context.texParameteri(context.TEXTURE_2D, context.TEXTURE_WRAP_S, context.CLAMP_TO_EDGE);
    context.texParameteri(context.TEXTURE_2D, context.TEXTURE_WRAP_T, context.CLAMP_TO_EDGE);
    context.texParameteri(context.TEXTURE_2D, context.TEXTURE_MIN_FILTER, context.LINEAR);
    context.texParameteri(context.TEXTURE_2D, context.TEXTURE_MAG_FILTER, context.LINEAR);

    gl = context;
    canvas.addEventListener('webglcontextlost', (e) => {
      e.preventDefault();
      gl = null;
      glTexture = null;
    });
    canvas.addEventListener('webglcontextrestored', () => initRenderer());
  }

  function renderFrameToCanvas(source, width, height) {
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
      invalidateCanvasRect();
    }
    if (gl && glTexture) {
      gl.viewport(0, 0, width, height);
      gl.bindTexture(contextTexTarget(), glTexture);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, source);
      gl.drawArrays(gl.TRIANGLES, 0, 6);
    } else if (ctx2d) {
      ctx2d.drawImage(source, 0, 0, width, height);
    }
  }

  function contextTexTarget() {
    return gl.TEXTURE_2D;
  }

  initRenderer();

  // MARK: - Cursor Overlay (reuses single offscreen bitmap canvas — zero per-frame allocations)

  const cursorSprite = document.createElement('canvas');
  const cursorSpriteCtx = cursorSprite.getContext('2d');
  let hasCursorSprite = false;
  let cursorPos = { x: 0, y: 0, hotX: 0, hotY: 0, visible: false };
  let sourceWidth = 0;
  let sourceHeight = 0;

  function resizeCursorOverlay() {
    const dpr = window.devicePixelRatio || 1;
    cursorCanvas.width = Math.round(window.innerWidth * dpr);
    cursorCanvas.height = Math.round(window.innerHeight * dpr);
    drawCursor();
  }

  function getDrawnRect() {
    if (!cachedCanvasRect) {
      cachedCanvasRect = canvas.getBoundingClientRect();
    }
    const rect = cachedCanvasRect;
    const cw = canvas.width || rect.width || 1;
    const ch = canvas.height || rect.height || 1;
    const isFill = canvas.classList.contains('fill');
    const scale = isFill
      ? Math.max(rect.width / cw, rect.height / ch)
      : Math.min(rect.width / cw, rect.height / ch);
    const drawnW = cw * scale;
    const drawnH = ch * scale;
    const offsetX = rect.left + (rect.width - drawnW) / 2;
    const offsetY = rect.top + (rect.height - drawnH) / 2;
    return { offsetX, offsetY, drawnW, drawnH };
  }

  function onCursor(payload) {
    if (payload.byteLength < 10) return;
    const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
    cursorPos = {
      x: view.getUint16(0, true),
      y: view.getUint16(2, true),
      hotX: view.getInt16(4, true),
      hotY: view.getInt16(6, true),
      visible: payload[8] === 1
    };
    if (payload[9] === 1 && payload.byteLength > 14) {
      const w = view.getUint16(10, true);
      const h = view.getUint16(12, true);
      const pixels = payload.subarray(14, 14 + w * h * 4);
      if (w > 0 && h > 0 && pixels.length === w * h * 4) {
        cursorSprite.width = w;
        cursorSprite.height = h;
        cursorSpriteCtx.putImageData(new ImageData(new Uint8ClampedArray(pixels), w, h), 0, 0);
        hasCursorSprite = true;
      }
    }
    drawCursor();
  }

  function drawCursor() {
    cursorCtx.clearRect(0, 0, cursorCanvas.width, cursorCanvas.height);
    if (!cursorPos.visible || !hasCursorSprite || !sourceWidth || !sourceHeight) return;
    const dpr = window.devicePixelRatio || 1;
    const { offsetX, offsetY, drawnW, drawnH } = getDrawnRect();
    const sx = (drawnW * dpr) / sourceWidth;
    const sy = (drawnH * dpr) / sourceHeight;
    const x = offsetX * dpr + (cursorPos.x - cursorPos.hotX) * sx;
    const y = offsetY * dpr + (cursorPos.y - cursorPos.hotY) * sy;
    cursorCtx.drawImage(cursorSprite, x, y, cursorSprite.width * sx, cursorSprite.height * sy);
  }

  resizeCursorOverlay();

  // MARK: - State & Transport Negotiation

  const canUseWebCodecs = Boolean(window.isSecureContext && typeof VideoDecoder === 'function');
  let streamMode = canUseWebCodecs ? 'h264' : 'jpeg';
  let hevcFailed = false;

  let ws = null;
  let welcome = null;
  let decoder = null;
  let decoderConfigured = false;
  let awaitingKeyframe = true;
  let touchEnabled = true;
  let hudTimer = null;
  let frameCounter = 0;
  let lastFpsTick = performance.now();
  let jpegDecoding = false;
  let pendingJpegPayload = null;
  let decodeStartTimes = new Map();
  let smoothedDecodeMs = 0;
  let lastKeyframeRequestMs = 0;
  let wakeLock = null;
  let pingInterval = null;
  let lastRttMs = 0;
  let serverInfo = { httpPort: 8080, httpsPort: 8443, httpsAvailable: false, preferredCodec: 'hevc' };

  function requestKeyframeThrottled() {
    const now = performance.now();
    if (now - lastKeyframeRequestMs < 250) return;
    lastKeyframeRequestMs = now;
    sendJSON({ cmd: 'keyframe' });
  }

  function recordDecodeLatency(ms) {
    if (ms >= 0 && ms < 500) {
      smoothedDecodeMs = smoothedDecodeMs === 0 ? ms : (smoothedDecodeMs * 0.8 + ms * 0.2);
    }
  }

  async function bootstrap() {
    try {
      const r = await fetch('/api/info');
      const info = await r.json();
      serverInfo = info;
      if (info.width && info.height) {
        sourceWidth = info.width;
        sourceHeight = info.height;
      }
      if (!canUseWebCodecs && info.httpsAvailable) {
        btnUpgrade.classList.remove('hidden');
        openHttpsLink.href = `https://${window.location.hostname}:${info.httpsPort}/`;
      }
      if (canUseWebCodecs && !hevcFailed && info.preferredCodec === 'hevc' && typeof VideoDecoder.isConfigSupported === 'function') {
        try {
          const support = await VideoDecoder.isConfigSupported({
            codec: 'hev1.1.6.L120.B0',
            codedWidth: 16,
            codedHeight: 16,
            optimizeForLatency: true,
            hardwareAcceleration: 'prefer-hardware'
          });
          if (support && support.supported) {
            streamMode = 'hevc';
          }
        } catch (_) {}
      }
    } catch (_) {}
    connect();
  }

  function showHUD(autoHide = true) {
    hudEl.classList.remove('hidden');
    clearTimeout(hudTimer);
    if (autoHide) {
      hudTimer = setTimeout(() => hudEl.classList.add('hidden'), 4500);
    }
  }

  function toggleHUD() {
    if (hudEl.classList.contains('hidden')) {
      showHUD(true);
    } else {
      hudEl.classList.add('hidden');
    }
  }

  async function requestWakeLock() {
    try {
      if ('wakeLock' in navigator && !wakeLock) {
        wakeLock = await navigator.wakeLock.request('screen');
        wakeLock.addEventListener('release', () => { wakeLock = null; });
      }
    } catch (_) {}
  }

  // MARK: - WebCodecs Decoder + JPEG Fallback

  function onWelcome(message) {
    welcome = message;
    sourceWidth = message.width;
    sourceHeight = message.height;
    if (!canUseWebCodecs) return;

    if (decoder) {
      try { decoder.close(); } catch (_) {}
      decoder = null;
    }

    const description = message.description ? b64(message.description) : undefined;
    decoder = new VideoDecoder({
      output: (frame) => {
        renderFrameToCanvas(frame, frame.displayWidth, frame.displayHeight);
        const startMs = decodeStartTimes.get(frame.timestamp);
        if (startMs !== undefined) {
          decodeStartTimes.delete(frame.timestamp);
          recordDecodeLatency(performance.now() - startMs);
        }
        frame.close();
        onFrameRendered();
      },
      error: () => {
        decoderConfigured = false;
        awaitingKeyframe = true;
        decodeStartTimes.clear();
        if (message.codecFamily === 'hevc' && !hevcFailed) {
          hevcFailed = true;
          streamMode = 'h264';
          modeBadge.textContent = 'Switching to H.264…';
          try { ws.close(); } catch (_) {}
          return;
        }
        requestKeyframeThrottled();
      }
    });

    const config = {
      codec: message.codec,
      codedWidth: message.width,
      codedHeight: message.height,
      optimizeForLatency: true,
      hardwareAcceleration: 'prefer-hardware'
    };
    if (description) config.description = description;
    decoder.configure(config);
    decoderConfigured = true;
    awaitingKeyframe = true;
  }

  function onVideo(payload) {
    if (!decoder || !decoderConfigured || decoder.state !== 'configured' || payload.byteLength < 10) return;
    const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
    const isKey = (payload[0] & 1) === 1;
    const timestampMs = Number(view.getBigInt64(1, true));
    const timestampUs = timestampMs * 1000;
    const annex = payload.subarray(9);

    if (awaitingKeyframe && !isKey) return;
    if (isKey) awaitingKeyframe = false;

    if (!isKey && decoder.decodeQueueSize > 1) {
      awaitingKeyframe = true;
      requestKeyframeThrottled();
      return;
    }

    const data = welcome?.description ? lengthPrefixed(annex) : annex;
    try {
      if (decodeStartTimes.size > 16) decodeStartTimes.clear();
      decodeStartTimes.set(timestampUs, performance.now());
      decoder.decode(new EncodedVideoChunk({
        type: isKey ? 'key' : 'delta',
        timestamp: timestampUs,
        data
      }));
    } catch (_) {
      awaitingKeyframe = true;
      decodeStartTimes.clear();
      requestKeyframeThrottled();
    }
  }

  function onJpeg(payload) {
    if (payload.byteLength <= 8) return;
    const jpegBytes = payload.subarray(8);
    if (jpegDecoding) {
      pendingJpegPayload = jpegBytes;
      return;
    }
    decodeJpegPayload(jpegBytes);
  }

  function decodeJpegPayload(jpegBytes) {
    jpegDecoding = true;
    const start = performance.now();
    const blob = new Blob([jpegBytes], { type: 'image/jpeg' });
    createImageBitmap(blob)
      .then((bitmap) => {
        if (!sourceWidth || !sourceHeight) {
          sourceWidth = bitmap.width;
          sourceHeight = bitmap.height;
        }
        renderFrameToCanvas(bitmap, bitmap.width, bitmap.height);
        bitmap.close();
        recordDecodeLatency(performance.now() - start);
        onFrameRendered();
      })
      .catch(() => {})
      .finally(() => {
        jpegDecoding = false;
        if (pendingJpegPayload) {
          const next = pendingJpegPayload;
          pendingJpegPayload = null;
          decodeJpegPayload(next);
        }
      });
  }

  function onFrameRendered() {
    connectingEl.classList.add('hidden');
    frameCounter++;
    const now = performance.now();
    if (now - lastFpsTick >= 1000) {
      const fps = Math.round((frameCounter * 1000) / (now - lastFpsTick));
      fpsBadge.textContent = `${fps} FPS`;
      frameCounter = 0;
      lastFpsTick = now;
    }
  }

  function handleBinaryPacket(arrayBuffer) {
    const bytes = new Uint8Array(arrayBuffer);
    if (bytes.length === 0) return;
    const type = bytes[0];
    const payload = bytes.subarray(1);
    if (type === MSG_WELCOME) {
      onWelcome(JSON.parse(new TextDecoder().decode(payload)));
    } else if (type === MSG_VIDEO) {
      onVideo(payload);
    } else if (type === MSG_JPEG) {
      onJpeg(payload);
    } else if (type === MSG_CURSOR) {
      onCursor(payload);
    } else if (type === MSG_STATS) {
      const s = JSON.parse(new TextDecoder().decode(payload));
      if (s.width && s.height) {
        sourceWidth = s.width;
        sourceHeight = s.height;
      }
    }
  }

  // MARK: - WebSocket Connection

  function sendBinary(type, payload) {
    if (!ws || ws.readyState !== WebSocket.OPEN) return;
    const bytes = new Uint8Array(1 + (payload?.length || 0));
    bytes[0] = type;
    if (payload) bytes.set(payload, 1);
    ws.send(bytes);
  }

  function sendHello() {
    const codecs = streamMode === 'jpeg'
      ? ['jpeg']
      : (streamMode === 'hevc' ? ['hevc', 'avc'] : ['avc']);
    const hello = {
      viewportWidth: Math.round(window.innerWidth || window.screen.width),
      viewportHeight: Math.round(window.innerHeight || window.screen.height),
      devicePixelRatio: Number(window.devicePixelRatio || 2),
      maxFps: 60,
      codecs,
      client: 'safari-pwa'
    };
    sendBinary(MSG_HELLO, new TextEncoder().encode(JSON.stringify(hello)));
  }

  function connect() {
    const proto = window.location.protocol === 'https:' ? 'wss' : 'ws';
    const url = `${proto}://${window.location.host}/ws?mode=${streamMode}`;

    statusDot.className = 'dot offline';
    modeBadge.className = 'badge';
    modeBadge.textContent = 'Connecting…';

    ws = new WebSocket(url);
    ws.binaryType = 'arraybuffer';

    ws.onopen = () => {
      statusDot.className = 'dot online';
      if (streamMode === 'hevc') {
        modeBadge.className = 'badge h264';
        modeBadge.textContent = 'HEVC 60fps';
      } else if (streamMode === 'h264') {
        modeBadge.className = 'badge h264';
        modeBadge.textContent = 'H.264 60fps';
      } else {
        modeBadge.className = 'badge';
        modeBadge.textContent = 'HTTP Mode';
      }
      connectingText.textContent = 'Waiting for Windows display frame…';
      showHUD(true);
      requestWakeLock();
      clearInterval(pingInterval);
      pingInterval = setInterval(() => {
        sendJSON({ cmd: 'ping', t: performance.now(), rttMs: lastRttMs });
      }, 1500);
    };

    ws.onmessage = (evt) => {
      if (evt.data instanceof ArrayBuffer) {
        handleBinaryPacket(evt.data);
      } else if (typeof evt.data === 'string') {
        try {
          const msg = JSON.parse(evt.data);
          if (msg.cmd === 'pong' && typeof msg.t === 'number') {
            lastRttMs = Math.max(0, performance.now() - msg.t);
            const oneWay = Math.round(lastRttMs / 2);
            const encMs = Math.round(Number(msg.encodeMs || 0));
            const decMs = Math.round(smoothedDecodeMs);
            const mbps = Number(msg.bitrateMbps || 0).toFixed(1);
            const dropped = Number(msg.dropped || 0);
            telemetryBadge.textContent = `${encMs}+${oneWay}+${decMs} ms • ${mbps} Mbps • ${dropped} drop`;
          } else if (msg.cmd === 'authRequired') {
            const cachedPin = sessionStorage.getItem('paddisplay_pin');
            if (cachedPin && cachedPin.length === 4) {
              sendJSON({ cmd: 'auth', pin: cachedPin });
            } else {
              authStatus.textContent = '';
              authModal.classList.remove('hidden');
              setTimeout(() => pinInput.focus(), 100);
            }
          } else if (msg.cmd === 'authOK') {
            authModal.classList.add('hidden');
            authStatus.textContent = '';
            sendHello();
            sendDisplayMetrics();
          } else if (msg.cmd === 'authFailed') {
            sessionStorage.removeItem('paddisplay_pin');
            authModal.classList.remove('hidden');
            authStatus.textContent = msg.reason || 'Incorrect PIN. Please try again.';
            pinInput.value = '';
            pinInput.focus();
          } else if (msg.cmd === 'authDenied') {
            authModal.classList.remove('hidden');
            authStatus.textContent = 'Connection request was denied on your PC.';
          }
        } catch (_) {}
      }
    };

    ws.onclose = () => {
      clearInterval(pingInterval);
      statusDot.className = 'dot offline';
      modeBadge.className = 'badge';
      modeBadge.textContent = 'Reconnecting…';
      connectingEl.classList.remove('hidden');
      connectingText.textContent = 'Reconnecting to Windows PC…';
      setTimeout(connect, 1200);
    };

    ws.onerror = () => {
      try { ws.close(); } catch (_) {}
    };
  }

  function sendJSON(obj) {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(obj));
    }
  }

  let metricsDebounceTimer = null;
  function sendDisplayMetrics() {
    const w = Math.round(window.innerWidth || window.screen.width);
    const h = Math.round(window.innerHeight || window.screen.height);
    const dpr = Number(window.devicePixelRatio || 2);
    if (w > 0 && h > 0) {
      sendJSON({ cmd: 'displayMetrics', width: w, height: h, dpr });
    }
  }

  function scheduleDisplayMetrics() {
    clearTimeout(metricsDebounceTimer);
    metricsDebounceTimer = setTimeout(sendDisplayMetrics, 250);
  }

  window.addEventListener('resize', () => {
    invalidateCanvasRect();
    resizeCursorOverlay();
    scheduleDisplayMetrics();
  });
  window.addEventListener('orientationchange', () => {
    invalidateCanvasRect();
    resizeCursorOverlay();
    scheduleDisplayMetrics();
  });
  document.addEventListener('fullscreenchange', () => {
    invalidateCanvasRect();
    resizeCursorOverlay();
  });

  // MARK: - Touch, Apple Pencil & Gesture Mapping

  function canvasNormalizedCoords(clientX, clientY) {
    const { offsetX, offsetY, drawnW, drawnH } = getDrawnRect();
    const x = Math.min(1, Math.max(0, (clientX - offsetX) / drawnW));
    const y = Math.min(1, Math.max(0, (clientY - offsetY) / drawnH));
    return { x, y };
  }

  let activeTouches = new Map();
  let isDragging = false;
  let longPressTimer = null;
  let twoFingerLastMid = null;
  let twoFingerMoved = false;

  canvas.addEventListener('touchstart', (e) => {
    e.preventDefault();
    requestWakeLock();

    // 3-finger tap toggles HUD
    if (e.touches.length === 3) {
      clearTimeout(longPressTimer);
      toggleHUD();
      return;
    }

    if (!touchEnabled) return;

    if (e.touches.length === 1) {
      const t = e.touches[0];
      const pt = canvasNormalizedCoords(t.clientX, t.clientY);
      activeTouches.set(t.identifier, { x: t.clientX, y: t.clientY });
      isDragging = true;
      sendJSON({ action: 'down', x: pt.x, y: pt.y });

      clearTimeout(longPressTimer);
      longPressTimer = setTimeout(() => {
        if (activeTouches.size === 1) {
          sendJSON({ action: 'up', x: pt.x, y: pt.y });
          sendJSON({ action: 'rightClick', x: pt.x, y: pt.y });
          isDragging = false;
        }
      }, 520);
    } else if (e.touches.length === 2) {
      clearTimeout(longPressTimer);
      if (isDragging) {
        const t0 = e.touches[0];
        const pt = canvasNormalizedCoords(t0.clientX, t0.clientY);
        sendJSON({ action: 'up', x: pt.x, y: pt.y });
        isDragging = false;
      }
      const midX = (e.touches[0].clientX + e.touches[1].clientX) / 2;
      const midY = (e.touches[0].clientY + e.touches[1].clientY) / 2;
      twoFingerLastMid = { x: midX, y: midY };
      twoFingerMoved = false;
    }
  }, { passive: false });

  canvas.addEventListener('touchmove', (e) => {
    e.preventDefault();
    if (!touchEnabled) return;

    if (e.touches.length === 1 && isDragging) {
      const t = e.touches[0];
      const prev = activeTouches.get(t.identifier);
      if (prev && Math.hypot(t.clientX - prev.x, t.clientY - prev.y) > 8) {
        clearTimeout(longPressTimer);
      }
      const pt = canvasNormalizedCoords(t.clientX, t.clientY);
      sendJSON({ action: 'drag', x: pt.x, y: pt.y });
    } else if (e.touches.length === 2 && twoFingerLastMid) {
      const midX = (e.touches[0].clientX + e.touches[1].clientX) / 2;
      const midY = (e.touches[0].clientY + e.touches[1].clientY) / 2;
      const dx = (midX - twoFingerLastMid.x) * 2.2;
      const dy = (midY - twoFingerLastMid.y) * 2.2;
      if (Math.hypot(dx, dy) > 2) {
        twoFingerMoved = true;
        const pt = canvasNormalizedCoords(midX, midY);
        sendJSON({ action: 'scroll', x: pt.x, y: pt.y, dx, dy });
        twoFingerLastMid = { x: midX, y: midY };
      }
    }
  }, { passive: false });

  canvas.addEventListener('touchend', (e) => {
    e.preventDefault();
    clearTimeout(longPressTimer);

    if (twoFingerLastMid && e.touches.length === 0) {
      if (!twoFingerMoved && touchEnabled) {
        const pt = canvasNormalizedCoords(twoFingerLastMid.x, twoFingerLastMid.y);
        sendJSON({ action: 'rightClick', x: pt.x, y: pt.y });
      }
      twoFingerLastMid = null;
      twoFingerMoved = false;
    }

    for (const t of e.changedTouches) {
      activeTouches.delete(t.identifier);
      if (isDragging && e.touches.length === 0 && touchEnabled) {
        const pt = canvasNormalizedCoords(t.clientX, t.clientY);
        sendJSON({ action: 'up', x: pt.x, y: pt.y });
        isDragging = false;
      }
    }
  }, { passive: false });

  // Desktop browser / Apple Pencil hover & wheel support
  canvas.addEventListener('pointermove', (e) => {
    if (!touchEnabled || e.pointerType === 'touch') return;
    const pt = canvasNormalizedCoords(e.clientX, e.clientY);
    sendJSON({ action: e.buttons ? 'drag' : 'move', x: pt.x, y: pt.y });
  });
  canvas.addEventListener('pointerdown', (e) => {
    if (!touchEnabled || e.pointerType === 'touch') return;
    const pt = canvasNormalizedCoords(e.clientX, e.clientY);
    sendJSON({ action: e.button === 2 ? 'rightClick' : 'down', x: pt.x, y: pt.y });
  });
  canvas.addEventListener('pointerup', (e) => {
    if (!touchEnabled || e.pointerType === 'touch') return;
    const pt = canvasNormalizedCoords(e.clientX, e.clientY);
    sendJSON({ action: 'up', x: pt.x, y: pt.y });
  });
  canvas.addEventListener('wheel', (e) => {
    if (!touchEnabled) return;
    e.preventDefault();
    const pt = canvasNormalizedCoords(e.clientX, e.clientY);
    sendJSON({ action: 'scroll', x: pt.x, y: pt.y, dx: -e.deltaX, dy: -e.deltaY });
  }, { passive: false });

  // MARK: - HUD & Modal Controls

  btnTouch.addEventListener('click', () => {
    touchEnabled = !touchEnabled;
    btnTouch.textContent = touchEnabled ? 'Touch: ON' : 'Touch: OFF';
    btnTouch.classList.toggle('active', touchEnabled);
    showHUD(true);
  });

  btnFit.addEventListener('click', () => {
    canvas.classList.toggle('fill');
    invalidateCanvasRect();
    drawCursor();
    btnFit.textContent = canvas.classList.contains('fill') ? 'Fill' : 'Fit';
    showHUD(true);
  });

  btnFullscreen.addEventListener('click', () => {
    if (!document.fullscreenElement) {
      document.documentElement.requestFullscreen?.().catch(() => {});
    } else {
      document.exitFullscreen?.().catch(() => {});
    }
    showHUD(true);
  });

  btnHide.addEventListener('click', () => hudEl.classList.add('hidden'));
  btnUpgrade.addEventListener('click', () => upgradeModal.classList.remove('hidden'));
  btnCloseModal.addEventListener('click', () => upgradeModal.classList.add('hidden'));

  function submitPIN() {
    const pin = (pinInput.value || '').trim();
    if (pin.length !== 4) {
      authStatus.textContent = 'Please enter all 4 digits.';
      return;
    }
    sessionStorage.setItem('paddisplay_pin', pin);
    authStatus.textContent = 'Verifying…';
    sendJSON({ cmd: 'auth', pin });
  }

  btnPinSubmit.addEventListener('click', submitPIN);
  pinInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') submitPIN();
  });
  pinInput.addEventListener('input', () => {
    if ((pinInput.value || '').trim().length === 4) {
      submitPIN();
    }
  });
  btnRequestApproval.addEventListener('click', () => {
    authStatus.textContent = 'Waiting for approval in PadDisplay on your PC…';
    sendJSON({ cmd: 'requestApproval' });
  });

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && (streamMode === 'h264' || streamMode === 'hevc')) {
      awaitingKeyframe = true;
      sendJSON({ cmd: 'keyframe' });
      requestWakeLock();
    }
  });

  // MARK: - Annex-B -> Length-Prefixed Helpers

  function lengthPrefixed(annex) {
    const nals = splitAnnex(annex);
    let size = 0;
    for (const nal of nals) size += 4 + nal.length;
    const out = new Uint8Array(size);
    const view = new DataView(out.buffer);
    let o = 0;
    for (const nal of nals) {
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

  bootstrap();
})();
