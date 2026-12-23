// ZERO VAULT - UI 测试专用 Core 桩（仅用于在真 Core 未就绪/需要可控对话框延时时验证 Host）。
// 只实现 BRIDGE-CONTRACT 的 public VaultService 表面，数据为内存态、不加密、不落盘；绝不用于发布。
#if STUB_CORE
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace ZeroVault.Core
{
    public sealed class VaultService : IDisposable
    {
        private readonly object _gate = new object();
        private readonly string _dataDir;
        private string _backupDir;
        private readonly double _autoLockMs;
        private readonly int _autoLockMinutes;
        private readonly string _version;
        private readonly Timer _idleTimer;

        private bool _initialized;
        private bool _unlocked;
        private bool _recoveryAckPending;
        private string _password;
        private string _recoveryCode;
        private bool _disposed;
        private int _failedAttempts;

        private readonly List<JObject> _zeroEntries = new List<JObject>();
        private readonly List<JObject> _selfEntries = new List<JObject>();
        private string _zeroUpdatedAt;
        private string _selfUpdatedAt;
        private int _sequence;

        public event Action<string> Locked;

        public VaultService(string dataDir, string backupDirEnv, string version, double autoLockMs)
        {
            _dataDir = dataDir;
            _backupDir = string.IsNullOrWhiteSpace(backupDirEnv)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ZeroVault", "Backups")
                : backupDirEnv;
            _version = string.IsNullOrEmpty(version) ? "4.0.0" : version;
            _autoLockMs = (!double.IsNaN(autoLockMs) && !double.IsInfinity(autoLockMs) && autoLockMs > 0) ? autoLockMs : 600000d;
            _autoLockMinutes = Math.Max(1, (int)Math.Round(_autoLockMs / 60000d, MidpointRounding.AwayFromZero));
            _idleTimer = new Timer(OnIdle, null, Timeout.Infinite, Timeout.Infinite);
            // 跨重启标记：已初始化但默认锁定（便于重复测试 unlocked 启动路径）。
            _initialized = File.Exists(Path.Combine(_dataDir, "stub.initialized"));
        }

        public bool IsUnlocked
        {
            get { lock (_gate) { return !_disposed && _unlocked; } }
        }

        public string GetBackupDir()
        {
            lock (_gate) { return _backupDir; }
        }

        private void ArmLocked()
        {
            try
            {
                long due = (long)Math.Ceiling(_autoLockMs);
                if (due < 1) due = 1;
                _idleTimer.Change(due, Timeout.Infinite);
            }
            catch { }
        }

        private void DisarmLocked()
        {
            try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }

        private void OnIdle(object state)
        {
            bool fire = false;
            lock (_gate)
            {
                if (_disposed || !_unlocked || _recoveryAckPending) return;
                _unlocked = false;
                DisarmLocked();
                fire = true;
            }
            if (fire) Fire("idle");
        }

        private void Fire(string reason)
        {
            Action<string> handler = Locked;
            if (handler == null) return;
            try { handler(reason); } catch { }
        }

        public void Touch()
        {
            lock (_gate)
            {
                if (_disposed || !_unlocked || _recoveryAckPending) return;
                ArmLocked();
            }
        }

        public void LockExternal(string reason)
        {
            bool fire = false;
            lock (_gate)
            {
                if (_disposed) return;
                DisarmLocked();
                _recoveryAckPending = false;
                if (_unlocked) { _unlocked = false; fire = true; }
            }
            if (fire) Fire(string.IsNullOrEmpty(reason) ? "system" : reason);
        }

        public void Dispose()
        {
            try
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    _disposed = true;
                    _unlocked = false;
                    _recoveryAckPending = false;
                    _password = null;
                    _recoveryCode = null;
                    DisarmLocked();
                    _idleTimer.Dispose();
                }
            }
            catch { }
        }

        private JObject StatusLocked()
        {
            var o = new JObject();
            o["initialized"] = _initialized;
            o["locked"] = _initialized ? !_unlocked : true;
            o["backupDir"] = _backupDir;
            o["defaultBackupDir"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ZeroVault", "Backups");
            o["isDefaultBackupDir"] = false;
            o["retention"] = 3;
            o["autoLockMinutes"] = _autoLockMinutes;
            o["version"] = _version;
            o["recoveryAckPending"] = _recoveryAckPending;
            o["stub"] = true;
            return o;
        }

        public string GetStatusJson()
        {
            lock (_gate) { return StatusLocked().ToString(Newtonsoft.Json.Formatting.None); }
        }

        private JObject EntriesLocked(string category)
        {
            return category == "self" ? new JObject() : null;
        }

        private JObject StateLocked()
        {
            var zero = new JObject();
            zero["entries"] = new JArray(_zeroEntries.ToArray());
            zero["updatedAt"] = _zeroUpdatedAt;
            var self = new JObject();
            self["entries"] = new JArray(_selfEntries.ToArray());
            self["updatedAt"] = _selfUpdatedAt;
            var vaults = new JObject();
            vaults["zero"] = zero;
            vaults["self"] = self;
            var zones = new JObject();
            var z0 = new JObject(); z0["unlocked"] = true; z0["error"] = null;
            var z1 = new JObject(); z1["unlocked"] = true; z1["error"] = null;
            zones["zero"] = z0; zones["self"] = z1;
            var backup = new JObject();
            backup["enabled"] = true;
            backup["dir"] = _backupDir;
            backup["retention"] = 3;
            backup["lastBackupAt"] = DateTimeOffset.UtcNow.ToString("o");
            backup["count"] = Math.Max(1, _sequence + 2);
            var state = new JObject();
            state["vaults"] = vaults;
            state["zones"] = zones;
            state["backup"] = backup;
            state["autoLockMinutes"] = _autoLockMinutes;
            return state;
        }

        private static JObject Err(string code, string message)
        {
            var error = new JObject();
            error["code"] = code;
            error["message"] = message;
            var o = new JObject();
            o["ok"] = false;
            o["error"] = error;
            return o;
        }

        private static JObject Ok(JObject body)
        {
            var o = new JObject();
            o["ok"] = true;
            if (body != null)
            {
                foreach (JProperty p in body.Properties()) o[p.Name] = p.Value;
            }
            return o;
        }

        public string Invoke(string channel, string payloadJson)
        {
            try
            {
                lock (_gate)
                {
                    if (_disposed) return Err("INTERNAL_ERROR", "stub closed").ToString(Newtonsoft.Json.Formatting.None);
                    JObject payload = null;
                    try { payload = JObject.Parse(string.IsNullOrEmpty(payloadJson) ? "{}" : payloadJson); } catch { payload = new JObject(); }
                    JObject response = DispatchLocked(channel, payload);
                    return response.ToString(Newtonsoft.Json.Formatting.None);
                }
            }
            catch (Exception ex)
            {
                return Err("INTERNAL_ERROR", "stub exception: " + ex.GetType().Name).ToString(Newtonsoft.Json.Formatting.None);
            }
        }

        private JObject DispatchLocked(string channel, JObject payload)
        {
            switch (channel)
            {
                case "vault:getStatus":
                    return StatusLocked();
                case "vault:setup":
                {
                    if (_initialized) return Err("ALREADY_INITIALIZED", "密钥库已经创建，请直接解锁。");
                    string pw = payload["password"] != null && payload["password"].Type == JTokenType.String ? (string)payload["password"] : "";
                    if (pw.Length < 10) return Err("WEAK_PASSWORD", "主密码需为 10–256 个字符，且不能全是空白。");
                    _initialized = true;
                    _unlocked = true;
                    _password = pw;
                    _recoveryAckPending = true;
                    _recoveryCode = "STUB-RECOVERY-CODE-ZERO-0001";
                    DisarmLocked(); // setup 后恢复码确认前不 arm
                    try { File.WriteAllText(Path.Combine(_dataDir, "stub.initialized"), "1"); } catch { }
                    var codes = new JObject();
                    codes["zero"] = _recoveryCode;
                    codes["self"] = "STUB-RECOVERY-CODE-SELF-0002";
                    var body = new JObject();
                    body["state"] = StateLocked();
                    body["recoveryCodes"] = codes;
                    return Ok(body);
                }
                case "vault:unlock":
                {
                    if (!_initialized) return Err("NOT_INITIALIZED", "密钥库尚未创建，请先完成初始化。");
                    string pw = payload["password"] != null && payload["password"].Type == JTokenType.String ? (string)payload["password"] : "";
                    if (_failedAttempts >= 5) { _failedAttempts = 0; return Err("RATE_LIMITED", "尝试次数过多，请稍后再试。"); }
                    if (_password != null && !string.Equals(pw, _password, StringComparison.Ordinal))
                    {
                        _failedAttempts++;
                        return Err("INVALID_PASSWORD", "主密码不正确，请重新输入。");
                    }
                    _failedAttempts = 0;
                    _unlocked = true;
                    _recoveryAckPending = false;
                    ArmLocked();
                    var body = new JObject();
                    body["state"] = StateLocked();
                    return Ok(body);
                }
                case "vault:lock":
                {
                    // 与真 Core 一致：手动锁定不触发 Locked 事件（renderer 本地完成锁屏流程）。
                    _unlocked = false;
                    _recoveryAckPending = false;
                    DisarmLocked();
                    return Ok(null);
                }
                case "vault:ackRecovery":
                {
                    if (_unlocked)
                    {
                        _recoveryAckPending = false;
                        ArmLocked();
                        var b = new JObject(); b["acked"] = true; return Ok(b);
                    }
                    var b2 = new JObject(); b2["acked"] = false; return Ok(b2);
                }
                case "vault:activity":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    if (!_recoveryAckPending) ArmLocked();
                    return Ok(null);
                }
                case "vault:generatePassword":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    var b = new JObject(); b["password"] = "Stub-" + Guid.NewGuid().ToString("N").Substring(0, 12) + "#9";
                    return Ok(b);
                }
                case "vault:addEntry":
                case "vault:updateEntry":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    string category = payload["category"] != null ? (string)payload["category"] : "zero";
                    List<JObject> list = category == "self" ? _selfEntries : _zeroEntries;
                    JObject resultEntry = null;
                    if (channel == "vault:addEntry")
                    {
                        JObject src = payload["entry"] as JObject ?? new JObject();
                        var entry = (JObject)src.DeepClone();
                        _sequence++;
                        entry["id"] = Guid.NewGuid().ToString();
                        string now = DateTimeOffset.UtcNow.ToString("o");
                        entry["createdAt"] = now;
                        entry["updatedAt"] = now;
                        if (entry["username"] == null) entry["username"] = "";
                        if (entry["url"] == null) entry["url"] = "";
                        if (entry["notes"] == null) entry["notes"] = "";
                        list.Add(entry);
                        resultEntry = entry;
                    }
                    else
                    {
                        string id = payload["id"] != null ? (string)payload["id"] : "";
                        JObject patch = payload["patch"] as JObject ?? new JObject();
                        foreach (JObject e in list)
                        {
                            if ((string)e["id"] == id)
                            {
                                foreach (JProperty p in patch.Properties())
                                {
                                    if (p.Name != "id" && p.Name != "createdAt") e[p.Name] = p.Value;
                                }
                                e["updatedAt"] = DateTimeOffset.UtcNow.ToString("o");
                                resultEntry = e;
                            }
                        }
                    }
                    string iso = DateTimeOffset.UtcNow.ToString("o");
                    if (category == "self") _selfUpdatedAt = iso; else _zeroUpdatedAt = iso;
                    var b = new JObject();
                    b["state"] = StateLocked();
                    // renderer 契约（mock-api.js / 真 Core）：add/update 需返回创建/更新后的 entry 对象
                    if (resultEntry != null) b["entry"] = resultEntry.DeepClone();
                    return Ok(b);
                }
                case "vault:deleteEntry":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    string category = payload["category"] != null ? (string)payload["category"] : "zero";
                    string id = payload["id"] != null ? (string)payload["id"] : "";
                    List<JObject> list = category == "self" ? _selfEntries : _zeroEntries;
                    list.RemoveAll(e => (string)e["id"] == id);
                    var b = new JObject(); b["state"] = StateLocked(); b["id"] = id; return Ok(b);
                }
                case "vault:backupNow":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    _sequence++;
                    var b = new JObject(); b["state"] = StateLocked(); return Ok(b);
                }
                case "vault:listBackups":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    var b = new JObject(); b["backups"] = new JArray(); return Ok(b);
                }
                case "vault:selectBackupDir":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    string path = payload["path"] != null ? (string)payload["path"] : "";
                    if (string.IsNullOrWhiteSpace(path)) return Err("VALIDATION_ERROR", "备份目录不能为空。");
                    _backupDir = path;
                    var b = new JObject(); b["canceled"] = false; b["backupDir"] = path; return Ok(b);
                }
                case "vault:resetBackupDir":
                {
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    _backupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ZeroVault", "Backups");
                    var b = new JObject(); b["backupDir"] = _backupDir; b["isDefault"] = true; return Ok(b);
                }
                case "vault:restoreBackup":
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    return Err("STUB_UNSUPPORTED", "stub: restoreBackup not implemented");
                case "vault:changeMasterPassword":
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    return Err("STUB_UNSUPPORTED", "stub: changeMasterPassword not implemented");
                case "vault:resetSelfPassword":
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    return Err("STUB_UNSUPPORTED", "stub: resetSelfPassword not implemented");
                case "vault:openBackupFolder":
                    if (!_unlocked) return Err("NOT_INITIALIZED", "密钥库已锁定，请先解锁。");
                    var b3 = new JObject(); b3["backupDir"] = _backupDir; return Ok(b3);
                default:
                    return Err("VALIDATION_ERROR", "stub: unsupported channel");
            }
        }
    }
}
#endif
