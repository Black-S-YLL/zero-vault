/*
 * KEYCOFFER · 钥匣 — renderer controller
 * Plain browser script (no modules, no inline handlers). Talks only to window.vaultAPI.
 */
(function () {
  'use strict';

  const PREVIEW_STATES = [
    'setup', 'lock', 'lock-error', 'main', 'main-empty', 'edit',
    'generator', 'settings', 'restore', 'delete', 'locked-notice',
    'recovery-kit', 'reset', 'restore-zero', 'main-zero-unavailable'
  ];
  const CATEGORY_META = {
    zero: { name: '托管区', code: 'ZERO', icon: 'spark' },
    self: { name: '私人区', code: 'SELF', icon: 'user' }
  };
  const CATEGORIES = ['zero', 'self'];
  const PASSWORD_MASK = '••••••••••••';
  const GENERATOR_OPTIONS = ['upper', 'lower', 'digits', 'symbols'];
  const MAX_TOASTS = 4;

  const state = {
    api: null,
    isPreview: false,
    previewState: 'lock',
    booted: false,
    screen: 'boot',
    status: null,
    unlocked: null,
    category: 'zero',
    selectedId: null,
    search: '',
    mode: 'detail',
    editing: null,
    savingEntry: false,
    revealDetailPassword: false,
    authMode: 'lock',
    authError: null,
    authNotice: null,
    authBusy: false,
    authPendingShake: false,
    authFocusOnRender: false,
    authEpoch: 0,
    sessionId: 0,
    rateLimitedUntil: 0,
    rateTimer: null,
    pendingSetupState: null,
    recoveryCodes: null,
    recoveryAckBusy: false,
    resetBusy: false,
    resetSeq: 0,
    generator: {
      length: 20,
      upper: true,
      lower: true,
      digits: true,
      symbols: true,
      password: '',
      loading: false,
      error: null,
      seq: 0,
      debounce: null
    },
    backups: [],
    backupsLoading: false,
    backupsError: null,
    backupsRequestSeq: 0,
    backupBusy: false,
    backupDirBusy: false,
    folderBusy: false,
    changeBusy: false,
    restore: { info: null, busy: false },
    deleteTarget: null,
    deleteBusy: false,
    modalTriggers: new Map(),
    lastActivitySent: 0,
    activityErrorShownAt: 0,
    locking: false,
    enterTimer: null
  };

  /* ========================================================================
     Small utilities
     ======================================================================== */

  function $(selector, root) {
    return (root || document).querySelector(selector);
  }

  function $$(selector, root) {
    return Array.from((root || document).querySelectorAll(selector));
  }

  function escapeHtml(value) {
    return String(value == null ? '' : value).replace(/[&<>"']/g, (ch) => ({
      '&': '&amp;',
      '<': '&lt;',
      '>': '&gt;',
      '"': '&quot;',
      "'": '&#39;'
    }[ch]));
  }

  function icon(name, extraClass) {
    const cls = extraClass ? `icon ${extraClass}` : 'icon';
    return `<svg class="${cls}" aria-hidden="true" focusable="false"><use href="#i-${name}"></use></svg>`;
  }

  function isCategory(category) {
    return category === 'zero' || category === 'self';
  }

  function nextPaint() {
    return new Promise((resolve) => {
      window.requestAnimationFrame(() => window.requestAnimationFrame(resolve));
    });
  }

  function prefersReducedMotion() {
    try {
      return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    } catch (_) {
      return false;
    }
  }

  function pad2(value) {
    return String(value).padStart(2, '0');
  }

  function parseTime(value) {
    if (value instanceof Date) return value.getTime();
    if (typeof value === 'number') return Number.isFinite(value) ? value : null;
    if (typeof value !== 'string' || !value) return null;
    const ms = Date.parse(value);
    return Number.isFinite(ms) ? ms : null;
  }

  function isSameDay(a, b) {
    return a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
  }

  function yesterdayOf(date) {
    return new Date(date.getFullYear(), date.getMonth(), date.getDate() - 1);
  }

  function formatFullDateTime(value, includeSeconds) {
    const ms = parseTime(value);
    if (ms == null) return '—';
    const d = new Date(ms);
    const base = `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
    return includeSeconds ? `${base}:${pad2(d.getSeconds())}` : base;
  }

  function formatCompactDateTime(value) {
    const ms = parseTime(value);
    if (ms == null) return '—';
    const d = new Date(ms);
    const now = new Date();
    const clock = `${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
    if (isSameDay(d, now)) return `今天 ${clock}`;
    if (isSameDay(d, yesterdayOf(now))) return `昨天 ${clock}`;
    if (d.getFullYear() === now.getFullYear()) return `${pad2(d.getMonth() + 1)}-${pad2(d.getDate())} ${clock}`;
    return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
  }

  function formatShortTime(value) {
    const ms = parseTime(value);
    if (ms == null) return '—';
    const now = new Date();
    const d = new Date(ms);
    const diff = now.getTime() - ms;
    if (diff < 60 * 1000) return '刚刚';
    if (diff < 60 * 60 * 1000) return `${Math.max(1, Math.floor(diff / 60000))} 分钟前`;
    if (isSameDay(d, now)) return `${Math.max(1, Math.floor(diff / 3600000))} 小时前`;
    if (isSameDay(d, yesterdayOf(now))) return '昨天';
    if (d.getFullYear() === now.getFullYear()) return `${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
    return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
  }

  function formatBackupRowTime(value) {
    const ms = parseTime(value);
    if (ms == null) return '—';
    const d = new Date(ms);
    const now = new Date();
    const clock = `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
    if (isSameDay(d, now)) return `今天 ${clock}`;
    if (isSameDay(d, yesterdayOf(now))) return `昨天 ${clock}`;
    const date = d.getFullYear() === now.getFullYear()
      ? `${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`
      : `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
    return `${date} ${clock}`;
  }

  function formatBytes(bytes) {
    const n = Number(bytes);
    if (!Number.isFinite(n) || n < 0) return '—';
    if (n < 1024) return `${Math.round(n)} B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    return `${(n / (1024 * 1024)).toFixed(2)} MB`;
  }

  function truncate(value, max) {
    const chars = Array.from(String(value == null ? '' : value));
    return chars.length > max ? `${chars.slice(0, max).join('')}…` : chars.join('');
  }

  function initialOf(title) {
    const chars = Array.from(String(title == null ? '' : title).trim());
    const first = chars.length ? chars[0] : '?';
    return /[a-z]/.test(first) ? first.toUpperCase() : first;
  }

  function variantOf(id, title) {
    const text = `${id == null ? '' : id}${title == null ? '' : title}`;
    let sum = 0;
    for (let i = 0; i < text.length; i += 1) sum = (sum + text.charCodeAt(i)) % 9973;
    return sum % 4;
  }

  function getErrorMessage(result, fallback) {
    if (result && result.error && typeof result.error.message === 'string' && result.error.message.trim()) {
      return result.error.message;
    }
    return fallback || '操作未能完成，请稍后重试。';
  }

  async function safeCall(fn) {
    try {
      return await fn();
    } catch (_) {
      return {
        ok: false,
        error: { code: 'INTERNAL_ERROR', message: '操作未能完成，请稍后重试。' }
      };
    }
  }

  function runAsync(factory) {
    try {
      const result = factory();
      if (result && typeof result.catch === 'function') {
        result.catch(() => {
          showToast('操作未能完成，请稍后重试。', 'error');
        });
      }
    } catch (_) {
      showToast('操作未能完成，请稍后重试。', 'error');
    }
  }

  function setInlineMessage(element, message, type) {
    if (!element) return;
    const kind = type || 'error';
    element.className = `form-message is-${kind}`;
    const iconName = kind === 'error' ? 'alert' : (kind === 'success' ? 'check' : 'info');
    element.innerHTML = `${icon(iconName)}<span class="form-message-text"></span>`;
    const text = element.querySelector('.form-message-text');
    if (text) text.textContent = message;
    element.hidden = false;
  }

  function clearInlineMessage(element) {
    if (!element) return;
    element.hidden = true;
    element.innerHTML = '';
  }

  function shakeCard(element) {
    if (!element) return;
    element.classList.remove('is-shaking');
    void element.offsetWidth;
    element.classList.add('is-shaking');
    window.clearTimeout(element._shakeTimer);
    element._shakeTimer = window.setTimeout(() => {
      if (element.isConnected) element.classList.remove('is-shaking');
    }, 520);
  }

  function setCategoryGlobal(category) {
    document.documentElement.dataset.category = category === 'self' ? 'self' : 'zero';
  }

  function isZoneAvailable(category) {
    if (category === 'self') return true;
    const zones = state.unlocked && state.unlocked.zones;
    if (zones && zones[category] && zones[category].unlocked === false) return false;
    return true;
  }

  function getZoneError(category, fallback) {
    const zones = state.unlocked && state.unlocked.zones;
    const zone = zones && zones[category];
    if (zone && zone.error && typeof zone.error === 'string' && zone.error.trim()) return zone.error;
    if (zone && zone.error && typeof zone.error.message === 'string' && zone.error.message.trim()) return zone.error.message;
    return fallback || '';
  }

  function getEntries(category) {
    const cat = category || state.category;
    if (!isZoneAvailable(cat)) return [];
    const vault = state.unlocked && state.unlocked.vaults && state.unlocked.vaults[cat];
    return vault && Array.isArray(vault.entries) ? vault.entries : [];
  }

  function getSelectedEntry() {
    if (!state.selectedId) return null;
    return getEntries().find((entry) => entry.id === state.selectedId) || null;
  }

  function filterEntries(entries, query) {
    const q = String(query == null ? '' : query).trim().toLowerCase();
    if (!q) return entries.slice();
    return entries.filter((entry) => [entry.title, entry.username, entry.url, entry.notes]
      .some((value) => typeof value === 'string' && value.toLowerCase().includes(q)));
  }

  function ensureSelection() {
    const entries = getEntries();
    if (!state.selectedId || !entries.some((entry) => entry.id === state.selectedId)) {
      state.selectedId = entries.length ? entries[0].id : null;
    }
    if (state.mode === 'edit' && state.editing && state.editing.id) {
      if (!entries.some((entry) => entry.id === state.editing.id)) {
        state.mode = 'detail';
        state.editing = null;
      }
    }
  }

  /* ========================================================================
     Toasts
     ======================================================================== */

  function showToast(message, type, options) {
    if (!message) return null;
    const root = $('#toast-root');
    if (!root) return null;
    const kind = type === 'error' || type === 'success' ? type : 'info';
    const opts = options || {};
    const iconName = kind === 'error' ? 'alert' : (kind === 'success' ? 'check' : 'info');

    while (root.children.length >= MAX_TOASTS) {
      const oldest = root.firstElementChild;
      if (!oldest) break;
      window.clearTimeout(oldest._timer);
      oldest.remove();
    }

    const toast = document.createElement('div');
    toast.className = `toast toast-${kind}`;
    toast.setAttribute('data-testid', 'toast');
    toast.setAttribute('role', kind === 'error' ? 'alert' : 'status');
    toast.innerHTML = `<span class="toast-icon" aria-hidden="true">${icon(iconName)}</span><span class="toast-text"></span><button type="button" class="toast-close" data-action="dismiss-toast" aria-label="关闭通知" title="关闭">${icon('close')}</button>`;
    const text = toast.querySelector('.toast-text');
    if (text) text.textContent = String(message);
    root.appendChild(toast);

    const duration = Number.isFinite(opts.duration)
      ? opts.duration
      : (kind === 'error' ? 6800 : (kind === 'success' ? 3800 : 4300));
    toast._timer = window.setTimeout(() => dismissToast(toast), duration);
    window.requestAnimationFrame(() => {
      if (toast.isConnected) toast.classList.add('is-visible');
    });
    return toast;
  }

  function dismissToast(toast, immediate) {
    if (!toast || !toast.isConnected || toast.classList.contains('is-leaving')) return;
    window.clearTimeout(toast._timer);
    if (immediate) {
      toast.remove();
      return;
    }
    toast.classList.remove('is-visible');
    toast.classList.add('is-leaving');
    window.setTimeout(() => {
      if (toast.isConnected) toast.remove();
    }, prefersReducedMotion() ? 0 : 230);
  }

  function clearToasts() {
    const root = $('#toast-root');
    if (!root) return;
    Array.from(root.children).forEach((toast) => {
      window.clearTimeout(toast._timer);
      toast.remove();
    });
  }

  /* ========================================================================
     Modal framework
     ======================================================================== */

  function getModalLayer(name) {
    const layers = $$('#modal-root .modal-layer');
    if (!name) return layers.length ? layers[layers.length - 1] : null;
    return layers.find((layer) => layer.dataset.modal === name) || null;
  }

  function activeModalLayer() {
    return getModalLayer(null);
  }

  function getFocusable(root) {
    if (!root) return [];
    return $$('a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), textarea:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])', root)
      .filter((element) => !element.closest('[hidden]') && element.getClientRects().length > 0);
  }

  function cleanupModal(name) {
    if (name === 'generator') {
      const g = state.generator;
      g.seq += 1;
      g.password = '';
      g.loading = false;
      g.error = null;
      if (g.debounce) {
        window.clearTimeout(g.debounce);
        g.debounce = null;
      }
    } else if (name === 'delete') {
      state.deleteTarget = null;
      state.deleteBusy = false;
    } else if (name === 'restore') {
      state.restore.info = null;
      state.restore.busy = false;
    } else if (name === 'settings') {
      state.backupsRequestSeq += 1;
      state.backups = [];
      state.backupsLoading = false;
      state.backupsError = null;
      state.backupBusy = false;
      state.backupDirBusy = false;
      state.folderBusy = false;
      state.changeBusy = false;
    } else if (name === 'reset') {
      state.resetBusy = false;
      state.resetSeq += 1;
    }
  }

  function openModal(name, html, options) {
    const opts = options || {};
    const root = $('#modal-root');
    if (!root) return null;
    const existing = getModalLayer(name);
    if (existing) existing.remove();

    const layer = document.createElement('div');
    layer.className = 'modal-layer';
    layer.dataset.modal = name;
    layer.innerHTML = `<div class="modal-backdrop" data-action="modal-backdrop" data-modal="${name}"></div>${html}`;
    root.appendChild(layer);

    const trigger = opts.trigger || (document.activeElement instanceof HTMLElement ? document.activeElement : null);
    state.modalTriggers.set(name, trigger);

    const mainView = $('#main-view');
    if (mainView) mainView.inert = true;
    const authView = $('#auth-view');
    // 锁屏上的恢复重置弹窗：让底层认证卡片暂时退出 Tab 顺序，但仍保持锁屏可见。
    if (authView && state.screen === 'lock' && !authView.hidden) authView.inert = true;

    window.requestAnimationFrame(() => {
      if (layer.isConnected) layer.classList.add('is-open');
    });

    const card = layer.querySelector('.modal-card');
    if (opts.autoFocus !== false && card) {
      const target = (opts.initialFocus && layer.querySelector(opts.initialFocus))
        || card.querySelector('[data-autofocus]')
        || card;
      if (target === card) card.setAttribute('tabindex', '-1');
      target.focus({ preventScroll: true });
    }
    return layer;
  }

  function closeModal(name, options) {
    const opts = options || {};
    if (name === 'reset' && state.resetBusy && opts.force !== true) return;
    const layer = getModalLayer(name);
    if (!layer) return;
    const trigger = state.modalTriggers.get(name) || null;
    state.modalTriggers.delete(name);
    cleanupModal(name);
    layer.remove();

    const remaining = $$('#modal-root .modal-layer');
    const mainView = $('#main-view');
    if (remaining.length === 0 && mainView) mainView.inert = false;
    const authView = $('#auth-view');
    if (remaining.length === 0 && authView) authView.inert = false;

    if (opts.restoreFocus !== false) {
      let target = trigger && trigger.isConnected && !trigger.disabled ? trigger : null;
      if (!target && remaining.length === 0) target = fallbackFocusForScreen();
      if (target) target.focus({ preventScroll: true });
    }
  }

  function closeAllModals(options) {
    const opts = options || {};
    $$('#modal-root .modal-layer').forEach((layer) => {
      const name = layer.dataset.modal;
      cleanupModal(name);
      layer.remove();
    });
    state.modalTriggers.clear();
    const mainView = $('#main-view');
    if (mainView) mainView.inert = false;
    const authView = $('#auth-view');
    if (authView) authView.inert = false;
    if (opts.restoreFocus) {
      const target = fallbackFocusForScreen();
      if (target) target.focus({ preventScroll: true });
    }
  }

  function fallbackFocusForScreen() {
    if (state.screen === 'main') {
      const edit = $('[data-testid="detail-edit"]');
      if (edit) return edit;
      const row = $('.entry-row.is-selected') || $('.entry-row');
      if (row) return row;
      return $('[data-testid="add-entry"]');
    }
    if (state.screen === 'lock') return $('#unlock-password');
    if (state.screen === 'setup') return $('#setup-password');
    if (state.screen === 'recovery') return $('#recovery-saved');
    return null;
  }

  function trapFocus(event, layer) {
    const card = layer.querySelector('.modal-card');
    if (!card) return;
    const items = getFocusable(card);
    if (items.length === 0) {
      event.preventDefault();
      card.focus({ preventScroll: true });
      return;
    }
    const first = items[0];
    const last = items[items.length - 1];
    const active = document.activeElement;
    if (event.shiftKey) {
      if (active === first || active === card || !card.contains(active)) {
        event.preventDefault();
        last.focus({ preventScroll: true });
      }
    } else if (active === last || active === card || !card.contains(active)) {
      event.preventDefault();
      first.focus({ preventScroll: true });
    }
  }

  /* ========================================================================
     Title bar & boot
     ======================================================================== */

  function updateTitlebar() {
    const status = $('#titlebar-status');
    const text = $('#titlebar-status-text');
    if (!status || !text) return;
    if (state.isPreview) {
      status.dataset.tone = 'preview';
      text.textContent = '预览模式 · 演示数据';
      return;
    }
    if (state.screen === 'main' && state.unlocked) {
      const minutes = (state.unlocked && state.unlocked.autoLockMinutes)
        || (state.status && state.status.autoLockMinutes) || 10;
      status.dataset.tone = 'secure';
      text.textContent = `已解锁 · ${minutes} 分钟自动锁定`;
    } else if (state.screen === 'setup') {
      status.dataset.tone = 'setup';
      text.textContent = '本地离线 · 创建密钥库';
    } else if (state.screen === 'lock') {
      status.dataset.tone = 'locked';
      text.textContent = '本地离线 · 已锁定';
    } else {
      status.dataset.tone = 'idle';
      text.textContent = '正在启动…';
    }
  }

  function showBootError(message) {
    state.screen = 'boot';
    const boot = $('#boot-screen');
    const authView = $('#auth-view');
    const mainView = $('#main-view');
    if (authView) authView.hidden = true;
    if (mainView) mainView.hidden = true;
    if (boot) {
      boot.hidden = false;
      boot.classList.add('is-error');
      const bootText = $('#boot-text');
      if (bootText) bootText.textContent = message || '无法启动 KEYCOFFER，请重新打开应用。';
      if (!boot.querySelector('.boot-retry')) {
        const retry = document.createElement('button');
        retry.type = 'button';
        retry.className = 'btn btn-secondary btn-sm boot-retry';
        retry.setAttribute('data-action', 'retry-boot');
        retry.textContent = '重新加载';
        boot.appendChild(retry);
      }
    }
    updateTitlebar();
  }

  function loadScript(src) {
    return new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.src = src;
      script.async = false;
      script.onload = () => resolve();
      script.onerror = () => reject(new Error('script-load-failed'));
      document.head.appendChild(script);
    });
  }

  function subscribeLock() {
    if (!state.api || typeof state.api.onLocked !== 'function') return;
    try {
      const unsubscribe = state.api.onLocked((payload) => {
        handleAutoLocked(payload);
      });
      if (typeof unsubscribe === 'function') state.unsubscribeLock = unsubscribe;
    } catch (_) { /* event subscription failure is non-fatal */ }
  }

  async function boot() {
    if (state.booted) return;
    state.booted = true;
    bindGlobalEvents();
    try {
      let api = window.vaultAPI || null;
      if (!api) {
        state.isPreview = true;
        await loadScript('mock-api.js');
        api = window.vaultAPI || null;
        if (!api) throw new Error('mock-unavailable');
        const params = new URLSearchParams(window.location.search);
        const requested = params.get('state') || 'lock';
        state.previewState = PREVIEW_STATES.includes(requested) ? requested : 'lock';
        document.documentElement.dataset.preview = '1';
      }
      state.api = api;
      subscribeLock();

      let rawStatus;
      try {
        rawStatus = await api.getStatus();
      } catch (_) {
        rawStatus = null;
      }
      if (!rawStatus || typeof rawStatus !== 'object') {
        showBootError('无法连接本地保险库服务，请重新打开 KEYCOFFER。');
        return;
      }
      state.status = Object.assign({
        initialized: false,
        locked: true,
        backupDir: '',
        autoLockMinutes: 10,
        version: '3.0.0'
      }, rawStatus);

      if (state.isPreview) {
        await enterPreviewPreset(state.previewState);
        await nextPaint();
        document.documentElement.dataset.previewReady = '1';
        return;
      }

      if (state.status.initialized) {
        showAuth('lock');
      } else {
        showAuth('setup');
      }
    } catch (_) {
      showBootError('无法启动 KEYCOFFER，请关闭应用后重新打开。');
    }
  }

  async function enterPreviewPreset(preset) {
    if (preset === 'setup') {
      showAuth('setup', { focus: false });
      return;
    }
    if (preset === 'lock') {
      showAuth('lock', { focus: false });
      return;
    }
    if (preset === 'lock-error') {
      showAuth('lock', { error: '主密码不正确，请重新输入。', shake: true, focus: false });
      return;
    }
    if (preset === 'locked-notice') {
      const minutes = state.status.autoLockMinutes || 10;
      showAuth('lock', { notice: `无操作 ${minutes} 分钟，已自动锁定`, focus: false });
      return;
    }
    if (preset === 'reset') {
      showAuth('lock', { focus: false });
      // 预览态也把焦点放进恢复面板，并在取消后回到锁屏的“忘记主密码”入口，
      // 与真实用户从锁屏打开再取消的键盘路径一致。
      const forgotTrigger = $('[data-testid="forgot-password"]');
      openResetModal(forgotTrigger, { autoFocus: true });
      return;
    }
    if (preset === 'recovery-kit') {
      const setupRes = await safeCall(() => state.api.setup({ password: 'demo-preview-session' }));
      if (!setupRes || !setupRes.ok || !setupRes.recoveryCodes) {
        showAuth('lock', { error: getErrorMessage(setupRes, '无法载入恢复码预览。'), focus: false });
        return;
      }
      state.status = Object.assign({}, state.status, { initialized: true, locked: false });
      showRecoveryKit(setupRes.state, setupRes.recoveryCodes, { focus: false });
      return;
    }

    const res = await safeCall(() => state.api.unlock({ password: 'demo-preview-session' }));
    if (!res || !res.ok) {
      showAuth('lock', { error: getErrorMessage(res, '无法载入预览数据。'), focus: false });
      return;
    }
    adoptSession(res.state, { resetCategory: true });
    showMain({ animate: false, focus: false });
    if (!isZoneAvailable('zero')) {
      showToast('托管区的密钥暂不可用；私人区仍可正常使用。', 'info', { duration: 7000 });
    }

    if (preset === 'edit') {
      startEditEntry({ focus: false });
    } else if (preset === 'generator') {
      const entries = getEntries('zero');
      const target = entries[1] || entries[0];
      if (target) {
        selectEntry(target.id, { focusRow: false });
        startEditEntry({ focus: false });
        await openGenerator();
      }
    } else if (preset === 'settings') {
      await openSettings({ autoFocus: false });
    } else if (preset === 'restore') {
      await openSettings({ autoFocus: false });
      const first = state.backups.find((item) => item.category === 'self') || state.backups[0];
      if (first) {
        const settingsLayer = getModalLayer('settings');
        const row = settingsLayer && $$('.backup-row', settingsLayer).find((item) => item.dataset.backupId === first.id);
        const trigger = row ? row.querySelector('.restore-open-btn') : null;
        openRestoreModal(first.id, trigger, { autoFocus: false });
      }
    } else if (preset === 'restore-zero') {
      await openSettings({ autoFocus: false });
      const target = state.backups.find((item) => item.category === 'zero');
      if (target) {
        const settingsLayer = getModalLayer('settings');
        const row = settingsLayer && $$('.backup-row', settingsLayer).find((item) => item.dataset.backupId === target.id);
        const trigger = row ? row.querySelector('.restore-open-btn') : null;
        openRestoreModal(target.id, trigger, { autoFocus: false });
      }
    } else if (preset === 'delete') {
      const entries = getEntries('zero');
      const target = entries[2] || entries[0];
      if (target) {
        selectEntry(target.id, { focusRow: false });
        openDeleteModal($('[data-testid="detail-delete"]'), { autoFocus: false });
      }
    }
  }

  /* ========================================================================
     Auth — lock & setup
     ======================================================================== */

  function stopRateTimer() {
    if (state.rateTimer) {
      window.clearInterval(state.rateTimer);
      state.rateTimer = null;
    }
    state.rateLimitedUntil = 0;
  }

  function updateStrength() {
    const input = $('#setup-password');
    const meter = $('#setup-strength');
    if (!input || !meter) return;
    const value = input.value;
    const classes = [/[a-z]/, /[A-Z]/, /\d/, /[^A-Za-z0-9\s]/].filter((re) => re.test(value)).length;
    let score = 0;
    if (!value) {
      score = 0;
    } else {
      if (value.length >= 10) score += 1;
      if (value.length >= 14) score += 1;
      if (classes >= 2) score += 1;
      if (classes >= 3) score += 1;
      if (classes >= 4) score += 1;
      if (value.length < 10) score = Math.min(score, 2);
      else if (value.length < 12) score = Math.min(score, 3);
      score = Math.max(1, Math.min(4, score));
    }
    const labels = ['等待输入', '偏弱', '一般', '良好', '很强'];
    meter.dataset.score = String(score);
    $$('.strength-seg', meter).forEach((seg, index) => {
      seg.classList.toggle('is-on', index < score);
    });
    const label = $('#strength-label');
    if (label) label.textContent = labels[score];
    const validLength = value.length >= 10 && !/^\s*$/.test(value);
    meter.classList.toggle('is-valid', validLength);
    const hint = $('#strength-hint-text');
    if (hint) hint.textContent = validLength ? '已满足长度要求 · 建议混合多种字符' : '至少 10 个字符 · 建议混合大小写、数字与符号';
  }

  function clearAuthFieldMarks() {
    const form = $('#auth-form');
    if (!form) return;
    $$('.input-shell.is-invalid', form).forEach((shell) => shell.classList.remove('is-invalid'));
    $$('input[aria-invalid="true"]', form).forEach((input) => input.removeAttribute('aria-invalid'));
  }

  function markAuthField(field, invalid) {
    if (!field) return;
    const shell = field.closest('.input-shell');
    if (shell) shell.classList.toggle('is-invalid', !!invalid);
    if (invalid) field.setAttribute('aria-invalid', 'true');
    else field.removeAttribute('aria-invalid');
  }

  function clearAuthErrors() {
    const err = $('#auth-error');
    if (err) clearInlineMessage(err);
    clearAuthFieldMarks();
    state.authError = null;
  }

  function startRateLimit(seconds) {
    if (state.rateTimer) window.clearInterval(state.rateTimer);
    const safeSeconds = Math.max(1, Math.ceil(Number(seconds) || 30));
    state.rateLimitedUntil = Date.now() + safeSeconds * 1000;
    const tick = () => {
      const remaining = Math.max(0, Math.ceil((state.rateLimitedUntil - Date.now()) / 1000));
      const err = $('#auth-error');
      const submit = $('#auth-submit');
      if (remaining <= 0) {
        if (state.rateTimer) window.clearInterval(state.rateTimer);
        state.rateTimer = null;
        state.rateLimitedUntil = 0;
        clearAuthErrors();
        if (submit) submit.disabled = false;
        const input = $('#unlock-password') || $('#setup-password');
        if (input && input.isConnected) input.focus({ preventScroll: true });
        return;
      }
      state.authError = `尝试次数过多，请在 ${remaining} 秒后重试。`;
      if (err) setInlineMessage(err, state.authError, 'error');
      if (submit) submit.disabled = true;
    };
    state.rateTimer = window.setInterval(tick, 250);
    tick();
  }

  function setAuthBusy(busy) {
    state.authBusy = !!busy;
    const form = $('#auth-form');
    const button = $('#auth-submit');
    if (form) {
      form.setAttribute('aria-busy', busy ? 'true' : 'false');
      $$('input, button', form).forEach((el) => { el.disabled = !!busy; });
    }
    if (button) {
      button.classList.toggle('is-busy', !!busy);
      const label = button.querySelector('.btn-label');
      if (label) {
        label.textContent = busy
          ? (state.authMode === 'setup' ? '正在创建…' : '正在解锁…')
          : (state.authMode === 'setup' ? '创建密钥库' : '解锁密钥库');
      }
      button.disabled = !!busy || state.rateLimitedUntil > Date.now();
    }
  }

  function renderAuthCard() {
    const card = $('#auth-card');
    if (!card) return;
    const isSetup = state.authMode === 'setup';
    const overline = isSetup ? 'INITIALIZE VAULT' : 'WELCOME BACK';
    const iconName = isSetup ? 'shield' : 'key';
    const passwordId = isSetup ? 'setup-password' : 'unlock-password';
    const passwordTestId = isSetup ? 'setup-password' : 'unlock-password';
    const errorTestId = isSetup ? 'setup-error' : 'unlock-error';
    const submitTestId = isSetup ? 'setup-submit' : 'unlock-submit';
    const submitLabel = isSetup ? '创建密钥库' : '解锁密钥库';
    const title = isSetup ? '创建你的密钥库' : '解锁密钥库';
    const desc = isSetup
      ? '设置只有你知道的主密码，开启两份独立加密空间。'
      : '输入主密码，或使用私人区恢复码重置主密码后解锁。';

    const noticeHtml = isSetup ? '' : `
      <div class="auth-notice" id="auth-notice" data-testid="unlock-notice" role="status" ${state.authNotice ? '' : 'hidden'}>
        ${icon('clock')}<span class="form-message-text" id="unlock-notice-text"></span>
      </div>`;

    const confirmHtml = isSetup ? `
      <div class="form-field">
        <div class="field-label-row">
          <label class="field-label" for="setup-confirm">确认主密码</label>
          <span class="field-hint">再次输入以确认</span>
        </div>
        <div class="input-shell">
          <span class="input-leading">${icon('shield')}</span>
          <input class="text-input" id="setup-confirm" data-testid="setup-confirm" name="confirm-password" type="password" maxlength="256" placeholder="再次输入主密码" autocomplete="new-password" spellcheck="false" autocapitalize="off" aria-describedby="auth-error">
          <button type="button" class="input-trailing" data-action="toggle-password" data-target="setup-confirm" aria-label="显示密码" aria-pressed="false" title="显示密码">${icon('eye')}</button>
        </div>
      </div>
      <div class="strength-meter" id="setup-strength" data-score="0" role="group" aria-label="主密码强度">
        <div class="strength-head"><span>密码强度</span><strong id="strength-label">等待输入</strong></div>
        <div class="strength-bars" aria-hidden="true">
          <span class="strength-seg"></span><span class="strength-seg"></span><span class="strength-seg"></span><span class="strength-seg"></span>
        </div>
        <p class="strength-hint"><span id="strength-hint-text">至少 10 个字符 · 建议混合大小写、数字与符号</span></p>
      </div>
      <div class="notice notice-unrecoverable">
        ${icon('alert')}
        <div>
          <span class="notice-title">主密码与两把恢复码，都要收好</span>
          <p>主密码不落盘。创建后会一次性显示两把恢复码：私人区恢复码可重置主密码，托管区恢复码用于在托管区密钥失效时恢复访问。二者不会再次显示。</p>
        </div>
      </div>` : '';

    const hintHtml = isSetup
      ? '<span class="field-hint">10–256 个字符</span>'
      : '<span class="field-hint">仅在本机解密</span>';

    card.classList.remove('is-shaking');
    card.innerHTML = `
      <p class="overline auth-overline">${overline}</p>
      <span class="auth-icon" aria-hidden="true">${icon(iconName)}</span>
      <h2 class="auth-title">${title}</h2>
      <p class="auth-desc">${desc}</p>
      ${noticeHtml}
      <form class="auth-form" id="auth-form" data-form="auth" novalidate autocomplete="off" aria-busy="false">
        <div class="form-field">
          <div class="field-label-row">
            <label class="field-label" for="${passwordId}">主密码</label>
            ${hintHtml}
          </div>
          <div class="input-shell">
            <span class="input-leading">${icon('key')}</span>
            <input class="text-input" id="${passwordId}" data-testid="${passwordTestId}" name="password" type="password" maxlength="256" placeholder="${isSetup ? '创建主密码' : '输入主密码'}" autocomplete="${isSetup ? 'new-password' : 'current-password'}" spellcheck="false" autocapitalize="off" aria-describedby="auth-error">
            <button type="button" class="input-trailing" data-action="toggle-password" data-target="${passwordId}" aria-label="显示密码" aria-pressed="false" title="显示密码">${icon('eye')}</button>
          </div>
        </div>
        ${confirmHtml}
        <div class="caps-hint" id="auth-caps" role="status">${icon('info')}<span>Caps Lock 已开启</span></div>
        <div class="form-message" id="auth-error" data-testid="${errorTestId}" role="alert" hidden></div>
        <button type="submit" class="btn btn-primary btn-lg auth-submit" id="auth-submit" data-testid="${submitTestId}">
          <span class="btn-spinner" aria-hidden="true"></span>
          <span class="btn-label">${submitLabel}</span>
          ${icon('arrow-right', 'btn-icon-trail')}
        </button>
      </form>
      ${isSetup ? '' : `
        <div class="auth-forgot-row">
          <button type="button" class="auth-forgot-link" id="forgot-password" data-action="open-reset" data-testid="forgot-password">${icon('key')}<span>忘记主密码？用恢复码重置</span></button>
        </div>`}`;

    if (!isSetup && state.authNotice) {
      const noticeText = $('#unlock-notice-text');
      if (noticeText) noticeText.textContent = state.authNotice;
    }
    if (state.authError) setInlineMessage($('#auth-error'), state.authError, 'error');
    if (isSetup) updateStrength();

    if (state.authPendingShake || (state.authError && !isSetup && state.rateLimitedUntil === 0)) {
      state.authPendingShake = false;
      void card.offsetWidth;
      card.classList.add('is-shaking');
    }
  }

  function showAuth(mode, options) {
    const opts = options || {};
    const authView = $('#auth-view');
    const mainView = $('#main-view');
    const bootScreen = $('#boot-screen');
    const recoveryView = $('#recovery-view');
    if (!authView || !mainView || !bootScreen) return;

    stopRateTimer();
    state.authEpoch += 1;
    state.screen = mode === 'setup' ? 'setup' : 'lock';
    state.authMode = state.screen;
    state.authError = opts.error || null;
    state.authNotice = opts.notice || null;
    state.authBusy = false;
    state.authPendingShake = !!opts.shake;
    state.authFocusOnRender = opts.focus !== false;
    state.unlocked = null;
    state.locking = false;
    state.selectedId = null;
    state.mode = 'detail';
    state.editing = null;
    state.savingEntry = false;
    state.revealDetailPassword = false;
    state.pendingSetupState = null;
    state.recoveryCodes = null;
    state.recoveryAckBusy = false;
    state.resetBusy = false;
    state.resetSeq += 1;
    setCategoryGlobal('zero');

    bootScreen.hidden = true;
    authView.hidden = false;
    authView.inert = false;
    if (recoveryView) {
      recoveryView.hidden = true;
      recoveryView.innerHTML = '';
    }
    mainView.hidden = true;
    mainView.inert = false;
    mainView.classList.remove('is-entering');

    renderAuthCard();
    updateTitlebar();

    if (state.authFocusOnRender) {
      const primary = state.screen === 'setup' ? $('#setup-password') : $('#unlock-password');
      if (primary) primary.focus({ preventScroll: true });
    }
  }

  function refreshCapsHint(source) {
    const target = source || document.activeElement;
    const isAuthPassword = !!(target && target.matches && target.matches('#setup-password, #setup-confirm, #unlock-password'));
    const isResetPassword = !!(target && target.matches && target.matches('#reset-code-input, #reset-new-password, #reset-confirm-password'));
    const hint = isAuthPassword ? $('#auth-caps') : (isResetPassword ? $('#reset-caps') : null);
    const other = isAuthPassword ? $('#reset-caps') : $('#auth-caps');
    if (other) other.classList.remove('is-visible');
    if (!hint) return;
    let caps = false;
    try {
      caps = !!(target.getModifierState && target.getModifierState('CapsLock'));
    } catch (_) {
      caps = false;
    }
    hint.classList.toggle('is-visible', caps);
  }

  function authFieldFail(message, field) {
    setInlineMessage($('#auth-error'), message, 'error');
    state.authError = message;
    clearAuthFieldMarks();
    markAuthField(field, true);
    shakeCard($('#auth-card'));
    if (field) field.focus({ preventScroll: true });
  }

  async function handleAuthSubmit(form) {
    if (state.authBusy) return;
    if (state.rateLimitedUntil > Date.now()) return;
    const isSetup = state.authMode === 'setup';
    const passwordInput = isSetup ? $('#setup-password') : $('#unlock-password');
    if (!passwordInput) return;
    const password = passwordInput.value;
    clearAuthErrors();

    if (isSetup) {
      const confirmInput = $('#setup-confirm');
      const confirmPassword = confirmInput ? confirmInput.value : '';
      if (!password) return authFieldFail('请输入主密码。', passwordInput);
      if (/^\s*$/.test(password)) return authFieldFail('主密码不能全是空白字符。', passwordInput);
      if (password.length < 10) return authFieldFail('主密码至少需要 10 个字符。', passwordInput);
      if (password.length > 256) return authFieldFail('主密码不能超过 256 个字符。', passwordInput);
      if (!confirmPassword) return authFieldFail('请再次输入主密码以确认。', confirmInput);
      if (password !== confirmPassword) return authFieldFail('两次输入的主密码不一致，请重新确认。', confirmInput);
    } else {
      if (!password) return authFieldFail('请输入主密码。', passwordInput);
      if (password.length > 256) return authFieldFail('主密码不正确，请重新输入。', passwordInput);
    }

    const epoch = state.authEpoch;
    setAuthBusy(true);
    const result = await safeCall(() => (isSetup
      ? state.api.setup({ password })
      : state.api.unlock({ password })));
    if (epoch !== state.authEpoch) return;

    if (!result || !result.ok) {
      setAuthBusy(false);
      handleAuthError(result, isSetup);
      return;
    }

    $$('input', form).forEach((input) => { input.value = ''; });
    setAuthBusy(false);
    state.authError = null;
    state.authNotice = null;
    state.authPendingShake = false;
    state.status = Object.assign({}, state.status, { initialized: true, locked: false });
    if (isSetup && result.recoveryCodes && result.recoveryCodes.zero && result.recoveryCodes.self) {
      showRecoveryKit(result.state, result.recoveryCodes, { focus: true });
      return;
    }
    adoptSession(result.state, { resetCategory: true });
    showMain({ animate: true, focus: true });
    if (isSetup) showToast('密钥库已创建，自动加密备份已开启', 'success');
    else if (!isZoneAvailable('zero')) {
      showToast('托管区的密钥暂不可用；私人区仍可正常使用。', 'info', { duration: 7000 });
    }
  }

  function handleAuthError(result, isSetup) {
    const code = result && result.error ? result.error.code : '';
    const message = getErrorMessage(result, isSetup ? '创建密钥库失败，请稍后重试。' : '解锁失败，请稍后重试。');

    if (isSetup && code === 'ALREADY_INITIALIZED') {
      state.status.initialized = true;
      state.status.locked = true;
      showAuth('lock', { notice: message });
      return;
    }

    if (!isSetup && code === 'RATE_LIMITED') {
      const seconds = result && result.error && Number.isFinite(result.error.retryAfterSeconds)
        ? result.error.retryAfterSeconds
        : 30;
      startRateLimit(seconds);
      shakeCard($('#auth-card'));
      return;
    }

    setInlineMessage($('#auth-error'), message, 'error');
    state.authError = message;
    let field = isSetup ? $('#setup-password') : $('#unlock-password');
    if (!isSetup && field) {
      if (code === 'INVALID_PASSWORD' || code === 'NOT_INITIALIZED') field.value = '';
    }
    clearAuthFieldMarks();
    markAuthField(field, true);
    shakeCard($('#auth-card'));
    if (field) field.focus({ preventScroll: true });
  }

  function handleAuthFieldInput(target) {
    if (state.rateLimitedUntil > Date.now()) return;
    if (!state.authError) {
      markAuthField(target, false);
      return;
    }
    clearAuthErrors();
  }

  /* ========================================================================
     Recovery reset (lock screen) — only the self zone master password
     ======================================================================== */

  const RECOVERY_CODE_PATTERN = /^[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{32}$/;

  function normalizeRecoveryCode(value) {
    return String(value == null ? '' : value).toUpperCase().replace(/[\s-]+/g, '');
  }

  function renderResetTemplate() {
    return `
      <div class="modal-card modal-reset" role="dialog" aria-modal="true" aria-labelledby="reset-title" data-testid="recovery-reset">
        <button type="button" class="icon-btn modal-close-floating" data-action="close-modal" data-modal="reset" aria-label="关闭恢复码重置" title="关闭">${icon('close')}</button>
        <div class="reset-heading">
          <span class="reset-orb" aria-hidden="true">${icon('key')}</span>
          <p class="overline">RECOVERY RESET</p>
          <h2 id="reset-title">用恢复码重置主密码</h2>
          <p class="modal-desc">仅重置「私人区」私人区的主密码。托管区区不受影响，恢复码在重置后继续有效。</p>
        </div>
        <form id="reset-form" class="reset-form" data-form="reset" novalidate autocomplete="off" aria-busy="false">
          <div class="form-field">
            <div class="field-label-row">
              <label class="field-label" for="reset-code-input">私人区 · 恢复码</label>
              <span class="field-hint">8 组 × 4 位</span>
            </div>
            <div class="input-shell">
              <span class="input-leading">${icon('shield')}</span>
              <input class="text-input input-mono" id="reset-code-input" data-testid="recovery-code-input" name="recovery-code" type="text" maxlength="96" placeholder="XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX" autocomplete="off" autocapitalize="characters" spellcheck="false" aria-describedby="reset-error">
            </div>
          </div>
          <div class="password-split reset-password-split">
            <div class="form-field">
              <label class="field-label" for="reset-new-password">新主密码</label>
              <div class="input-shell">
                <span class="input-leading">${icon('key')}</span>
                <input class="text-input" id="reset-new-password" data-testid="reset-new-password" name="new-password" type="password" maxlength="256" placeholder="至少 10 个字符" autocomplete="new-password" spellcheck="false" autocapitalize="off" aria-describedby="reset-error">
                <button type="button" class="input-trailing" data-action="toggle-password" data-target="reset-new-password" data-testid="reset-toggle-new" aria-label="显示新主密码" aria-pressed="false" title="显示新主密码">${icon('eye')}</button>
              </div>
            </div>
            <div class="form-field">
              <label class="field-label" for="reset-confirm-password">确认新主密码</label>
              <div class="input-shell">
                <span class="input-leading">${icon('shield')}</span>
                <input class="text-input" id="reset-confirm-password" data-testid="reset-confirm-password" name="confirm-password" type="password" maxlength="256" placeholder="再次输入新主密码" autocomplete="new-password" spellcheck="false" autocapitalize="off" aria-describedby="reset-error">
                <button type="button" class="input-trailing" data-action="toggle-password" data-target="reset-confirm-password" data-testid="reset-toggle-confirm" aria-label="显示确认新主密码" aria-pressed="false" title="显示确认新主密码">${icon('eye')}</button>
              </div>
            </div>
          </div>
          <div class="caps-hint" id="reset-caps" role="status">${icon('info')}<span>Caps Lock 已开启</span></div>
          <p class="form-inline-hint">${icon('info')}<span>不区分大小写，空格与连字符会自动忽略。重置后旧主密码立即失效，恢复码继续有效。</span></p>
          <div class="form-message" id="reset-error" data-testid="reset-error" role="alert" hidden></div>
          <div class="modal-actions reset-actions">
            <button type="button" class="btn btn-ghost" data-action="close-modal" data-modal="reset" data-testid="reset-cancel">取消</button>
            <button type="submit" class="btn btn-primary" id="reset-submit" data-testid="reset-submit">
              <span class="btn-spinner" aria-hidden="true"></span>
              <span class="btn-label">重置主密码</span>
              ${icon('arrow-right', 'btn-icon-trail')}
            </button>
          </div>
        </form>
      </div>`;
  }

  function openResetModal(trigger, options) {
    const opts = options || {};
    if (state.screen !== 'lock' || getModalLayer('reset')) return;
    state.resetBusy = false;
    openModal('reset', renderResetTemplate(), {
      trigger: trigger || null,
      initialFocus: '#reset-code-input',
      autoFocus: opts.autoFocus !== false
    });
  }

  function markResetField(field, invalid) {
    if (!field) return;
    const shell = field.closest('.input-shell');
    if (shell) shell.classList.toggle('is-invalid', !!invalid);
    if (invalid) field.setAttribute('aria-invalid', 'true');
    else field.removeAttribute('aria-invalid');
  }

  function clearResetErrors() {
    const err = $('#reset-error');
    if (err) clearInlineMessage(err);
    ['#reset-code-input', '#reset-new-password', '#reset-confirm-password'].forEach((selector) => {
      markResetField($(selector), false);
    });
  }

  function setResetBusy(busy) {
    const form = $('#reset-form');
    if (!form) return;
    form.setAttribute('aria-busy', busy ? 'true' : 'false');
    $$('input, button', form).forEach((el) => { el.disabled = !!busy; });
    const button = $('#reset-submit');
    if (button) {
      button.classList.toggle('is-busy', !!busy);
      const label = button.querySelector('.btn-label');
      if (label) label.textContent = busy ? '正在重置…' : '重置主密码';
    }
    const close = $('.modal-reset .modal-close-floating');
    if (close) close.disabled = !!busy;
  }

  function resetFail(message, field) {
    const errEl = $('#reset-error');
    const card = $('.modal-reset');
    clearResetErrors();
    if (errEl) setInlineMessage(errEl, message, 'error');
    markResetField(field, true);
    shakeCard(card);
    if (field) field.focus({ preventScroll: true });
  }

  function handleResetInput(target) {
    if (state.resetBusy) return;
    clearResetErrors();
    refreshCapsHint(target);
  }

  async function handleResetSubmit(form) {
    if (state.resetBusy || state.screen !== 'lock' || !getModalLayer('reset')) return;
    const codeInput = $('#reset-code-input');
    const newInput = $('#reset-new-password');
    const confirmInput = $('#reset-confirm-password');
    const errEl = $('#reset-error');
    if (!codeInput || !newInput || !confirmInput) return;
    clearResetErrors();

    const recoveryCode = normalizeRecoveryCode(codeInput.value);
    const newPassword = newInput.value;
    const confirmPassword = confirmInput.value;
    if (!recoveryCode) return resetFail('请输入私人区（私人区）的恢复码。', codeInput);
    if (!RECOVERY_CODE_PATTERN.test(recoveryCode)) {
      return resetFail('恢复码格式不正确：应为 8 组、每组 4 位（共 32 位）字符，不含 0、1、I、O。', codeInput);
    }
    if (!newPassword) return resetFail('请输入新的主密码。', newInput);
    if (/^\s*$/.test(newPassword)) return resetFail('新主密码不能全是空白字符。', newInput);
    if (newPassword.length < 10) return resetFail('新主密码至少需要 10 个字符。', newInput);
    if (newPassword.length > 256) return resetFail('新主密码不能超过 256 个字符。', newInput);
    if (!confirmPassword) return resetFail('请再次输入新主密码以确认。', confirmInput);
    if (newPassword !== confirmPassword) return resetFail('两次输入的新主密码不一致，请重新确认。', confirmInput);
    if (typeof state.api.resetSelfPassword !== 'function') {
      return resetFail('当前版本尚不支持恢复码重置，请更新应用后再试。', codeInput);
    }

    const epoch = state.authEpoch;
    const seq = ++state.resetSeq;
    state.resetBusy = true;
    setResetBusy(true);
    const result = await safeCall(() => state.api.resetSelfPassword({ recoveryCode, newPassword }));
    if (epoch !== state.authEpoch || seq !== state.resetSeq || state.screen !== 'lock' || !getModalLayer('reset')) return;
    state.resetBusy = false;

    if (!result || !result.ok) {
      if (!form.isConnected) return;
      setResetBusy(false);
      const code = result && result.error ? result.error.code : '';
      const message = code === 'INVALID_RECOVERY_CODE'
        ? '恢复码不正确，请检查后重试。'
        : getErrorMessage(result, '恢复码重置失败，请稍后重试。');
      if (code === 'INVALID_RECOVERY_CODE' || code === 'RATE_LIMITED') {
        codeInput.value = '';
        resetFail(message, codeInput);
      } else if (code === 'WEAK_PASSWORD') {
        resetFail(message, newInput);
      } else {
        if (errEl) setInlineMessage(errEl, message, 'error');
        shakeCard($('.modal-reset'));
      }
      return;
    }
    if (!result.state) {
      setResetBusy(false);
      if (errEl) setInlineMessage(errEl, '重置成功但未能载入密钥库状态，请重新解锁。', 'error');
      return;
    }

    closeModal('reset', { restoreFocus: false });
    adoptSession(result.state, { resetCategory: false });
    state.category = 'self';
    setCategoryGlobal('self');
    ensureSelection();
    showMain({ animate: true, focus: true });
    showToast('主密码已重置；恢复码仍然有效；托管区区域未改动。', 'success', { duration: 6500 });
    if (!isZoneAvailable('zero')) {
      showToast('托管区的密钥仍不可用，请使用「托管区」恢复码恢复。', 'info', { duration: 7000 });
    }
  }

  /* ========================================================================
     One-time recovery kit (after setup; deliberately never persisted)
     ======================================================================== */

  function renderRecoveryKit() {
    const view = $('#recovery-view');
    if (!view) return;
    const codes = state.recoveryCodes;
    if (!codes) {
      view.innerHTML = '';
      return;
    }
    const zeroCode = escapeHtml(String(codes.zero));
    const selfCode = escapeHtml(String(codes.self));
    view.innerHTML = `
      <div class="recovery-stage">
        <div class="recovery-top">
          <div class="recovery-heading">
            <span class="recovery-orb" aria-hidden="true">${icon('shield')}</span>
            <div>
              <p class="overline">ONE-TIME RECOVERY KIT</p>
              <h1>把两把恢复钥匙，离线收好。</h1>
              <p class="recovery-lead">它们只在这里显示一次。继续后立即从界面和内存中清除，不会写入磁盘，也无法再次查看。</p>
            </div>
          </div>
          <span class="recovery-once-chip">${icon('alert')}<span>仅显示一次</span></span>
        </div>

        <div class="recovery-cards">
          <article class="recovery-card recovery-card-zero" data-category="zero" aria-labelledby="recovery-zero-title">
            <header class="recovery-card-head">
              <span class="recovery-cat-chip">${icon('spark')}<span>托管区</span></span>
              <span class="recovery-purpose">ZERO · 托管密钥恢复</span>
            </header>
            <h2 id="recovery-zero-title">托管区的恢复码</h2>
            <p class="recovery-desc">当本机托管区密钥丢失、损坏或换机时，可用这把恢复码恢复对「托管区」的访问。</p>
            <div class="recovery-code-box">
              <code class="recovery-code" id="recovery-zero-code" data-testid="recovery-zero-code" tabindex="0" aria-label="托管区恢复码">${zeroCode}</code>
              <button type="button" class="recovery-copy-btn" data-action="copy-recovery" data-category="zero" data-testid="recovery-copy-zero">${icon('copy')}<span>复制恢复码</span></button>
            </div>
          </article>

          <article class="recovery-card recovery-card-self" data-category="self" aria-labelledby="recovery-self-title">
            <header class="recovery-card-head">
              <span class="recovery-cat-chip">${icon('user')}<span>私人区</span></span>
              <span class="recovery-purpose">SELF · 主密码重置</span>
            </header>
            <h2 id="recovery-self-title">给你的恢复码</h2>
            <p class="recovery-desc">忘记主密码时，在锁屏用这把恢复码重置私人区主密码。重置后它继续有效，旧主密码立即作废。</p>
            <div class="recovery-code-box">
              <code class="recovery-code" id="recovery-self-code" data-testid="recovery-self-code" tabindex="0" aria-label="私人区恢复码">${selfCode}</code>
              <button type="button" class="recovery-copy-btn" data-action="copy-recovery" data-category="self" data-testid="recovery-copy-self">${icon('copy')}<span>复制恢复码</span></button>
            </div>
          </article>
        </div>

        <div class="recovery-rules">
          <div class="recovery-warn">${icon('alert')}<div><strong>不要拍照发到网上，也不要存进在线密码本。</strong><span>分别抄写在纸上或放进离线保险箱。谁拿到恢复码，谁就能恢复对应区域。</span></div></div>
          <ul class="recovery-steps">
            <li>${icon('key')}<span><strong>忘记主密码：</strong>在锁屏点「忘记主密码？用恢复码重置」，使用「私人区」恢复码。</span></li>
            <li>${icon('shield')}<span><strong>托管密钥不可用：</strong>使用「托管区」恢复码重建托管区密钥。两把密钥不能互相替代。</span></li>
          </ul>
        </div>

        <div class="recovery-footer">
          <label class="recovery-confirm">
            <input type="checkbox" id="recovery-saved" data-testid="recovery-saved">
            <span class="recovery-check-ui" aria-hidden="true">${icon('check')}</span>
            <span>我已把两把恢复码分别离线保存好，并明白继续后无法再次查看。</span>
          </label>
          <button type="button" class="btn btn-primary btn-lg recovery-continue" id="recovery-continue" data-action="recovery-continue" data-testid="recovery-continue" disabled>
            ${icon('arrow-right')}<span>我已保存，继续进入密钥库</span>
          </button>
        </div>
      </div>`;
  }

  function showRecoveryKit(nextState, codes, options) {
    const opts = options || {};
    const recoveryView = $('#recovery-view');
    const authView = $('#auth-view');
    const mainView = $('#main-view');
    const bootScreen = $('#boot-screen');
    if (!recoveryView) return;
    if (!nextState) return;
    if (!codes || !codes.zero || !codes.self) {
      adoptSession(nextState, { resetCategory: true });
      showMain({ animate: true, focus: opts.focus !== false });
      showToast('当前版本未返回恢复码；请立即检查并更新 KEYCOFFER。', 'error', { duration: 8000 });
      return;
    }
    state.screen = 'recovery';
    state.authMode = null;
    state.authError = null;
    state.authNotice = null;
    state.authBusy = false;
    state.authPendingShake = false;
    state.locking = false;
    state.unlocked = null;
    state.selectedId = null;
    state.mode = 'detail';
    state.editing = null;
    state.savingEntry = false;
    state.revealDetailPassword = false;
    state.pendingSetupState = nextState;
    state.recoveryCodes = { zero: String(codes.zero), self: String(codes.self) };
    state.recoveryAckBusy = false;
    state.category = 'zero';
    setCategoryGlobal('zero');

    if (bootScreen) bootScreen.hidden = true;
    if (authView) {
      authView.hidden = true;
      authView.inert = false;
    }
    if (mainView) {
      mainView.hidden = true;
      mainView.inert = false;
      mainView.classList.remove('is-entering');
    }
    recoveryView.hidden = false;
    renderRecoveryKit();
    updateTitlebar();
    if (opts.focus !== false) {
      const code = $('#recovery-zero-code');
      if (code) code.focus({ preventScroll: true });
    }
  }

  function updateRecoveryContinueUi() {
    const checkbox = $('#recovery-saved');
    const button = $('#recovery-continue');
    if (button) button.disabled = state.recoveryAckBusy || !(checkbox && checkbox.checked);
  }

  async function copyRecoveryCode(category, button) {
    if (!isCategory(category) || state.screen !== 'recovery' || !state.recoveryCodes) return;
    const text = state.recoveryCodes[category];
    if (!text) return;
    let copied = false;
    let transient = false;
    // 优先走主进程受控临时剪贴板（30 秒后仅在内容仍匹配时清除）；接口不可用或被拒绝时再退回浏览器剪贴板。
    if (typeof state.api.copyTransient === 'function') {
      try {
        const res = await state.api.copyTransient({ text });
        if (!res || res.ok !== false) {
          copied = true;
          transient = true;
        }
      } catch (_) {
        copied = false;
      }
    }
    if (!copied) {
      try {
        if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
          await navigator.clipboard.writeText(text);
          copied = true;
        }
      } catch (_) {
        copied = false;
      }
    }
    if (!copied) {
      const helper = document.createElement('textarea');
      helper.value = text;
      helper.setAttribute('readonly', '');
      helper.setAttribute('aria-hidden', 'true');
      helper.style.position = 'fixed';
      helper.style.opacity = '0';
      helper.style.pointerEvents = 'none';
      document.body.appendChild(helper);
      try {
        helper.select();
        copied = document.execCommand('copy');
      } catch (_) {
        copied = false;
      }
      helper.remove();
    }
    if (copied) {
      if (button && button.isConnected) {
        const label = button.querySelector('span');
        if (label) {
          label.textContent = '已复制';
          window.setTimeout(() => { if (button.isConnected) label.textContent = '复制恢复码'; }, 2400);
        }
      }
      const clearHint = transient ? '，将在 30 秒后自动从剪贴板清除' : '';
      showToast(`${CATEGORY_META[category].name}恢复码已复制${clearHint}。请只粘贴到可信的离线位置。`, 'success', { duration: 5200 });
      return;
    }
    const codeEl = $(`[data-testid="recovery-${category}-code"]`);
    if (codeEl) {
      const selection = window.getSelection && window.getSelection();
      if (selection) {
        const range = document.createRange();
        range.selectNodeContents(codeEl);
        selection.removeAllRanges();
        selection.addRange(range);
      }
    }
    showToast('无法自动写入剪贴板，已选中恢复码，请按 Ctrl+C 手动复制。', 'info', { duration: 5200 });
  }

  async function handleRecoveryContinue() {
    if (state.screen !== 'recovery' || state.recoveryAckBusy) return;
    const checkbox = $('#recovery-saved');
    if (!checkbox || !checkbox.checked) return;
    const api = state.api;
    if (!api || typeof api.ackRecovery !== 'function') {
      showToast('无法确认恢复码已保存，恢复码仍保留在界面上。请更新应用后重试。', 'error', { duration: 7000 });
      return;
    }
    // 只有主进程明确确认“已解除一次性展示状态、恢复正常自动锁”后才清空界面上的恢复码。
    // 确认失败、被拒绝或主进程已锁定，都必须保留恢复码并让用户重试，不能静默进入主界面。
    state.recoveryAckBusy = true;
    updateRecoveryContinueUi();
    let ack = null;
    let ackFailed = false;
    try {
      ack = await api.ackRecovery();
    } catch (_err) {
      ackFailed = true;
    }
    if (state.screen !== 'recovery') return;
    if (ackFailed || !ack || ack.ok !== true || ack.acked !== true) {
      state.recoveryAckBusy = false;
      updateRecoveryContinueUi();
      showToast('无法确认恢复码已保存，恢复码仍保留在界面上，请重试。', 'error', { duration: 7000 });
      return;
    }
    state.recoveryAckBusy = false;
    const pending = state.pendingSetupState;
    state.pendingSetupState = null;
    state.recoveryCodes = null;
    state.recoveryAckBusy = false;
    const recoveryView = $('#recovery-view');
    if (recoveryView) {
      recoveryView.innerHTML = '';
      recoveryView.hidden = true;
    }
    if (!pending) {
      showAuth('lock', { notice: '请重新解锁以进入密钥库。' });
      return;
    }
    adoptSession(pending, { resetCategory: true });
    showMain({ animate: true, focus: true });
    showToast('恢复码已从界面清除，密钥库已就绪。', 'success');
  }

  /* ========================================================================
     Session & main screen
     ======================================================================== */

  function adoptSession(nextState, options) {
    const opts = options || {};
    state.unlocked = nextState;
    state.sessionId += 1;
    state.status = Object.assign({}, state.status, { initialized: true, locked: false });
    if (opts.resetCategory) state.category = 'zero';
    if (!isCategory(state.category)) state.category = 'zero';
    state.search = '';
    state.mode = 'detail';
    state.editing = null;
    state.savingEntry = false;
    state.revealDetailPassword = false;
    state.deleteTarget = null;
    state.deleteBusy = false;
    state.locking = false;
    setCategoryGlobal(state.category);
    ensureSelection();
    state.lastActivitySent = Date.now();
  }

  function showMain(options) {
    const opts = options || {};
    if (!state.unlocked) return;
    const authView = $('#auth-view');
    const mainView = $('#main-view');
    const bootScreen = $('#boot-screen');
    const recoveryView = $('#recovery-view');
    if (!authView || !mainView || !bootScreen) return;

    stopRateTimer();
    state.screen = 'main';
    state.authMode = null;
    state.authError = null;
    state.authNotice = null;
    state.authBusy = false;
    state.authPendingShake = false;
    state.pendingSetupState = null;
    state.recoveryCodes = null;
    bootScreen.hidden = true;
    authView.hidden = true;
    authView.inert = false;
    if (recoveryView) {
      recoveryView.hidden = true;
      recoveryView.innerHTML = '';
    }
    mainView.hidden = false;
    mainView.inert = false;
    // 手动锁定时按钮会短暂禁用；重新进入主界面后必须恢复可点，否则同进程内再次解锁后无法手动锁定。
    const lockBtn = $('[data-testid="lock-button"]');
    if (lockBtn) lockBtn.disabled = false;

    window.clearTimeout(state.enterTimer);
    if (opts.animate !== false && !prefersReducedMotion()) {
      mainView.classList.remove('is-entering');
      void mainView.offsetWidth;
      mainView.classList.add('is-entering');
      state.enterTimer = window.setTimeout(() => {
        if (mainView.isConnected) mainView.classList.remove('is-entering');
      }, 820);
    } else {
      mainView.classList.remove('is-entering');
    }

    renderMain();
    if (opts.focus !== false) focusMainInitial();
  }

  function focusMainInitial() {
    if (!state.unlocked) return;
    const row = $('.entry-row.is-selected') || $('.entry-row');
    if (row) {
      row.focus({ preventScroll: true });
      return;
    }
    const add = $('[data-testid="add-entry"]');
    if (add) add.focus({ preventScroll: true });
  }

  function renderMain() {
    if (!state.unlocked) return;
    setCategoryGlobal(state.category);
    renderSidebar();
    renderListArea({ syncInput: true });
    renderDetail();
    updateTitlebar();
  }

  function renderSidebar() {
    CATEGORIES.forEach((category) => {
      const card = document.getElementById(`category-${category}`);
      const count = document.getElementById(`count-${category}`);
      const entries = getEntries(category);
      const available = isZoneAvailable(category);
      if (count) count.textContent = available ? String(entries.length) : '—';
      if (card) {
        const active = state.category === category;
        card.classList.toggle('is-active', active);
        card.classList.toggle('is-unavailable', !available);
        card.setAttribute('aria-pressed', active ? 'true' : 'false');
        if (!available) {
          card.title = '托管密钥不可用';
          card.setAttribute('aria-label', `${CATEGORY_META[category].name}，托管密钥暂不可用`);
        } else {
          card.removeAttribute('title');
          card.removeAttribute('aria-label');
        }
      }
    });

    const backup = state.unlocked && state.unlocked.backup ? state.unlocked.backup : {};
    const last = $('#sidebar-last-backup');
    if (last) {
      if (backup.lastBackupAt) {
        last.textContent = formatCompactDateTime(backup.lastBackupAt);
        last.title = formatFullDateTime(backup.lastBackupAt, true);
      } else {
        last.textContent = '尚未备份';
        last.removeAttribute('title');
      }
    }
    const countEl = $('#sidebar-backup-count');
    if (countEl) countEl.textContent = `${Number(backup.count) || 0} 份`;
    const titleEl = $('#backup-card-title');
    if (titleEl) titleEl.textContent = backup.enabled === false ? '自动备份未开启' : '自动备份已开启';
    const versionEl = $('#sidebar-version');
    if (versionEl) versionEl.textContent = `v${(state.status && state.status.version) || '3.0.0'}`;
  }

  /* ========================================================================
     Credential list
     ======================================================================== */

  function renderListArea(options) {
    const opts = options || {};
    const meta = CATEGORY_META[state.category];
    const available = isZoneAvailable(state.category);
    const title = $('#list-title');
    if (title) title.textContent = meta.name;

    const input = $('#search-input');
    if (input && opts.syncInput) input.value = state.search;
    if (input) {
      input.disabled = !available;
      input.placeholder = available ? '搜索名称、账号、网址或备注…' : '托管密钥不可用，暂时无法搜索';
    }
    const hasValue = state.search.length > 0;
    const searchBox = input ? input.closest('.search-box') : null;
    if (searchBox) {
      searchBox.classList.toggle('has-value', hasValue && available);
      searchBox.classList.toggle('is-disabled', !available);
    }
    const clear = $('#search-clear');
    if (clear) clear.hidden = !hasValue || !available;

    // 托管区密钥不可用时，新增入口要呈现明确的禁用态（v1 只在点击时拦截）。
    const addButton = $('[data-testid="add-entry"]');
    if (addButton) {
      addButton.disabled = !available;
      addButton.setAttribute('aria-disabled', available ? 'false' : 'true');
      addButton.title = available ? '' : '托管密钥不可用，暂时无法新增凭据；请先用「托管区」恢复码恢复。';
    }

    const entries = getEntries();
    const filtered = filterEntries(entries, state.search);
    const count = $('#list-count');
    if (count) count.textContent = available ? String(filtered.length) : '—';
    const metaText = $('#list-meta-text');
    if (metaText) {
      if (!available) {
        metaText.textContent = '托管密钥不可用 · 此区域暂不可访问';
      } else {
        const query = state.search.trim();
        metaText.textContent = query
          ? `找到 ${filtered.length} 份 · 共 ${entries.length} 份`
          : `共 ${entries.length} 份凭据`;
      }
    }
    renderEntryList(filtered, entries);
  }

  function renderEntryList(filteredArg, entriesArg) {
    const list = $('#entry-list');
    if (!list) return;
    const entries = entriesArg || getEntries();
    const filtered = filteredArg || filterEntries(entries, state.search);
    if (!isZoneAvailable(state.category)) {
      list.innerHTML = renderEmptyState('unavailable');
      return;
    }
    if (!entries.length) {
      list.innerHTML = renderEmptyState('vault');
      return;
    }
    if (!filtered.length) {
      list.innerHTML = renderEmptyState('search');
      return;
    }
    list.innerHTML = filtered.map((entry) => {
      const selected = entry.id === state.selectedId;
      const variant = variantOf(entry.id, entry.title);
      const username = entry.username ? escapeHtml(entry.username) : '未填写账号';
      const fullTime = escapeHtml(formatFullDateTime(entry.updatedAt));
      const shortTime = escapeHtml(formatShortTime(entry.updatedAt));
      return `
        <button type="button" class="entry-row${selected ? ' is-selected' : ''}" data-action="select-entry" data-entry-id="${escapeHtml(entry.id)}" data-testid="entry-row" aria-label="${escapeHtml(`${entry.title}，${entry.username || '未填写账号'}`)}" aria-current="${selected ? 'true' : 'false'}">
          <span class="entry-avatar" data-variant="${variant}" aria-hidden="true">${escapeHtml(initialOf(entry.title))}</span>
          <span class="entry-copy">
            <span class="entry-title">${escapeHtml(entry.title)}</span>
            <span class="entry-user${entry.username ? '' : ' is-empty'}">${username}</span>
          </span>
          <span class="entry-side">
            <span class="entry-time" title="更新于 ${fullTime}">${shortTime}</span>
            ${icon('chevron-right', 'entry-arrow')}
          </span>
        </button>`;
    }).join('');
  }

  function emptyVaultArt() {
    return `<div class="empty-art" aria-hidden="true">
      <svg viewBox="0 0 220 160" xmlns="http://www.w3.org/2000/svg" focusable="false">
        <defs>
          <linearGradient id="ev-stroke" x1="62" y1="40" x2="164" y2="128" gradientUnits="userSpaceOnUse">
            <stop stop-color="#67E8F9"/><stop offset="0.55" stop-color="#8EA8FF"/><stop offset="1" stop-color="#C4B5FD"/>
          </linearGradient>
          <linearGradient id="ev-core" x1="86" y1="46" x2="136" y2="124" gradientUnits="userSpaceOnUse">
            <stop stop-color="#1C3657"/><stop offset="0.55" stop-color="#0D1A30"/><stop offset="1" stop-color="#08111F"/>
          </linearGradient>
          <radialGradient id="ev-glow" cx="0" cy="0" r="1" gradientUnits="userSpaceOnUse" gradientTransform="translate(110 78) rotate(90) scale(74)">
            <stop stop-color="#22D3EE" stop-opacity="0.28"/><stop offset="0.55" stop-color="#8B5CF6" stop-opacity="0.11"/><stop offset="1" stop-color="#8B5CF6" stop-opacity="0"/>
          </radialGradient>
          <filter id="ev-shadow" x="30" y="116" width="160" height="34" filterUnits="userSpaceOnUse" color-interpolation-filters="sRGB"><feGaussianBlur stdDeviation="6"/></filter>
          <filter id="ev-soft" x="43" y="18" width="134" height="134" filterUnits="userSpaceOnUse" color-interpolation-filters="sRGB"><feGaussianBlur stdDeviation="8"/></filter>
        </defs>
        <circle cx="110" cy="78" r="74" fill="url(#ev-glow)"/>
        <ellipse cx="110" cy="133" rx="54" ry="6" fill="#010308" opacity="0.68" filter="url(#ev-shadow)"/>
        <ellipse cx="110" cy="78" rx="86" ry="36" transform="rotate(-14 110 78)" fill="none" stroke="url(#ev-stroke)" stroke-opacity="0.5" stroke-width="1.4" stroke-dasharray="3 7"/>
        <ellipse cx="110" cy="82" rx="72" ry="52" transform="rotate(18 110 82)" fill="none" stroke="#A78BFA" stroke-opacity="0.26" stroke-width="1.2"/>
        <rect x="73" y="48" width="74" height="74" rx="23" fill="#22D3EE" opacity="0.25" filter="url(#ev-soft)"/>
        <rect x="70" y="44" width="80" height="80" rx="25" fill="url(#ev-core)" stroke="url(#ev-stroke)" stroke-width="1.7"/>
        <rect x="75" y="49" width="70" height="70" rx="20" fill="none" stroke="#FFFFFF" stroke-opacity="0.06"/>
        <circle cx="110" cy="84" r="25" fill="rgba(103,232,249,0.055)" stroke="url(#ev-stroke)" stroke-opacity="0.9" stroke-width="1.8" stroke-dasharray="102 36" stroke-linecap="round" transform="rotate(-42 110 84)"/>
        <circle cx="110" cy="84" r="14" fill="#081324" stroke="#67E8F9" stroke-opacity="0.65" stroke-width="1.4"/>
        <circle cx="110" cy="80.5" r="3.5" fill="#D9F8FF"/>
        <path d="M108.3 82.5l-1.4 7.5h6.2l-1.4-7.5z" fill="#D9F8FF"/>
        <circle cx="172" cy="57" r="3.2" fill="#C4B5FD"/><circle cx="172" cy="57" r="8" fill="#A78BFA" opacity="0.14"/>
        <circle cx="49" cy="98" r="2.4" fill="#67E8F9"/><circle cx="49" cy="98" r="6" fill="#67E8F9" opacity="0.13"/>
        <path d="M160 111h8M164 107v8M52 45h7M55.5 41.5v7" stroke="#A5F3FC" stroke-opacity="0.55" stroke-width="1.3" stroke-linecap="round"/>
        <path d="M110 32V22" stroke="#A78BFA" stroke-opacity="0.42" stroke-width="1.2" stroke-linecap="round"/>
        <circle cx="110" cy="20" r="2" fill="#C4B5FD" opacity="0.8"/>
      </svg>
    </div>`;
  }

  function emptySearchArt() {
    return `<div class="empty-art" aria-hidden="true">
      <svg viewBox="0 0 220 160" xmlns="http://www.w3.org/2000/svg" focusable="false">
        <defs>
          <linearGradient id="es-stroke" x1="62" y1="36" x2="168" y2="132" gradientUnits="userSpaceOnUse">
            <stop stop-color="#67E8F9"/><stop offset="0.55" stop-color="#8EA8FF"/><stop offset="1" stop-color="#C4B5FD"/>
          </linearGradient>
          <radialGradient id="es-glow" cx="0" cy="0" r="1" gradientUnits="userSpaceOnUse" gradientTransform="translate(104 74) rotate(90) scale(66)">
            <stop stop-color="#22D3EE" stop-opacity="0.25"/><stop offset="0.6" stop-color="#8B5CF6" stop-opacity="0.1"/><stop offset="1" stop-color="#8B5CF6" stop-opacity="0"/>
          </radialGradient>
          <filter id="es-soft" x="35" y="2" width="138" height="138" filterUnits="userSpaceOnUse" color-interpolation-filters="sRGB"><feGaussianBlur stdDeviation="9"/></filter>
        </defs>
        <circle cx="104" cy="75" r="66" fill="url(#es-glow)"/>
        <ellipse cx="104" cy="76" rx="86" ry="36" transform="rotate(-14 104 76)" fill="none" stroke="url(#es-stroke)" stroke-opacity="0.42" stroke-width="1.3" stroke-dasharray="3 7"/>
        <ellipse cx="104" cy="80" rx="68" ry="50" transform="rotate(18 104 80)" fill="none" stroke="#A78BFA" stroke-opacity="0.25" stroke-width="1.1"/>
        <circle cx="103" cy="72" r="38" fill="#22D3EE" opacity="0.21" filter="url(#es-soft)"/>
        <circle cx="101" cy="71" r="34" fill="#081426" fill-opacity="0.78" stroke="url(#es-stroke)" stroke-width="2.3"/>
        <circle cx="101" cy="71" r="25" fill="rgba(103,232,249,0.045)" stroke="#A5F3FC" stroke-opacity="0.22" stroke-width="1.2" stroke-dasharray="2 6"/>
        <path d="M126 97l25 25" stroke="url(#es-stroke)" stroke-width="7.5" stroke-linecap="round"/>
        <path d="M126 97l25 25" stroke="#0C1629" stroke-width="3.2" stroke-linecap="round"/>
        <path d="M87 70h28M87 62h17" stroke="#A5D8F0" stroke-opacity="0.68" stroke-width="2.2" stroke-linecap="round"/>
        <circle cx="159" cy="54" r="3" fill="#C4B5FD"/><circle cx="159" cy="54" r="7.5" fill="#A78BFA" opacity="0.15"/>
        <circle cx="56" cy="106" r="2.3" fill="#67E8F9"/><circle cx="56" cy="106" r="6" fill="#67E8F9" opacity="0.12"/>
        <path d="M156 104h7M159.5 100.5v7M50 42h6M53 39v6" stroke="#A5F3FC" stroke-opacity="0.5" stroke-width="1.3" stroke-linecap="round"/>
      </svg>
    </div>`;
  }

  function renderEmptyState(kind) {
    if (kind === 'unavailable') {
      const reason = getZoneError('zero', '托管区的密钥缺失或无法由 Windows 解密。');
      return `
        <div class="empty-state zone-unavailable" data-testid="zone-unavailable" data-unavailable-zone="zero">
          <div class="zone-unavailable-art" aria-hidden="true">
            <svg viewBox="0 0 180 132" fill="none" xmlns="http://www.w3.org/2000/svg">
              <defs>
                <linearGradient id="zu-grad" x1="30" y1="20" x2="150" y2="116" gradientUnits="userSpaceOnUse">
                  <stop stop-color="#67E8F9" stop-opacity="0.9"/><stop offset="1" stop-color="#818CF8" stop-opacity="0.45"/>
                </linearGradient>
                <radialGradient id="zu-glow" cx="0" cy="0" r="1" gradientUnits="userSpaceOnUse" gradientTransform="translate(90 64) rotate(90) scale(58)">
                  <stop stop-color="#22D3EE" stop-opacity="0.24"/><stop offset="1" stop-color="#22D3EE" stop-opacity="0"/>
                </radialGradient>
              </defs>
              <circle cx="90" cy="64" r="58" fill="url(#zu-glow)"/>
              <circle cx="90" cy="64" r="50" stroke="#67E8F9" stroke-opacity="0.16" stroke-dasharray="3 7"/>
              <circle cx="90" cy="64" r="36" stroke="#67E8F9" stroke-opacity="0.24"/>
              <path d="M48 92c18-9 32-4 45 4s24 6 39-3" stroke="#67E8F9" stroke-opacity="0.28" stroke-width="1.4" stroke-linecap="round"/>
              <g transform="translate(73 39)">
                <rect x="3" y="21" width="31" height="25" rx="7" fill="#0A1730" stroke="url(#zu-grad)" stroke-width="1.8"/>
                <path d="M10 21v-6a8.5 8.5 0 0 1 17 0v6" stroke="url(#zu-grad)" stroke-width="1.8" stroke-linecap="round" stroke-dasharray="3 3"/>
                <circle cx="18.5" cy="32" r="3.2" fill="#A5F3FC"/>
                <path d="M18.5 34.5v4.5" stroke="#A5F3FC" stroke-width="2" stroke-linecap="round"/>
              </g>
              <circle cx="140" cy="40" r="2.2" fill="#67E8F9" fill-opacity="0.6"/>
              <circle cx="42" cy="56" r="1.8" fill="#A78BFA" fill-opacity="0.6"/>
              <path d="M145 48l2 2 2-2M46 76h6M49 73v6" stroke="#A5F3FC" stroke-opacity="0.4" stroke-width="1.2" stroke-linecap="round"/>
            </svg>
          </div>
          <h3 class="empty-title">托管区的密钥暂不可用</h3>
          <p class="empty-text">这一区域暂时无法解密。你自己用的私人区不受影响，仍然可以正常查看和管理凭据。</p>
          <p class="zone-unavailable-reason">${icon('alert')}<span>${escapeHtml(reason)}</span></p>
          <p class="zone-unavailable-hint">请使用你离线保存的「托管区」恢复码恢复托管区密钥，然后重新解锁。</p>
          <button type="button" class="btn btn-secondary" data-action="select-category" data-category="self">${icon('user')}<span>前往「私人区」私人区</span></button>
        </div>`;
    }
    if (kind === 'search') {
      const q = escapeHtml(truncate(state.search.trim(), 36));
      return `
        <div class="empty-state" data-testid="empty-state" data-empty-kind="search">
          ${emptySearchArt()}
          <h3 class="empty-title">没有匹配的凭据</h3>
          <p class="empty-text">没有找到与「${q}」匹配的记录。换个关键词，或清空搜索查看全部凭据。</p>
          <button type="button" class="btn btn-secondary" data-action="clear-search">${icon('close')}<span>清空搜索</span></button>
        </div>`;
    }
    const copy = state.category === 'zero'
      ? { title: '这份空间还是空的', text: '把愿意交托管区的账号与密钥放进来。它们会独立加密保存，并由你决定何时分享。' }
      : { title: '这里只属于你', text: '把只留给自己的私人凭据收进这里。它与托管区的空间彼此隔离、各自加密。' };
    return `
      <div class="empty-state" data-testid="empty-state" data-empty-kind="vault">
        ${emptyVaultArt()}
        <h3 class="empty-title">${copy.title}</h3>
        <p class="empty-text">${copy.text}</p>
        <button type="button" class="btn btn-primary" data-action="add-entry">${icon('plus')}<span>新增第一条凭据</span></button>
      </div>`;
  }

  /* ========================================================================
     Detail & edit form
     ======================================================================== */

  function fieldCopyButton(field, label, testId) {
    const attr = testId ? ` data-testid="${testId}"` : '';
    return `<button type="button" class="field-tool" data-action="detail-copy" data-field="${field}"${attr} aria-label="复制${label}" title="复制${label}">${icon('copy')}</button>`;
  }

  function renderTextCard(field, label, iconName, value, options) {
    const opts = options || {};
    const hasValue = typeof value === 'string' && value.length > 0;
    const classes = ['field-value'];
    if (opts.mono) classes.push('is-mono');
    if (opts.notes) classes.push('field-value-notes');
    if (!hasValue) classes.push('is-empty');
    return `
      <section class="field-card${opts.cardClass ? ` ${opts.cardClass}` : ''}" aria-label="${label}">
        <div class="field-head">
          <span class="field-label">${icon(iconName)}<span>${label}</span></span>
          <div class="field-tools">${hasValue ? fieldCopyButton(field, label) : ''}</div>
        </div>
        <div class="${classes.join(' ')}">${hasValue ? escapeHtml(value) : '未填写'}</div>
      </section>`;
  }

  function renderDetailTemplate(entry) {
    const meta = CATEGORY_META[state.category];
    const revealed = state.revealDetailPassword;
    const variant = variantOf(entry.id, entry.title);
    const passwordDisplay = revealed ? escapeHtml(entry.password) : PASSWORD_MASK;
    const updatedFull = escapeHtml(formatFullDateTime(entry.updatedAt, true));
    return `
      <div class="detail-inner">
        <header class="detail-header">
          <div class="detail-heading-row">
            <span class="detail-avatar" data-variant="${variant}" aria-hidden="true">${escapeHtml(initialOf(entry.title))}</span>
            <div class="detail-heading-text">
              <div class="detail-badges">
                <span class="category-chip">${icon(meta.icon)}<span>${meta.name}</span></span>
                <span class="updated-at" title="最后更新：${updatedFull}">${icon('clock')}<span>更新于 ${escapeHtml(formatFullDateTime(entry.updatedAt))}</span></span>
              </div>
              <h2 class="detail-title" id="detail-title" data-testid="detail-title" tabindex="-1">${escapeHtml(entry.title)}</h2>
              <p class="detail-handle${entry.username ? '' : ' is-muted'}">${entry.username ? escapeHtml(entry.username) : '未填写账号'}</p>
            </div>
          </div>
        </header>

        <div class="detail-body">
          <div class="fields-stack">
            ${renderTextCard('username', '账号', 'user', entry.username, { mono: true })}

            <section class="field-card field-card-password" aria-label="密码">
              <div class="field-head">
                <span class="field-label">${icon('key')}<span>密码</span></span>
                <div class="field-tools">
                  <button type="button" class="field-tool" data-action="detail-toggle-password" data-testid="detail-toggle-password" aria-label="${revealed ? '隐藏密码' : '显示密码'}" aria-pressed="${revealed ? 'true' : 'false'}" title="${revealed ? '隐藏密码' : '显示密码'}">${icon(revealed ? 'eye-off' : 'eye')}</button>
                  ${fieldCopyButton('password', '密码', 'detail-copy-password')}
                </div>
              </div>
              <div class="field-value">
                <span class="password-display${revealed ? ' is-revealed' : ''}" id="detail-password-value">${passwordDisplay}</span>
              </div>
              <p class="field-hint">${icon('clock')}<span>复制后 30 秒自动清除剪贴板</span></p>
            </section>

            ${renderTextCard('url', '网址', 'link', entry.url, { mono: true })}
            ${renderTextCard('notes', '备注', 'note', entry.notes, { notes: true })}
          </div>
        </div>

        <footer class="detail-actions">
          <button type="button" class="btn btn-primary" data-action="detail-edit" data-testid="detail-edit">
            ${icon('edit')}<span class="btn-label">编辑</span>
          </button>
          <button type="button" class="btn btn-danger-ghost" data-action="detail-delete" data-testid="detail-delete">
            ${icon('trash')}<span class="btn-label">删除</span>
          </button>
        </footer>
      </div>`;
  }

  function detailEmptyArt() {
    return `<div class="detail-empty-art" aria-hidden="true">
      <svg viewBox="0 0 280 206" xmlns="http://www.w3.org/2000/svg" focusable="false">
        <defs>
          <linearGradient id="de-stroke" x1="86" y1="58" x2="210" y2="162" gradientUnits="userSpaceOnUse">
            <stop stop-color="#67E8F9"/><stop offset="0.55" stop-color="#93B0FF"/><stop offset="1" stop-color="#C4B5FD"/>
          </linearGradient>
          <linearGradient id="de-core" x1="118" y1="78" x2="166" y2="152" gradientUnits="userSpaceOnUse">
            <stop stop-color="#1A304F"/><stop offset="0.6" stop-color="#0D1A30"/><stop offset="1" stop-color="#08111F"/>
          </linearGradient>
          <radialGradient id="de-glow" cx="0" cy="0" r="1" gradientUnits="userSpaceOnUse" gradientTransform="translate(140 100) rotate(90) scale(92)">
            <stop stop-color="#22D3EE" stop-opacity="0.2"/><stop offset="0.55" stop-color="#8B5CF6" stop-opacity="0.09"/><stop offset="1" stop-color="#8B5CF6" stop-opacity="0"/>
          </radialGradient>
          <filter id="de-soft" x="78" y="38" width="124" height="124" filterUnits="userSpaceOnUse" color-interpolation-filters="sRGB"><feGaussianBlur stdDeviation="11"/></filter>
        </defs>
        <circle cx="140" cy="100" r="92" fill="url(#de-glow)"/>
        <ellipse cx="140" cy="102" rx="122" ry="42" transform="rotate(-12 140 102)" fill="none" stroke="url(#de-stroke)" stroke-opacity="0.5" stroke-width="1.3" stroke-dasharray="3 8"/>
        <ellipse cx="140" cy="102" rx="94" ry="66" transform="rotate(20 140 102)" fill="none" stroke="#A78BFA" stroke-opacity="0.26" stroke-width="1.1"/>
        <circle cx="140" cy="101" r="65" fill="rgba(8,16,32,0.42)" stroke="url(#de-stroke)" stroke-opacity="0.3" stroke-width="1.1"/>
        <circle cx="140" cy="101" r="64" fill="none" stroke="#9DD9F2" stroke-opacity="0.24" stroke-width="4" stroke-dasharray="1 15.7"/>
        <circle cx="140" cy="101" r="49" fill="rgba(12,24,44,0.62)" stroke="url(#de-stroke)" stroke-opacity="0.72" stroke-width="1.8" stroke-dasharray="122 34" stroke-linecap="round" transform="rotate(-46 140 101)"/>
        <circle cx="140" cy="101" r="37" fill="#22D3EE" opacity="0.16" filter="url(#de-soft)"/>
        <circle cx="140" cy="101" r="30" fill="url(#de-core)" stroke="url(#de-stroke)" stroke-opacity="0.8" stroke-width="1.4"/>
        <path d="M140 84l17 6.5V104c0 11.5-6.5 20.5-17 26-10.5-5.5-17-14.5-17-26V90.5L140 84z" fill="#091528" stroke="url(#de-stroke)" stroke-width="1.4" stroke-linejoin="round"/>
        <circle cx="140" cy="103" r="3.6" fill="#C8F6FF"/>
        <path d="M138.3 105l-1.3 7.5h6l-1.3-7.5z" fill="#C8F6FF"/>
        <circle cx="73" cy="126" r="3.4" fill="#67E8F9"/><circle cx="73" cy="126" r="8.5" fill="#67E8F9" opacity="0.13"/>
        <circle cx="209" cy="73" r="3" fill="#C4B5FD"/><circle cx="209" cy="73" r="8" fill="#A78BFA" opacity="0.15"/>
        <circle cx="246" cy="130" r="1.8" fill="#A5F3FC" opacity="0.7"/><circle cx="39" cy="70" r="1.8" fill="#C4B5FD" opacity="0.7"/>
        <path d="M224 112h8M228 108v8M48 137h7M51.5 133.5v7" stroke="#A5F3FC" stroke-opacity="0.45" stroke-width="1.2" stroke-linecap="round"/>
      </svg>
    </div>`;
  }

  function renderDetailEmptyTemplate() {
    if (!isZoneAvailable(state.category)) {
      return `
        <div class="detail-empty zone-unavailable-detail" data-testid="zone-unavailable-detail">
          <span class="zone-unavailable-glyph" aria-hidden="true">${icon('shield')}</span>
          <h2>这里暂时打不开，但不是你的问题。</h2>
          <p>「托管区」区的托管密钥当前不可用；你随时可以切回私人区继续处理自己的凭据。</p>
          <dl class="zone-facts">
            <div><dt>托管区</dt><dd><span class="zone-state-dot is-off"></span>托管密钥不可用</dd></div>
            <div><dt>私人区</dt><dd><span class="zone-state-dot is-on"></span>已解锁 · 正常可用</dd></div>
          </dl>
          <button type="button" class="btn btn-secondary" data-action="select-category" data-category="self">${icon('user')}<span>切换到「私人区」</span></button>
        </div>`;
    }
    const emptyVault = getEntries().length === 0;
    return `
      <div class="detail-empty" data-empty-kind="${emptyVault ? 'vault' : 'none'}">
        ${detailEmptyArt()}
        <h2>${emptyVault ? '安静，且安全。' : '选择一份凭据'}</h2>
        <p>${emptyVault
          ? '当前空间还没有内容。当第一份凭据被保存，它的完整信息与快捷复制会在这里展开。'
          : '从左侧列表选择一份凭据，查看账号、密码、网址与备注。'}</p>
      </div>`;
  }

  function renderEntryFormTemplate() {
    const editing = state.editing || { id: null, category: state.category, draft: {} };
    const draft = editing.draft || {};
    const isNew = !editing.id;
    const meta = CATEGORY_META[isNew ? state.category : editing.category] || CATEGORY_META[state.category];
    const value = (key) => escapeHtml(draft[key] == null ? '' : draft[key]);
    return `
      <div class="detail-form-wrap">
        <header class="form-header">
          <span class="form-header-icon" aria-hidden="true">${icon(isNew ? 'plus' : 'edit')}</span>
          <div class="form-header-text">
            <p class="overline">${isNew ? 'NEW CREDENTIAL' : 'EDIT CREDENTIAL'}</p>
            <h2>${isNew ? '新增凭据' : '编辑凭据'}</h2>
          </div>
          <span class="category-chip">${icon(meta.icon)}<span>${meta.name}</span></span>
        </header>

        <form class="entry-form" id="entry-form" data-form="entry" novalidate autocomplete="off" aria-busy="false">
          <div class="entry-form-body">
            <div class="form-field">
              <div class="field-label-row">
                <label class="field-label" for="form-title">名称<span class="required-mark" aria-hidden="true">*</span></label>
                <span class="field-hint">1–120 个字符</span>
              </div>
              <div class="input-shell">
                <span class="input-leading">${icon('file')}</span>
                <input class="text-input" id="form-title" data-testid="form-title" name="title" type="text" maxlength="120" placeholder="例如：演示云控制台" autocomplete="off" spellcheck="false" value="${value('title')}">
              </div>
            </div>

            <div class="form-field">
              <div class="field-label-row">
                <label class="field-label" for="form-username">账号<span class="field-optional">选填</span></label>
                <span class="field-hint">最多 200 个字符</span>
              </div>
              <div class="input-shell">
                <span class="input-leading">${icon('user')}</span>
                <input class="text-input" id="form-username" data-testid="form-username" name="username" type="text" maxlength="200" placeholder="用户名、邮箱或工号" autocomplete="off" spellcheck="false" value="${value('username')}">
              </div>
            </div>

            <div class="form-field">
              <div class="field-label-row">
                <label class="field-label" for="form-password">密码<span class="required-mark" aria-hidden="true">*</span></label>
                <button type="button" class="generate-link" data-action="open-generator" data-testid="form-password-generate">${icon('wand')}<span>生成强密码</span></button>
              </div>
              <div class="input-shell form-password-shell">
                <span class="input-leading">${icon('key')}</span>
                <input class="text-input" id="form-password" data-testid="form-password" name="password" type="password" maxlength="512" placeholder="输入或生成密码" autocomplete="new-password" spellcheck="false" autocapitalize="off" value="${value('password')}">
                <button type="button" class="input-trailing" data-action="toggle-password" data-target="form-password" data-testid="form-password-toggle" aria-label="显示密码" aria-pressed="false" title="显示密码">${icon('eye')}</button>
              </div>
            </div>

            <div class="form-field">
              <div class="field-label-row">
                <label class="field-label" for="form-url">网址<span class="field-optional">选填</span></label>
                <span class="field-hint">最多 2048 个字符</span>
              </div>
              <div class="input-shell">
                <span class="input-leading">${icon('link')}</span>
                <input class="text-input" id="form-url" data-testid="form-url" name="url" type="text" maxlength="2048" placeholder="https://example.invalid" autocomplete="off" spellcheck="false" value="${value('url')}">
              </div>
            </div>

            <div class="form-field">
              <div class="field-label-row">
                <label class="field-label" for="form-notes">备注<span class="field-optional">选填</span></label>
                <span class="field-hint">最多 4000 个字符</span>
              </div>
              <textarea class="text-area" id="form-notes" data-testid="form-notes" name="notes" maxlength="4000" placeholder="补充说明、使用范围或提醒…" spellcheck="false">${value('notes')}</textarea>
            </div>

            <div class="form-message" id="form-error" data-testid="form-error" role="alert" hidden></div>
          </div>

          <div class="entry-form-actions">
            <button type="button" class="btn btn-ghost" data-action="form-cancel" data-testid="form-cancel"><span class="btn-label">取消</span></button>
            <button type="submit" class="btn btn-primary" id="form-save" data-testid="form-save">
              <span class="btn-spinner" aria-hidden="true"></span>
              <span class="btn-label">${isNew ? '保存凭据' : '保存修改'}</span>
              ${icon('check', 'btn-icon-trail')}
            </button>
          </div>
        </form>
      </div>`;
  }

  function renderDetail() {
    const panel = $('#detail-panel');
    if (!panel) return;
    if (!state.unlocked) {
      panel.innerHTML = '';
      return;
    }
    if (state.mode === 'edit' && state.editing) {
      panel.innerHTML = renderEntryFormTemplate();
      return;
    }
    const entry = getSelectedEntry();
    panel.innerHTML = entry ? renderDetailTemplate(entry) : renderDetailEmptyTemplate();
  }

  function selectCategory(category) {
    if (!state.unlocked || !isCategory(category) || category === state.category) return;
    state.category = category;
    state.search = '';
    state.mode = 'detail';
    state.editing = null;
    state.revealDetailPassword = false;
    state.selectedId = getEntries(category).length ? getEntries(category)[0].id : null;
    setCategoryGlobal(category);
    renderMain();
  }

  function clearSearch(options) {
    const opts = options || {};
    state.search = '';
    renderListArea({ syncInput: true });
    if (opts.focusSearch) {
      const input = $('#search-input');
      if (input) input.focus({ preventScroll: true });
    }
  }

  function selectEntry(id, options) {
    const opts = options || {};
    if (!state.unlocked) return;
    const entry = getEntries().find((item) => item.id === id);
    if (!entry) return;
    state.selectedId = entry.id;
    state.mode = 'detail';
    state.editing = null;
    state.revealDetailPassword = false;
    renderEntryList();
    renderDetail();
    if (opts.focusRow !== false) {
      const row = $$('.entry-row').find((el) => el.dataset.entryId === entry.id);
      if (row) {
        row.focus({ preventScroll: true });
        row.scrollIntoView({ block: 'nearest' });
      }
    }
  }

  function startAddEntry(options) {
    const opts = options || {};
    if (!state.unlocked || state.savingEntry) return;
    if (!isZoneAvailable(state.category)) {
      showToast('托管区的密钥暂不可用，暂时无法在这里新增凭据。', 'info');
      return;
    }
    const previousSelectedId = state.selectedId;
    state.mode = 'edit';
    state.selectedId = null;
    state.revealDetailPassword = false;
    state.editing = {
      id: null,
      category: state.category,
      previousSelectedId,
      draft: { title: '', username: '', password: '', url: '', notes: '' }
    };
    renderEntryList();
    renderDetail();
    if (opts.focus !== false) {
      const title = $('#form-title');
      if (title) title.focus({ preventScroll: true });
    }
  }

  function startEditEntry(options) {
    const opts = options || {};
    if (!state.unlocked || state.savingEntry) return;
    if (!isZoneAvailable(state.category)) {
      showToast('托管区的密钥暂不可用，暂时无法编辑这里的凭据。', 'info');
      return;
    }
    const entry = getSelectedEntry();
    if (!entry) return;
    state.mode = 'edit';
    state.revealDetailPassword = false;
    state.editing = {
      id: entry.id,
      category: state.category,
      previousSelectedId: entry.id,
      draft: {
        title: entry.title || '',
        username: entry.username || '',
        password: entry.password || '',
        url: entry.url || '',
        notes: entry.notes || ''
      }
    };
    renderEntryList();
    renderDetail();
    if (opts.focus !== false) {
      const title = $('#form-title');
      if (title) {
        title.focus({ preventScroll: true });
        const len = title.value.length;
        try { title.setSelectionRange(len, len); } catch (_) { /* noop */ }
      }
    }
  }

  function focusAfterEditExit() {
    const target = $('[data-testid="detail-edit"]') || $('[data-testid="add-entry"]');
    if (target) target.focus({ preventScroll: true });
  }

  function cancelEdit() {
    if (state.savingEntry) return;
    const previous = state.editing ? state.editing.previousSelectedId : null;
    state.mode = 'detail';
    state.editing = null;
    state.revealDetailPassword = false;
    const entries = getEntries();
    state.selectedId = previous && entries.some((entry) => entry.id === previous)
      ? previous
      : (entries.length ? entries[0].id : null);
    renderEntryList();
    renderDetail();
    focusAfterEditExit();
  }

  function clearEntryFormError() {
    const err = $('#form-error');
    if (err) clearInlineMessage(err);
    const form = $('#entry-form');
    if (!form) return;
    $$('.input-shell.is-invalid', form).forEach((shell) => shell.classList.remove('is-invalid'));
    $$('[aria-invalid="true"]', form).forEach((field) => field.removeAttribute('aria-invalid'));
  }

  function entryFormFail(message, fieldId) {
    const err = $('#form-error');
    if (err) setInlineMessage(err, message, 'error');
    const field = fieldId ? document.getElementById(fieldId) : null;
    if (!field) return;
    field.setAttribute('aria-invalid', 'true');
    const shell = field.closest('.input-shell');
    if (shell) shell.classList.add('is-invalid');
    field.focus({ preventScroll: true });
    try { field.scrollIntoView({ block: 'nearest' }); } catch (_) { /* noop */ }
  }

  function setEntryFormBusy(form, busy) {
    if (!form) return;
    form.setAttribute('aria-busy', busy ? 'true' : 'false');
    $$('input, textarea, button', form).forEach((el) => { el.disabled = !!busy; });
    const button = $('#form-save');
    if (button) {
      button.classList.toggle('is-busy', !!busy);
      const label = button.querySelector('.btn-label');
      if (label) {
        const isNew = !(state.editing && state.editing.id);
        label.textContent = busy ? '正在保存…' : (isNew ? '保存凭据' : '保存修改');
      }
    }
  }

  function guessFieldFromMessage(message) {
    if (!message) return null;
    if (message.includes('名称') || message.includes('标题')) return 'form-title';
    if (message.includes('密码')) return 'form-password';
    if (message.includes('账号') || message.includes('用户名')) return 'form-username';
    if (message.includes('网址') || message.includes('URL')) return 'form-url';
    if (message.includes('备注')) return 'form-notes';
    return null;
  }

  async function handleEntrySubmit(form) {
    if (state.savingEntry || !state.unlocked) return;
    const editing = state.editing;
    if (!editing) return;
    const titleEl = $('#form-title');
    const usernameEl = $('#form-username');
    const passwordEl = $('#form-password');
    const urlEl = $('#form-url');
    const notesEl = $('#form-notes');
    if (!titleEl || !usernameEl || !passwordEl || !urlEl || !notesEl) return;

    clearEntryFormError();
    const title = titleEl.value.trim();
    const username = usernameEl.value.trim();
    const password = passwordEl.value;
    const url = urlEl.value.trim();
    const notes = notesEl.value;
    if (title.length < 1 || title.length > 120) return entryFormFail('请填写名称（1–120 个字符）。', 'form-title');
    if (username.length > 200) return entryFormFail('账号不能超过 200 个字符。', 'form-username');
    if (password.length < 1 || password.length > 512) return entryFormFail('请填写密码（1–512 个字符）。', 'form-password');
    if (url.length > 2048) return entryFormFail('网址不能超过 2048 个字符。', 'form-url');
    if (notes.length > 4000) return entryFormFail('备注不能超过 4000 个字符。', 'form-notes');

    const isNew = !editing.id;
    const category = editing.category;
    if (!isZoneAvailable(category)) {
      entryFormFail('托管区的密钥暂不可用，暂时无法保存到这个区域。', null);
      return;
    }
    const session = state.sessionId;
    state.savingEntry = true;
    setEntryFormBusy(form, true);

    const fields = { title, username, password, url, notes };
    const result = await safeCall(() => (isNew
      ? state.api.addEntry({ category, entry: fields })
      : state.api.updateEntry({ category, id: editing.id, patch: fields })));

    if (session !== state.sessionId) return;
    state.savingEntry = false;

    if (!result || !result.ok || !result.state || !result.entry) {
      const message = getErrorMessage(result, '保存失败，请稍后重试。');
      if (form.isConnected) {
        setEntryFormBusy(form, false);
        const fieldId = guessFieldFromMessage(message);
        entryFormFail(message, fieldId);
      } else {
        showToast(message, 'error');
      }
      return;
    }

    state.unlocked = result.state;
    state.category = category;
    state.selectedId = result.entry.id;
    state.mode = 'detail';
    state.editing = null;
    state.search = '';
    state.revealDetailPassword = false;
    setCategoryGlobal(state.category);
    renderMain();
    const row = $$('.entry-row').find((el) => el.dataset.entryId === result.entry.id);
    if (row) row.scrollIntoView({ block: 'nearest' });
    focusAfterEditExit();
    showToast(isNew ? '凭据已保存并加密' : '修改已保存并加密', 'success');
  }

  function handleEntryFieldInput(target) {
    if (state.savingEntry) return;
    if ($('#form-error') && !$('#form-error').hidden) clearEntryFormError();
    else {
      target.removeAttribute('aria-invalid');
      const shell = target.closest('.input-shell');
      if (shell) shell.classList.remove('is-invalid');
    }
  }

  function toggleDetailPassword() {
    const entry = getSelectedEntry();
    if (!entry) return;
    state.revealDetailPassword = !state.revealDetailPassword;
    const valueEl = $('#detail-password-value');
    const button = $('[data-action="detail-toggle-password"]');
    if (valueEl) {
      valueEl.textContent = state.revealDetailPassword ? entry.password : PASSWORD_MASK;
      valueEl.classList.toggle('is-revealed', state.revealDetailPassword);
    }
    if (button) {
      const visible = state.revealDetailPassword;
      const label = visible ? '隐藏密码' : '显示密码';
      const use = button.querySelector('use');
      if (use) use.setAttribute('href', visible ? '#i-eye-off' : '#i-eye');
      button.setAttribute('aria-pressed', visible ? 'true' : 'false');
      button.setAttribute('aria-label', label);
      button.title = label;
    }
  }

  async function handleDetailCopy(field, button) {
    const entry = getSelectedEntry();
    if (!entry) return;
    const value = entry[field];
    if (typeof value !== 'string' || value.length === 0) return;
    const session = state.sessionId;
    if (button) button.disabled = true;
    const result = await safeCall(() => state.api.copySecret({ text: value }));
    if (session !== state.sessionId) return;
    if (button && button.isConnected) button.disabled = false;
    if (!result || !result.ok) {
      showToast(getErrorMessage(result, '复制失败，请稍后重试。'), 'error');
      return;
    }
    if (field === 'password') {
      const seconds = Number.isFinite(Number(result.clearAfterSeconds)) ? Number(result.clearAfterSeconds) : 30;
      showToast(`已复制 · ${seconds} 秒后自动清除`, 'success');
    } else {
      showToast('已复制到剪贴板', 'success');
    }
  }

  /* ========================================================================
     Password generator
     ======================================================================== */

  function renderGeneratorTemplate() {
    const g = state.generator;
    const option = (key, title, sample) => `
      <label class="char-option" for="generator-${key}">
        <input type="checkbox" id="generator-${key}" data-testid="generator-${key}" data-generator-option="${key}" ${g[key] ? 'checked' : ''}>
        <span class="switch-track" aria-hidden="true"><span class="switch-thumb"></span></span>
        <span class="char-info"><span class="char-title">${title}</span><span class="char-sample">${sample}</span></span>
      </label>`;
    return `
      <div class="modal-card modal-generator" role="dialog" aria-modal="true" aria-labelledby="generator-title">
        <header class="modal-head">
          <div class="modal-head-main">
            <span class="modal-icon" aria-hidden="true">${icon('wand')}</span>
            <div>
              <h2 id="generator-title">密码生成器</h2>
              <p>用本地密码学随机源生成强密码</p>
            </div>
          </div>
          <button type="button" class="icon-btn modal-close" data-action="close-modal" data-modal="generator" data-testid="generator-close" aria-label="关闭密码生成器" title="关闭">${icon('close')}</button>
        </header>
        <div class="modal-body generator-body">
          <div class="generator-preview">
            <div class="preview-head">
              <span class="preview-label">新密码预览 · <span id="generator-count">${g.length} 位</span></span>
              <div class="preview-tools">
                <button type="button" class="icon-btn" data-action="generator-refresh" data-testid="generator-refresh" aria-label="重新生成密码" title="重新生成">${icon('refresh')}</button>
                <button type="button" class="icon-btn" data-action="generator-copy" id="generator-copy" aria-label="复制生成的密码" title="复制密码" disabled>${icon('copy')}</button>
              </div>
            </div>
            <div class="generator-value is-loading" id="generator-value" data-testid="generator-value" aria-live="polite">正在生成…</div>
          </div>

          <div class="generator-controls">
            <div class="length-control">
              <div class="control-head">
                <label for="generator-length-input">密码长度</label>
                <output id="generator-length-value" for="generator-length-input" data-value="${g.length}">${g.length}</output>
              </div>
              <input class="range-input" id="generator-length-input" data-testid="generator-length" data-value="${g.length}" type="range" min="12" max="40" step="1" value="${g.length}" aria-label="密码长度" data-autofocus>
              <div class="range-scale" aria-hidden="true"><span>12</span><span>19</span><span>26</span><span>33</span><span>40</span></div>
            </div>

            <div class="switch-grid" role="group" aria-label="字符类型">
              ${option('upper', '大写字母', 'A–Z')}
              ${option('lower', '小写字母', 'a–z')}
              ${option('digits', '数字', '0–9')}
              ${option('symbols', '符号', '!@#…')}
            </div>
            <p class="generator-note">${icon('shield')}<span>密码在本地生成，至少包含每一种已启用字符。</span></p>
            <div class="form-message" id="generator-error" data-testid="generator-error" role="alert" hidden></div>
          </div>

          <div class="modal-actions">
            <button type="button" class="btn btn-ghost" data-action="close-modal" data-modal="generator" data-testid="generator-cancel">取消</button>
            <button type="button" class="btn btn-primary" id="generator-apply" data-action="generator-apply" data-testid="generator-apply" disabled>
              ${icon('check')}<span class="btn-label">应用密码</span>
            </button>
          </div>
        </div>
      </div>`;
  }

  function updateGeneratorRangeVisual() {
    const g = state.generator;
    const range = $('#generator-length-input');
    if (range) {
      const pct = ((g.length - 12) / (40 - 12)) * 100;
      range.style.setProperty('--range-pct', `${pct.toFixed(2)}%`);
      range.value = String(g.length);
      range.dataset.value = String(g.length);
    }
    const output = $('#generator-length-value');
    if (output) {
      output.textContent = String(g.length);
      output.dataset.value = String(g.length);
    }
    const count = $('#generator-count');
    if (count) count.textContent = `${g.length} 位`;
  }

  function updateGeneratorOptionConstraints() {
    const boxes = $$('[data-generator-option]', $('#modal-root'));
    if (!boxes.length) return;
    const active = boxes.filter((box) => box.checked).length;
    boxes.forEach((box) => {
      box.disabled = box.checked && active <= 1;
    });
  }

  function invalidateGeneratorPreview() {
    const g = state.generator;
    g.seq += 1;
    g.loading = true;
    g.error = null;
    g.password = '';
    const valueEl = $('#generator-value');
    const errEl = $('#generator-error');
    const apply = $('#generator-apply');
    const copy = $('#generator-copy');
    if (valueEl) {
      valueEl.classList.remove('is-error', 'is-long', 'is-xlong');
      valueEl.classList.add('is-loading');
      valueEl.textContent = '正在生成…';
    }
    if (errEl) clearInlineMessage(errEl);
    if (apply) apply.disabled = true;
    if (copy) copy.disabled = true;
  }

  async function generatePreview() {
    if (!state.unlocked || !getModalLayer('generator')) return;
    const g = state.generator;
    const seq = ++g.seq;
    g.loading = true;
    g.error = null;
    g.password = '';
    const valueEl = $('#generator-value');
    const errEl = $('#generator-error');
    const apply = $('#generator-apply');
    const copy = $('#generator-copy');
    const refresh = $('[data-action="generator-refresh"]', $('#modal-root'));
    if (valueEl) {
      valueEl.classList.remove('is-error', 'is-long', 'is-xlong');
      valueEl.classList.add('is-loading');
      valueEl.textContent = '正在生成…';
    }
    if (errEl) clearInlineMessage(errEl);
    if (apply) apply.disabled = true;
    if (copy) copy.disabled = true;
    if (refresh) refresh.disabled = true;

    const result = await safeCall(() => state.api.generatePassword({
      length: g.length,
      upper: g.upper,
      lower: g.lower,
      digits: g.digits,
      symbols: g.symbols
    }));

    if (seq !== g.seq || !getModalLayer('generator')) return;
    g.loading = false;
    if (refresh) refresh.disabled = false;

    if (!result || !result.ok || typeof result.password !== 'string' || result.password.length === 0) {
      g.error = getErrorMessage(result, '无法生成密码，请稍后重试。');
      g.password = '';
      if (valueEl) {
        valueEl.classList.remove('is-loading', 'is-long', 'is-xlong');
        valueEl.classList.add('is-error');
        valueEl.textContent = '生成失败';
      }
      if (errEl) setInlineMessage(errEl, g.error, 'error');
      return;
    }

    g.password = result.password;
    if (valueEl) {
      valueEl.classList.remove('is-loading', 'is-error');
      valueEl.textContent = g.password;
      valueEl.classList.toggle('is-long', g.password.length > 28 && g.password.length <= 34);
      valueEl.classList.toggle('is-xlong', g.password.length > 34);
    }
    if (apply) apply.disabled = false;
    if (copy) copy.disabled = false;
  }

  function openGenerator() {
    if (!state.unlocked || state.mode !== 'edit' || !state.editing || getModalLayer('generator')) return Promise.resolve();
    const g = state.generator;
    g.length = 20;
    g.upper = true;
    g.lower = true;
    g.digits = true;
    g.symbols = true;
    g.password = '';
    g.loading = false;
    g.error = null;
    if (g.debounce) {
      window.clearTimeout(g.debounce);
      g.debounce = null;
    }
    const trigger = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    openModal('generator', renderGeneratorTemplate(), {
      trigger,
      initialFocus: '#generator-length-input'
    });
    updateGeneratorRangeVisual();
    updateGeneratorOptionConstraints();
    return generatePreview();
  }

  function handleGeneratorRangeInput(target) {
    if (state.generator.loading && target.disabled) return;
    let value = Number.parseInt(target.value, 10);
    if (!Number.isFinite(value)) value = 20;
    value = Math.min(40, Math.max(12, value));
    const g = state.generator;
    g.length = value;
    updateGeneratorRangeVisual();
    invalidateGeneratorPreview();
    if (g.debounce) window.clearTimeout(g.debounce);
    g.debounce = window.setTimeout(() => {
      g.debounce = null;
      if (getModalLayer('generator')) runAsync(() => generatePreview());
    }, 110);
  }

  function handleGeneratorOptionChange(target) {
    const key = target.dataset.generatorOption;
    if (!GENERATOR_OPTIONS.includes(key)) return;
    const g = state.generator;
    if (!target.checked) {
      const hasOther = GENERATOR_OPTIONS.some((other) => other !== key && g[other]);
      if (!hasOther) {
        target.checked = true;
        showToast('至少保留一种字符类型', 'info');
        return;
      }
    }
    g[key] = target.checked;
    updateGeneratorOptionConstraints();
    runAsync(() => generatePreview());
  }

  async function copyGeneratedPassword() {
    const g = state.generator;
    if (!g.password || g.loading || !getModalLayer('generator')) return;
    const session = state.sessionId;
    const result = await safeCall(() => state.api.copySecret({ text: g.password, clearAfterSeconds: 30 }));
    if (session !== state.sessionId) return;
    if (!result || !result.ok) {
      showToast(getErrorMessage(result, '复制失败，请稍后重试。'), 'error');
      return;
    }
    const seconds = Number.isFinite(Number(result.clearAfterSeconds)) ? Number(result.clearAfterSeconds) : 30;
    showToast(`已复制 · ${seconds} 秒后自动清除`, 'success');
  }

  function applyGeneratedPassword() {
    const g = state.generator;
    if (!g.password || g.loading) return;
    const input = $('#form-password');
    if (!input) {
      closeModal('generator');
      return;
    }
    const wasInvalid = input.getAttribute('aria-invalid') === 'true';
    input.value = g.password;
    input.removeAttribute('aria-invalid');
    const shell = input.closest('.input-shell');
    if (shell) shell.classList.remove('is-invalid');
    if (wasInvalid) clearEntryFormError();
    const wrap = $('.form-password-shell');
    if (wrap) {
      wrap.classList.remove('is-just-filled');
      void wrap.offsetWidth;
      wrap.classList.add('is-just-filled');
      window.clearTimeout(wrap._glowTimer);
      wrap._glowTimer = window.setTimeout(() => {
        if (wrap.isConnected) wrap.classList.remove('is-just-filled');
      }, 820);
    }
    closeModal('generator');
    showToast('已应用新密码', 'success');
  }

  /* ========================================================================
     Settings, backups & restore
     ======================================================================== */

  function renderSettingsTemplate() {
    const backup = state.unlocked && state.unlocked.backup ? state.unlocked.backup : {};
    const dir = backup.dir || (state.status && state.status.backupDir) || '未设置';
    const lastLabel = backup.lastBackupAt ? formatCompactDateTime(backup.lastBackupAt) : '尚未备份';
    const count = Number.isFinite(Number(backup.count)) ? Number(backup.count) : 0;
    const retention = Number.isFinite(Number(backup.retention)) ? Number(backup.retention) : 3;
    const minutes = (state.unlocked && state.unlocked.autoLockMinutes)
      || (state.status && state.status.autoLockMinutes) || 10;
    const version = (state.status && state.status.version) || '3.0.0';
    const pwdInput = (id, testId, label, placeholder, autocomplete, iconName, toggleTestId) => `
      <div class="form-field">
        <label class="field-label" for="${id}">${label}</label>
        <div class="input-shell">
          <span class="input-leading">${icon(iconName)}</span>
          <input class="text-input" id="${id}" data-testid="${testId}" type="password" maxlength="256" placeholder="${placeholder}" autocomplete="${autocomplete}" spellcheck="false" autocapitalize="off" aria-describedby="change-error">
          <button type="button" class="input-trailing" data-action="toggle-password" data-target="${id}" data-testid="${toggleTestId}" aria-label="显示${label}" aria-pressed="false" title="显示${label}">${icon('eye')}</button>
        </div>
      </div>`;
    return `
      <div class="modal-card modal-settings" role="dialog" aria-modal="true" aria-labelledby="settings-title" data-testid="settings-modal">
        <header class="modal-head">
          <div class="modal-head-main">
            <span class="modal-icon" aria-hidden="true">${icon('settings')}</span>
            <div>
              <h2 id="settings-title">设置</h2>
              <p>管理双钥匙备份、主密码与应用信息</p>
            </div>
          </div>
          <button type="button" class="icon-btn modal-close" data-action="close-modal" data-modal="settings" data-testid="settings-close" data-autofocus aria-label="关闭设置" title="关闭">${icon('close')}</button>
        </header>

        <div class="modal-body settings-body">
          <div class="settings-grid">
            <div class="settings-col">
              <section class="settings-card backup-overview" aria-labelledby="backup-section-title">
                <div class="section-head">
                  <div>
                    <p class="overline">ENCRYPTED BACKUPS</p>
                    <h3 id="backup-section-title"><span class="online-dot" aria-hidden="true"></span>自动备份 <span class="status-pill status-on">已开启</span></h3>
                  </div>
                  <span class="section-icon" aria-hidden="true">${icon('database')}</span>
                </div>
                <p class="section-desc">每区仅保留最近 ${retention} 份加密快照；立即备份覆盖所有可用分区。更改目录只影响之后写入，旧备份不会自动移动或删除。</p>
                <div class="dir-panel">
                  <div class="dir-box">
                    <span class="dir-label">保存目录</span>
                    <span class="dir-path" id="settings-backup-dir" data-testid="settings-backup-dir" title="${escapeHtml(dir)}">${escapeHtml(dir)}</span>
                  </div>
                  <div class="dir-actions" aria-label="备份目录操作">
                    <button type="button" class="btn btn-secondary btn-xs dir-choose-btn" data-action="choose-backup-dir" data-testid="choose-backup-dir" aria-label="更改备份目录">
                      <span class="btn-spinner" aria-hidden="true"></span>${icon('folder', 'btn-icon-lead')}<span class="btn-label">更改备份目录</span>
                    </button>
                    <button type="button" class="btn btn-ghost btn-xs dir-reset-btn" data-action="reset-backup-dir" data-testid="reset-backup-dir" aria-label="恢复默认备份目录">
                      <span class="btn-spinner" aria-hidden="true"></span>${icon('refresh', 'btn-icon-lead')}<span class="btn-label">恢复默认</span>
                    </button>
                    <span class="dir-actions-note" aria-hidden="true">旧备份不搬移</span>
                  </div>
                </div>
                <div class="mini-stats">
                  <div class="settings-stat"><span>最近备份</span><strong id="settings-last-backup">${escapeHtml(lastLabel)}</strong></div>
                  <div class="settings-stat"><span>备份数量</span><strong id="settings-backup-count" data-testid="settings-backup-count">${count} 份</strong></div>
                  <div class="settings-stat"><span>保留策略</span><strong>最近 ${retention} 份</strong></div>
                </div>
                <div class="backup-actions">
                  <button type="button" class="btn btn-primary btn-sm" data-action="backup-now" data-testid="backup-now">
                    <span class="btn-spinner" aria-hidden="true"></span>${icon('database', 'btn-icon-lead')}<span class="btn-label">立即备份</span>
                  </button>
                  <button type="button" class="btn btn-secondary btn-sm" data-action="open-backup-folder" data-testid="open-backup-folder">
                    <span class="btn-spinner" aria-hidden="true"></span>${icon('folder', 'btn-icon-lead')}<span class="btn-label">打开备份文件夹</span>
                  </button>
                </div>
              </section>

              <section class="settings-card backup-history" aria-labelledby="history-title">
                <div class="section-head compact">
                  <div>
                    <h3 id="history-title">备份历史</h3>
                    <p class="section-sub">按时间倒序 · 两区备份合并显示 · 仅本地加密文件</p>
                  </div>
                  <button type="button" class="icon-text-btn" data-action="refresh-backups" aria-label="刷新备份列表">${icon('refresh')}<span>刷新</span></button>
                </div>
                <div class="backup-list" id="backup-list" data-testid="backup-list" aria-label="备份历史"></div>
              </section>
            </div>

            <div class="settings-col">
              <section class="settings-card password-card" aria-labelledby="change-title">
                <div class="section-head compact">
                  <div>
                    <p class="overline">SELF VAULT PASSWORD</p>
                    <h3 id="change-title">修改主密码</h3>
                  </div>
                  <span class="section-icon" aria-hidden="true">${icon('key')}</span>
                </div>
                <form id="change-password-form" data-form="change-password" novalidate autocomplete="off" aria-busy="false">
                  ${pwdInput('change-old-password', 'change-old-password', '旧主密码', '输入当前主密码', 'current-password', 'lock', 'change-toggle-old')}
                  <div class="password-split">
                    ${pwdInput('change-new-password', 'change-new-password', '新主密码', '≥ 10 个字符', 'new-password', 'key', 'change-toggle-new')}
                    ${pwdInput('change-confirm-password', 'change-confirm-password', '确认新主密码', '再次输入', 'new-password', 'shield', 'change-toggle-confirm')}
                  </div>
                  <p class="form-inline-hint">${icon('info')}<span>新主密码至少 10 个字符。只更新私人区，不影响托管区；恢复码继续有效。</span></p>
                  <div class="form-message" id="change-error" data-testid="change-error" role="alert" hidden></div>
                  <button type="submit" class="btn btn-accent-ghost btn-block" id="change-submit" data-testid="change-submit">
                    <span class="btn-spinner" aria-hidden="true"></span>${icon('key', 'btn-icon-lead')}<span class="btn-label">更新主密码</span>
                  </button>
                </form>
                <p class="card-footnote">${icon('info')}<span>修改后，旧的私人区备份仍需使用旧主密码恢复。恢复码继续有效，托管区区域不受影响。</span></p>
              </section>

              <section class="settings-card about-card" aria-labelledby="about-title">
                <div class="section-head compact">
                  <div>
                    <p class="overline">ABOUT</p>
                    <h3 id="about-title">关于 KEYCOFFER</h3>
                  </div>
                  <img class="about-logo" src="assets/logo.svg" alt="" width="32" height="32" draggable="false">
                </div>
                <p class="about-lead">你的秘密，只属于这台机器。</p>
                <dl class="about-grid">
                  <div><dt>版本</dt><dd>v${escapeHtml(version)}</dd></div>
                  <div><dt>运行方式</dt><dd>本地离线</dd></div>
                  <div><dt>自动锁定</dt><dd>${escapeHtml(String(minutes))} 分钟无操作</dd></div>
                  <div><dt>自动备份</dt><dd>保留最近 ${retention} 份</dd></div>
                </dl>
                <p class="about-crypto">${icon('shield')}<span><span style="font-family: var(--font-mono); color: #bdd3ec;">Argon2id13 · XChaCha20-Poly1305-IETF</span><span>双钥匙独立加密：托管区由 Windows DPAPI 托管，私人区只由主密码保护，两边各有独立恢复码。</span></span></p>
              </section>
            </div>
          </div>
        </div>
      </div>`;
  }

  function syncSettingsMeta() {
    const layer = getModalLayer('settings');
    if (!layer || !state.unlocked) return;
    const backup = state.unlocked.backup || {};
    const dirEl = layer.querySelector('#settings-backup-dir');
    const dir = backup.dir || (state.status && state.status.backupDir) || '未设置';
    if (dirEl) {
      dirEl.textContent = dir;
      dirEl.title = dir;
    }
    const lastEl = layer.querySelector('#settings-last-backup');
    if (lastEl) {
      lastEl.textContent = backup.lastBackupAt ? formatCompactDateTime(backup.lastBackupAt) : '尚未备份';
      if (backup.lastBackupAt) lastEl.title = formatFullDateTime(backup.lastBackupAt, true);
      else lastEl.removeAttribute('title');
    }
    const countEl = layer.querySelector('#settings-backup-count');
    if (countEl) countEl.textContent = `${Number.isFinite(Number(backup.count)) ? Number(backup.count) : 0} 份`;
  }

  function updateSettingsBusyUi() {
    const layer = getModalLayer('settings');
    if (!layer) return;
    const dirBusy = state.backupDirBusy;
    const backupBtn = layer.querySelector('[data-testid="backup-now"]');
    if (backupBtn) {
      backupBtn.classList.toggle('is-busy', state.backupBusy);
      backupBtn.disabled = state.backupBusy || state.folderBusy || dirBusy;
      const label = backupBtn.querySelector('.btn-label');
      if (label) label.textContent = state.backupBusy ? '正在备份…' : '立即备份';
    }
    const folderBtn = layer.querySelector('[data-testid="open-backup-folder"]');
    if (folderBtn) {
      folderBtn.classList.toggle('is-busy', state.folderBusy);
      folderBtn.disabled = state.folderBusy || state.backupBusy || dirBusy;
      const label = folderBtn.querySelector('.btn-label');
      if (label) label.textContent = state.folderBusy ? '正在打开…' : '打开备份文件夹';
    }
    const chooseDirBtn = layer.querySelector('[data-testid="choose-backup-dir"]');
    if (chooseDirBtn) {
      chooseDirBtn.classList.toggle('is-busy', dirBusy);
      chooseDirBtn.disabled = dirBusy || state.backupBusy || state.folderBusy;
      const label = chooseDirBtn.querySelector('.btn-label');
      if (label) label.textContent = dirBusy ? '正在切换…' : '更改备份目录';
    }
    const resetDirBtn = layer.querySelector('[data-testid="reset-backup-dir"]');
    if (resetDirBtn) {
      resetDirBtn.classList.toggle('is-busy', dirBusy);
      resetDirBtn.disabled = dirBusy || state.backupBusy || state.folderBusy;
    }
    const dirActions = layer.querySelector('.dir-actions');
    if (dirActions) dirActions.classList.toggle('is-busy', dirBusy);
    const refreshBtn = layer.querySelector('[data-action="refresh-backups"]');
    if (refreshBtn) {
      refreshBtn.classList.toggle('is-busy', state.backupsLoading);
      refreshBtn.disabled = state.backupsLoading || dirBusy;
    }
  }

  function applyBackupSummaryFromList() {
    if (!state.unlocked) return;
    const list = Array.isArray(state.backups) ? state.backups : [];
    const backup = Object.assign({}, state.unlocked.backup || {}, {
      count: list.length,
      lastBackupAt: list.length ? list[0].createdAt : null
    });
    state.unlocked = Object.assign({}, state.unlocked, { backup });
  }

  function renderBackupList() {
    const list = $('#backup-list');
    if (!list) return;
    if (state.backupsLoading && state.backups.length === 0) {
      list.innerHTML = `<div class="list-status" role="status"><span class="btn-spinner" aria-hidden="true"></span><span>正在读取备份…</span></div>`;
      return;
    }
    if (state.backupsError) {
      list.innerHTML = `<div class="list-status is-error" role="alert">${icon('alert')}<span>${escapeHtml(state.backupsError)}</span><button type="button" class="btn btn-ghost btn-xs" data-action="refresh-backups">重试</button></div>`;
      return;
    }
    if (!state.backups.length) {
      list.innerHTML = `<div class="list-status">${icon('history')}<span>还没有备份。完成一次保存或点击“立即备份”后，加密快照会出现在这里。</span></div>`;
      return;
    }
    list.innerHTML = state.backups.map((backup) => {
      const category = isCategory(backup.category) ? backup.category : 'zero';
      const meta = CATEGORY_META[category];
      const iconName = category === 'zero' ? 'bot' : 'user';
      return `
      <div class="backup-row is-${category}" data-backup-id="${escapeHtml(backup.id)}" data-backup-category="${category}" data-testid="backup-row">
        <span class="backup-file-icon" aria-hidden="true">${icon(iconName)}</span>
        <div class="backup-row-main">
          <div class="backup-row-top">
            <span class="backup-category-badge is-${category}" data-testid="backup-category-badge">${icon(iconName)}<span>${meta.name}</span></span>
            <span class="backup-row-time">${escapeHtml(formatBackupRowTime(backup.createdAt))}</span>
          </div>
          <span class="backup-row-file" title="${escapeHtml(backup.fileName)}">${escapeHtml(backup.fileName)}</span>
        </div>
        <div class="backup-row-side">
          <span class="backup-size">${escapeHtml(formatBytes(backup.sizeBytes))}</span>
          <button type="button" class="restore-open-btn" data-action="restore-open" data-backup-id="${escapeHtml(backup.id)}" aria-label="恢复备份 ${escapeHtml(meta.name)} ${escapeHtml(backup.fileName)}">恢复${icon('chevron-right')}</button>
        </div>
      </div>`;
    }).join('');
  }

  async function refreshBackups(options) {
    const opts = options || {};
    if (!state.unlocked) return false;
    const session = state.sessionId;
    const req = ++state.backupsRequestSeq;
    state.backupsLoading = true;
    state.backupsError = null;
    renderBackupList();
    updateSettingsBusyUi();

    const result = await safeCall(() => state.api.listBackups());
    if (session !== state.sessionId || req !== state.backupsRequestSeq || !getModalLayer('settings')) return false;

    state.backupsLoading = false;
    if (!result || !result.ok) {
      state.backupsError = getErrorMessage(result, '无法读取备份列表，请稍后重试。');
      updateSettingsBusyUi();
      renderBackupList();
      if (!opts.initial) showToast(state.backupsError, 'error');
      return false;
    }
    const rawList = Array.isArray(result.backups) ? result.backups : [];
    state.backups = rawList
      .filter((item) => item && typeof item.id === 'string' && typeof item.fileName === 'string' && typeof item.createdAt === 'string')
      .map((item) => ({
        id: item.id,
        category: isCategory(item.category) ? item.category : 'zero',
        fileName: item.fileName,
        createdAt: item.createdAt,
        sizeBytes: Number.isFinite(Number(item.sizeBytes)) ? Number(item.sizeBytes) : 0
      }))
      .sort((a, b) => (parseTime(b.createdAt) || 0) - (parseTime(a.createdAt) || 0));
    state.backupsError = null;
    applyBackupSummaryFromList();
    updateSettingsBusyUi();
    renderBackupList();
    syncSettingsMeta();
    renderSidebar();
    return true;
  }

  async function openSettings(options) {
    const opts = options || {};
    if (!state.unlocked || state.screen !== 'main' || getModalLayer('settings')) return;
    state.backups = [];
    state.backupsError = null;
    state.backupsLoading = false;
    state.backupBusy = false;
    state.backupDirBusy = false;
    state.folderBusy = false;
    state.changeBusy = false;
    const trigger = opts.trigger || (document.activeElement instanceof HTMLElement ? document.activeElement : null);
    openModal('settings', renderSettingsTemplate(), {
      trigger,
      autoFocus: opts.autoFocus !== false
    });
    syncSettingsMeta();
    await refreshBackups({ initial: true });
    if (opts.focusBackups) {
      const layer = getModalLayer('settings');
      if (layer) {
        const history = layer.querySelector('.backup-history');
        if (history) {
          history.scrollIntoView({ block: 'nearest' });
          history.classList.remove('is-highlight');
          void history.offsetWidth;
          history.classList.add('is-highlight');
        }
      }
    }
  }

  async function handleBackupNow() {
    if (state.backupBusy || state.folderBusy || state.backupDirBusy || !state.unlocked) return;
    const session = state.sessionId;
    state.backupBusy = true;
    updateSettingsBusyUi();
    const result = await safeCall(() => state.api.backupNow());
    if (session !== state.sessionId) return;
    state.backupBusy = false;
    const layer = getModalLayer('settings');
    if (layer) updateSettingsBusyUi();

    if (!result || !result.ok) {
      const message = getErrorMessage(result, '备份失败，请检查备份目录后重试。');
      if (layer) showToast(message, 'error');
      return;
    }
    if (result.state) {
      state.unlocked = result.state;
      ensureSelection();
      renderSidebar();
      updateTitlebar();
      if (layer) syncSettingsMeta();
    }
    if (layer) await refreshBackups();
    showToast('已创建新的加密备份', 'success');
  }

  async function handleOpenBackupFolder() {
    if (state.folderBusy || state.backupBusy || state.backupDirBusy) return;
    const session = state.sessionId;
    state.folderBusy = true;
    updateSettingsBusyUi();
    const result = await safeCall(() => state.api.openBackupFolder());
    if (session !== state.sessionId) return;
    state.folderBusy = false;
    if (getModalLayer('settings')) updateSettingsBusyUi();
    if (!result || !result.ok) {
      showToast(getErrorMessage(result, '无法打开备份文件夹，请检查目录是否存在。'), 'error');
      return;
    }
    showToast('已打开备份文件夹', 'info');
  }

  async function handleChangeBackupDirectory(kind) {
    if (state.backupDirBusy || state.backupBusy || state.folderBusy || !state.unlocked) return;
    const isReset = kind === 'reset';
    const api = state.api;
    const method = isReset ? 'resetBackupDir' : 'chooseBackupDir';
    if (!api || typeof api[method] !== 'function') {
      showToast(isReset ? '当前版本暂不支持恢复默认备份目录。' : '当前版本暂不支持更改备份目录。', 'error');
      return;
    }
    const session = state.sessionId;
    state.backupDirBusy = true;
    updateSettingsBusyUi();

    const result = await safeCall(() => api[method]());
    if (session !== state.sessionId || !state.unlocked) return;

    const layer = getModalLayer('settings');
    const finishBusy = () => {
      state.backupDirBusy = false;
      if (getModalLayer('settings')) updateSettingsBusyUi();
    };

    if (!result || !result.ok) {
      finishBusy();
      showToast(getErrorMessage(
        result,
        isReset ? '无法恢复默认备份目录，请稍后重试。' : '无法更改备份目录，请稍后重试。'
      ), 'error');
      return;
    }
    if (!isReset && result.canceled === true) {
      // 用户取消选择：保持原目录与右侧改密表单不动，只复位忙碌状态。
      finishBusy();
      return;
    }

    const newDir = typeof result.backupDir === 'string' ? result.backupDir.trim() : '';
    if (!newDir) {
      finishBusy();
      showToast(isReset ? '未能获取默认备份目录，请稍后重试。' : '未能获取新的备份目录，请稍后重试。', 'error');
      return;
    }

    // 目录已经切换成功：先更新目录与汇总占位，再按 listBackups 的实际结果回填列表、数量和最近备份。
    // 不重渲染设置弹层，右侧改密表单中尚未提交的输入与焦点保持原样。
    state.status = Object.assign({}, state.status || {}, { backupDir: newDir });
    state.unlocked = Object.assign({}, state.unlocked, {
      backup: Object.assign({}, state.unlocked.backup || {}, {
        dir: newDir,
        count: 0,
        lastBackupAt: null
      })
    });
    state.backups = [];
    state.backupsError = null;
    if (layer) {
      syncSettingsMeta();
      renderSidebar();
      await refreshBackups();
    }

    if (session !== state.sessionId || !state.unlocked) return;
    finishBusy();
    showToast(
      isReset ? '已恢复默认备份目录' : '备份目录已更改；旧备份不会自动移动或删除',
      'success'
    );
  }

  function renderRestoreTemplate(info) {
    const category = isCategory(info.category) ? info.category : 'zero';
    const isZero = category === 'zero';
    const meta = CATEGORY_META[category];
    const iconName = isZero ? 'bot' : 'user';
    return `
      <div class="modal-card modal-restore is-${category}" role="dialog" aria-modal="true" aria-labelledby="restore-title" data-restore-category="${category}">
        <header class="modal-head">
          <div class="modal-head-main">
            <span class="modal-icon modal-icon-${isZero ? 'cyan' : 'purple'}" aria-hidden="true">${icon(iconName)}</span>
            <div>
              <h2 id="restore-title">${isZero ? '恢复托管区备份' : '恢复私人区备份'}</h2>
              <p>${isZero ? '由 Windows 托管密钥验证，无需输入主密码' : '用备份时期的主密码解锁历史快照'}</p>
            </div>
          </div>
          <button type="button" class="icon-btn modal-close" data-action="close-modal" data-modal="restore" aria-label="关闭恢复备份" title="关闭">${icon('close')}</button>
        </header>
        <form class="modal-body restore-body" id="restore-form" data-form="restore" novalidate autocomplete="off" aria-busy="false">
          <div class="restore-file-card">
            <span class="restore-file-icon" aria-hidden="true">${icon('file')}</span>
            <div class="restore-file-copy">
              <span class="restore-file-name" title="${escapeHtml(info.fileName)}">${escapeHtml(info.fileName)}</span>
              <span class="restore-file-meta"><span class="backup-category-badge is-${category}">${icon(iconName)}<span>${meta.name}</span></span><span>${escapeHtml(formatBackupRowTime(info.createdAt))}</span><span class="meta-dot" aria-hidden="true"></span><span>${escapeHtml(formatBytes(info.sizeBytes))}</span></span>
            </div>
          </div>
          <div class="notice ${isZero ? 'notice-cyan' : 'notice-warning'}" data-testid="restore-guidance">
            ${icon('alert')}
            <div>
              ${isZero
                ? `<strong>托管区备份由托管密钥恢复，无需输入主密码。</strong>
              <span>恢复前会先为当前托管区自动保存一份安全备份；私人区区域不会改动。</span>`
                : `<strong>恢复后，私人区主密码将变为该备份对应的主密码。</strong>
              <span>恢复前会先为当前私人区自动保存安全备份；托管区区域不会改动。</span>`}
            </div>
          </div>
          ${isZero ? `
          <div class="restore-keyless" data-testid="restore-keyless-note">
            <span class="restore-keyless-icon" aria-hidden="true">${icon('shield')}</span>
            <div><strong>托管区备份 · 免主密码恢复</strong><span>你的私人区密钥和主密码都不会被读取或改变。</span></div>
          </div>` : `
          <div class="form-field">
            <label class="field-label" for="restore-password">备份的旧主密码</label>
            <div class="input-shell">
              <span class="input-leading">${icon('key')}</span>
              <input class="text-input" id="restore-password" data-testid="restore-backup-old-password" name="backup-password" type="password" maxlength="256" placeholder="输入创建该备份时的主密码" autocomplete="off" spellcheck="false" autocapitalize="off" aria-describedby="restore-error">
              <button type="button" class="input-trailing" data-action="toggle-password" data-target="restore-password" data-testid="restore-toggle-password" aria-label="显示备份主密码" aria-pressed="false" title="显示备份主密码">${icon('eye')}</button>
            </div>
          </div>`}
          <div class="form-message" id="restore-error" data-testid="restore-error" role="alert" hidden></div>
          <div class="modal-actions">
            <button type="button" class="btn btn-ghost" data-action="close-modal" data-modal="restore">取消</button>
            <button type="submit" class="btn btn-primary" id="restore-submit" data-testid="restore-submit">
              <span class="btn-spinner" aria-hidden="true"></span>
              <span class="btn-label">恢复此备份</span>
            </button>
          </div>
        </form>
      </div>`;
  }

  function openRestoreModal(backupId, trigger, options) {
    const opts = options || {};
    if (!state.unlocked || getModalLayer('restore')) return;
    const info = state.backups.find((item) => item.id === backupId);
    if (!info) {
      showToast('未找到该备份文件，请刷新备份列表。', 'error');
      return;
    }
    state.restore.info = info;
    state.restore.busy = false;
    openModal('restore', renderRestoreTemplate(info), {
      trigger: trigger || (document.activeElement instanceof HTMLElement ? document.activeElement : null),
      initialFocus: isCategory(info.category) && info.category === 'zero' ? '[data-testid="restore-submit"]' : '#restore-password',
      autoFocus: opts.autoFocus !== false
    });
  }

  function markRestoreInvalid(invalid) {
    const input = $('#restore-password');
    if (!input) return;
    const shell = input.closest('.input-shell');
    if (shell) shell.classList.toggle('is-invalid', !!invalid);
    if (invalid) input.setAttribute('aria-invalid', 'true');
    else input.removeAttribute('aria-invalid');
  }

  function clearRestoreError() {
    const err = $('#restore-error');
    if (err) clearInlineMessage(err);
    markRestoreInvalid(false);
  }

  function setRestoreBusy(busy) {
    const form = $('#restore-form');
    if (!form) return;
    form.setAttribute('aria-busy', busy ? 'true' : 'false');
    $$('input, button', form).forEach((el) => { el.disabled = !!busy; });
    const button = $('#restore-submit');
    if (button) {
      button.classList.toggle('is-busy', !!busy);
      const label = button.querySelector('.btn-label');
      if (label) label.textContent = busy ? '正在恢复…' : '恢复此备份';
    }
  }

  async function handleRestoreSubmit(form) {
    if (state.restore.busy || !state.restore.info || !state.unlocked) return;
    const info = state.restore.info;
    const category = isCategory(info.category) ? info.category : 'zero';
    const isZero = category === 'zero';
    const input = $('#restore-password');
    const errEl = $('#restore-error');
    clearRestoreError();
    const password = isZero || !input ? '' : input.value;
    if (!isZero && !password) {
      if (!input) return;
      if (errEl) setInlineMessage(errEl, '请输入该备份对应的主密码。', 'error');
      markRestoreInvalid(true);
      shakeCard(getModalLayer('restore') && getModalLayer('restore').querySelector('.modal-restore'));
      input.focus({ preventScroll: true });
      return;
    }

    const session = state.sessionId;
    state.restore.busy = true;
    setRestoreBusy(true);
    const result = await safeCall(() => state.api.restoreBackup({ category, id: info.id, password }));
    if (session !== state.sessionId) return;
    state.restore.busy = false;
    const layer = getModalLayer('restore');

    if (!result || !result.ok) {
      const message = getErrorMessage(result, '恢复失败，请检查备份文件与主密码。');
      if (layer) {
        setRestoreBusy(false);
        if (errEl) setInlineMessage(errEl, message, 'error');
        if (!isZero && input && result && result.error && result.error.code === 'INVALID_PASSWORD') {
          input.value = '';
          markRestoreInvalid(true);
          input.focus({ preventScroll: true });
        }
        shakeCard(layer.querySelector('.modal-restore'));
      } else {
        showToast(message, 'error');
      }
      return;
    }

    state.unlocked = result.state;
    state.sessionId += 1;
    // 恢复会开启新会话：上一会话仍在途的备份/改密/删除/锁定请求都会按 sessionId 早退，
    // 这里统一复位瞬时忙碌标志，避免按钮卡在禁用态（旧设置弹层随后即被关闭）。
    state.backupBusy = false;
    state.backupDirBusy = false;
    state.folderBusy = false;
    state.changeBusy = false;
    state.deleteBusy = false;
    state.restore.busy = false;
    state.locking = false;
    state.backupsLoading = false;
    state.backupsRequestSeq += 1;
    state.category = category;
    state.mode = 'detail';
    state.editing = null;
    state.savingEntry = false;
    state.revealDetailPassword = false;
    state.search = '';
    state.lastActivitySent = Date.now();
    ensureSelection();

    closeModal('restore', { restoreFocus: false });
    closeModal('settings', { restoreFocus: false });
    setCategoryGlobal(state.category);
    renderMain();
    showToast(isZero
      ? `已恢复托管区备份「${info.fileName}」，私人区未受影响。`
      : `已恢复私人区备份「${info.fileName}」，当前主密码已更新为备份时的密码。`, 'success', { duration: 5200 });
    const target = $('[data-testid="detail-edit"]') || $('[data-testid="add-entry"]') || $('[data-testid="recovery-kit"]');
    if (target) target.focus({ preventScroll: true });
  }

  async function handleRestoreInput(target) {
    if (state.restore.busy) return;
    clearRestoreError();
  }

  /* ========================================================================
     Change master password
     ======================================================================== */

  function markChangeFieldInvalid(field, invalid) {
    if (!field) return;
    const shell = field.closest('.input-shell');
    if (shell) shell.classList.toggle('is-invalid', !!invalid);
    if (invalid) field.setAttribute('aria-invalid', 'true');
    else field.removeAttribute('aria-invalid');
  }

  function clearChangePasswordErrors() {
    const err = $('#change-error');
    if (err) clearInlineMessage(err);
    ['change-old-password', 'change-new-password', 'change-confirm-password'].forEach((id) => {
      const input = document.getElementById(id);
      if (input) markChangeFieldInvalid(input, false);
    });
  }

  function setChangePasswordError(message, field) {
    const err = $('#change-error');
    if (err) setInlineMessage(err, message, 'error');
    markChangeFieldInvalid(field, true);
  }

  function failChangePassword(message, field) {
    setChangePasswordError(message, field);
    if (field) field.focus({ preventScroll: true });
  }

  function setChangePasswordBusy(busy) {
    const form = $('#change-password-form');
    if (!form) return;
    form.setAttribute('aria-busy', busy ? 'true' : 'false');
    $$('input, button', form).forEach((el) => { el.disabled = !!busy; });
    const button = $('#change-submit');
    if (button) {
      button.classList.toggle('is-busy', !!busy);
      const label = button.querySelector('.btn-label');
      if (label) label.textContent = busy ? '正在更新…' : '更新主密码';
    }
  }

  function resetChangePasswordForm() {
    const form = $('#change-password-form');
    if (!form) return;
    form.reset();
    $$('.input-trailing', form).forEach((button) => setPasswordVisibility(button, false));
    clearChangePasswordErrors();
  }

  async function handleChangePasswordSubmit(form) {
    if (state.changeBusy || !state.unlocked) return;
    const oldInput = $('#change-old-password');
    const newInput = $('#change-new-password');
    const confirmInput = $('#change-confirm-password');
    if (!oldInput || !newInput || !confirmInput) return;
    clearChangePasswordErrors();
    const oldPassword = oldInput.value;
    const newPassword = newInput.value;
    const confirmPassword = confirmInput.value;

    if (!oldPassword) return failChangePassword('请输入旧主密码。', oldInput);
    if (!newPassword) return failChangePassword('请输入新主密码。', newInput);
    if (/^\s*$/.test(newPassword)) return failChangePassword('新主密码不能全是空白字符。', newInput);
    if (newPassword.length < 10) return failChangePassword('新主密码至少需要 10 个字符。', newInput);
    if (newPassword.length > 256) return failChangePassword('新主密码不能超过 256 个字符。', newInput);
    if (!confirmPassword) return failChangePassword('请再次输入新主密码。', confirmInput);
    if (newPassword !== confirmPassword) return failChangePassword('两次输入的新主密码不一致，请重新确认。', confirmInput);

    const session = state.sessionId;
    state.changeBusy = true;
    setChangePasswordBusy(true);
    const result = await safeCall(() => state.api.changeMasterPassword({ oldPassword, newPassword }));
    if (session !== state.sessionId) return;
    state.changeBusy = false;
    const layer = getModalLayer('settings');

    if (result && result.ok) {
      if (result.state) {
        state.unlocked = result.state;
        ensureSelection();
        renderSidebar();
        updateTitlebar();
      }
      if (layer) {
        resetChangePasswordForm();
        setChangePasswordBusy(false);
        syncSettingsMeta();
        await refreshBackups({ initial: true });
      }
      showToast('主密码已更新，请牢记新的主密码。', 'success', { duration: 5000 });
      if (getModalLayer('settings')) {
        const oldEl = $('#change-old-password');
        if (oldEl) oldEl.focus({ preventScroll: true });
      }
      return;
    }

    const message = getErrorMessage(result, '修改主密码失败，请稍后重试。');
    const code = result && result.error ? result.error.code : '';
    if (layer && form.isConnected) {
      setChangePasswordBusy(false);
      let field = newInput;
      if (code === 'INVALID_PASSWORD') {
        field = oldInput;
        oldInput.value = '';
      }
      setChangePasswordError(message, field);
      shakeCard(layer.querySelector('.password-card'));
      if (field) field.focus({ preventScroll: true });
    } else {
      showToast(message, 'error');
    }
  }

  function handleChangeFieldInput(target) {
    if (state.changeBusy) return;
    const err = $('#change-error');
    if (err && !err.hidden) clearChangePasswordErrors();
    else markChangeFieldInvalid(target, false);
  }

  /* ========================================================================
     Delete confirmation
     ======================================================================== */

  function renderDeleteTemplate(entry) {
    const meta = CATEGORY_META[state.category];
    return `
      <div class="modal-card modal-delete" role="dialog" aria-modal="true" aria-labelledby="delete-title">
        <button type="button" class="icon-btn modal-close-floating" data-action="close-modal" data-modal="delete" aria-label="关闭删除确认" title="关闭">${icon('close')}</button>
        <div class="delete-orb" aria-hidden="true">${icon('trash')}</div>
        <p class="overline overline-danger">DELETE CREDENTIAL</p>
        <h2 id="delete-title">删除这份凭据？</h2>
        <p class="modal-desc">「<strong>${escapeHtml(entry.title)}</strong>」将从「${meta.name}」中永久移除，此操作无法撤销。</p>
        <div class="notice notice-soft">${icon('shield')}<span>操作完成后会自动生成一份新的加密备份。</span></div>
        <div class="form-message" id="delete-error" data-testid="delete-error" role="alert" hidden></div>
        <div class="modal-actions modal-actions-delete">
          <button type="button" class="btn btn-ghost" data-action="close-modal" data-modal="delete" data-testid="delete-cancel" data-autofocus>取消</button>
          <button type="button" class="btn btn-danger" id="delete-confirm" data-action="delete-confirm" data-testid="delete-confirm"><span class="btn-spinner" aria-hidden="true"></span><span class="btn-label">删除凭据</span></button>
        </div>
      </div>`;
  }

  function openDeleteModal(trigger, options) {
    const opts = options || {};
    if (!state.unlocked || getModalLayer('delete')) return;
    if (!isZoneAvailable(state.category)) {
      showToast('托管区的密钥暂不可用，暂时无法删除这里的凭据。', 'info');
      return;
    }
    const entry = getSelectedEntry();
    if (!entry) return;
    state.deleteTarget = { id: entry.id, category: state.category, title: entry.title };
    state.deleteBusy = false;
    openModal('delete', renderDeleteTemplate(entry), {
      trigger: trigger || (document.activeElement instanceof HTMLElement ? document.activeElement : null),
      initialFocus: '[data-testid="delete-cancel"]',
      autoFocus: opts.autoFocus !== false
    });
  }

  function setDeleteBusy(busy) {
    const layer = getModalLayer('delete');
    if (!layer) return;
    const confirm = layer.querySelector('[data-testid="delete-confirm"]');
    const cancel = layer.querySelector('[data-testid="delete-cancel"]');
    const close = layer.querySelector('.modal-close-floating');
    if (confirm) {
      confirm.disabled = !!busy;
      confirm.classList.toggle('is-busy', !!busy);
      const label = confirm.querySelector('.btn-label');
      if (label) label.textContent = busy ? '正在删除…' : '删除凭据';
    }
    if (cancel) cancel.disabled = !!busy;
    if (close) close.disabled = !!busy;
  }

  async function handleDeleteConfirm() {
    if (state.deleteBusy || !state.deleteTarget || !state.unlocked) return;
    const target = state.deleteTarget;
    if (!isZoneAvailable(target.category)) {
      const layer = getModalLayer('delete');
      const message = '托管区的密钥暂不可用，无法删除该区域的凭据。';
      if (layer) setInlineMessage(layer.querySelector('#delete-error'), message, 'error');
      else showToast(message, 'error');
      return;
    }
    const before = getEntries(target.category).map((entry) => entry.id);
    const oldIndex = before.indexOf(target.id);
    const session = state.sessionId;
    state.deleteBusy = true;
    setDeleteBusy(true);

    const result = await safeCall(() => state.api.deleteEntry({ category: target.category, id: target.id }));
    if (session !== state.sessionId) return;
    state.deleteBusy = false;

    const layer = getModalLayer('delete');
    if (!result || !result.ok) {
      const message = getErrorMessage(result, '删除失败，请稍后重试。');
      if (layer) {
        setDeleteBusy(false);
        setInlineMessage(layer.querySelector('#delete-error'), message, 'error');
        shakeCard(layer.querySelector('.modal-delete'));
      } else {
        showToast(message, 'error');
      }
      return;
    }

    state.unlocked = result.state;
    state.search = '';
    state.category = target.category;
    const remaining = getEntries(target.category);
    const nextIndex = remaining.length ? Math.min(Math.max(oldIndex, 0), remaining.length - 1) : -1;
    state.selectedId = nextIndex >= 0 ? remaining[nextIndex].id : null;
    state.mode = 'detail';
    state.editing = null;
    state.revealDetailPassword = false;

    closeModal('delete', { restoreFocus: false });
    setCategoryGlobal(state.category);
    renderMain();
    showToast(`已删除「${target.title}」`, 'success');
    const focusTarget = $('[data-testid="detail-edit"]') || $('[data-testid="add-entry"]');
    if (focusTarget) focusTarget.focus({ preventScroll: true });
  }

  /* ========================================================================
     Locking
     ======================================================================== */

  function clearWorkspaceDom() {
    const detail = $('#detail-panel');
    if (detail) detail.innerHTML = '';
    const list = $('#entry-list');
    if (list) list.innerHTML = '';
    const search = $('#search-input');
    if (search) search.value = '';
    const count = $('#list-count');
    if (count) count.textContent = '0';
  }

  function clearSessionMemory() {
    state.unlocked = null;
    state.pendingSetupState = null;
    state.recoveryCodes = null;
    state.resetBusy = false;
    state.resetSeq += 1;
    state.selectedId = null;
    state.search = '';
    state.mode = 'detail';
    state.editing = null;
    state.savingEntry = false;
    state.revealDetailPassword = false;
    state.deleteTarget = null;
    state.deleteBusy = false;
    state.restore.info = null;
    state.restore.busy = false;
    state.backups = [];
    state.backupsLoading = false;
    state.backupsError = null;
    state.backupsRequestSeq += 1;
    state.backupBusy = false;
    state.backupDirBusy = false;
    state.folderBusy = false;
    state.changeBusy = false;
    state.generator.password = '';
    state.generator.loading = false;
    state.generator.error = null;
    state.generator.seq += 1;
    if (state.generator.debounce) {
      window.clearTimeout(state.generator.debounce);
      state.generator.debounce = null;
    }
  }

  function forceLockScreen(options) {
    const opts = options || {};
    window.clearTimeout(state.enterTimer);
    closeAllModals({ restoreFocus: false });
    state.sessionId += 1;
    clearSessionMemory();
    clearToasts();
    clearWorkspaceDom();
    state.status = Object.assign({}, state.status, { locked: true });
    showAuth('lock', { notice: opts.notice || null, error: opts.error || null, shake: !!opts.error });
  }

  function handleAutoLocked(payload) {
    if (state.screen === 'boot' || state.screen === 'setup') return;
    const minutes = (state.unlocked && state.unlocked.autoLockMinutes)
      || (state.status && state.status.autoLockMinutes) || 10;
    const reason = payload && payload.reason === 'system' ? 'system' : 'idle';
    const notice = reason === 'system' ? '系统锁定，已自动锁定' : `无操作 ${minutes} 分钟，已自动锁定`;
    forceLockScreen({ notice });
  }

  async function lockVault(trigger) {
    if (state.screen !== 'main' || !state.unlocked || state.locking) return;
    const session = state.sessionId;
    state.locking = true;
    if (trigger) trigger.disabled = true;
    const result = await safeCall(() => state.api.lock());
    if (session !== state.sessionId) return;
    state.locking = false;
    if (!result || !result.ok) {
      if (trigger && trigger.isConnected) trigger.disabled = false;
      if (result && result.error && result.error.code === 'NOT_INITIALIZED') {
        forceLockScreen({});
        return;
      }
      showToast(getErrorMessage(result, '锁定失败，请稍后重试。'), 'error');
      return;
    }
    forceLockScreen({});
  }

  /* ========================================================================
     User activity heartbeat
     ======================================================================== */

  function recordUserActivity() {
    if (state.screen !== 'main' || !state.unlocked) return;
    const now = Date.now();
    if (now - state.lastActivitySent < 20000) return;
    state.lastActivitySent = now;
    const session = state.sessionId;
    const api = state.api;
    if (!api || typeof api.activity !== 'function') return;
    safeCall(() => api.activity()).then((result) => {
      if (session !== state.sessionId) return;
      if (result && result.ok === false && result.error && result.error.code !== 'NOT_INITIALIZED') {
        if (Date.now() - state.activityErrorShownAt > 60000) {
          state.activityErrorShownAt = Date.now();
          showToast(result.error.message || '自动锁定计时更新失败。', 'error');
        }
      }
    });
  }

  /* ========================================================================
     Window controls & password toggles
     ======================================================================== */

  async function handleWindowAction(action) {
    const api = state.api;
    if (!['minimize', 'toggleMaximize', 'close'].includes(action)
      || !api || typeof api[action] !== 'function') {
      showToast('窗口控制暂不可用。', 'error');
      return;
    }
    try {
      const result = await Promise.resolve(api[action]());
      if (result && result.ok === false) {
        showToast(getErrorMessage(result, '窗口操作失败，请稍后重试。'), 'error');
      }
    } catch (_) {
      showToast('窗口操作失败，请稍后重试。', 'error');
    }
  }

  function setPasswordVisibility(button, visible) {
    if (!button) return;
    const targetId = button.dataset.target;
    const input = targetId ? document.getElementById(targetId) : null;
    if (!input) return;
    input.type = visible ? 'text' : 'password';
    button.setAttribute('aria-pressed', visible ? 'true' : 'false');
    const label = visible ? '隐藏密码' : '显示密码';
    button.setAttribute('aria-label', label);
    button.title = label;
    const use = button.querySelector('use');
    if (use) use.setAttribute('href', visible ? '#i-eye-off' : '#i-eye');
  }

  function togglePasswordVisibility(button) {
    const visible = button.getAttribute('aria-pressed') === 'true';
    setPasswordVisibility(button, !visible);
  }

  /* ========================================================================
     Event handlers
     ======================================================================== */

  function handleDocumentClick(event) {
    const target = event.target instanceof Element ? event.target : null;
    if (!target) return;
    const actionEl = target.closest('[data-action]');
    if (!actionEl || actionEl.disabled) return;
    const action = actionEl.dataset.action;

    switch (action) {
      case 'modal-backdrop':
        if (event.target === actionEl) closeModal(actionEl.dataset.modal || '');
        break;
      case 'close-modal':
        closeModal(actionEl.dataset.modal || (activeModalLayer() ? activeModalLayer().dataset.modal : ''));
        break;
      case 'toggle-password':
        togglePasswordVisibility(actionEl);
        break;
      case 'dismiss-toast':
        dismissToast(actionEl.closest('.toast'));
        break;
      case 'retry-boot':
        window.location.reload();
        break;
      case 'select-category':
        selectCategory(actionEl.dataset.category);
        break;
      case 'select-entry':
        selectEntry(actionEl.dataset.entryId);
        break;
      case 'add-entry':
        startAddEntry();
        break;
      case 'clear-search':
        clearSearch({ focusSearch: true });
        break;
      case 'form-cancel':
        cancelEdit();
        break;
      case 'detail-edit':
        startEditEntry();
        break;
      case 'detail-delete':
        openDeleteModal(actionEl);
        break;
      case 'detail-copy':
        runAsync(() => handleDetailCopy(actionEl.dataset.field, actionEl));
        break;
      case 'detail-toggle-password':
        toggleDetailPassword();
        break;
      case 'open-generator':
        runAsync(() => openGenerator());
        break;
      case 'generator-refresh':
        runAsync(() => generatePreview());
        break;
      case 'generator-copy':
        runAsync(() => copyGeneratedPassword());
        break;
      case 'generator-apply':
        applyGeneratedPassword();
        break;
      case 'open-settings':
        runAsync(() => openSettings({
          focusBackups: actionEl.dataset.focus === 'backups',
          trigger: actionEl,
          autoFocus: true
        }));
        break;
      case 'open-reset':
        openResetModal(actionEl);
        break;
      case 'copy-recovery':
        runAsync(() => copyRecoveryCode(actionEl.dataset.category, actionEl));
        break;
      case 'recovery-continue':
        runAsync(() => handleRecoveryContinue());
        break;
      case 'lock-vault':
        runAsync(() => lockVault(actionEl));
        break;
      case 'refresh-backups':
        runAsync(() => refreshBackups());
        break;
      case 'backup-now':
        runAsync(() => handleBackupNow());
        break;
      case 'open-backup-folder':
        runAsync(() => handleOpenBackupFolder());
        break;
      case 'choose-backup-dir':
        runAsync(() => handleChangeBackupDirectory('choose'));
        break;
      case 'reset-backup-dir':
        runAsync(() => handleChangeBackupDirectory('reset'));
        break;
      case 'restore-open':
        openRestoreModal(actionEl.dataset.backupId, actionEl, { autoFocus: true });
        break;
      case 'delete-confirm':
        runAsync(() => handleDeleteConfirm());
        break;
      default:
        break;
    }
  }

  function handleDocumentSubmit(event) {
    const form = event.target;
    if (!(form instanceof HTMLFormElement)) return;
    event.preventDefault();
    const kind = form.dataset.form;
    if (kind === 'auth') runAsync(() => handleAuthSubmit(form));
    else if (kind === 'entry') runAsync(() => handleEntrySubmit(form));
    else if (kind === 'change-password') runAsync(() => handleChangePasswordSubmit(form));
    else if (kind === 'restore') runAsync(() => handleRestoreSubmit(form));
    else if (kind === 'reset') runAsync(() => handleResetSubmit(form));
  }

  function handleDocumentInput(event) {
    const target = event.target;
    if (!(target instanceof HTMLElement)) return;

    if (target.id === 'search-input') {
      state.search = target.value;
      renderListArea({ syncInput: false });
      return;
    }
    if (target.id === 'setup-password') {
      updateStrength();
      handleAuthFieldInput(target);
      return;
    }
    if (target.id === 'setup-confirm' || target.id === 'unlock-password') {
      handleAuthFieldInput(target);
      return;
    }
    if (target.id === 'generator-length-input') {
      handleGeneratorRangeInput(target);
      return;
    }
    if (target.id === 'form-password' || target.id === 'form-title' || target.id === 'form-username' || target.id === 'form-url' || target.id === 'form-notes') {
      handleEntryFieldInput(target);
      return;
    }
    if (target.id === 'change-old-password' || target.id === 'change-new-password' || target.id === 'change-confirm-password') {
      handleChangeFieldInput(target);
      return;
    }
    if (target.id === 'reset-code-input' || target.id === 'reset-new-password' || target.id === 'reset-confirm-password') {
      handleResetInput(target);
      return;
    }
    if (target.id === 'restore-password') {
      runAsync(() => handleRestoreInput(target));
    }
  }

  function handleDocumentChange(event) {
    const target = event.target;
    if (!(target instanceof HTMLElement)) return;
    if (target.matches('[data-generator-option]')) {
      handleGeneratorOptionChange(target);
    } else if (target.id === 'recovery-saved') {
      updateRecoveryContinueUi();
    }
  }

  function handleDocumentKeyDown(event) {
    const modal = activeModalLayer();
    if (event.key === 'Escape') {
      if (modal) {
        event.preventDefault();
        const modalName = modal.dataset.modal || '';
        if (modalName === 'reset' && state.resetBusy) return;
        closeModal(modalName);
        return;
      }
      const target = event.target instanceof Element ? event.target : null;
      if (state.screen === 'main' && target && target.id === 'search-input' && state.search) {
        event.preventDefault();
        clearSearch({ focusSearch: true });
        return;
      }
    }

    if (modal) {
      if (event.key === 'Tab') trapFocus(event, modal);
    } else if (state.screen === 'main') {
      const target = event.target instanceof Element ? event.target : null;
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        const search = $('#search-input');
        if (search) {
          search.focus({ preventScroll: true });
          search.select();
        }
      } else if ((event.ctrlKey || event.metaKey) && event.key === 'Enter' && state.mode === 'edit' && state.editing && !state.savingEntry) {
        if (target && target.matches('input, textarea') && target.closest('#entry-form')) {
          event.preventDefault();
          const form = $('#entry-form');
          if (form) runAsync(() => handleEntrySubmit(form));
        }
      }
    }

    const source = event.target instanceof Element ? event.target : null;
    if (event.key === 'CapsLock' || (source && source.matches && source.matches('#setup-password, #setup-confirm, #unlock-password, #reset-code-input, #reset-new-password, #reset-confirm-password'))) {
      refreshCapsHint(source);
    }
  }

  function handleDocumentKeyUp(event) {
    const source = event.target instanceof Element ? event.target : null;
    if (event.key === 'CapsLock' || (source && source.matches && source.matches('#setup-password, #setup-confirm, #unlock-password, #reset-code-input, #reset-new-password, #reset-confirm-password'))) {
      refreshCapsHint(source);
    }
  }

  function handleFocusIn(event) {
    const target = event.target;
    if (target instanceof Element && target.matches('#setup-password, #setup-confirm, #unlock-password, #reset-code-input, #reset-new-password, #reset-confirm-password')) {
      refreshCapsHint(target);
    }
  }

  function handleFocusOut(event) {
    const target = event.target;
    if (target instanceof Element && target.matches('#setup-password, #setup-confirm, #unlock-password, #reset-code-input, #reset-new-password, #reset-confirm-password')) {
      window.setTimeout(() => refreshCapsHint(null), 0);
    }
  }

  function bindGlobalEvents() {
    document.addEventListener('click', handleDocumentClick);
    document.addEventListener('submit', handleDocumentSubmit);
    document.addEventListener('input', handleDocumentInput);
    document.addEventListener('change', handleDocumentChange);
    document.addEventListener('keydown', handleDocumentKeyDown);
    document.addEventListener('keyup', handleDocumentKeyUp);
    document.addEventListener('focusin', handleFocusIn);
    document.addEventListener('focusout', handleFocusOut);

    $$('.window-btn').forEach((button) => {
      button.addEventListener('click', () => {
        runAsync(() => handleWindowAction(button.dataset.windowAction));
      });
    });
    const titlebar = $('#titlebar');
    if (titlebar) {
      titlebar.addEventListener('dblclick', (event) => {
        if (event.target instanceof Element && !event.target.closest('.window-controls')) {
          runAsync(() => handleWindowAction('toggleMaximize'));
        }
      });
    }

    const authCard = $('#auth-card');
    if (authCard) {
      authCard.addEventListener('animationend', (event) => {
        if (event.animationName === 'shakeX') authCard.classList.remove('is-shaking');
      });
    }

    window.addEventListener('pointerdown', recordUserActivity, { capture: true, passive: true });
    window.addEventListener('keydown', recordUserActivity, { capture: true, passive: true });
    window.addEventListener('wheel', recordUserActivity, { capture: true, passive: true });
    window.addEventListener('touchstart', recordUserActivity, { capture: true, passive: true });
  }

  /* ========================================================================
     Start
     ======================================================================== */

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', () => { runAsync(() => boot()); });
  } else {
    runAsync(() => boot());
  }
})();
