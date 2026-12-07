'use strict';

function takeLaunchTicket() {
  const parameters = new URLSearchParams(window.location.hash.slice(1));
  if (!parameters.has('ticket')) return '';
  const ticket = parameters.get('ticket') || '';
  window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search);
  return ticket;
}

let launchTicket = takeLaunchTicket();
let sessionExchange;
const launchInstruction = '请通过 AgentDesk 启动入口重新打开监控室。';

const id = (key) => document.getElementById(key);
const html = (value) => String(value ?? '').replace(/[&<>"']/g, c => ({
  '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
})[c]);
const icons = {
  power: '<path d="M12 2v9M6.3 5.5a8 8 0 1 0 11.4 0"/>',
  eye: '<path d="M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12Z"/><circle cx="12" cy="12" r="3"/>',
  pause: '<path d="M8 5v14M16 5v14"/>', play: '<path d="m8 5 11 7-11 7V5Z"/>',
  stop: '<rect x="5" y="5" width="14" height="14" rx="2"/>',
  mouse: '<rect x="6" y="2" width="12" height="20" rx="6"/><path d="M12 2v6"/>',
  unlock: '<rect x="4" y="10" width="16" height="11" rx="2"/><path d="M8 10V7a4 4 0 0 1 7.5-2M12 14v3"/>',
  return: '<path d="m9 4-6 6 6 6M3 10h12a5 5 0 0 1 0 10h-3"/>',
  settings: '<path d="M4 7h16M4 17h16"/><circle cx="9" cy="7" r="3" fill="currentColor"/><circle cx="15" cy="17" r="3" fill="currentColor"/>',
  plug: '<path d="M8 2v5M16 2v5M6 7h12v4a6 6 0 0 1-12 0V7ZM12 17v5"/>',
  up: '<path d="m6 12 6-6 6 6M12 6v13"/>', down: '<path d="m6 12 6 6 6-6M12 18V5"/>',
  jump: '<path d="M5 19 19 5M8 5h11v11"/>', x: '<path d="m6 6 12 12M18 6 6 18"/>',
  top: '<path d="M5 4h14M6 14l6-6 6 6M12 8v13"/>',
  layout: '<rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 10h18M10 10v11"/>',
  chevron: '<path d="m9 5 7 7-7 7"/>', check: '<path d="m5 12 4 4L19 6"/>',
  grip: '<path d="M9 5h.01M15 5h.01M9 12h.01M15 12h.01M9 19h.01M15 19h.01"/>',
  copy: '<rect x="8" y="8" width="12" height="12" rx="2"/><path d="M15 5V4H4v11h1"/>',
  display: '<rect x="2" y="3" width="20" height="14" rx="2"/><path d="M12 17v4M8 21h8"/>'
};
const icon = name => `<svg class="icon" aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round">${icons[name] ?? ''}</svg>`;
const labels = {
  idle: '空闲', offline: '未连接', queued: '排队中', running: '执行中', manual: '用户接管中',
  paused: '已暂停', waiting: '等待处理', cleaning: '清理中', completed: 'Agent 已完成',
  ended: '已结束', needs_attention: '需要处理'
};
const statusText = value => labels[value] ?? String(value ?? '未知状态');
const statusStyle = { idle: 'idle', offline: 'idle', paused: 'paused', manual: 'manual', waiting: 'wait', cleaning: 'cleaning', needs_attention: 'paused' };
const pad = n => String(n).padStart(2, '0');
const settings = () => state.snapshot?.settings ?? {};
const capacityLimit = () => settings().capacityLimit ?? 16;
const seats = () => state.snapshot?.seats ?? [];
const tasks = () => state.snapshot?.tasks ?? [];
const seatById = key => seats().find(s => s.id === key);
const taskById = key => tasks().find(t => t.id === key);
const queue = () => (state.snapshot?.queue ?? []).map(taskById).filter(Boolean);
const taskWaking = s => !!(s?.taskWakePhase || s?.taskWakeTaskId);
function reservedForWake(s) {
  if (!taskWaking(s)) return false;
  if (s.taskWakePhase !== 'quarantined') return true;
  if (s.nativeLogin) return !s.nativeLoginOwner && s.canLogin !== true;
  return (!s.online || s.operatorSetup) ? s.canStartLogin !== true : s.canLogin !== true;
}
const wakeTaskId = s => taskWaking(s) && s.taskWakePhase !== 'quarantined' ? s.taskWakeTaskId || s.reservedTaskId || s.taskId : null;
const wakingSeat = taskId => seats().find(s => wakeTaskId(s) === taskId);
const waitingQueue = () => queue().filter(t => !wakingSeat(t.id));
const wakeLabels = {
  reserved:'已预留工位', starting:'正在启动工位', verifying:'正在核验桌面',
  unlocking:'等待 Windows 解锁', blocked:'工位准备受阻', quarantined:'工位待核实'
};
function taskWakeMessage(s) {
  if (!taskWaking(s)) return '';
  switch (s.taskWakePhase) {
    case 'reserved': return '工位已为此任务预留，正在等待启动。';
    case 'starting': return '工位正在启动。如 Windows 提示登录，请在本机窗口输入凭据。核验通过后任务会自动继续。';
    case 'verifying': return '正在核对桌面、输入状态和最新画面，核验通过后任务会自动继续。';
    case 'unlocking': return '如 Windows 提示解锁，请在本机窗口完成。核验通过后任务会自动继续。';
    case 'blocked': return '任务正在等待工位就绪，暂不接收新的输入。';
    case 'quarantined': return '工位仍待核实，暂时无法分配任务。';
    default: return '正在准备任务工位。';
  }
}

function loadLayout() {
  try {
    const value = JSON.parse(localStorage.getItem('agentdesk.layout.v1'));
    if (value && Array.isArray(value.order) && value.sizes && typeof value.sizes === 'object') {
      return {order: value.order.filter(v => typeof v === 'string'), sizes: Object.assign(Object.create(null), value.sizes)};
    }
  } catch { /* private mode or cleared storage */ }
  return {order: [], sizes: Object.create(null)};
}

function rememberedSession() {
  try {return sessionStorage.getItem('agentdesk.operator') || '';} catch {return '';}
}

const state = {
  snapshot: null, online: false, authRequired: false, connectionError: '', operationError: '', token: rememberedSession(),
  integration: null, integrationRequest: 0, shutdownConfirmation: 0, tab: 'active', selection: null, view: null, busy: false, pendingSeat: null, panicPending: false, panicGoal: false, drag: null, resize: null,
  compatibilityExpanded: false, layout: loadLayout(), poll: 0, sequence: 0, failures: 0, toastTimer: 0
};

function storeLayout() {
  try {localStorage.setItem('agentdesk.layout.v1', JSON.stringify(state.layout));} catch {toast('浏览器无法保存布局，本次布局仍可用。');}
}

function toast(message) {
  id('toast').textContent = message;
  id('toast').classList.add('show');
  clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(() => id('toast').classList.remove('show'), 4000);
}

function setOperatorError(message) {
  state.operationError = String(message || '');
  const node = id('dialogError');
  node.hidden = !state.operationError;
  node.textContent = state.operationError;
  renderNotice();
}

function renderNotice() {
  const node = id('connectionAlert');
  const messages = [];
  if (state.authRequired) messages.push(launchInstruction);
  else if (state.connectionError) messages.push(`调度服务连接中断，正在重连。${state.snapshot ? '下方保留上次收到的工位状态。' : ''}${state.connectionError}`);
  const pause = pauseNotice();
  if (state.online && pause && pause !== '所有 Agent 输入已暂停') messages.push(pause);
  if (state.operationError && !id('dialog').open) messages.push(state.operationError);
  node.hidden = messages.length === 0;
  node.textContent = messages.join('　');
}

async function responseError(response) {
  let message = `${response.status} ${response.statusText}`.trim();
  try {
    const error = await response.json();
    message = error.message || error.detail || error.error?.message || (typeof error.error === 'string' && error.error) || message;
  } catch { /* proxy returned a non-JSON error */ }
  const problem = new Error(message);
  problem.status = response.status;
  return problem;
}

async function request(path, options = {}, jsonReviver) {
  const headers = new Headers(options.headers);
  if (state.token && path !== '/api/ui/session') headers.set('X-AgentDesk-UI', state.token);
  const response = await fetch(path, {
    cache: 'no-store', credentials: 'same-origin', redirect: 'error', signal: AbortSignal.timeout(options.method === 'POST' ? 65000 : 12000),
    ...options, headers
  });
  if (!response.ok) throw await responseError(response);
  if (response.status === 204) return {};
  return jsonReviver ? JSON.parse(await response.text(),jsonReviver) : response.json();
}

function rememberToken(token) {
  state.token = token;
  try {
    if (token) sessionStorage.setItem('agentdesk.operator', token);
    else sessionStorage.removeItem('agentdesk.operator');
  } catch { /* keep the current tab session in memory */ }
}

async function ensureOperatorSession() {
  if (sessionExchange) return sessionExchange;
  if (!launchTicket) {
    if (state.token) return;
    state.authRequired = true;
    throw new Error(launchInstruction);
  }
  const ticket = launchTicket;
  launchTicket = '';
  rememberToken('');
  sessionExchange = (async () => {
    try {
      const session = await request('/api/ui/session', {
        method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ticket})
      });
      if (!session.uiToken) throw new Error('调度服务未提供监控室会话。');
      rememberToken(session.uiToken);
    } catch {
      state.authRequired = true;
      throw new Error(launchInstruction);
    }
  })();
  try {await sessionExchange;} finally {sessionExchange = null;}
}

function expireSession() {
  rememberToken('');
  state.authRequired = true;
  state.snapshot = null;
  state.selection = null;
  state.integration = null;
  state.integrationRequest++;
  state.operationError = '';
  if (state.view) {
    state.view = null;
    id('dialog').close();
    id('dialogBody').replaceChildren();
    id('dialogBody')._markup = null;
  }
}

function schedule(delay) {
  clearTimeout(state.poll);
  state.poll = setTimeout(refresh, delay);
}

window.addEventListener('hashchange', async () => {
  const nextTicket = takeLaunchTicket();
  if (!nextTicket) return;
  clearTimeout(state.poll);
  state.sequence++;
  state.online = false;
  expireSession();
  state.authRequired = false;
  state.connectionError = '';
  render();
  launchTicket = nextTicket;
  if (sessionExchange) await sessionExchange.catch(() => {});
  await refresh();
});

async function refresh() {
  clearTimeout(state.poll);
  const seq = ++state.sequence;
  try {
    await ensureOperatorSession();
    if (seq !== state.sequence) return;
    const snapshot = await request('/api/state');
    if (seq !== state.sequence) return;
    if (!snapshot.settings || !Array.isArray(snapshot.seats) || !Array.isArray(snapshot.tasks) || !Array.isArray(snapshot.queue)) {
      throw new Error('调度服务返回了无法读取的工位状态。');
    }
    state.snapshot = snapshot;
    state.online = true;
    state.authRequired = false;
    state.connectionError = '';
    state.failures = 0;
  } catch (error) {
    if (seq !== state.sequence) return;
    state.online = false;
    state.failures++;
    state.connectionError = error.message;
    if (state.authRequired || error.status === 401 || error.status === 403) expireSession();
  }
  render();
  if (!state.authRequired) schedule(state.online ? (document.hidden ? 5000 : 1600) : Math.min(10000, 1000 * 2 ** Math.min(state.failures, 4)));
}

