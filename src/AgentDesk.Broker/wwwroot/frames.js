/* Read-only wall previews, scoped to the current seat assignment and display. */
(() => {
  'use strict';

  let monitor = { seats: [], online: false };
  const streams = new Map();
  let timer;
  let disposed = false;

  function identify(seat) {
    return JSON.stringify([monitor.online, seat.taskId, seat.reservedTaskId, seat.taskWakePhase, seat.taskWakeTaskId, seat.leaseGeneration, seat.displayGeneration,
      seat.sessionId, seat.status, seat.online, seat.manualOwner, seat.remediating, seat.transitionPending, seat.nativeLogin,
      monitor.pendingLoginSeat === seat.id, monitor.pendingStartupSeat === seat.id, monitor.pendingShutdownSeat === seat.id, seat.shutdownStatus, seat.operatorSetup, seat.setupStatus, seat.showCursor,
      seat.capabilities?.includes('screenshot'), monitor.panic, monitor.uiToken]);
  }

  function releaseFrame(stream) {
    if (stream.frame) URL.revokeObjectURL(stream.frame.url);
    stream.frame = null;
  }

  function reset(stream) {
    stream.discarded = true;
    stream.capture?.abort();
    if (stream.decodingUrl) URL.revokeObjectURL(stream.decodingUrl);
    stream.decodingUrl = null;
    releaseFrame(stream);
  }

  function visible(node) {
    const box = node.getBoundingClientRect();
    return !document.hidden && box.width > 0 && box.height > 0 &&
      box.top < window.innerHeight && box.bottom > 0 && box.left < window.innerWidth && box.right > 0;
  }

  function availability(seat) {
    if (!monitor.online) return '监控连接已断开，正在重连';
    if (!monitor.uiToken) return '正在连接监控服务';
    if (seat.shutdownStatus || monitor.pendingShutdownSeat === seat.id) return seat.shutdownMessage || (seat.shutdownStatus === 'needs_attention' ? '工位关闭状态待核验' : '正在关闭工位');
    if (seat.taskWakePhase != null || seat.taskWakeTaskId != null) {
      const message = monitor.taskWakeMessage?.(seat);
      if (message) return message;
      switch (seat.taskWakePhase) {
        case 'quarantined': return '工位待人工核验，预览已暂停';
        case 'blocked': return '任务启动受阻，等待核验工位';
        case 'starting': return '正在启动任务工位，预览已暂停';
        case 'verifying': return '正在核验任务工位，预览已暂停';
        case 'unlocking': return '正在等待 Windows 解锁，预览已暂停';
        default: return '任务已预留工位，预览已暂停';
      }
    }
    if (seat.nativeLogin || monitor.pendingLoginSeat === seat.id) return '原生窗口接管期间，预览已暂停';
    const diagnostic = monitor.startupDiagnostic?.(seat);
    const startupMessage = diagnostic?.summary || seat.setupMessage;
    if (seat.operatorSetup && seat.setupStatus === 'waiting_setup') return startupMessage || '工位启动需要处理';
    if (monitor.pendingStartupSeat === seat.id || ['requested','starting'].includes(seat.setupStatus) || seat.operatorSetup) {
      return startupMessage || '正在启动工位，等待控制器就绪';
    }
    if (!seat.online) {
      if (seat.setupStatus === 'waiting_setup') return startupMessage || seat.error || '工位启动需要处理';
      if (diagnostic) return startupMessage;
      if (seat.previouslyEnrolled || seat.setupStatus === 'offline') return '工位离线。接管工位或分配任务时启动。';
      if (seat.setupStatus === 'unprovisioned' && seat.previouslyEnrolled === false) return '工位待创建。接管工位或分配任务时启动。';
      return seat.setupMessage || seat.error || '工位控制器尚未连接';
    }
    if (!seat.taskId && (seat.status !== 'idle' || seat.reservedTaskId || seat.transitionPending || seat.setupStatus === 'waiting_setup')) {
      return startupMessage || seat.error || (seat.reservedTaskId ? '等待分配已预留的工位' : '等待工位就绪');
    }
    if (!seat.capabilities?.includes('screenshot')) return '工位未提供屏幕捕获能力';
    return '';
  }

  function imageBox(img, frame) {
    const rect = img.getBoundingClientRect();
    const scale = Math.min(rect.width / frame.imageWidth, rect.height / frame.imageHeight);
    const width = frame.imageWidth * scale;
    const height = frame.imageHeight * scale;
    return { left: rect.left + (rect.width - width) / 2, top: rect.top + (rect.height - height) / 2, width, height };
  }

  function clearScreen(screen, message) {
    const img = screen.querySelector('img');
    const status = screen.querySelector('.frame-status');
    const pointer = screen.querySelector('.frame-pointer');
    const label = screen.querySelector('.mini-label');
    if (!img || !status || !pointer || !label) return;
    img.hidden = pointer.hidden = label.hidden = true;
    img.removeAttribute('src');
    if (status.textContent !== message) status.textContent = message;
    status.hidden = false;
  }

  function paintScreen(screen, stream) {
    const frame = stream.frame;
    const unavailable = availability(stream.seat);
    if (!frame || unavailable) {
      clearScreen(screen, unavailable || stream.message || '正在读取工位画面');
      return;
    }
    const img = screen.querySelector('img');
    const status = screen.querySelector('.frame-status');
    const pointer = screen.querySelector('.frame-pointer');
    const label = screen.querySelector('.mini-label');
    if (!img || !status || !pointer || !label) return;
    if (img.getAttribute('src') !== frame.url) img.setAttribute('src', frame.url);
    img.hidden = false;
    status.hidden = true;
    label.hidden = false;
    label.textContent = frame.width + ' × ' + frame.height + ' · 只读预览';
    pointer.hidden = true;
    if (stream.seat.showCursor && frame.cursor) {
      const bounds = imageBox(img, frame);
      const parent = screen.getBoundingClientRect();
      pointer.style.left = (bounds.left - parent.left - screen.clientLeft + bounds.width * frame.cursor.x / frame.width) + 'px';
      pointer.style.top = (bounds.top - parent.top - screen.clientTop + bounds.height * frame.cursor.y / frame.height) + 'px';
      pointer.hidden = false;
    }
  }

  async function responseError(response) {
    const payload = await response.json().catch(() => null);
    const message = payload?.error?.message ?? payload?.message ?? payload?.detail ?? payload?.error;
    return typeof message === 'string' && message ? message : 'HTTP ' + response.status;
  }

  function intHeader(headers, name) {
    const raw = headers.get(name);
    if (raw === null || !/^[0-9]+$/.test(raw)) return null;
    const number = Number(raw);
    return Number.isSafeInteger(number) ? number : null;
  }

  function draw(stream) {
    for (const screen of stream.screens) paintScreen(screen, stream);
  }

  async function capture(stream) {
    const seat = stream.seat;
    const controller = new AbortController();
    stream.capture = controller;
    const timeout = setTimeout(() => controller.abort(), 12000);
    // The broker interprets an empty expectedTaskId as a guard for an unassigned seat.
    const query = new URLSearchParams({ expectedTaskId: seat.taskId ?? '', leaseGeneration: String(seat.leaseGeneration) });
    let url;
    try {
      const response = await fetch('/api/ui/seats/' + encodeURIComponent(seat.id) + '/frame?' + query, {
        cache: 'no-store', credentials: 'same-origin', redirect: 'error',
        headers: { 'X-AgentDesk-UI': monitor.uiToken }, signal: controller.signal
      });
      if (stream.discarded) return;
      if (!response.ok) {
        const message = await responseError(response);
        if (!stream.discarded && [401, 409].includes(response.status)) monitor.onStale?.();
        throw new Error(message);
      }
      const generation = intHeader(response.headers, 'X-Display-Generation');
      if (generation === null || generation !== seat.displayGeneration) {
        if (!stream.discarded) monitor.onStale?.();
        throw new Error('显示尺寸已变化，正在更新');
      }
      const width = intHeader(response.headers, 'X-Capture-Width');
      const height = intHeader(response.headers, 'X-Capture-Height');
      if (!(width > 0 && height > 0)) throw new Error('工位未返回有效的画面尺寸');
      const blob = await response.blob();
      if (!['image/jpeg', 'image/png', 'image/webp'].includes(blob.type)) throw new Error('工位返回的画面格式不可读取');
      if (stream.discarded) return;
      url = URL.createObjectURL(blob);
      stream.decodingUrl = url;
      const decoded = new Image();
      decoded.src = url;
      await decoded.decode();
      if (stream.discarded) return;
      const x = intHeader(response.headers, 'X-Cursor-X');
      const y = intHeader(response.headers, 'X-Cursor-Y');
      const previous = stream.frame;
      stream.frame = { url, width, height, imageWidth: decoded.naturalWidth, imageHeight: decoded.naturalHeight,
        cursor: x !== null && y !== null && x < width && y < height ? { x, y } : null };
      url = null;
      stream.decodingUrl = null;
      stream.message = '';
      draw(stream);
      if (previous) URL.revokeObjectURL(previous.url);
    } catch (error) {
      if (!stream.discarded) {
        releaseFrame(stream);
        stream.message = '画面暂不可用 · ' + (error.name === 'AbortError' ? '读取超时' : error.message);
        draw(stream);
      }
    } finally {
      if (url && stream.decodingUrl === url) {
        URL.revokeObjectURL(url);
        stream.decodingUrl = null;
      }
      clearTimeout(timeout);
      stream.capture = null;
      const interval = seat.taskId ? 1500 : 2000;
      stream.next = Date.now() + (stream.message ? 2500 : interval);
    }
  }

  function reconcile() {
    clearTimeout(timer);
    if (disposed) return;
    const screens = [...document.querySelectorAll('[data-screen]')];
    const active = new Set();
    const linked = new Set();
    for (const seat of monitor.seats) {
      const matching = screens.filter(screen => screen.dataset.screen === seat.id && screen.dataset.task === (seat.taskId || ''));
      if (!matching.length) continue;
      active.add(seat.id);
      let stream = streams.get(seat.id);
      const id = identify(seat);
      if (!stream || stream.id !== id) {
        if (stream) reset(stream);
        stream = { id, next: 0 };
        streams.set(seat.id, stream);
      }
      stream.seat = seat;
      stream.screens = matching;
      for (const screen of matching) linked.add(screen);
      draw(stream);
      if (!availability(seat) && !stream.capture && Date.now() >= stream.next && matching.some(visible)) void capture(stream);
    }
    for (const [id, stream] of streams) {
      if (!active.has(id)) { reset(stream); streams.delete(id); }
    }
    for (const screen of screens) {
      if (!linked.has(screen)) clearScreen(screen, '工位分配已变化，正在更新');
    }
    timer = setTimeout(reconcile, document.hidden ? 3000 : 300);
  }

  function visibility() {
    if (document.hidden) {
      for (const stream of streams.values()) reset(stream);
      streams.clear();
    }
    reconcile();
  }

  function dispose() {
    disposed = true;
    clearTimeout(timer);
    for (const stream of streams.values()) {
      reset(stream);
      for (const screen of stream.screens) clearScreen(screen, '正在重新连接监控服务');
    }
    streams.clear();
    document.removeEventListener('visibilitychange', visibility);
  }

  document.addEventListener('visibilitychange', visibility);
  window.AgentDeskFrames = {
    sync(options) {
      if (disposed) {
        disposed = false;
        document.addEventListener('visibilitychange', visibility);
      }
      monitor = options;
      reconcile();
    },
    dispose
  };
})();
