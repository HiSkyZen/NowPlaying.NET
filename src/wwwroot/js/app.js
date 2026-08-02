(() => {
  'use strict';

  const artwork = document.getElementById('artwork');
  const ambientImageA = document.getElementById('ambientImageA');
  const ambientImageB = document.getElementById('ambientImageB');
  const ambientOverlay = document.getElementById('ambientOverlay');
  const ambientGlow = document.getElementById('ambientGlow');
  const player = document.querySelector('.player');
  const title = document.getElementById('title');
  const subtitle = document.getElementById('subtitle');
  const source = document.getElementById('source');
  const elapsed = document.getElementById('elapsed');
  const remaining = document.getElementById('remaining');
  const timeline = document.getElementById('timeline');
  const progressTrack = document.getElementById('progressTrack');
  const progressFill = document.getElementById('progressFill');
  const previousButton = document.getElementById('previousButton');
  const playPauseButton = document.getElementById('playPauseButton');
  const nextButton = document.getElementById('nextButton');
  const pauseIcon = document.getElementById('pauseIcon');
  const playIcon = document.getElementById('playIcon');
  const connectionState = document.getElementById('connectionState');
  const fullscreenButton = document.getElementById('fullscreenButton');
  const enterFullscreenIcon = document.getElementById('enterFullscreenIcon');
  const exitFullscreenIcon = document.getElementById('exitFullscreenIcon');
  const paletteCanvas = document.getElementById('paletteCanvas');
  const ambientCanvas = document.getElementById('ambientCanvas');
  const ambientPixelCanvas = document.createElement('canvas');
  ambientPixelCanvas.width = ambientCanvas.width * 8;
  ambientPixelCanvas.height = ambientCanvas.height * 8;

  const marqueeRows = [
    { container: title.parentElement, content: title, overflow: 0 },
    { container: subtitle.parentElement, content: subtitle, overflow: 0 }
  ];

  let state = null;
  let anchorPositionMs = 0;
  let anchorTime = performance.now();
  let lastPresentedPositionMs = 0;
  let currentTrackKey = '';
  let dragging = false;
  let dragRatio = 0;
  let seekGuard = null;

  let socket = null;
  let socketOpen = false;
  let lastWebSocketMessageAt = 0;
  let socketGeneration = 0;
  let reconnectDelay = 1000;
  let reconnectTimer = 0;
  let pollTimer = 0;
  let connectionMessageTimer = 0;

  let currentArtworkUrl = '';
  let ambientRevision = 0;
  let ambientInitialized = false;
  let activeAmbientObjectUrl = '';
  const ambientObjectUrls = new Set();

  let marqueeStartTime = performance.now();
  let marqueeTravelDuration = 0;
  let marqueeMeasureFrame = 0;
  const marqueePauseDuration = 1150;
  const marqueeSpeed = 24;

  let fullscreenChromeTimer = 0;
  const fullscreenChromeTimeout = 3000;

  document.body.classList.add('media-paused');

  function clamp(value, minimum, maximum) {
    return Math.min(maximum, Math.max(minimum, value));
  }

  function trackKey(media) {
    return [
      media.sourceAppId || '',
      media.title || '',
      media.artist || '',
      media.album || '',
      media.durationMs || 0
    ].join('\u001f');
  }

  function predictedPositionMs(now = performance.now()) {
    if (!state) {
      return 0;
    }

    if (dragging) {
      return Math.round(Math.max(0, state.durationMs || 0) * dragRatio);
    }

    let position = anchorPositionMs;
    if (state.isPlaying) {
      position += now - anchorTime;
    }

    if (state.durationMs > 0) {
      position = Math.min(position, state.durationMs);
    }

    return Math.max(0, position);
  }

  function reconcileClock(nextState, now) {
    const incomingPosition = Math.max(0, Number(nextState.positionMs) || 0);
    const nextTrackKey = trackKey(nextState);
    const trackChanged = !state || nextTrackKey !== currentTrackKey;
    const playbackChanged = !state || Boolean(nextState.isPlaying) !== Boolean(state.isPlaying);
    const predicted = predictedPositionMs(now);

    let reconciled = incomingPosition;

    if (!trackChanged && !playbackChanged && !dragging) {
      if (seekGuard && now < seekGuard.expiresAt && Math.abs(incomingPosition - seekGuard.positionMs) > 1200) {
        reconciled = predicted;
      } else {
        seekGuard = null;
        const drift = incomingPosition - predicted;
        const absoluteDrift = Math.abs(drift);

        if (!nextState.isPlaying) {
          reconciled = incomingPosition;
        } else if (absoluteDrift >= 2500) {
          reconciled = incomingPosition;
        } else if (absoluteDrift >= 700) {
          reconciled = predicted + drift * 0.12;
        } else {
          reconciled = predicted;
        }

        if (nextState.isPlaying) {
          reconciled = Math.max(lastPresentedPositionMs, reconciled);
        }
      }
    }

    anchorPositionMs = Math.max(0, reconciled);
    anchorTime = now;
    currentTrackKey = nextTrackKey;

    if (trackChanged) {
      lastPresentedPositionMs = anchorPositionMs;
    }
  }

  function applyState(nextState) {
    if (!nextState || typeof nextState !== 'object') {
      return;
    }

    if (state && Number(nextState.revision) < Number(state.revision)) {
      return;
    }

    const now = performance.now();
    reconcileClock(nextState, now);
    state = nextState;

    const nextTitle = nextState.title || '제목 없음';
    const nextSubtitle = buildSubtitle(nextState);
    const metadataChanged = title.textContent !== nextTitle || subtitle.textContent !== nextSubtitle;

    if (title.textContent !== nextTitle) {
      title.textContent = nextTitle;
    }
    if (subtitle.textContent !== nextSubtitle) {
      subtitle.textContent = nextSubtitle;
    }

    source.textContent = prettifySource(nextState.sourceAppId);
    source.hidden = !nextState.sourceAppId;

    player.classList.toggle('idle', !nextState.isAvailable);
    document.body.classList.toggle('media-playing', Boolean(nextState.isPlaying));
    document.body.classList.toggle('media-paused', !nextState.isPlaying);
    previousButton.disabled = !nextState.canPrevious;
    nextButton.disabled = !nextState.canNext;
    playPauseButton.disabled = !(nextState.canPlay || nextState.canPause);
    timeline.style.opacity = nextState.canSeek || nextState.durationMs > 0 ? '1' : '.55';

    pauseIcon.classList.toggle('hidden', !nextState.isPlaying);
    playIcon.classList.toggle('hidden', Boolean(nextState.isPlaying));

    if (metadataChanged) {
      updateMarqueeLayout(true);
    }

    const artUrl = nextState.artworkUrl || '/assets/placeholder.svg';
    if (artUrl !== currentArtworkUrl) {
      currentArtworkUrl = artUrl;
      artwork.style.opacity = '.18';
      artwork.onload = () => {
        artwork.style.opacity = '1';
        updateAmbient();
      };
      artwork.onerror = () => {
        if (!artwork.src.endsWith('/assets/placeholder.svg')) {
          artwork.src = '/assets/placeholder.svg';
        }
      };
      artwork.src = artUrl;
    }
  }

  function buildSubtitle(media) {
    const parts = [];
    if (media.artist) {
      parts.push(media.artist);
    }
    if (media.album && media.album !== media.artist) {
      parts.push(media.album);
    }
    return parts.length ? parts.join(' — ') : ' ';
  }

  function prettifySource(value) {
    if (!value) {
      return '';
    }

    const lower = value.toLowerCase();
    if (lower.includes('microsoft.zunemusic') || lower.includes('zunemusic')) {
      return '미디어 플레이어';
    }
    if (lower.includes('applemusic') || lower.includes('apple.music')) {
      return 'Apple Music';
    }
    if (lower.includes('spotify')) {
      return 'Spotify';
    }
    if (lower.includes('chrome')) {
      return 'Google Chrome';
    }
    if (lower.includes('msedge')) {
      return 'Microsoft Edge';
    }
    if (lower.includes('firefox')) {
      return 'Firefox';
    }
    if (lower.includes('vlc')) {
      return 'VLC';
    }

    const appId = value.split('!')[0];
    const pieces = appId.split(/[\\/.]/).filter(Boolean);
    return pieces.at(-1) || value;
  }

  function endpointEase(progress) {
    const easingZone = 0.12;
    const normalized = clamp(progress, 0, 1);

    if (normalized < easingZone) {
      const t = normalized / easingZone;
      return easingZone * (-t * t * t + 2 * t * t);
    }

    if (normalized > 1 - easingZone) {
      const t = (normalized - (1 - easingZone)) / easingZone;
      return (1 - easingZone) + easingZone * (-t * t * t + t * t + t);
    }

    return normalized;
  }

  function measuredTextWidth(element) {
    const range = document.createRange();
    range.selectNodeContents(element);
    const width = range.getBoundingClientRect().width;
    range.detach?.();
    return Math.ceil(width) + 2;
  }

  function updateMarqueeLayout(resetPhase = true) {
    cancelAnimationFrame(marqueeMeasureFrame);
    marqueeMeasureFrame = requestAnimationFrame(() => {
      let maximumOverflow = 0;

      for (const row of marqueeRows) {
        row.content.style.transform = 'translate3d(0,0,0)';
        row.content.style.width = '100%';
        row.content.style.minWidth = '100%';
        row.content.style.textAlign = 'center';
        row.container.classList.remove('is-overflowing');
        row.container.style.maskImage = 'none';
        row.container.style.webkitMaskImage = 'none';

        const containerWidth = row.container.getBoundingClientRect().width;
        const textWidth = measuredTextWidth(row.content);
        row.overflow = Math.max(0, textWidth - containerWidth);

        if (row.overflow > 0.5) {
          row.content.style.width = `${textWidth}px`;
          row.content.style.minWidth = '0';
          row.content.style.textAlign = 'left';
          row.container.classList.add('is-overflowing');
          maximumOverflow = Math.max(maximumOverflow, row.overflow);
        } else {
          row.overflow = 0;
        }
      }

      const nextDuration = maximumOverflow > 0 ? maximumOverflow / marqueeSpeed * 1000 : 0;
      const durationChanged = Math.abs(nextDuration - marqueeTravelDuration) > 1;
      marqueeTravelDuration = nextDuration;

      if (resetPhase || durationChanged) {
        marqueeStartTime = performance.now();
      }
    });
  }

  function marqueeProgress(now) {
    if (marqueeTravelDuration <= 0) {
      return 0;
    }

    const cycleDuration = marqueePauseDuration * 2 + marqueeTravelDuration * 2;
    const cycleTime = (now - marqueeStartTime) % cycleDuration;

    if (cycleTime < marqueePauseDuration) {
      return 0;
    }

    if (cycleTime < marqueePauseDuration + marqueeTravelDuration) {
      const linear = (cycleTime - marqueePauseDuration) / marqueeTravelDuration;
      return endpointEase(linear);
    }

    if (cycleTime < marqueePauseDuration * 2 + marqueeTravelDuration) {
      return 1;
    }

    const linear = (cycleTime - marqueePauseDuration * 2 - marqueeTravelDuration) / marqueeTravelDuration;
    return 1 - endpointEase(linear);
  }

  function updateMarquees(now) {
    const progress = marqueeProgress(now);

    for (const row of marqueeRows) {
      if (row.overflow <= 0) {
        row.content.style.transform = 'translate3d(0,0,0)';
        continue;
      }

      row.content.style.transform = `translate3d(${-row.overflow * progress}px,0,0)`;

      const fadeTransition = 0.10;
      const leftEdgeAlpha = 1 - clamp(progress / fadeTransition, 0, 1);
      const rightEdgeAlpha = 1 - clamp((1 - progress) / fadeTransition, 0, 1);
      const fadeWidth = clamp(row.container.clientWidth * 0.055, 9, 16);
      const mask = `linear-gradient(to right, rgba(0,0,0,${leftEdgeAlpha}) 0, #000 ${fadeWidth}px, #000 calc(100% - ${fadeWidth}px), rgba(0,0,0,${rightEdgeAlpha}) 100%)`;
      row.container.style.maskImage = mask;
      row.container.style.webkitMaskImage = mask;
    }
  }

  function renderTimeline(now) {
    const duration = state ? Math.max(0, Number(state.durationMs) || 0) : 0;
    const position = predictedPositionMs(now);
    const ratio = duration > 0 ? clamp(position / duration, 0, 1) : 0;

    progressFill.style.width = `${ratio * 100}%`;

    const elapsedSecond = Math.floor(position / 1000);
    const remainingSecond = Math.floor(Math.max(0, duration - position) / 1000);
    const nextElapsed = formatSeconds(elapsedSecond);
    const nextRemaining = `-${formatSeconds(remainingSecond)}`;

    if (elapsed.textContent !== nextElapsed) {
      elapsed.textContent = nextElapsed;
    }
    if (remaining.textContent !== nextRemaining) {
      remaining.textContent = nextRemaining;
    }

    timeline.setAttribute('aria-valuenow', String(Math.round(ratio * 100)));
    if (!dragging) {
      lastPresentedPositionMs = Math.max(lastPresentedPositionMs, position);
    }
  }

  function renderFrame(now) {
    renderTimeline(now);
    updateMarquees(now);
    requestAnimationFrame(renderFrame);
  }

  function formatSeconds(totalSeconds) {
    const safeSeconds = Math.max(0, totalSeconds);
    const hours = Math.floor(safeSeconds / 3600);
    const minutes = Math.floor((safeSeconds % 3600) / 60);
    const seconds = safeSeconds % 60;

    if (hours > 0) {
      return `${hours}:${pad(minutes)}:${pad(seconds)}`;
    }
    return `${minutes}:${pad(seconds)}`;
  }

  function pad(value) {
    return value < 10 ? `0${value}` : String(value);
  }

  async function post(path, body = null) {
    try {
      const response = await fetch(path, {
        method: 'POST',
        cache: 'no-store',
        headers: body === null ? undefined : { 'Content-Type': 'application/json' },
        body: body === null ? undefined : JSON.stringify(body)
      });
      return response.ok;
    } catch {
      return false;
    }
  }

  async function command(name) {
    const success = await post(`/api/control/${encodeURIComponent(name)}`);
    if (!success) {
      showConnection('명령 실패', false);
    }
  }

  function ratioFromClientX(clientX) {
    const rect = progressTrack.getBoundingClientRect();
    if (!rect.width) {
      return 0;
    }
    return clamp((clientX - rect.left) / rect.width, 0, 1);
  }

  function startDrag(event) {
    if (!state || !state.canSeek || state.durationMs <= 0) {
      return;
    }

    dragging = true;
    timeline.classList.add('dragging');
    dragRatio = ratioFromClientX(event.clientX);
    progressTrack.setPointerCapture(event.pointerId);
    event.preventDefault();
  }

  function updateDrag(event) {
    if (!dragging) {
      return;
    }
    dragRatio = ratioFromClientX(event.clientX);
    event.preventDefault();
  }

  async function finishDrag(event) {
    if (!dragging || !state) {
      return;
    }

    dragging = false;
    timeline.classList.remove('dragging');
    if (progressTrack.hasPointerCapture(event.pointerId)) {
      progressTrack.releasePointerCapture(event.pointerId);
    }

    const requested = Math.round(state.durationMs * dragRatio);
    anchorPositionMs = requested;
    anchorTime = performance.now();
    lastPresentedPositionMs = requested;
    seekGuard = { positionMs: requested, expiresAt: anchorTime + 1800 };

    const success = await post('/api/seek', { positionMs: requested });
    if (!success) {
      seekGuard = null;
      showConnection('탐색 실패', false);
    } else {
      scheduleImmediatePoll();
    }
  }

  function showConnection(message, persistent) {
    connectionState.textContent = message;
    connectionState.classList.add('visible');
    clearTimeout(connectionMessageTimer);

    if (!persistent) {
      connectionMessageTimer = setTimeout(() => {
        connectionState.classList.remove('visible');
      }, 1100);
    }
  }

  function connect() {
    clearTimeout(reconnectTimer);
    const generation = ++socketGeneration;

    if (socket) {
      try {
        socket.close();
      } catch {
        // The replacement connection below becomes authoritative.
      }
    }

    showConnection('연결 중', true);
    const scheme = window.location.protocol === 'https:' ? 'wss://' : 'ws://';

    try {
      socket = new WebSocket(`${scheme}${window.location.host}/ws`);
    } catch {
      scheduleReconnect();
      return;
    }

    socket.addEventListener('open', () => {
      if (generation !== socketGeneration) return;
      socketOpen = true;
      reconnectDelay = 1000;
      showConnection('연결됨', false);
    });

    socket.addEventListener('message', event => {
      if (generation !== socketGeneration) return;
      try {
        lastWebSocketMessageAt = performance.now();
        applyState(JSON.parse(event.data));
      } catch {
        showConnection('데이터 오류', true);
      }
    });

    socket.addEventListener('error', () => {
      if (generation !== socketGeneration) return;
      socketOpen = false;
      showConnection('연결 오류', true);
    });

    socket.addEventListener('close', () => {
      if (generation !== socketGeneration) return;
      socketOpen = false;
      showConnection('재연결 중', true);
      scheduleReconnect();
    });
  }

  function scheduleReconnect() {
    clearTimeout(reconnectTimer);
    const jitter = Math.random() * Math.min(400, reconnectDelay * 0.2);
    reconnectTimer = setTimeout(connect, reconnectDelay + jitter);
    reconnectDelay = Math.min(reconnectDelay * 1.7, 12000);
  }

  async function pollState(force = false) {
    const now = performance.now();
    const socketHealthy = socketOpen && now - lastWebSocketMessageAt < 4500;
    if (!force && socketHealthy) {
      return;
    }

    try {
      const response = await fetch('/api/state', { cache: 'no-store' });
      if (!response.ok) {
        throw new Error(`HTTP ${response.status}`);
      }
      applyState(await response.json());
    } catch {
      if (!socketOpen) {
        showConnection('재연결 중', true);
      }
    }
  }

  function schedulePolling() {
    clearTimeout(pollTimer);
    pollTimer = setTimeout(async () => {
      await pollState(false);
      schedulePolling();
    }, 2000);
  }

  function scheduleImmediatePoll() {
    setTimeout(() => pollState(true), 180);
  }

  function hideFullscreenChrome() {
    const buttonHasKeyboardFocus = fullscreenButton.matches(':focus-visible');
    const buttonHovered = fullscreenButton.matches(':hover');

    if (buttonHasKeyboardFocus || buttonHovered) {
      showFullscreenChrome(true);
      return;
    }

    document.body.classList.remove('fullscreen-chrome-visible');
    document.body.classList.toggle('ui-idle', Boolean(document.fullscreenElement));
  }

  function showFullscreenChrome(autoHide = true) {
    clearTimeout(fullscreenChromeTimer);
    document.body.classList.add('fullscreen-chrome-visible');
    document.body.classList.remove('ui-idle');

    if (autoHide) {
      fullscreenChromeTimer = setTimeout(hideFullscreenChrome, fullscreenChromeTimeout);
    }
  }

  async function toggleFullscreen() {
    showFullscreenChrome();

    try {
      if (document.fullscreenElement) {
        await document.exitFullscreen();
      } else {
        await document.documentElement.requestFullscreen({ navigationUI: 'hide' });
      }
    } catch {
      showConnection('전체화면을 사용할 수 없습니다', false);
    }
  }

  function updateFullscreenButton() {
    const active = Boolean(document.fullscreenElement);
    document.body.classList.toggle('fullscreen-active', active);
    enterFullscreenIcon.classList.toggle('hidden', active);
    exitFullscreenIcon.classList.toggle('hidden', !active);
    fullscreenButton.setAttribute('aria-label', active ? '전체화면 종료' : '전체화면으로 전환');
    fullscreenButton.title = active ? '전체화면 종료' : '전체화면';
    showFullscreenChrome();
  }

  async function updateAmbient() {
    try {
      const context = paletteCanvas.getContext('2d', { willReadFrequently: true });
      context.clearRect(0, 0, paletteCanvas.width, paletteCanvas.height);
      context.drawImage(artwork, 0, 0, paletteCanvas.width, paletteCanvas.height);

      const pixels = context.getImageData(0, 0, paletteCanvas.width, paletteCanvas.height).data;
      const palette = extractPalette(pixels);
      applyAmbientPalette(palette);
      installAmbientTexture(await createAmbientTexture());
    } catch {
      // Keep the previous ambient scene if the image cannot be sampled.
    }
  }

  function createAmbientTexture() {
    const context = ambientCanvas.getContext('2d');
    const width = ambientCanvas.width;
    const height = ambientCanvas.height;

    context.clearRect(0, 0, width, height);
    context.imageSmoothingEnabled = false;
    context.drawImage(artwork, 0, 0, width, height);

    const pixelContext = ambientPixelCanvas.getContext('2d');
    pixelContext.clearRect(0, 0, ambientPixelCanvas.width, ambientPixelCanvas.height);
    pixelContext.imageSmoothingEnabled = false;
    pixelContext.drawImage(
      ambientCanvas,
      0,
      0,
      width,
      height,
      0,
      0,
      ambientPixelCanvas.width,
      ambientPixelCanvas.height);

    return new Promise(resolve => {
      ambientPixelCanvas.toBlob(blob => {
        resolve(blob ? URL.createObjectURL(blob) : (currentArtworkUrl || '/assets/placeholder.svg'));
      }, 'image/png');
    });
  }

  function installAmbientTexture(textureUrl) {
    const revision = ++ambientRevision;
    activeAmbientObjectUrl = textureUrl.startsWith('blob:') ? textureUrl : '';
    if (activeAmbientObjectUrl) ambientObjectUrls.add(activeAmbientObjectUrl);
    const cssImage = `url("${escapeCssUrl(textureUrl)}")`;

    const releaseUnusedTextures = () => {
      for (const objectUrl of ambientObjectUrls) {
        if (objectUrl !== activeAmbientObjectUrl) {
          URL.revokeObjectURL(objectUrl);
          ambientObjectUrls.delete(objectUrl);
        }
      }
    };

    if (!ambientInitialized) {
      ambientImageA.style.backgroundImage = cssImage;
      ambientImageB.style.backgroundImage = cssImage;
      ambientInitialized = true;
      document.body.classList.add('ambient-ready');
      releaseUnusedTextures();
      return;
    }

    ambientImageA.style.opacity = '0';
    setTimeout(() => {
      if (revision !== ambientRevision) return;
      ambientImageA.style.backgroundImage = cssImage;
      ambientImageA.style.opacity = '.38';

      setTimeout(() => {
        if (revision !== ambientRevision) return;
        ambientImageB.style.opacity = '0';
        setTimeout(() => {
          if (revision !== ambientRevision) return;
          ambientImageB.style.backgroundImage = cssImage;
          ambientImageB.style.opacity = '.19';
          releaseUnusedTextures();
        }, 260);
      }, 860);
    }, 220);
  }

  function extractPalette(pixels) {
    const bins = new Map();
    const average = [0, 0, 0];
    let averageWeight = 0;

    for (let index = 0; index < pixels.length; index += 4) {
      const r = pixels[index];
      const g = pixels[index + 1];
      const b = pixels[index + 2];
      const alpha = pixels[index + 3];
      if (alpha < 96) continue;

      const maximum = Math.max(r, g, b);
      const minimum = Math.min(r, g, b);
      const saturation = maximum - minimum;
      const luminance = r * .2126 + g * .7152 + b * .0722;
      const middleBias = 1 - Math.min(1, Math.abs(luminance - 132) / 132);
      let weight = .22 + saturation / 74 + middleBias * .44;
      if (luminance < 16 || luminance > 244) weight *= .18;

      const key = `${r >> 5}:${g >> 5}:${b >> 5}`;
      const bin = bins.get(key) || { score: 0, r: 0, g: 0, b: 0 };
      bin.score += weight;
      bin.r += r * weight;
      bin.g += g * weight;
      bin.b += b * weight;
      bins.set(key, bin);

      average[0] += r * weight;
      average[1] += g * weight;
      average[2] += b * weight;
      averageWeight += weight;
    }

    const averageColor = averageWeight > 0
      ? prepareAmbientColor(average.map(value => value / averageWeight))
      : [91, 82, 122];

    const candidates = Array.from(bins.values())
      .filter(bin => bin.score > 0)
      .map(bin => ({
        score: bin.score,
        color: prepareAmbientColor([bin.r / bin.score, bin.g / bin.score, bin.b / bin.score])
      }))
      .sort((a, b) => b.score - a.score);

    const selected = [];
    for (const candidate of candidates) {
      if (selected.every(color => colorDistanceSquared(candidate.color, color) >= 2500)) {
        selected.push(candidate.color);
      }
      if (selected.length === 4) break;
    }

    while (selected.length < 4) {
      if (selected.length === 0) selected.push(averageColor);
      else if (selected.length === 1) selected.push(mix(averageColor, [61, 69, 137], .48));
      else if (selected.length === 2) selected.push(mix(averageColor, [139, 72, 132], .44));
      else selected.push(mix(averageColor, [166, 143, 151], .40));
    }

    return selected;
  }

  function prepareAmbientColor(color) {
    let result = [...color];
    const maximum = Math.max(...result);
    const minimum = Math.min(...result);
    const saturation = maximum - minimum;
    const luminance = result[0] * .2126 + result[1] * .7152 + result[2] * .0722;

    if (luminance > 188) {
      result = mix(result, [72, 69, 91], Math.min(.42, (luminance - 188) / 118 + .16));
    } else if (luminance < 48) {
      result = mix(result, [126, 118, 145], Math.min(.44, (48 - luminance) / 90 + .18));
    }

    if (saturation < 28) {
      result = mix(result, [102, 87, 129], .27);
    }

    return result.map(Math.round);
  }

  function colorDistanceSquared(a, b) {
    return (a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2;
  }

  function applyAmbientPalette(palette) {
    const [first, second, third, fourth] = palette;
    const deepA = mix(first, [24, 27, 48], .56);
    const deepB = mix(second, [28, 30, 62], .54);
    const deepC = mix(third, [45, 28, 57], .52);

    ambientOverlay.style.background =
      `radial-gradient(circle at 16% 20%,${rgba(first, .88)} 0%,${rgba(first, 0)} 46%),` +
      `radial-gradient(circle at 80% 18%,${rgba(second, .84)} 0%,${rgba(second, 0)} 48%),` +
      `radial-gradient(circle at 76% 82%,${rgba(third, .80)} 0%,${rgba(third, 0)} 49%),` +
      `radial-gradient(circle at 18% 80%,${rgba(fourth, .74)} 0%,${rgba(fourth, 0)} 50%),` +
      `linear-gradient(128deg,${rgb(deepA)} 0%,${rgb(deepB)} 53%,${rgb(deepC)} 100%)`;

    ambientGlow.style.background =
      `radial-gradient(ellipse at 25% 27%,${rgba(mix(first, [255,255,255], .32), .22)} 0%,${rgba(first, 0)} 36%),` +
      `radial-gradient(ellipse at 73% 72%,${rgba(mix(third, [255,255,255], .26), .15)} 0%,${rgba(third, 0)} 39%)`;
  }

  function mix(a, b, amount) {
    return [
      Math.round(a[0] * (1 - amount) + b[0] * amount),
      Math.round(a[1] * (1 - amount) + b[1] * amount),
      Math.round(a[2] * (1 - amount) + b[2] * amount)
    ];
  }

  function rgba(color, alpha) {
    return `rgba(${Math.round(color[0])},${Math.round(color[1])},${Math.round(color[2])},${alpha})`;
  }

  function rgb(color) {
    return `rgb(${Math.round(color[0])},${Math.round(color[1])},${Math.round(color[2])})`;
  }

  function escapeCssUrl(value) {
    return String(value).replace(/(["\\])/g, '\\$1');
  }

  previousButton.addEventListener('click', () => command('previous'));
  nextButton.addEventListener('click', () => command('next'));
  playPauseButton.addEventListener('click', () => command('toggle'));

  progressTrack.addEventListener('pointerdown', startDrag);
  progressTrack.addEventListener('pointermove', updateDrag);
  progressTrack.addEventListener('pointerup', finishDrag);
  progressTrack.addEventListener('pointercancel', finishDrag);

  fullscreenButton.addEventListener('click', toggleFullscreen);
  fullscreenButton.addEventListener('pointerenter', () => showFullscreenChrome(false));
  fullscreenButton.addEventListener('pointerleave', () => showFullscreenChrome(true));
  fullscreenButton.addEventListener('focus', () => showFullscreenChrome(false));
  fullscreenButton.addEventListener('blur', () => showFullscreenChrome(true));
  document.addEventListener('fullscreenchange', updateFullscreenButton);
  document.addEventListener('pointermove', () => showFullscreenChrome(true), { passive: true });
  document.addEventListener('pointerdown', () => showFullscreenChrome(true), { passive: true });
  document.addEventListener('keydown', () => showFullscreenChrome(true));

  if (!document.fullscreenEnabled) {
    fullscreenButton.hidden = true;
  }

  new ResizeObserver(() => updateMarqueeLayout(true)).observe(document.querySelector('.metadata'));

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) {
      pollState(true);
      if (!socketOpen) connect();
      updateMarqueeLayout(true);
    }
  });

  window.addEventListener('beforeunload', () => {
    clearTimeout(reconnectTimer);
    clearTimeout(pollTimer);
    socketGeneration += 1;
    if (socket) socket.close();
    for (const objectUrl of ambientObjectUrls) URL.revokeObjectURL(objectUrl);
    ambientObjectUrls.clear();
  });

  updateMarqueeLayout(true);
  if (document.fonts?.ready) {
    document.fonts.ready.then(() => updateMarqueeLayout(true));
  }
  updateFullscreenButton();
  requestAnimationFrame(renderFrame);
  connect();
  pollState(true);
  schedulePolling();
})();