async function mutate(path, body, after, pendingSeat = null) {
  if (locked()) return;
  const viewAtSubmit = state.view;
  state.busy = true;
  state.pendingSeat = pendingSeat;
  setOperatorError('');
  render();
  try {
    await request(path, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
    if (after && viewAtSubmit === state.view) after();
  } catch (error) {
    setOperatorError(`操作未确认。${error.message}`);
  } finally {
    await refresh();
    state.busy = false;
    state.pendingSeat = null;
    render();
  }
}

async function setPanic() {
  if (!state.online || state.panicPending || (state.busy && settings().panic)) return;
  state.panicPending = true;
  state.panicGoal = !settings().panic;
  setOperatorError('');
  render();
  try {
    await request('/api/ui/settings', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({panic:state.panicGoal})});
  } catch (error) {
    setOperatorError(`全局输入状态未确认。${error.message}`);
  } finally {
    await refresh();
    state.panicPending = false;
    render();
  }
}

const seatGuards = s => ({expectedTaskId: s.taskId ?? null, leaseGeneration: s.leaseGeneration});
const immutableGuard = s => ({id: s.id, ...seatGuards(s)});
const sameGuard = (s, guard) => !!s && !!guard && s.id === guard.id && (s.taskId ?? null) === guard.expectedTaskId && s.leaseGeneration === guard.leaseGeneration;
const seatRoute = (s, action) => `/api/ui/seats/${encodeURIComponent(s.id)}/${action}`;
const taskRoute = (t, action) => `/api/ui/tasks/${encodeURIComponent(t.id)}/${action}`;
const queueRoute = (t, action) => `/api/ui/queue/${encodeURIComponent(t.id)}/${action}`;
const locked = () => !state.online ? '等待调度服务连接' : state.busy || state.panicPending ? '正在提交操作' : '';
const cap = (s, name) => (s?.capabilities ?? []).includes(name);
const reasonAttr = (reason, title) => `${reason ? ' disabled' : ''} title="${html(reason || title)}"`;
const dataId = value => ` data-id="${html(value)}"`;
const seatControlActions = new Set(['native-start','native-open','native-return','shutdown','pause','resume','end','retry-cleanup','cleanup-report','resolution','initial-resolution','showCursor']);

function seatData(s) {
  return `${dataId(s.id)} data-task="${html(s.taskId || '')}" data-lease="${html(s.leaseGeneration)}"`;
}

function actionData(action,key) {
  if (action === 'confirm-shutdown') return `${dataId(key)} data-confirm="${state.view.confirmation}"`;
  const s = seatControlActions.has(action) && seatById(key);
  return s ? seatData(s) : dataId(key);
}

const control = (action, key, glyph, label, reason = '', css = '') => `<button class="${css}" data-action="${action}"${actionData(action,key)}${reasonAttr(reason, label)} aria-label="${html(label)}">${icon(glyph)}<span>${html(label)}</span></button>`;

const iconControl = (action, key, glyph, label, reason = '', css = '') => `<button class="icon-button ${css}" data-action="${action}"${actionData(action,key)}${reasonAttr(reason, label)} aria-label="${html(label)}">${icon(glyph)}</button>`;

function labelSeat(s) {
  if (s?.name && s.name !== s.id) return s.name;
  const slot = /^seat-(\d+)$/.exec(s?.id);
  return slot ? '工位 ' + slot[1] : s?.id || '工位';
}
function seatSubtitle(s) {
  if (s.shutdownStatus || taskWaking(s)) return seatStatus(s);
  if (nativeLoginPhase(s)) return 'Windows 原生桌面';
  if (controllerStarting(s)) return s.setupOwner ? '正在为本页启动工位' : '正在启动工位控制器';
  if (s.reservedTaskId) return '为排队任务预留';
  if (s.setupStatus === 'waiting_setup') return '工位启动需要处理';
  if (!s.online && (s.previouslyEnrolled || s.setupStatus === 'offline')) return '控制器未运行，需要先启动';
  if (s.setupStatus === 'unprovisioned' && s.previouslyEnrolled === false) return '新工位，可按需启动';
  return s.online ? '等待外部 Agent 申请' : '后端尚未连接';
}
const readableError = value => typeof value === 'string' ? value : value?.message || '';
const seatConnectionError = s => !s.online && !s.previouslyEnrolled && ['unprovisioned', 'requested', 'starting'].includes(s.setupStatus) ? '' : readableError(s.error);

function startupDiagnostic(seat) {
  const candidates = [seat.setupMessage];
  if (seat.nativeLogin === 'needs_attention') candidates.push(seat.nativeLoginMessage);
  if (!seat.online || seat.setupStatus === 'waiting_setup') candidates.push(readableError(seat.error));
  const raw = candidates.find(value => typeof value === 'string' && /\bextended\s*=\s*16\b(?!\.\d)/i.test(value));
  if (!raw) return null;
  return {summary:'Windows 未能启动此工位的图形桌面。其他工位可继续使用。',raw};
}

function startupErrorMarkup(diagnostic, fallback) {
  if (!diagnostic) return fallback ? `<p class="attention">${html(fallback)}</p>` : '';
  return `<p class="attention">${html(diagnostic.summary)}图形进程异常退出（扩展代码 16）。</p>
    <details class="startup-diagnostic"><summary>原始错误</summary><pre>${html(diagnostic.raw)}</pre></details>`;
}

function controllerStarting(s) {
  if (s.nativeLogin) return false;
  if (state.pendingSeat?.id === s.id && state.pendingSeat.action === 'start-login') return true;
  return ['requested','starting'].includes(s.setupStatus) || (s.operatorSetup && !s.canStartLogin && s.setupStatus !== 'waiting_setup');
}

function startupReason(s) {
  if (locked()) return locked();
  if (reservedForWake(s)) return taskWakeMessage(s);
  if (controllerStarting(s)) return s.setupMessage || '正在启动工位，请等待控制器确认';
  if (s.canStartLogin === true && !s.taskId && (!s.online || s.operatorSetup) && !s.nativeLogin) return '';
  if (s.startupUnavailableReason) return s.startupUnavailableReason;
  if (s.operatorSetup && !s.setupOwner) return '此工位启动请求由另一监控室管理';
  if (s.taskId) return '此工位仍有任务，等待原控制器恢复';
  if (s.canStartLogin === undefined) return '当前调度服务未提供手动启动工位功能';
  return '当前工位无法启动，请查看工位状态';
}

function nativeLoginPhase(s) {
  if (state.pendingSeat?.id === s.id && state.pendingSeat.taskId === (s.taskId ?? null)) {
    if (state.pendingSeat.action === 'login') return 'opening';
    if (state.pendingSeat.action === 'login-return') return 'checking';
  }
  return s.nativeLogin || '';
}

function nativeLoginReason(s, action) {
  if (locked()) return locked();
  if (reservedForWake(s)) return taskWakeMessage(s);
  const phase = s.nativeLogin;
  if (!phase && (s.operatorSetup || controllerStarting(s))) return '正在准备工位';
  if (phase === 'opening' || phase === 'checking' || s.transitionPending) return '正在等待工位确认';
  if (action === 'login-return') {
    if (!['active','needs_attention'].includes(phase)) return '原生桌面尚未打开';
    if (s.nativeLoginOwner) return '';
    return s.canLogin ? '请先接手原生桌面' : '请由打开此工位的监控室返回';
  }
  if (s.canLogin === true) return '';
  if (phase && !s.nativeLoginOwner) return '此工位由另一监控室接管';
  if (s.shutdownStatus) return s.shutdownMessage || '请先等待关闭工位核验完成';
  if (s.nativeLoginMessage) return s.nativeLoginMessage;
  if (s.canLogin === undefined) return '当前服务未提供原生接管入口';
  if (!s.online) return s.setupMessage || '等待工位启动';
  if (!cap(s,'native_login')) return '当前控制器未提供原生接管入口';
  return '此工位暂时无法接管';
}

function nativeEntry(s) {
  const cold = !s.nativeLogin && (!s.online || s.operatorSetup || controllerStarting(s));
  const action = cold ? 'native-start' : 'native-open';
  return {action, reason: cold ? startupReason(s) : nativeLoginReason(s,'login')};
}

function seatStatus(s) {
  if (s.shutdownStatus === 'closing' || state.pendingSeat?.id === s.id && state.pendingSeat.action === 'shutdown') return '正在关闭工位';
  if (s.shutdownStatus === 'needs_attention') return '关闭需要核验';
  if (taskWaking(s) && (reservedForWake(s) || !nativeLoginPhase(s))) return wakeLabels[s.taskWakePhase] || '正在准备工位';
  const phase = nativeLoginPhase(s);
  if (phase) return ({opening:'正在打开工位',active:'原生接管中',checking:'正在返回监控',needs_attention:'接管需要处理'})[phase] || '原生接管中';
  if (controllerStarting(s)) return s.setupStatus === 'requested' ? '等待启动' : '启动中';
  if (!s.taskId && s.setupStatus === 'waiting_setup') return '启动需要处理';
  if (!s.taskId && !s.online && (s.previouslyEnrolled || s.setupStatus === 'offline')) return '控制器离线';
  if (!s.online && s.setupStatus === 'unprovisioned' && s.previouslyEnrolled === false) return '待创建';
  if (state.pendingSeat?.id === s.id && state.pendingSeat.taskId === s.taskId && state.pendingSeat.action === 'pause') return '正在暂停';
  if (s.transitionPending && s.status === 'paused') return '正在暂停';
  if (s.status === 'paused' && s.inputReleasePending) return '输入已锁定，待确认释放';
  if (s.remediating) return '人工处理遗留窗口';
  if (taskById(s.taskId)?.disconnected && s.status === 'paused') return 'Agent 失联，已暂停';
  return statusText(s.status);
}

function pauseNotice() {
  if (state.panicPending && !state.panicGoal) return '正在恢复输入，请等待调度服务确认。';
  if (state.panicPending || (settings().panic && seats().some(s=>s.transitionPending))) {
    return '正在暂停所有 Agent 输入，等待已提交的操作结束并确认按键释放。';
  }
  if (settings().panic && seats().some(s=>s.inputReleasePending && s.taskId)) {
    return '全局已阻止新的 Agent 输入。部分工位尚未确认按键释放，请展开对应工位的选项。';
  }
  if (settings().panic) return '所有 Agent 输入已暂停';
  const pausing = seats().find(s=>seatStatus(s) === '正在暂停');
  return pausing ? labelSeat(pausing) + '正在暂停，等待已提交的操作结束并确认按键释放。' : '';
}

const isCleanupOutcome = outcome => ['ended', 'completed', 'queued'].includes(outcome);

function pendingCleanup(s, task = taskById(s?.taskId)) {
  return s?.status === 'needs_attention' && !!s.taskId && isCleanupOutcome(task?.pendingOutcome ?? s.pendingOutcome);
}

