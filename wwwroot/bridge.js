/*
 * ZERO VAULT slim · renderer <-> native host bridge (WebView2 WebMessage)
 * ---------------------------------------------------------------------
 * In Electron the renderer talks to the main process through `window.vaultAPI`
 * (see src/preload.js + src/renderer/app.js). In the slim WinForms+WebView2
 * shell this file provides the exact same `window.vaultAPI` surface on top of
 * `window.chrome.webview.postMessage` / `window.chrome.webview` "message".
 *
 * Wire protocol (mirrored in src/App/HostForm.cs):
 *   Every message is a JSON *string* (never a raw object).
 *
 *   Renderer -> Host (request):
 *     { "v": 1, "id": "<unique string>", "method": "<name>", "payload": { ... } }
 *     - method "vault:<name>" is forwarded by the host to ZeroVault.Core
 *       (VaultService.Invoke("vault:"+name, JSON.stringify(payload))).
 *       Exceptions handled directly by the host:
 *         vault:getStatus      -> raw status object (NOT wrapped in {ok})
 *         vault:copySecret     -> { ok, clearAfterSeconds } | { ok:false, error }
 *         vault:copyTransient  -> { ok, clearAfterSeconds } | { ok:false, error }
 *         vault:chooseBackupDir-> { ok, canceled:true } | { ok, canceled:false, backupDir } | error
 *       Core methods (setup, unlock, lock, ackRecovery, activity, addEntry,
 *       updateEntry, deleteEntry, backupNow, listBackups, restoreBackup,
 *       changeMasterPassword, resetSelfPassword, resetBackupDir,
 *       openBackupFolder, generatePassword, ...) return their raw JSON result
 *       ({ ok:true, ... } | { ok:false, error:{code,message} }).
 *     - method "window:minimize" | "window:toggleMaximize" | "window:close"
 *         -> { ok:true }
 *     - method "window:beginDrag" (fire-and-forget, no response)
 *         -> host runs ReleaseCapture + SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)
 *
 *   Host -> Renderer (response):
 *     { "v": 1, "type": "response", "id": "<same id>", "result": <json> }
 *     { "v": 1, "type": "response", "id": "<same id>",
 *       "error": { "code": "...", "message": "..." } }          (transport/host failure)
 *     A response with "error" rejects the pending promise. Expected VaultError
 *     style failures come back inside "result" as { ok:false, error:{...} }.
 *
 *   Host -> Renderer (event):
 *     { "v": 1, "type": "event", "event": "vault:locked", "payload": { "reason": "idle|system|manual" } }
 *
 * If `chrome.webview` is absent (plain browser preview, tests) this script does
 * nothing, so app.js keeps using its existing preview / mock-api fallback.
 */