function actionReason(s, action) {
  const blocked = locked();
  if (blocked) return blocked;
  if (!s) return '工位已变更';
  if (taskWaking(s)) return taskWakeMessage(s);
  if (controllerStarting(s) || s.operatorSetup) return '工位正为启动请求保留';
  if (nativeLoginPhase(s)) return '请先关闭原生桌面或选择“返回监控”';
  if (!s.taskId) return '当前工位空闲';
  const t = taskById(s.taskId);
  if (s.transitionPending) return '工位正在切换控制权，等待后端确认';
  if (s.remediating) return '先结束遗留窗口处理，再按原结果重试清理';
  if (action === 'retry-cleanup') {
    if (!s.online) return '等待原子桌面重新连接';
    return pendingCleanup(s,t) ? '' : '没有可重试的清理操作';
  }
  if (s.status === 'cleaning') return '正在清理工位';
  if (pendingCleanup(s,t)) return action === 'end' ? '工位已进入清理流程，请重试清理' : '任务正在等待清理';
  if (action === 'end') return ['running', 'paused', 'waiting', 'manual', 'needs_attention'].includes(s.status) ? '' : '当前状态无法结束';
  if (s.status === 'needs_attention') return readableError(s.error) || '先处理工位异常';
  if (!s.online) return '子桌面尚未连接';
  if (settings().panic) return '所有 Agent 输入已暂停';
  if (action === 'pause') return s.status === 'running' ? '' : '只有执行中的任务可暂停';
  if (action === 'resume' && t?.disconnected) return '请等待 Agent 重新连接';
  if (action === 'resume') return s.status === 'paused' ? '' : '只有已暂停的任务可继续';
  return '';
}

function targetReason(s) {
  if (locked()) return locked();
  if (!s) return '工位已变更';
  if (taskWaking(s)) return taskWakeMessage(s);
  if (controllerStarting(s) || s.operatorSetup) return '工位正为启动请求保留';
  if (nativeLoginPhase(s)) return '工位正在原生接管';
  if (settings().allocationPaused || settings().panic) return '分配或输入已暂停';
  if (!s.online) return '子桌面尚未连接';
  if (s.retiring) return '工位已标记收缩';
  if (s.transitionPending || s.remediating) return '工位正在切换或处理遗留窗口';
  if (s.eligibleForAssignment === false || seats().some(other => other.id !== s.id && other.taskId && s.sessionId != null && s.sessionId === other.sessionId)) return '子桌面还不能分配';
  if (s.reservedTaskId) return '工位已预留';
  if (!['idle', 'running', 'paused'].includes(s.status)) return statusText(s.status);
  if (taskById(s.taskId)?.checkpointRequested) return '正在等待 Agent 保存进度';
  return '';
}
function queueReservation(taskId) {
  return seats().find(s=>s.reservedTaskId === taskId);
}

function pauseAction(s) {
  const resume = s.status === 'paused';
  return {action: resume ? 'resume' : 'pause', glyph: resume ? 'play' : 'pause', label: resume ? '继续' : '暂停'};
}

function screenMarkup(s) {
  return `<button type="button" class="screen" data-screen="${html(s.id)}" data-task="${html(s.taskId || '')}">
    <img alt="${html(labelSeat(s))}桌面预览" draggable="false" hidden><span class="frame-status" role="status">正在读取工位状态…</span>
    <i class="frame-pointer" hidden></i><span class="mini-label"></span></button>`;
}

function swapMarkup(node, markup) {
  if (node._markup === markup) return;
  node.innerHTML = markup;
  node._markup = markup;
}

function slotSize(s) {
  const saved = state.layout.sizes[s.id] || {};
  return {
    cols: Number.isInteger(saved.cols) ? Math.min(12, Math.max(3, saved.cols)) : (window.innerWidth <= 1200 ? 6 : Math.max(3, Math.floor(12 / Math.max(2, Math.min(4, settings().maxSeats ?? 4))))),
    rows: Number.isInteger(saved.rows) ? Math.min(16, Math.max(5, saved.rows)) : 7
  };
}

function orderedSeats() {
  const available = new Map(seats().filter(s => !s.retiring || seatInUse(s)).map(s=>[s.id,s]));
  const order = [...new Set([...state.layout.order, ...available.keys()])];
  return order.map(id=>available.get(id)).filter(Boolean);
}

function seatInUse(s) {
  return !!(s.shutdownStatus || taskWaking(s) || s.taskId || s.reservedTaskId || s.nativeLogin || s.operatorSetup || s.transitionPending || ['requested','starting'].includes(s.setupStatus));
}

function seatCard(s) {
  const card = document.createElement('article');
  card.className = 'station';
  card.dataset.seat = s.id;
  card.innerHTML = `<div class="card-head"><div class="seat-title" draggable="true" tabindex="0" title="拖动排序，或按 Alt 加左右方向键" aria-label="${html(labelSeat(s))}排序">${icon('grip')}<strong></strong></div><span class="pill"></span></div>
    <div class="meta"><div class="task-name"></div><div class="agent-line"><span></span><time></time></div></div>
    ${screenMarkup(s)}<div class="tile-note" hidden></div><div class="seat-actions"></div>
    <details class="seat-options"><summary>工位选项</summary><div class="seat-options-body"></div></details>
    <div class="pick-status" hidden></div>
    <span class="resize-grip" role="button" tabindex="0" title="拖动或使用方向键调整大小" aria-label="调整工位预览大小">◢</span>`;
  return card;
}

function updateCard(card, s) {
  const wake = taskWaking(s);
  const t = taskById(wake ? wakeTaskId(s) : s.taskId);
  const pick = !!state.selection;
  const why = targetReason(s);
  const size = slotSize(s);
  if (!state.resize || state.resize.seatId !== s.id) {
    card.style.setProperty('--cols', size.cols);
    card.style.setProperty('--rows', size.rows);
  }
  card.classList.toggle('pickable', pick && !why);
  if (pick) {
    card.tabIndex = why ? -1 : 0;
    card.setAttribute('aria-label', labelSeat(s) + (why ? '，' + why : '，可选为插队目标'));
  } else {
    card.removeAttribute('tabindex');
    card.removeAttribute('aria-label');
  }
  card.classList.toggle('drop-target', state.drag?.over === s.id);
  card.querySelector('.seat-title strong').textContent = labelSeat(s);
  const pill = card.querySelector('.pill');
  pill.textContent = seatStatus(s);
  const loginPhase = nativeLoginPhase(s);
  pill.className = `pill ${wake || loginPhase ? 'wait' : statusStyle[s.status] || ''}`;
  card.querySelector('.task-name').textContent = t?.title || seatSubtitle(s);
  card.querySelector('.agent-line > span').textContent = t?.agentName || t?.clientId ||
    (wake ? '' : s.online ? (s.sessionId != null ? 'Windows 会话 ' + s.sessionId : '已连接') : (s.previouslyEnrolled && s.lastSessionId > 0 ? '上次 Windows 会话 ' + s.lastSessionId : '按需连接'));
  const startedAt = new Date(t?.startedAt);
  card.querySelector('.agent-line time').textContent = t?.startedAt && Number.isFinite(startedAt.getTime()) ? startedAt.toLocaleTimeString('zh-CN', {hour: '2-digit', minute: '2-digit'}) + ' 开始' : '';
  const cleanupPending = pendingCleanup(s);
  card.classList.toggle('cleanup-pending',cleanupPending);
  renderCardControls(card,s,pick,wake,cleanupPending);

  const note = card.querySelector('.tile-note');
  const error = seatConnectionError(s) || readableError(t?.error);
  const noteText = s.shutdownMessage || (loginPhase ? s.nativeLoginMessage || '关闭原生窗口后，调度服务会核验工位并恢复监控。' : '') ||
    (seatStatus(s) === '正在暂停' ? '等待已提交的输入结束并确认按键释放' : '') ||
    (cleanupPending ? error || '工位清理尚未通过。' : '') || s.setupMessage || error ||
    (t?.checkpointRequested ? '等待 Agent 确认检查点' : s.reservedTaskId ? `预留给「${taskById(s.reservedTaskId)?.title || s.reservedTaskId}」` : s.retiring ? '任务结束后收缩工位池' : '');
  const diagnostic = startupDiagnostic(s);
  const showWake = wake && (!loginPhase || reservedForWake(s));
  note.textContent = showWake ? taskWakeMessage(s) : diagnostic ? diagnostic.summary : noteText;
  note.title = showWake ? readableError(s.taskWakeMessage) || note.textContent : diagnostic ? diagnostic.raw : noteText;
  const diagnosticOnScreen = diagnostic && !loginPhase && (!s.online || s.setupStatus === 'waiting_setup');
  note.hidden = !note.textContent || (!wake && !!diagnosticOnScreen);
  const picker = card.querySelector('.pick-status');
  picker.hidden = !pick;
  picker.className = `pick-status ${why ? 'pick-reason' : 'pick-action'}`;
  if (pick) swapMarkup(picker, why ? html(why) : `<button data-action="pick"${dataId(s.id)}>${s.taskId ? '替换这个工位' : '分配到此工位'}</button><span aria-hidden="true">→</span>`);
}

function renderWall() {
  const wall = id('wall');
  const items = orderedSeats();
  if (!items.length) {
    id('selectionInstruction').hidden = true;
    const message = state.online ? (capacityLimit() === 0 ? '当前配置中没有工位控制器。' : '尚无已登记的工位。等待子桌面提供程序连接。') : '等待调度服务连接…';
    swapMarkup(wall, `<div class="empty wall-empty">${state.authRequired ? '监控室需要启动授权' : message}</div>`);
    return;
  }
  wall._markup = null;
  const cards = new Map([...wall.querySelectorAll('.station')].map(el => [el.dataset.seat, el]));
  const visible = new Set(items.map(s => s.id));
  for (const child of [...wall.children]) if (!visible.has(child.dataset.seat)) child.remove();
  const selectedTask = taskById(state.selection);
  wall.classList.toggle('picking', !!selectedTask);
  const instruction = id('selectionInstruction');
  instruction.hidden = !selectedTask;
  if (selectedTask) swapMarkup(instruction, `<div><b>为「${html(selectedTask.title)}」选择工位</b><small>${items.some(s => !targetReason(s)) ? '点击高亮的工位，然后选择原任务的处理方式。' : '当前没有可用目标。可以取消，或等待工位状态变化。'}</small></div><button data-action="cancel-pick">取消插队</button>`);
  items.forEach((s, index) => {
    const card = cards.get(s.id) || seatCard(s);
    updateCard(card, s);
    if (wall.children[index] !== card) wall.insertBefore(card, wall.children[index] || null);
  });
}

function renderPool() {
  const capacity = settings().maxSeats;
  const active = seats().filter(seatInUse);
  const queued = waitingQueue();
  const running = active.filter(s => s.status === 'running' && !s.nativeLogin && !taskWaking(s)).length;
  const counts = {maxLabel: capacity, capacityCount: capacity, activeCount: active.length, runningCount: running, waitingCount: active.length - running, queuedCount: queued.length, queueCount: queued.length};
  for (const [key, val] of Object.entries(counts)) id(key).textContent = state.snapshot ? val : '—';
  const allocation = id('allocateButton'), panic = id('panicButton');
  swapMarkup(allocation, icon(settings().allocationPaused ? 'play' : 'pause') + (settings().allocationPaused ? '恢复分配' : '暂停分配'));
  const panicLabel = state.panicPending ? (state.panicGoal ? '正在暂停输入…' : '正在恢复输入…') : settings().panic ? '恢复 Agent 输入' : '暂停 Agent 输入';
  swapMarkup(panic, icon(settings().panic ? 'play' : 'pause') + panicLabel);
  for (const el of [allocation, panic]) {
    el.disabled = !!locked();
    el.title = locked();
  }
  if (state.online && !state.panicPending && !settings().panic) {
    panic.disabled = false;
    panic.title = '暂停所有 Agent 的键鼠输入';
  }
  for (const [direction, bound] of [['decrease', capacity <= 1], ['increase', capacity >= capacityLimit()]]) {
    const el = document.querySelector(`[data-action="${direction}"]`);
    el.disabled = !!locked() || bound;
    el.title = locked() || (capacityLimit() === 0 ? '当前配置中没有工位控制器' : bound ? '当前配置允许 1 至 ' + capacityLimit() + ' 个工位' : el.getAttribute('aria-label'));
  }
  const visible = orderedSeats();
  const online = visible.filter(s => s.online).length;
  const draining = visible.filter(s=>s.retiring).length;
  swapMarkup(id('poolSummary'), `<div class="pool-usage"><span>已连接 / 分配上限</span><b>${state.snapshot ? `${online} / ${html(capacity)}` : '—'}</b></div>
    <div class="slots">${visible.map(s => `<span class="slot-box ${seatInUse(s) ? 'occupied' : ''}" title="${html(labelSeat(s) + ' · ' + seatStatus(s))}">${html(s.id.replace(/^seat-/,'') || s.id)}</span>`).join('')}</div>
    ${draining ? `<p class="helper">另有 ${draining} 个工位正在收缩，结束占用后退出监控墙。</p>` : ''}
    <p class="helper">按需连接子桌面。暂停任务会保留现场，清理成功后归还工位。</p>`);
  id('queueState').textContent = settings().allocationPaused ? '分配已暂停' : settings().panic ? '输入已暂停' : state.online ? '按顺序分配' : '等待连接';
  const note = id('notice');
  note.textContent = state.authRequired ? '需要启动授权' : pauseNotice() || (state.online ? '已连接本机调度服务' : '等待调度服务连接…');
  note.classList.toggle('global-banner', !!settings().panic);
}

function renderTasks() {
  const all = tasks();
  const groups = {
    active: all.filter(t => t.status === 'queued' ? !!wakingSeat(t.id) : !['completed','ended'].includes(t.status)),
    completed: all.filter(t => t.status === 'completed').reverse(),
    ended: all.filter(t => t.status === 'ended').reverse()
  };
  const tabs = [['active','进行中'], ['completed','Agent 已完成'], ['ended','已结束']];
  swapMarkup(id('taskTabs'), tabs.map(([key, label]) => `<button class="${state.tab === key ? 'selected' : ''}" aria-pressed="${state.tab === key}" data-action="tab"${dataId(key)}>${label}<span>${groups[key].length}</span></button>`).join(''));
  swapMarkup(id('tasks'), groups[state.tab].map(t => {
    const wake = state.tab === 'active' ? wakingSeat(t.id) : null;
    const s = wake || seatById(t.seatId);
    let actions = '<span class="subtle">已归档</span>';
    if (state.tab === 'active') {
      if (wake && t.status === 'queued') {
        actions = iconControl('cancel-queue', t.id, 'x', '取消等待工位的任务', locked());
      } else if (s && s.taskId === t.id) {
        const p = pauseAction(s);
        actions = `<div class="row-actions">${iconControl(p.action, s.id, p.glyph, p.label + '任务', actionReason(s, p.action))}${iconControl('end', s.id, 'stop', '结束任务', actionReason(s, 'end'), 'end-action')}</div>`;
      } else actions = '<span class="subtle">等待工位</span>';
    }
    const error = readableError(t.error);
    const status = wake || s?.taskId === t.id ? seatStatus(s) : statusText(t.status);
    return `<tr><td><span class="table-task" title="${html(t.title)}">${html(t.title)}</span></td><td class="subtle">${html(t.agentName || t.clientId)}</td>
      <td class="mono">${html(s?.id || t.seatId || t.lastSeatId || '—')}</td><td><span class="table-status" title="${html(wake ? taskWakeMessage(wake) : error || status)}">${html(status)}</span></td><td class="align-right">${actions}</td></tr>`;
  }).join('') || `<tr><td colspan="5" class="empty">${state.tab === 'completed' ? 'Agent 上报完成后，记录显示在这里。' : '暂无任务记录'}</td></tr>`);

  const queued = waitingQueue();
  const cannotPick = locked() || (settings().allocationPaused || settings().panic ? '请先恢复输入与分配' : '');
  swapMarkup(id('queue'), queued.map((t, i) => {
    const reserved = queueReservation(t.id);
    const hold = reserved ? '已预留' + labelSeat(reserved) : '';
    return `<div class="queue-item${state.selection === t.id ? ' selecting' : ''}" draggable="${!reserved && !cannotPick}" data-queued="${html(t.id)}">
    <div class="q-top"><span class="q-number">${pad(i+1)}</span><div class="q-info"><b title="${html(t.title)}">${html(t.title)}</b><small>${html(t.agentName || t.clientId)}</small></div>
      ${control('select', t.id, 'jump', state.selection === t.id ? '选择中' : '插队', hold || cannotPick, 'queue-jump')}</div>
    <div class="q-bottom"><span>${html(hold || (t.hasCheckpoint ? '已保存检查点' : '等待可用工位'))}</span>
      <div class="queue-tools"><div class="queue-order-controls">
        ${iconControl('promote', t.id, 'top', '移到队首', locked() || hold || (!i ? '已在队首' : ''))}
        ${iconControl('up', t.id, 'up', '上移一位', locked() || hold || (!i ? '已在队首' : ''))}
        ${iconControl('down', t.id, 'down', '下移一位', locked() || hold || (i === queued.length - 1 ? '已在队尾' : ''))}</div>
        ${iconControl('cancel-queue', t.id, 'x', '取消排队任务', locked())}</div></div></div>`;
  }).join('') || '<div class="empty">暂无等待任务</div>');

  const events = (state.snapshot?.events || []).slice().sort((a,b) => String(b.at).localeCompare(String(a.at))).slice(0,40);
  swapMarkup(id('events'), events.map(v => {
    const date = new Date(v.at);
    const time = Number.isFinite(date.getTime()) ? date.toLocaleTimeString('zh-CN') : '';
    return `<div class="event"><time title="${html(v.at)}">${html(time)}</time><span>${html(v.message)}</span></div>`;
  }).join('') || '<p class="helper">暂无活动记录</p>');
}

function syncFrames() {
  window.AgentDeskFrames?.sync({
    startupDiagnostic, taskWakeMessage,
    seats: seats(), online: state.online, uiToken: state.token, panic: !!settings().panic, busy: state.busy || state.panicPending,
    pendingLoginSeat: ['login','login-return'].includes(state.pendingSeat?.action) ? state.pendingSeat.id : null,
    pendingStartupSeat: state.pendingSeat?.action === 'start-login' ? state.pendingSeat.id : null,
    pendingShutdownSeat: state.pendingSeat?.action === 'shutdown' ? state.pendingSeat.id : null,
    onError: setOperatorError, onStale: () => schedule(0)
  });
}

const compatibilityLabels = {
  pending: '待本机自测',
  failed: '本机自测失败',
  passed: '本机自测已通过',
  single_seat_verified: '部分工位已核验',
  capacity_pending: '当前容量待核验',
  configuration_blocked: 'Windows 会话配置待核实',
  drift_detected: 'Windows 会话文件已变化'
};
const compatibilityStatus = c => c?.driftDetected === true ? 'drift_detected' : c?.selfTestStatus;

function compatibilitySelfTestReason(c) {
  const status = compatibilityStatus(c);
  if (status === 'drift_detected') return '请先在“恢复与配置”中重新登记或恢复原始配置';
  if (status === 'configuration_blocked' || c?.mode !== 'experimental') {
    return '请先在“恢复与配置”中核实 Windows 会话配置';
  }
  return locked();
}

function renderCompatibility() {
  const node = id('compatibilityBanner');
  if (!node) return;
  const c = state.snapshot?.compatibility;
  const experimental = c?.mode === 'experimental';
  const status = compatibilityStatus(c);
  const gated = c?.allocationGated === true;
  const configurationBlocked = status === 'configuration_blocked' || status === 'drift_detected';
  const summary = id('compatibilitySummary');
  const compact = experimental && status === 'passed' && c.allocationGated === false;
  if (!compact) state.compatibilityExpanded = false;
  if (summary) {
    summary.hidden = !compact;
    summary.textContent = `本机已验证 · ${Number.isSafeInteger(c?.verifiedSeatCount) ? c.verifiedSeatCount : 0} 席`;
    summary.title = '实验配置：会话身份、在线状态和画面自测已通过；点击查看详情。';
    summary.setAttribute('aria-expanded', String(compact && state.compatibilityExpanded));
  }
  if (!experimental && !gated && !configurationBlocked) {
    node.hidden = true;
    swapMarkup(node, '');
    return;
  }
  node.hidden = compact && !state.compatibilityExpanded;
  const passed = status === 'passed' && !gated;
  const failed = configurationBlocked || status === 'failed';
  node.className = `compatibility-banner${passed ? ' passed' : failed ? ' failed' : ''}`;
  const badge = (experimental ? '实验模式 · ' : '') + (compatibilityLabels[status] || compatibilityLabels.pending);
  const shortHash = c.actualTermsrvHash ? c.actualTermsrvHash.slice(0, 12) + '…' : '—';
  const coverage = [
    Number.isSafeInteger(c.verifiedSeatCount) ? `已核验 ${c.verifiedSeatCount} 个工位` : '',
    Number.isSafeInteger(c.requiredSeatCount) ? `当前容量 ${c.requiredSeatCount} 个工位` : ''
  ].filter(Boolean).join(' · ');
  const allocation = gated ? '任务分配暂缓' : c.allocationGated === false ? '兼容性核验允许任务分配' : '';
  const progress = [coverage, allocation].filter(Boolean).join(' · ');
  const lock = locked();
  const selfTestReason = compatibilitySelfTestReason(c);
  const setupReason = lock || (c.canOpenSetup === false ? '未找到首次配置与恢复工具' : '');
  const detail = c.gateReason || (configurationBlocked ? selfTestReason
    : passed ? '' : '请在本机 Windows 窗口登录所需工位，再运行本机自测。');
  const failureMarkup = c.failureReason && c.failureReason !== detail
    ? `<details class="startup-diagnostic"><summary>原始原因</summary><pre>${html(c.failureReason)}</pre></details>`
    : '';
  swapMarkup(node, `<div class="compatibility-meta">
      <div class="compatibility-head"><span class="compat-badge">${html(badge)}</span>
        <small>${html(c.osBuild || '')} · termsrv ${html((c.termsrvFileVersion || '').split(' ')[0] || '未知')} (${html(shortHash)})</small>
      </div>
      ${progress ? `<div>${html(progress)}</div>` : ''}
      ${detail ? `<div>${html(detail)}</div>` : ''}
      ${experimental && !configurationBlocked ? '<div>自测以只读方式核验会话身份、桌面就绪状态、实时画面和键鼠能力。</div>' : ''}
      ${failureMarkup}
    </div>
    <div class="compatibility-actions">
      ${compact ? control('compat-toggle', '', 'up', '收起详情', '') : ''}
      ${control('compat-selftest', '', 'check', passed ? '重新运行自测' : '运行本机自测', selfTestReason, passed || configurationBlocked ? '' : 'primary')}
      ${control('compat-export', '', 'down', '导出诊断报告', lock)}
      ${control('compat-prompt', '', 'copy', '复制适配提示词', lock)}
      ${control('compat-setup', '', 'return', '恢复与配置', setupReason)}
    </div>`);
}