(function () {
  'use strict';

  var webview = window.chrome && window.chrome.webview;
  if (!webview || typeof webview.postMessage !== 'function' || typeof webview.addEventListener !== 'function') {
    return;
  }

  var PROTOCOL_VERSION = 1;
  var pending = new Map();
  var lockedListeners = new Set();
  var sequence = 0;

  function nextId() {
    sequence += 1;
    return 'r' + sequence.toString(36) + '-' + Math.random().toString(36).slice(2, 10);
  }

  function post(message) {
    try {
      webview.postMessage(JSON.stringify(message));
      return true;
    } catch (_err) {
      return false;
    }
  }

  function invoke(method, payload) {
    return new Promise(function (resolve, reject) {
      var id = nextId();
      pending.set(id, { resolve: resolve, reject: reject });
      var sent = post({
        v: PROTOCOL_VERSION,
        id: id,
        method: method,
        payload: payload === undefined || payload === null ? {} : payload
      });
      if (!sent) {
        pending.delete(id);
        reject(new Error('无法连接本地应用桥接。'));
      }
    });
  }

  function pick(source, keys) {
    var out = {};
    if (!source || typeof source !== 'object') return out;
    for (var i = 0; i < keys.length; i += 1) {
      var key = keys[i];
      if (Object.prototype.hasOwnProperty.call(source, key) && source[key] !== undefined) {
        out[key] = source[key];
      }
    }
    return out;
  }

  function toErrorInfo(raw) {
    var code = raw && typeof raw.code === 'string' && raw.code ? raw.code : 'INTERNAL_ERROR';
    var message = raw && typeof raw.message === 'string' && raw.message ? raw.message : '与本地应用通信失败，请稍后重试。';
    var info = { code: code, message: message };
    return info;
  }

  function onWebViewMessage(event) {
    var data = event ? event.data : null;
    var message = null;
    if (typeof data === 'string') {
      try {
        message = JSON.parse(data);
      } catch (_err) {
        message = null;
      }
    } else if (data && typeof data === 'object') {
      message = data;
    }
    if (!message || typeof message !== 'object') return;

    if (message.type === 'response') {
      var id = message.id;
      if (typeof id !== 'string' || !pending.has(id)) return;
      var entry = pending.get(id);
      pending.delete(id);
      if (message.error) {
        var info = toErrorInfo(message.error);
        var err = new Error(info.message);
        err.code = info.code;
        entry.reject(err);
        return;
      }
      entry.resolve(message.result);
      return;
    }

    if (message.type === 'event' && message.event === 'vault:locked') {
      var rawReason = message.payload && message.payload.reason;
      // 与 Electron preload 保持一致：只透传白名单内的锁定原因。
      var reason = (rawReason === 'system' || rawReason === 'idle' || rawReason === 'manual') ? rawReason : 'idle';
      var payload = { reason: reason };
      lockedListeners.forEach(function (listener) {
        try {
          listener(payload);
        } catch (_err) {
          // 渲染器回调异常不能影响其它监听器（与 Electron preload 的 try/catch 一致）。
        }
      });
    }
  }

  webview.addEventListener('message', onWebViewMessage);

  var vaultAPI = {
    getStatus: function getStatus() {
      // 原始 returned status 对象（不包 {ok}），与 preload.js 一致。
      return invoke('vault:getStatus', {});
    },
    setup: function setup(payload) {
      return invoke('vault:setup', pick(payload, ['password']));
    },
    unlock: function unlock(payload) {
      return invoke('vault:unlock', pick(payload, ['password']));
    },
    lock: function lock() {
      return invoke('vault:lock', {});
    },
    ackRecovery: function ackRecovery() {
      return invoke('vault:ackRecovery', {});
    },
    activity: function activity() {
      return invoke('vault:activity', {});
    },
    addEntry: function addEntry(payload) {
      var src = payload && typeof payload === 'object' ? payload : {};
      var entry = (src.entry && typeof src.entry === 'object') ? Object.assign({}, src.entry) : src.entry;
      return invoke('vault:addEntry', { category: src.category, entry: entry });
    },
    updateEntry: function updateEntry(payload) {
      var src = payload && typeof payload === 'object' ? payload : {};
      var patch = (src.patch && typeof src.patch === 'object') ? Object.assign({}, src.patch) : src.patch;
      return invoke('vault:updateEntry', { category: src.category, id: src.id, patch: patch });
    },
    deleteEntry: function deleteEntry(payload) {
      return invoke('vault:deleteEntry', pick(payload, ['category', 'id']));
    },
    backupNow: function backupNow(payload) {
      return invoke('vault:backupNow', pick(payload, ['category']));
    },
    listBackups: function listBackups() {
      return invoke('vault:listBackups', {});
    },
    openBackupFolder: function openBackupFolder() {
      return invoke('vault:openBackupFolder', {});
    },
    chooseBackupDir: function chooseBackupDir() {
      return invoke('vault:chooseBackupDir', {});
    },
    resetBackupDir: function resetBackupDir() {
      return invoke('vault:resetBackupDir', {});
    },
    restoreBackup: function restoreBackup(payload) {
      return invoke('vault:restoreBackup', pick(payload, ['category', 'id', 'password']));
    },
    changeMasterPassword: function changeMasterPassword(payload) {
      return invoke('vault:changeMasterPassword', pick(payload, ['oldPassword', 'newPassword']));
    },
    resetSelfPassword: function resetSelfPassword(payload) {
      return invoke('vault:resetSelfPassword', pick(payload, ['recoveryCode', 'newPassword']));
    },
    generatePassword: function generatePassword(payload) {
      return invoke('vault:generatePassword', pick(payload, ['length', 'upper', 'lower', 'digits', 'symbols']));
    },
    copySecret: function copySecret(payload) {
      return invoke('vault:copySecret', pick(payload, ['text', 'clearAfterSeconds']));
    },
    copyTransient: function copyTransient(payload) {
      return invoke('vault:copyTransient', pick(payload, ['text']));
    },
    minimize: function minimize() {
      return invoke('window:minimize', {});
    },
    toggleMaximize: function toggleMaximize() {
      return invoke('window:toggleMaximize', {});
    },
    close: function close() {
      return invoke('window:close', {});
    },
    onLocked: function onLocked(listener) {
      if (typeof listener !== 'function') return function () {};
      lockedListeners.add(listener);
      return function unsubscribe() {
        lockedListeners.delete(listener);
      };
    }
  };

  try {
    Object.defineProperty(window, 'vaultAPI', {
      value: Object.freeze(vaultAPI),
      writable: false,
      configurable: false,
      enumerable: true
    });
  } catch (_err) {
    window.vaultAPI = vaultAPI;
  }

  /* ------------------------------------------------------------------
   * 标题栏拖动
   * WebView2 / Chromium 不实现 Electron 专有的 `-webkit-app-region: drag`
   * （styles.css 里仅保留为无害声明）。因此这里只处理「在 .titlebar 上按下
   * 左键并实际移动超过 4px」的情况，向宿主发送 window:beginDrag，由宿主调用
   * ReleaseCapture + SendMessage(WM_NCLBUTTONDOWN, HTCAPTION) 进入系统移动循环。
   * 不拦截单/双击：未移动时由 app.js 自带的 dblclick 处理器调用 toggleMaximize。
   * ------------------------------------------------------------------ */
  function isNoDragTarget(target) {
    if (!target || typeof target.closest !== 'function') return false;
    return !!target.closest('.window-controls, button, a, input, select, textarea, [data-no-drag]');
  }

  function installTitlebarDrag() {
    var bar = document.getElementById('titlebar');
    if (!bar) return;
    var pendingDrag = null;

    bar.addEventListener('mousedown', function (event) {
      pendingDrag = null;
      if (event.button !== 0 || event.isTrusted === false) return;
      if (event.detail > 1) return;
      if (isNoDragTarget(event.target)) return;
      pendingDrag = { x: event.screenX, y: event.screenY };
    });

    window.addEventListener('mousemove', function (event) {
      if (!pendingDrag) return;
      if ((event.buttons & 1) === 0) {
        pendingDrag = null;
        return;
      }
      var dx = Math.abs(event.screenX - pendingDrag.x);
      var dy = Math.abs(event.screenY - pendingDrag.y);
      if (dx + dy < 4) return;
      pendingDrag = null;
      post({ v: PROTOCOL_VERSION, id: nextId(), method: 'window:beginDrag', payload: {} });
    });

    window.addEventListener('mouseup', function () { pendingDrag = null; });
    window.addEventListener('blur', function () { pendingDrag = null; });
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', installTitlebarDrag);
  } else {
    installTitlebarDrag();
  }
})();