async function runCompatibilitySelfTest() {
  if (compatibilitySelfTestReason(state.snapshot?.compatibility)) return;
  state.busy = true;
  setOperatorError('');
  render();
  try {
    const result = await request('/api/ui/compatibility/selftest', {
      method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({})
    });
    toast(result.message || (result.passed ? '本机实验自测通过' : '已记录本机自测结果'));
  } catch (error) {
    setOperatorError(error.message);
  } finally {
    await refresh();
    state.busy = false;
    render();
  }
}

async function handleCompatibilityExport(kind) {
  if (locked()) return;
  try {
    const data = await request('/api/ui/compatibility');
    const item = kind === 'compat-export' ? data.report : data.prompt;
    if (!item?.text) throw new Error('未能生成脱敏诊断内容。');
    if (kind === 'compat-export') {
      const url = URL.createObjectURL(new Blob([item.text], {type: 'application/json;charset=utf-8'}));
      const link = document.createElement('a');
      link.href = url; link.download = item.filename || 'AgentDesk-Compatibility-Report.json';
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      toast('已导出脱敏兼容性诊断报告');
    } else {
      await navigator.clipboard.writeText(item.text);
      toast('已复制本地编程 Agent 适配提示词');
    }
  } catch (error) {
    setOperatorError(`操作失败：${error.message}`);
  }
}

function render() {
  if (state.selection && !waitingQueue().some(t => t.id === state.selection)) state.selection = null;
  if (!state.online || settings().panic || settings().allocationPaused) state.selection = null;
  renderPool();
  renderWall();
  renderTasks();
  renderView();
  renderIntegration();
  renderCompatibility();
  renderNotice();
  syncFrames();
}

function openView(view) {
  state.view = view;
  setOperatorError('');
  renderView();
  const dialog = id('dialog');
  if (!dialog.open) dialog.showModal();
  syncFrames();
}

function closeView(cancelSelection = true) {
  state.view = null;
  if (cancelSelection) state.selection = null;
  id('dialog').close();
  id('dialogBody').replaceChildren();
  id('dialogBody')._markup = null;
  setOperatorError('');
  render();
}

function displaySwitch(s, field, title, reason = '') {
  return `<div class="switch-row"><span>${title}</span><button class="switch${s[field] ? ' on' : ''}" data-action="${field}"${seatData(s)} role="switch" aria-checked="${!!s[field]}" aria-label="${title}"${reasonAttr(reason, title)}><i></i></button></div>${reason ? `<p class="switch-help">${html(reason)}</p>` : ''}`;
}

function resolutionReason(s, initial) {
  if (locked()) return locked();
  if (taskWaking(s)) return taskWakeMessage(s);
  if (!s || s.transitionPending || s.nativeLogin || s.remediating || controllerStarting(s)) return '等待工位切换完成';
  if (initial) {
    if (s.online || s.taskId || s.reservedTaskId || s.retiring) return '请在未占用的离线工位上设置启动分辨率';
    if (s.canConfigureInitialResolution !== true) return '当前控制器或启动保留状态不允许更改启动分辨率';
    return '';
  }
  if (s.operatorSetup || ['cleaning','needs_attention'].includes(s.status)) return '请先处理当前工位状态';
  if (settings().panic) return '所有 Agent 输入已暂停';
  return s.online && cap(s,'resize') ? '' : '当前后端未提供动态分辨率';
}

function initialResolutionControl(s) {
  if (s.online || s.canConfigureInitialResolution === undefined) return '';
  const reason = resolutionReason(s,true);
  return `<button class="display-setting" data-action="initial-resolution"${seatData(s)}${reasonAttr(reason,'设置下次启动分辨率')}>
    <span>${icon('display')}下次启动分辨率</span><b>${html(s.initialWidth)} × ${html(s.initialHeight)} ${icon('chevron')}</b></button>
    ${reason ? `<p class="switch-help">${html(reason)}</p>` : ''}`;
}

function cursorReason(s) {
  if (locked()) return locked();
  if (taskWaking(s) || nativeLoginPhase(s) || controllerStarting(s) || s.operatorSetup) return '等待工位就绪';
  return !cap(s,'mouse_pos') ? '当前后端未提供光标位置' : '';
}

function seatOptions(s) {
  const t = taskById(s.taskId);
  const displayReason = resolutionReason(s,false);
  const error = seatConnectionError(s) || readableError(t?.error) || s.setupMessage || readableError(s.nativeLoginMessage);
  const wakeDiagnostic = taskWaking(s) ? readableError(s.taskWakeMessage) : '';
  return `${!s.online && s.canConfigureInitialResolution !== undefined ? initialResolutionControl(s) :
    `<button class="display-setting" data-action="resolution"${seatData(s)}${reasonAttr(displayReason,'修改桌面分辨率')}><span>${icon('display')}桌面分辨率</span><b>${s.online && s.width && s.height ? `${html(s.width)} × ${html(s.height)}` : '未连接'} ${icon('chevron')}</b></button>`}
    ${displaySwitch(s,'showCursor','显示光标',cursorReason(s))}
    ${startupErrorMarkup(startupDiagnostic(s),wakeDiagnostic || error)}`;
}

function verifiedShutdownTarget(s) {
  const t = s?.shutdownTarget;
  if (!t || !s.online || s.sessionId !== t.sessionId || !Number.isSafeInteger(s.leaseGeneration)) return null;
  if (typeof t.identityTag !== 'string' || !t.identityTag || typeof t.controllerInstance !== 'string' || !t.controllerInstance) return null;
  if (![t.controllerPid,t.sessionId,t.agentPid].every(id=>Number.isSafeInteger(id) && id > 0)) return null;
  if (typeof t.agentStartUtcTicks !== 'string' || !/^[1-9]\d*$/.test(t.agentStartUtcTicks)) return null;
  return t;
}

function shutdownReason(s) {
  if (locked()) return locked();
  if (pendingCleanup(s)) return '请先重试清理并等待工位归还';
  if (s.status === 'cleaning') return '正在清理工位，请等待工位归还';
  if (s.taskId) return '请先结束当前任务并等待清理完成';
  if (s.reservedTaskId || taskWaking(s) || s.operatorSetup || s.transitionPending) return '工位仍被预留，请等待工位归还';
  if (s.nativeLogin) return '请先返回监控，并等待工位归还';
  if (s.shutdownStatus === 'closing') return '正在注销此 Windows 子桌面';
  if (s.canShutdown !== true) return s.shutdownUnavailableReason || (!s.online ? '工位未运行' : '调度服务尚未授权关闭此工位');
  if (s.status !== 'idle' || s.remediating) return '请等待工位归还并进入空闲状态';
  return verifiedShutdownTarget(s) ? '' : '等待核实此工位的 Windows 会话';
}

function sameShutdownTarget(s,target) {
  const current = verifiedShutdownTarget(s);
  return !!current && !!target && ['identityTag','controllerInstance','controllerPid','sessionId','agentPid','agentStartUtcTicks']
    .every(field=>target[field] === current[field]);
}

function cleanupControls(s) {
  const reason = actionReason(s,'retry-cleanup');
  const canReport = canReadCleanupReport(s);
  const help = reason || (canReport
    ? '请查看清理报告。如能确认窗口归属，保存并关闭相关窗口后再重试。清理通过后才能关闭工位。'
    : '处理清理提示的问题后，点击“重试清理”。清理通过后才能关闭工位。');
  return `<div class="cleanup-controls"><p class="cleanup-help">${html(help)}</p><div class="cleanup-buttons">
    ${control('retry-cleanup',s.id,'return','重试清理',reason,'primary')}
    ${canReport ? control('cleanup-report',s.id,'eye','查看清理报告',locked()) : ''}</div></div>`;
}

function renderCardControls(card,s,pick,wake,cleanupPending) {
  const entry = nativeEntry(s);
  const screen = card.querySelector('[data-screen]');
  screen.dataset.task = s.taskId || '';
  screen.dataset.action = entry.action;
  screen.dataset.id = s.id;
  screen.dataset.lease = String(s.leaseGeneration);
  card.dataset.lease = screen.dataset.lease;
  card.dataset.task = screen.dataset.task;
  screen.disabled = pick || reservedForWake(s) || !!entry.reason;
  screen.title = entry.reason || `接管${labelSeat(s)} · 打开 Windows 原生桌面`;
  screen.setAttribute('aria-label', screen.title);
  const p = pauseAction(s);
  const actions = [];
  if (cleanupPending) actions.push(cleanupControls(s));
  if (!reservedForWake(s)) actions.push(control(entry.action,s.id,'display','接管工位',entry.reason,'native-action'));
  actions.push(control('shutdown',s.id,'power','关闭工位',shutdownReason(s),'shutdown-action'));
  if (!reservedForWake(s) && s.nativeLogin) actions.push(control('native-return',s.id,'return','返回监控',nativeLoginReason(s,'login-return')));
  if (s.taskId && !wake && !s.nativeLogin) {
    actions.push(control(p.action,s.id,p.glyph,p.label,actionReason(s,p.action)));
    actions.push(control('end',s.id,'stop','结束',actionReason(s,'end'),'end-action'));
  }
  swapMarkup(card.querySelector('.seat-actions'),actions.join(''));
  swapMarkup(card.querySelector('.seat-options-body'),seatOptions(s));
}

function canReadCleanupReport(s) {
  return s?.canCleanupReport === true && s.status === 'needs_attention' && !!s.taskId &&
    isCleanupOutcome(taskById(s.taskId)?.pendingOutcome);
}

function currentReportRequest(view, s) {
  return state.online && !view.stale && sameGuard(s,view.guard) && canReadCleanupReport(s) &&
    s.sessionId === view.sessionId;
}

function cleanupWindowList(windows, identitiesOnly = false) {
  if (!windows.length) return '<p class="helper">无</p>';
  return '<ul>' + windows.map(w => {
    const ids = `PID ${html(w.processId)} · HWND ${html(w.hwnd)}`;
    if (identitiesOnly) return `<li class="mono">${ids}</li>`;
    return `<li><strong>${html(w.title || '（无标题）')}</strong><p class="helper">${html(w.processName || '未报告进程名')} · ${ids}<br>窗口类 ${html(w.className || '未报告')}</p></li>`;
  }).join('') + '</ul>';
}

const validWindowEntries = items => Array.isArray(items) && items.every(w =>
  w && typeof w === 'object' && Number.isInteger(w.processId) && w.processId > 0 &&
  (Number.isSafeInteger(w.hwnd) && w.hwnd !== 0 || typeof w.hwnd === 'string' && /^-?\d+$/.test(w.hwnd)));

function cleanupReportValue(key, value, context) {
  // .NET UTC ticks exceed JavaScript's exact integer range. Keep the wire digits when available.
  if (key === 'processStartUtcTicks' && typeof value === 'number' && typeof context?.source === 'string' &&
      /^\d+$/.test(context.source)) return context.source;
  return value;
}

function processBirthText(ticks) {
  if (typeof ticks === 'string' && /^[1-9]\d{0,18}$/.test(ticks)) {
    const date = new Date(Number(BigInt(ticks) / 10000n - 62135596800000n));
    if (Number.isFinite(date.getTime())) return date.toISOString() + ' · UTC ticks ' + ticks;
  }
  if (typeof ticks === 'number' && Number.isFinite(ticks) && ticks > 0) {
    const date = new Date(ticks / 10000 - 62135596800000);
    if (Number.isFinite(date.getTime())) return date.toISOString().slice(0,19) + 'Z（约，到秒）';
  }
  return '';
}

function cleanupClassifications(r) {
  const retained = r.retainedSystemWindows, unresolved = r.unresolvedAdded, reasons = r.unresolvedReasons;
  if (!r.baselinePresent || !Array.isArray(retained) || !Array.isArray(unresolved) || !Array.isArray(reasons)) return '';
  const key = w => w.processId + '/' + w.hwnd;
  const all = new Map(r.added.map(w => [key(w),w]));
  const remaining = new Set(all.keys());
  if (!validWindowEntries(retained) || !validWindowEntries(unresolved) || !validWindowEntries(reasons) ||
      ![...retained,...unresolved].every(w => remaining.delete(key(w))) || remaining.size ||
      !retained.every(w => w.sessionId === r.sessionId && processBirthText(w.processStartUtcTicks) &&
        [w.imagePath,w.signer,w.signatureStatus,w.windowClass].every(v => typeof v === 'string' && v.length)))
    return '<p class="attention">核实结果与新增清单或会话不一致，请以原始新增清单为准。</p>';
  const why = new Map(reasons.map(w => [key(w),w.reason]));
  const verified = retained.length ? `<h4>已核实系统输入窗口，保留运行（${retained.length}）</h4><ul>${retained.map(w => {
    const original = all.get(key(w));
    return `<li><strong>${html(original.title || '（无标题）')}</strong>
      <p class="helper">${html(original.processName)} · PID ${html(w.processId)} · HWND ${html(w.hwnd)} · WTS ${html(w.sessionId)}<br>
      进程启动 ${html(processBirthText(w.processStartUtcTicks))}<br>映像路径 ${html(w.imagePath)}<br>
      签名状态 ${html(w.signatureStatus)} · 签名者 ${html(w.signer)}<br>窗口类 ${html(w.windowClass)}</p></li>`;
  }).join('')}</ul>` : '';
  const pending = unresolved.map(w => {
    const original = all.get(key(w));
    return `<li><strong>${html(original.title || '（无标题）')}</strong> · ${html(original.processName)} · PID ${html(w.processId)} · HWND ${html(w.hwnd)}
      <p class="helper">${html(why.get(key(w)) || '本次未取得完整的核实证据。')}</p></li>`;
  }).join('');
  return verified + `<h4>仍待核实的新增窗口（${unresolved.length}）</h4>` +
    (pending ? '<ul>' + pending + '</ul>' : '<p class="helper">无</p>') +
    (r.windowSetChangedDuringVerification === true ? '<p class="attention">核实期间窗口清单发生了变化。</p>' : '');
}

function renderCleanupReport(view, s) {
  const body = id('dialogBody');
  id('dialogTitle').textContent = '清理报告';
  if (!currentReportRequest(view,s)) {
    view.stale = true;
    view.report = null;
    swapMarkup(body,'<p role="status">工位状态或任务归属已变化，此报告已失效。</p>');
    return;
  }
  if (view.error || !view.report) {
    swapMarkup(body,`<p role="status">${html(view.error || '正在读取当前工位的窗口清单…')}</p>`);
    return;
  }
  const r = view.report;
  const when = new Date(r.observedAt).toLocaleString('zh-CN',{hour12:false});
  const header = `<h3>${html(labelSeat(s))} · Windows 会话 ${html(r.sessionId)}</h3>
    <p>${html(taskById(s.taskId)?.title || s.taskId)} · ${html(when)}</p>
    <p class="helper">此报告只读。读取报告不执行清理，也不释放工位。</p>`;
  const historical = r.historicalControllerEvidenceUnavailable ?
    '<p class="attention">缺少任务开始时的控制器身份证据。当前窗口清单无法证明窗口归属。</p>' : '';
  let comparison;
  if (r.baselinePresent) {
    comparison = `<p>基线 ${html(r.baselineCount)} 个 · 当前 ${html(r.currentCount)} 个 · 与基线相同 ${html(r.unchangedCount)} 个</p>
      <h4>新增窗口（${r.added.length}）</h4>${cleanupWindowList(r.added)}${cleanupClassifications(r)}
      <details><summary>基线中已消失的窗口（${r.missing.length}）</summary>${cleanupWindowList(r.missing,true)}</details>`;
  } else {
    comparison = `<p>此任务没有可比较的窗口基线，无法判定哪些窗口是新增的。</p>
      <h4>当前窗口（${html(r.currentCount)}）</h4>${cleanupWindowList(r.current)}`;
  }
  swapMarkup(body,header + historical + comparison);
}

async function openCleanupReport(s) {
  const view = {type:'cleanup-report',seatId:s.id,sessionId:s.sessionId,guard:immutableGuard(s)};
  openView(view);
  try {
    const r = await request(seatRoute(s,'cleanup-report'),{
      method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(seatGuards(s))
    },cleanupReportValue);
    if (state.view !== view || !currentReportRequest(view,seatById(s.id))) return;
    if (r?.seatId !== s.id || r.taskId !== view.guard.expectedTaskId || r.leaseGeneration !== view.guard.leaseGeneration ||
        r.sessionId !== view.sessionId || typeof r.historicalControllerEvidenceUnavailable !== 'boolean' ||
        typeof r.baselinePresent !== 'boolean' || !validWindowEntries(r.current) || r.currentCount !== r.current.length ||
        !Number.isFinite(Date.parse(r.observedAt)) || (r.baselinePresent && (!validWindowEntries(r.added) || !validWindowEntries(r.missing))))
      throw new Error('报告未能核对当前工位、任务或窗口清单。');
    view.report = r;
  } catch (err) {
    view.error = `读取报告失败。${err.message}`;
  } finally {
    if (state.view === view) renderView();
  }
}

function dialogButtons(primary, cancel = '取消') {
  return `<div class="dialog-actions"><button data-action="close">${cancel}</button>${primary}</div>`;
}

function renderView() {
  const v = state.view;
  if (!v) return;
  const body = id('dialogBody'), title = id('dialogTitle');
  const s = seatById(v.seatId), t = taskById(v.taskId);
  if (v.type === 'cleanup-report') { renderCleanupReport(v,s); return; }
  if (v.type === 'shutdown' && state.pendingSeat?.action === 'shutdown' && state.pendingSeat.id === v.seatId) {
    title.textContent = '正在关闭工位';
    swapMarkup(body,`<p role="status">${html(labelSeat(s))} 的 Windows 会话 ${html(v.target.sessionId)} 正在注销，请等待系统确认。</p>`);
    return;
  }
  const invalidTarget = v.type === 'preempt' && (queueReservation(v.taskId) || (!!targetReason(s) && !locked()));
  const noLongerQueued = ['preempt','cancel-queue'].includes(v.type) && !queue().some(item => item.id === v.taskId);
  if (v.type === 'shutdown' && (!sameGuard(s,v.guard) || s?.canShutdown !== true || !sameShutdownTarget(s,v.target))) v.stale = true;
  if ((v.seatId && !s) || (v.guard && !sameGuard(s,v.guard)) || invalidTarget || noLongerQueued || v.stale) {

    title.textContent = '工位或队列状态已变化';
    swapMarkup(body, '<p>请返回监控室，查看最新任务归属后重新操作。</p><div class="dialog-actions"><button data-action="close">返回监控室</button></div>');
    return;
  }
  if (v.type === 'shutdown') {
    title.textContent = '关闭工位';
    swapMarkup(body, `<div class="end-confirmation"><div class="confirmation-icon">${icon('power')}</div>
      <h3>关闭${html(labelSeat(s))}？</h3><p>将注销 Windows 会话 <strong>${html(v.target.sessionId)}</strong> 并关闭其中所有程序。未保存的更改会丢失。</p></div>
      ${dialogButtons(control('confirm-shutdown',s.id,'power','确认关闭工位',shutdownReason(s),'danger-solid'),'保留工位')}`);
  } else if (v.type === 'end') {

    title.textContent = '结束任务';
    const task = taskById(s.taskId);
    swapMarkup(body, `<div class="end-confirmation"><div class="confirmation-icon">${icon('stop')}</div><h3>结束「${html(task?.title)}」？</h3>
      <p>${html(labelSeat(s))} 将撤销此任务的桌面控制权，清理任务使用的资源。未保存的更改可能丢失。清理失败的工位将保留并标记为需要处理。</p></div>
      ${dialogButtons(control('confirm-end',s.id,'stop','结束任务',actionReason(s,'end'),'danger-solid'))}`);
  } else if (v.type === 'cancel-queue') {
    title.textContent = '取消排队任务';
    swapMarkup(body, `<h3>${html(t?.title)}</h3><p>取消这个任务的工位申请。</p>${dialogButtons(control('confirm-cancel', v.taskId, 'x', '取消排队', locked(), 'danger-solid'), '保留排队')}`);
  } else if (v.type === 'preempt') {
    const outgoing = taskById(s.taskId);
    const checkpoint = outgoing?.status === 'running' && outgoing?.capabilities?.includes('checkpoint');
    const checkpointReason = outgoing?.status !== 'running' ? '原任务需在执行中才能确认检查点。' : '原 Agent 未声明支持检查点。';
    title.textContent = `插队到${labelSeat(s)}`;
    const lock = targetReason(s);
    const options = !outgoing
      ? `<div class="option"><h3>使用空闲工位</h3><p>将这项排队任务分配到选定的工位。</p>${control('assign', t.id,'display','分配并运行',lock,'primary')}</div>`
      : `<div class="option ${checkpoint ? '' : 'disabled'}"><h3>保存进度，原任务归队</h3>
        <p>${checkpoint ? '向原 Agent 请求检查点。它确认并提交进度后，调度服务才清理工位、交接任务。' : checkpointReason}</p>
        ${control('checkpoint',t.id,'return','请求保存并插队',lock || (!checkpoint ? checkpointReason : ''),'primary')}</div>
        <div class="option"><h3>结束原任务，运行新任务</h3><p>清理成功后，将这个工位交给排队任务。原任务未保存的更改可能丢失。</p>
        ${control(v.confirmEnd ? 'confirm-replace' : 'replace', t.id, 'stop', v.confirmEnd ? '确认结束原任务并插队' : '结束原任务后插队…', lock,v.confirmEnd ? 'danger-solid' : 'danger')}</div>`;
    swapMarkup(body, `<div class="flow-breadcrumb"><span>1 选择工位</span><span>›</span><b>2 处理原任务</b></div>
      <div class="swap-overview"><div><span>即将运行</span><strong>${html(t.title)}</strong><small>${html(t.agentName || t.clientId)}</small></div>
      <div class="arrow">→</div><div><span>目标 · ${html(labelSeat(s))}</span><strong>${html(outgoing?.title || '空闲工位')}</strong><small>${html(outgoing?.agentName || '')}</small></div></div>${options}
      <div class="preempt-actions"><button data-action="reselect">← 重新选工位</button><button data-action="cancel-pick">取消插队</button></div>`);
  } else if (v.type === 'resolution' || v.type === 'initial-resolution') {
    const initial = v.type === 'initial-resolution';
    const width = initial ? s.initialWidth : s.width;
    const height = initial ? s.initialHeight : s.height;
    const presets = [[800,600],[1280,800],[1600,900],[1920,1080],[2560,1440]];
    const hasFrameBufferOption = initial && typeof s.enableFrameBufferRedirection === 'boolean';
    title.textContent = `${labelSeat(s)} · ${initial ? '下次启动分辨率' : '当前桌面分辨率'}`;
    if (!body.querySelector('#resolutionForm')) {
      body.innerHTML = `<form id="resolutionForm"><p>${initial ? '保存后，此工位在下次创建桌面连接时使用所选尺寸。' : '应用后将重新获取当前桌面的画面和坐标范围。'}</p>
        <label>常用分辨率 <select id="displayPreset"><option value="">自定义</option>${presets.map(([w,h])=>`<option value="${w}x${h}">${w} × ${h}${initial && w===800 ? '（低资源）' : initial && w===1280 ? '（默认）' : ''}</option>`).join('')}</select></label>
        <div class="resolution-form"><label>宽度（像素）<input id="newWidth" required type="number" step="1" min="800" max="3840" value="${html(width)}"></label>
        <label>高度（像素）<input id="newHeight" required type="number" step="1" min="600" max="2160" value="${html(height)}"></label></div>
        ${hasFrameBufferOption ? `<details class="startup-advanced"><summary>高级显示设置</summary>
          <label><input id="frameBufferRedirection" type="checkbox"${s.enableFrameBufferRedirection ? ' checked' : ''}> 本机连接优化</label>
          <p class="helper">下次创建此工位的本机 RDP 连接时使用共享帧缓冲。</p></details>` : ''}
        <div class="dialog-actions"><button type="button" data-action="close">取消</button><button type="submit" class="primary">${initial ? '保存启动设置' : '应用分辨率'}</button></div></form>`;
      body._markup = null;
      if (presets.some(([w,h])=>w===width && h===height)) id('displayPreset').value = width+'x'+height;
    }
    const button = body.querySelector('[type=submit]');
    const reason = resolutionReason(s,initial);
    button.disabled = !!reason;
    button.title = reason;
  } else if (v.type === 'retry-cleanup') {
    title.textContent = '重试工位清理';
    swapMarkup(body, `<h3>${html(labelSeat(s))}</h3><p>重新检查按键释放，并清理此任务拥有的进程。只有后端确认清理成功后才会归还工位。</p>
      ${dialogButtons(control('confirm-cleanup',s.id,'return','重试清理',actionReason(s,'retry-cleanup'),'primary'))}`);
  }
}

function choose(taskId, seatId) {
  if (!state.online || settings().panic || settings().allocationPaused) return;
  if (!queue().some(t => t.id === taskId) || queueReservation(taskId)) return;
  state.selection = taskId;
  if (seatId) {
    const seat = seatById(seatId);
    if (!seat || targetReason(seat)) {
      toast(seat ? targetReason(seat) : '工位已变化');
      render();
      return;
    }
    openView({type:'preempt', taskId, seatId, guard:immutableGuard(seat)});
  } else {
    if (id('dialog').open) closeView(false);
    render();
    id('wallHeading').scrollIntoView({block:'start',behavior:'smooth'});
    id('wallHeading').focus({preventScroll:true});
  }
}

function toggleIntegration(action) {
  if (action === 'close-connect' || (action === 'connect' && state.integration)) {
    state.integration = null;
    state.integrationRequest++;
    renderIntegration();
    id('connectButton').focus();
    return;
  }
  state.integration = {data:null,client:'',error:'',loading:false};
  renderIntegration();
}

async function loadIntegration(panel) {
  panel.loading = true;
  const n = ++state.integrationRequest;
  const token = state.token;
  try {
    const data = await request('/api/ui/agent-integration');
    if (!data?.prompt?.text || !Array.isArray(data.configurations) || !data.configurations.length ||
        data.configurations.some(c => !c.id || typeof c.text !== 'string' || !c.text)) {
      throw new Error('调度服务未提供完整的接入配置。');
    }
    if (n !== state.integrationRequest || state.integration !== panel || state.token !== token) return;
    panel.data = data;
    panel.client = data.configurations[0].id;
  } catch (error) {
    if (n !== state.integrationRequest || state.integration !== panel || state.token !== token) return;
    panel.error = error.message;
    if ([401,403].includes(error.status)) {
      clearTimeout(state.poll); state.sequence++; expireSession(); state.online = false; render(); return;
    }
  }
  panel.loading = false;
  if (state.integration === panel) renderIntegration();
}

function renderIntegration() {
  const panel = state.integration;
  id('connectButton').setAttribute('aria-expanded',String(!!panel));
  id('integrationPanel').hidden = !panel;
  const body = id('integrationBody');
  if (!panel) {swapMarkup(body,''); return;}
  if (state.online && !panel.data && !panel.loading && !panel.error) void loadIntegration(panel);
  if (!panel.data || !state.online) {
    const error = panel.error || (!state.online ? (state.authRequired ? launchInstruction : '正在等待调度服务连接。') : '');
    swapMarkup(body,`<p role="status">${html(error || '正在读取本机 MCP 配置…')}</p>${error ? control('retry-connect','','return','重新读取',state.online ? '' : '等待连接') : ''}`);
    return;
  }
  const data = panel.data;
  const config = data.configurations.find(c=>c.id === panel.client);
  const client = `<label>客户端 <select id="integrationClient">${data.configurations.map(c=>`<option value="${html(c.id)}"${c.id===panel.client?' selected':''}>${html(c.label)}</option>`).join('')}</select></label>`;
  const actions = key => `<div class="snippet-actions">${control('copy-snippet',key,'copy','复制')}${control('download-snippet',key,'down','下载')}</div>`;
  swapMarkup(body,`<p>将配置添加到当前 Windows 账户运行的 AI 客户端，再将提示词连同任务发给 Agent。</p>
    ${!data.mcpAvailable ? '<p class="attention">安装目录中未找到 AgentDesk.Mcp.exe。请检查解压目录是否完整。</p>' : ''}
    <div class="integration-grid"><div><div class="snippet-head"><h3>客户端配置</h3>${client}</div>
      <small>${html(config.filename)} · ${html(config.format)}</small><textarea id="configSnippet" readonly spellcheck="false" aria-label="客户端 MCP 配置">${html(config.text)}</textarea>${actions('config')}</div>
    <div><div class="snippet-head"><h3>Agent 任务提示词</h3></div><small>${html(data.prompt.filename)}</small>
      <textarea id="promptSnippet" readonly spellcheck="false" aria-label="Agent 任务提示词">${html(data.prompt.text)}</textarea>${actions('prompt')}</div></div>
    <p class="helper">客户端需支持本机 stdio MCP 和图像结果。修改配置后请重新加载客户端。</p>`);
}

async function exportSnippet(action,key) {
  const panel = state.integration;
  if (!state.online || !panel?.data) return;
  const snippet = key === 'prompt' ? panel.data.prompt : key === 'config' ? panel.data.configurations.find(c=>c.id === panel.client) : null;
  if (!snippet) return;
  if (action === 'download-snippet') {
    const url = URL.createObjectURL(new Blob([snippet.text],{type:'text/plain;charset=utf-8'}));
    const link = document.createElement('a');
    link.href = url; link.download = snippet.filename;
    link.click();
    setTimeout(()=>URL.revokeObjectURL(url),1000);
    return;
  }
  try {
    await navigator.clipboard.writeText(snippet.text);
    toast(key === 'prompt' ? '已复制任务提示词' : '已复制客户端配置');
  } catch {
    const field = id(key === 'prompt' ? 'promptSnippet' : 'configSnippet');
    field.select();
    toast('已选中文本，按 Ctrl+C 复制。');
  }
}

function guardedView(type, s) {
  openView({type, seatId:s.id, guard:immutableGuard(s)});
}

function commitPreempt(mode) {
  const v = state.view;
  const s = seatById(v?.seatId);
  const t = queue().find(t => t.id === v?.taskId);
  if (v?.type !== 'preempt' || !sameGuard(s,v.guard) || !t || queueReservation(t.id) || targetReason(s)) return;
  if ((mode === 'assign' && s.taskId) || (mode === 'end' && !v.confirmEnd) ||
      (mode === 'checkpoint' && (s.status !== 'running' || !taskById(s.taskId)?.capabilities.includes('checkpoint')))) return;
  mutate('/api/ui/preempt', {incomingTaskId:t.id, seatId:s.id, ...seatGuards(s), mode}, () => closeView());
}

function activate(action, key) {
  const s = seatById(key), v = state.view;
  if (action === 'pick') {choose(state.selection,key); return;}
  if (action === 'connect' || action === 'close-connect' || action === 'retry-connect') {toggleIntegration(action); return;}
  if (action === 'copy-snippet' || action === 'download-snippet') {void exportSnippet(action,key); return;}
  if (action === 'close' || action === 'cancel-pick') {closeView(); return;}
  if (action === 'reselect') {choose(v.taskId); return;}
  if (action === 'select') {choose(key); return;}
  if (action === 'tab') {state.tab = key; renderTasks(); return;}
  if (action === 'reset-layout') {
    state.layout = {order:[], sizes:Object.create(null)};
    storeLayout(); renderWall(); syncFrames(); return;
  }
  if (action === 'compat-toggle') {
    const c = state.snapshot?.compatibility;
    if (c?.mode === 'experimental' && compatibilityStatus(c) === 'passed' && c.allocationGated === false) {
      state.compatibilityExpanded = !state.compatibilityExpanded;
      renderCompatibility();
    }
    return;
  }
  if (action === 'panic') {setPanic(); return;}
  if (locked()) return;
  if (action === 'compat-selftest') {void runCompatibilitySelfTest(); return;}
  if (action === 'compat-export' || action === 'compat-prompt') {void handleCompatibilityExport(action); return;}
  if (action === 'compat-setup') {mutate('/api/ui/compatibility/open-setup', {}, () => toast('已打开首次配置与恢复窗口')); return;}
  if (action === 'cleanup-report') {
    if (canReadCleanupReport(s)) void openCleanupReport(s);
    return;
  }
  if (['native-start','native-open','native-return'].includes(action) && s && !reservedForWake(s)) {
    const returning = action === 'native-return';
    const entry = nativeEntry(s);
    if (returning ? nativeLoginReason(s,'login-return') : action !== entry.action || entry.reason) return;
    const command = returning ? 'login-return' : action === 'native-start' ? 'start-login' : 'login';
    mutate(seatRoute(s,command),seatGuards(s),null,{id:s.id,taskId:s.taskId ?? null,action:command});
    return;
  }

  if (action === 'increase' || action === 'decrease') {
    const current = settings().maxSeats;
    const next = current + (action === 'increase' ? 1 : -1);
    if (next >= 1 && next <= capacityLimit()) mutate('/api/ui/settings', {maxSeats:next});
    return;
  }
  if (action === 'allocation') {
    mutate('/api/ui/settings', {allocationPaused:!settings().allocationPaused}); return;
  }
  if (['pause','resume'].includes(action) && s && !actionReason(s,action)) {
    const t = taskById(s.taskId);
    if (t) mutate(taskRoute(t,action), {leaseGeneration:s.leaseGeneration}, null, {id:s.id, taskId:t.id, action});
    return;
  }
  if (action === 'shutdown' && s && !shutdownReason(s)) {
    openView({type:'shutdown',seatId:s.id,guard:immutableGuard(s),target:{...verifiedShutdownTarget(s)},confirmation:++state.shutdownConfirmation});
    return;
  }
  if (action === 'confirm-shutdown' && v?.type === 'shutdown' && !v.stale && sameGuard(s,v.guard) &&
      sameShutdownTarget(s,v.target) && !shutdownReason(s)) {
    mutate(seatRoute(s,'shutdown'),{...seatGuards(s),confirm:true,shutdownTarget:v.target},() => {
      closeView();
      toast(labelSeat(s) + '已关闭');
    },{id:s.id,taskId:null,action:'shutdown'});
    return;
  }
  if (['end','retry-cleanup'].includes(action) && s && !actionReason(s,action)) {guardedView(action,s); return;}
  if (action === 'confirm-end' && v?.type === 'end' && sameGuard(s,v.guard) && !actionReason(s,'end')) {
    mutate(taskRoute(taskById(s.taskId),'end'), {leaseGeneration:s.leaseGeneration}, () => closeView()); return;
  }
  if (action === 'confirm-cleanup' && v?.type === 'retry-cleanup' && sameGuard(s,v.guard) && !actionReason(s,'retry-cleanup')) {
    mutate(seatRoute(s,'retry-cleanup'), seatGuards(s), () => closeView()); return;
  }
  if (['resolution','initial-resolution'].includes(action) && s && !resolutionReason(s,action === 'initial-resolution')) {
    openView({type:action,seatId:s.id,guard:immutableGuard(s)});
    return;
  }
  if (action === 'showCursor' && s && !cursorReason(s)) {
    mutate(seatRoute(s,'settings'), {...seatGuards(s), [action]:!s[action]}); return;
  }
  if (action === 'cancel-queue' && queue().some(t => t.id === key)) {openView({type:'cancel-queue',taskId:key}); return;}
  if (['up','down','promote','confirm-cancel'].includes(action)) {
    const t = queue().find(t => t.id === key);
    if (t && (action !== 'confirm-cancel' || (v?.type === 'cancel-queue' && v.taskId === key))) {
      mutate(queueRoute(t,action === 'confirm-cancel' ? 'cancel' : action), {}, action === 'confirm-cancel' ? () => closeView() : undefined);
    }
    return;
  }
  if (action === 'replace' && v?.type === 'preempt') {v.confirmEnd = true; renderView(); return;}
  if (['assign','checkpoint','confirm-replace'].includes(action)) commitPreempt(action === 'confirm-replace' ? 'end' : action);
}

function renderedSeatMatches(key,task,lease) {
  const s = seatById(key);
  return !!s && task === (s.taskId || '') && lease === String(s.leaseGeneration);
}

document.addEventListener('click', event => {
  const card = event.target.closest('.station');
  if (state.selection && card) {
    event.preventDefault();
    choose(state.selection,card.dataset.seat);
    return;
  }
  const button = event.target.closest('[data-action]');
  if (button) {
    if (button.disabled) return;
    const {action,id:key,task,lease} = button.dataset;
    if (seatControlActions.has(action) && !renderedSeatMatches(key,task,lease)) return;
    if (action === 'confirm-shutdown' && (state.view?.type !== 'shutdown' || button.dataset.confirm !== String(state.view.confirmation))) return;
    activate(action,key);
  } else if (card && !event.target.closest('details,.resize-grip,.cleanup-controls,.cleanup-pending .tile-note') &&
      !state.drag && !state.resize) {
    const {seat:key,task,lease} = card.dataset;
    if (renderedSeatMatches(key,task,lease)) activate(nativeEntry(seatById(key)).action,key);
  }
});

document.addEventListener('submit', event => {
  if (event.target.id !== 'resolutionForm') return;
  event.preventDefault();
  const v = state.view;
  const s = seatById(v?.seatId);
  const initial = v?.type === 'initial-resolution';
  if ((!initial && v?.type !== 'resolution') || !sameGuard(s,v.guard) || resolutionReason(s,initial)) return;
  const width = id('newWidth').valueAsNumber, height = id('newHeight').valueAsNumber;
  if (!Number.isSafeInteger(width) || !Number.isSafeInteger(height) || width<800 || width>3840 || height<600 || height>2160) {
    setOperatorError('请输入有效像素值，宽度 800 至 3840，高度 600 至 2160。');
    return;
  }
  const payload = initial ? {initialWidth:width,initialHeight:height} : {width,height};
  if (initial && typeof s.enableFrameBufferRedirection === 'boolean') {
    payload.enableFrameBufferRedirection = id('frameBufferRedirection').checked;
  }
  mutate(seatRoute(s,initial ? 'settings' : 'resolution'), {...seatGuards(s),...payload}, () => closeView());
});

document.addEventListener('change', event => {
  if (event.target.id === 'integrationClient' && state.integration?.data?.configurations.some(c => c.id === event.target.value)) {
    state.integration.client = event.target.value;
    renderIntegration();
    id('integrationClient').focus();
    return;
  }
  if (event.target.id === 'displayPreset' && event.target.value) {
    const [w,h] = event.target.value.split('x');
    id('newWidth').value = w;
    id('newHeight').value = h;
  }
  if (['newWidth','newHeight'].includes(event.target.id)) id('displayPreset').value = '';
});

function reorderSeat(source, target) {
  if (source === target) return;
  const order = orderedSeats().map(s => s.id);
  const from = order.indexOf(source), to = order.indexOf(target);
  if (from < 0 || to < 0) return;
  order.splice(from,1);
  order.splice(to,0,source);
  // Preserve the positions of temporarily retired seats when rearranging the visible ones.
  const visible = new Set(order);
  const all = [...new Set([...state.layout.order,...seats().map(s=>s.id)])];
  let index = 0;
  state.layout.order = all.map(id=>visible.has(id) ? order[index++] : id);
  storeLayout();
  renderWall();
  syncFrames();
}

function clearDrag() {
  state.drag = null;
  document.querySelectorAll('.drop-target, .layout-drag').forEach(el=>el.classList.remove('drop-target','layout-drag'));
}

document.addEventListener('dragstart', event => {
  const handle = event.target.closest('.seat-title, .queue-item');
  if (!handle) return;
  if (event.target.closest('button')) {event.preventDefault(); return;}
  const queued = handle.dataset.queued, seat = handle.closest('.station')?.dataset.seat;
  if (!seat && !queued) return;
  if (queued && (locked() || settings().panic || settings().allocationPaused)) {event.preventDefault(); return;}
  state.drag = {kind:queued ? 'queue' : 'layout', key:queued || seat, over:null};
  event.dataTransfer.effectAllowed = 'move';
  event.dataTransfer.setData('text/plain', state.drag.key);
  handle.classList.add('layout-drag');
});

id('wall').addEventListener('dragover', event => {
  const card = event.target.closest('.station');
  if (!card || !state.drag || (state.drag.kind === 'queue' && targetReason(seatById(card.dataset.seat)))) return;
  event.preventDefault();
  event.dataTransfer.dropEffect = 'move';
  if (state.drag.over !== card.dataset.seat) {
    id('wall').querySelector('.drop-target')?.classList.remove('drop-target');
    state.drag.over = card.dataset.seat;
    card.classList.add('drop-target');
  }
});
id('wall').addEventListener('dragleave', event => {
  const card = event.target.closest('.station');
  if (card && !card.contains(event.relatedTarget)) {
    card.classList.remove('drop-target');
    if (state.drag) state.drag.over = null;
  }
});
id('wall').addEventListener('drop', event => {
  const card = event.target.closest('.station'), drag = state.drag;
  if (!card || !drag) return;
  event.preventDefault();
  clearDrag();
  if (drag.kind === 'layout') reorderSeat(drag.key,card.dataset.seat);
  else choose(drag.key,card.dataset.seat);
});
document.addEventListener('dragend',clearDrag);

id('wall').addEventListener('pointerdown', event => {
  if (event.button !== 0 || state.selection || !event.target.closest('.resize-grip')) return;
  const grip = event.target.closest('.resize-grip'), card = grip.closest('.station');
  const grid = getComputedStyle(id('wall'));
  const xStep = parseFloat(grid.gridTemplateColumns.split(' ')[0]) + parseFloat(grid.columnGap);
  const yStep = parseFloat(grid.gridAutoRows) + parseFloat(grid.rowGap);
  if (!Number.isFinite(xStep) || !Number.isFinite(yStep)) return;
  event.preventDefault();
  grip.setPointerCapture(event.pointerId);
  state.resize = {seatId:card.dataset.seat, size:slotSize(seatById(card.dataset.seat)), pointer:event.pointerId,
    x:event.clientX, y:event.clientY, xStep,yStep,card,grip};
});

function previewSize(size, dx, dy) {
  return {cols:Math.min(12,Math.max(3,size.cols+dx)),rows:Math.min(16,Math.max(5,size.rows+dy))};
}

document.addEventListener('pointermove', event => {
  const r = state.resize;
  if (!r || r.pointer !== event.pointerId) return;
  const dx = Math.round((event.clientX-r.x)/r.xStep), dy = Math.round((event.clientY-r.y)/r.yStep);
  r.next = previewSize(r.size,dx,dy);
  r.card.style.setProperty('--cols',r.next.cols);
  r.card.style.setProperty('--rows',r.next.rows);
});
function endResize(event) {
  const r = state.resize;
  if (!r || r.pointer !== event.pointerId) return;
  state.resize = null;
  if (r.grip.hasPointerCapture(event.pointerId)) r.grip.releasePointerCapture(event.pointerId);
  if (event.type === 'pointerup' && r.next) {
    state.layout.sizes[r.seatId] = r.next;
    storeLayout();
  }
  renderWall(); syncFrames();
}
document.addEventListener('pointerup',endResize);
document.addEventListener('pointercancel',endResize);

document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && state.selection && !id('dialog').open) {event.preventDefault(); closeView(); return;}
  const card = event.target.closest('.station');
  if (!card) return;
  if ((state.selection && event.target === card) && ['Enter',' '].includes(event.key)) {
    event.preventDefault();
    choose(state.selection,card.dataset.seat);
  } else if (event.target.matches('.seat-title') && event.altKey && ['ArrowLeft','ArrowRight'].includes(event.key)) {
    event.preventDefault();
    const order = orderedSeats().map(s=>s.id), delta = event.key === 'ArrowLeft' ? -1 : 1;
    const other = order[order.indexOf(card.dataset.seat)+delta];
    if (other) reorderSeat(card.dataset.seat,other);
    card.querySelector('.seat-title').focus();
  } else if (event.target.matches('.resize-grip') && event.key.startsWith('Arrow')) {
    event.preventDefault();
    const dx = Number(event.key === 'ArrowRight')-Number(event.key === 'ArrowLeft');
    const dy = Number(event.key === 'ArrowDown')-Number(event.key === 'ArrowUp');
    state.layout.sizes[card.dataset.seat] = previewSize(slotSize(seatById(card.dataset.seat)),dx,dy);
    storeLayout(); renderWall(); syncFrames();
  }
});

id('dialog').addEventListener('cancel', event => {event.preventDefault(); closeView();});
window.addEventListener('resize', () => {renderWall(); syncFrames();});
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) schedule(0);
});
window.addEventListener('pagehide', () => {
  clearTimeout(state.poll);
  state.sequence++;
  window.AgentDeskFrames?.dispose();
});
window.addEventListener('pageshow', event => {if (event.persisted) schedule(0);});
for (const button of document.querySelectorAll('[data-icon]')) button.insertAdjacentHTML('afterbegin',icon(button.dataset.icon));
render();
refresh();
