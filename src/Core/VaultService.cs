using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace ZeroVault.Core
{
    /// <summary>
    /// ZERO VAULT 原生后端入口（BRIDGE-CONTRACT）。
    /// 负责：会话状态、vault:* 通道分发、共享认证限速、空闲自动锁、恢复码确认门禁、备份目录设置持久化。
    /// 数据格式/加密参数/错误码与 Node v3 完全一致。
    /// </summary>
    public sealed class VaultService : IDisposable
    {
        private readonly object _gate = new object();
        private readonly VaultStore _store;
        private readonly string _defaultBackupDir;
        private readonly double _autoLockMs;
        private readonly RateLimiter _rateLimiter = new RateLimiter();
        private readonly Timer _timer;
        private bool _recoveryAckPending;
        private bool _disposed;

        public event Action<string> Locked;

        public VaultService(string dataDir, string backupDirEnv, string version, double autoLockMs)
        {
            Sodium.EnsureInit();
            var resolvedDataDir = ResolveDataDir(dataDir);
            _defaultBackupDir = ComputeDefaultBackupDir();
            _autoLockMs = (!double.IsNaN(autoLockMs) && !double.IsInfinity(autoLockMs) && autoLockMs > 0) ? autoLockMs : VaultStore.DefaultAutoLockMs;
            var chosenBackupDir = ResolveStartupBackupDir(resolvedDataDir, backupDirEnv, _defaultBackupDir);
            _store = new VaultStore(resolvedDataDir, chosenBackupDir, string.IsNullOrEmpty(version) ? "4.0.0" : version, _autoLockMs, new DpapiProtector());
            _timer = new Timer(OnIdleTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        private static string ResolveDataDir(string dataDir)
        {
            if (dataDir != null) return dataDir;
            var env = Environment.GetEnvironmentVariable("ZERO_VAULT_DATA_DIR");
            if (!string.IsNullOrEmpty(env) && env.Trim().Length > 0) return env;
            var appData = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(appData)) appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "ZeroVault");
        }

        private static string ComputeDefaultBackupDir()
        {
            // 可选覆盖（宿主/自动化测试隔离用）：未设置时始终为 MyDocuments\ZeroVault\Backups
            var overrideDir = Environment.GetEnvironmentVariable("ZERO_VAULT_DEFAULT_BACKUP_DIR");
            if (!string.IsNullOrEmpty(overrideDir) && overrideDir.Trim().Length > 0)
            {
                try { return PathUtil.Resolve(overrideDir.Trim()); } catch { }
            }
            string docs = null;
            try { docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); } catch { }
            if (string.IsNullOrEmpty(docs))
            {
                var profile = Environment.GetEnvironmentVariable("USERPROFILE");
                if (string.IsNullOrEmpty(profile)) profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                docs = Path.Combine(profile, "Documents");
            }
            try { return PathUtil.Resolve(Path.Combine(docs, "ZeroVault", "Backups")); }
            catch { return Path.Combine(docs, "ZeroVault", "Backups"); }
        }

        private static bool TryProbe(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try
            {
                AtomicFile.ProbeWritableDirectory(dir);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveStartupBackupDir(string dataDir, string backupDirEnv, string defaultBackupDir)
        {
            string envDir = null;
            if (!string.IsNullOrEmpty(backupDirEnv) && backupDirEnv.Trim().Length > 0)
            {
                try { envDir = PathUtil.Resolve(backupDirEnv.Trim()); }
                catch { envDir = null; }
            }
            if (envDir != null)
            {
                // 与 main.js 一致：ZERO_VAULT_BACKUP_DIR 优先级最高；不可写时不静默改写其他目录
                return envDir;
            }
            string saved = null;
            try { saved = AppSettings.ReadBackupDir(dataDir); } catch { saved = null; }
            if (!string.IsNullOrEmpty(saved) && TryProbe(saved)) return saved;
            if (TryProbe(defaultBackupDir)) return defaultBackupDir;
            return defaultBackupDir;
        }

        // ------------------------------------------------------------------
        // 公共 API
        // ------------------------------------------------------------------
        public bool IsUnlocked
        {
            get { lock (_gate) { return !_disposed && _store.Unlocked; } }
        }

        public string GetBackupDir()
        {
            lock (_gate) { return _store.BackupDir; }
        }

        public string GetStatusJson()
        {
            lock (_gate) { return GetStatusJsonLocked().ToString(Newtonsoft.Json.Formatting.None); }
        }

        private JObject GetStatusJsonLocked()
        {
            var status = _store.GetStatus();
            status["backupDir"] = _store.BackupDir;
            status["defaultBackupDir"] = _defaultBackupDir;
            status["isDefaultBackupDir"] = PathUtil.SamePath(_store.BackupDir, _defaultBackupDir);
            return status;
        }

        public void Touch()
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_store.Unlocked) ArmAutoLockLocked();
            }
        }

        public void LockExternal(string reason)
        {
            bool fire = false;
            lock (_gate)
            {
                if (_disposed) return;
                fire = LockForReasonLocked(reason);
            }
            if (fire) FireLocked(reason ?? "system");
        }

        public void Dispose()
        {
            try
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    _disposed = true;
                    _recoveryAckPending = false;
                    try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                    try { _timer.Dispose(); } catch { }
                    try { _store.Lock(); } catch { }
                }
            }
            catch
            {
                // Dispose 不抛异常
            }
        }

        // ------------------------------------------------------------------
        // 自动锁
        // ------------------------------------------------------------------
        private void DisarmAutoLockLocked()
        {
            try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }

        private void ArmAutoLockLocked()
        {
            DisarmAutoLockLocked();
            if (_disposed) return;
            if (!_store.Unlocked) return;
            if (_recoveryAckPending) return;
            long due = (long)Math.Ceiling(_autoLockMs);
            if (due < 1) due = 1;
            if (due > 4294967294L) due = 4294967294L;
            try { _timer.Change(due, Timeout.Infinite); } catch { }
        }

        private bool LockForReasonLocked(string reason)
        {
            DisarmAutoLockLocked();
            _recoveryAckPending = false;
            bool wasUnlocked = _store.Unlocked;
            if (wasUnlocked) _store.Lock();
            return wasUnlocked;
        }

        private void OnIdleTimer(object state)
        {
            bool fire = false;
            lock (_gate)
            {
                if (_disposed) return;
                if (!_store.Unlocked) return;
                if (_recoveryAckPending) return;
                fire = LockForReasonLocked("idle");
            }
            if (fire) FireLocked("idle");
        }

        private void FireLocked(string reason)
        {
            var handler = Locked;
            if (handler == null) return;
            foreach (Delegate d in handler.GetInvocationList())
            {
                try { ((Action<string>)d)(reason); }
                catch { }
            }
        }

        // ------------------------------------------------------------------
        // 认证限速
        // ------------------------------------------------------------------
        private T WithAuthRateLimit<T>(Func<T> fn)
        {
            _rateLimiter.Check();
            try
            {
                var result = fn();
                _rateLimiter.RecordSuccess();
                return result;
            }
            catch (VaultException ex)
            {
                if (ex.Code == "INVALID_PASSWORD" || ex.Code == "INVALID_RECOVERY_CODE")
                {
                    _rateLimiter.RecordFailure();
                }
                throw;
            }
        }

        // ------------------------------------------------------------------
        // 通道分发
        // ------------------------------------------------------------------
        private static JObject ParsePayload(string payloadJson)
        {
            if (string.IsNullOrEmpty(payloadJson)) return new JObject();
            JToken token;
            if (!JsonUtil.TryParse(payloadJson, out token)) return new JObject();
            return token as JObject ?? new JObject();
        }

        private static JObject ErrorPayload(Exception ex)
        {
            VaultException vex = ex as VaultException;
            var error = new JObject();
            if (vex != null)
            {
                error["code"] = vex.Code;
                error["message"] = vex.Message;
                if (vex.RetryAfterSeconds.HasValue) error["retryAfterSeconds"] = vex.RetryAfterSeconds.Value;
            }
            else
            {
                error["code"] = "INTERNAL_ERROR";
                error["message"] = Errors.InternalMessage;
            }
            return error;
        }

        public string Invoke(string channel, string payloadJson)
        {
            try
            {
                lock (_gate)
                {
                    if (_disposed) throw new VaultException("INTERNAL_ERROR", "服务已关闭");
                    if (channel == "vault:getStatus") return GetStatusJsonLocked().ToString(Newtonsoft.Json.Formatting.None);
                    var payload = ParsePayload(payloadJson);
                    var result = DispatchLocked(channel, payload);
                    var response = new JObject();
                    response["ok"] = true;
                    if (result != null)
                    {
                        foreach (var prop in ((JObject)result.DeepClone()).Properties())
                        {
                            response[prop.Name] = prop.Value;
                        }
                    }
                    return response.ToString(Newtonsoft.Json.Formatting.None);
                }
            }
            catch (Exception ex)
            {
                var response = new JObject();
                response["ok"] = false;
                response["error"] = ErrorPayload(ex);
                try { return response.ToString(Newtonsoft.Json.Formatting.None); }
                catch
                {
                    return "{\"ok\":false,\"error\":{\"code\":\"INTERNAL_ERROR\",\"message\":\"" + Errors.InternalMessage + "\"}}";
                }
            }
        }

        private JObject DispatchLocked(string channel, JObject payload)
        {
            switch (channel)
            {
                case "vault:setup":
                {
                    var result = _store.Setup(JsonUtil.Prop(payload, "password"));
                    _recoveryAckPending = true;
                    DisarmAutoLockLocked();
                    _rateLimiter.Reset();
                    return result;
                }
                case "vault:unlock":
                {
                    var result = WithAuthRateLimit(() => _store.Unlock(JsonUtil.Prop(payload, "password")));
                    _recoveryAckPending = false;
                    ArmAutoLockLocked();
                    _rateLimiter.Reset();
                    return result;
                }
                case "vault:lock":
                {
                    DisarmAutoLockLocked();
                    _recoveryAckPending = false;
                    if (_store.Unlocked) _store.Lock();
                    return new JObject();
                }
                case "vault:ackRecovery":
                {
                    var r = new JObject();
                    if (!_store.Unlocked)
                    {
                        _recoveryAckPending = false;
                        r["acked"] = false;
                        return r;
                    }
                    _recoveryAckPending = false;
                    ArmAutoLockLocked();
                    r["acked"] = true;
                    return r;
                }
                case "vault:activity":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    return new JObject();
                }
                case "vault:addEntry":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = _store.AddEntry(payload);
                    if (_store.Unlocked) ArmAutoLockLocked();
                    return r;
                }
                case "vault:updateEntry":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = _store.UpdateEntry(payload);
                    if (_store.Unlocked) ArmAutoLockLocked();
                    return r;
                }
                case "vault:deleteEntry":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = _store.DeleteEntry(payload);
                    if (_store.Unlocked) ArmAutoLockLocked();
                    return r;
                }
                case "vault:backupNow":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = _store.BackupNow(JsonUtil.Prop(payload, "category"));
                    if (_store.Unlocked) ArmAutoLockLocked();
                    return r;
                }
                case "vault:listBackups":
                {
                    var list = _store.ListBackups(null);
                    var arr = new JArray();
                    foreach (var meta in list) arr.Add(meta.ToJObject());
                    var r = new JObject();
                    r["backups"] = arr;
                    return r;
                }
                case "vault:restoreBackup":
                {
                    var r = WithAuthRateLimit(() => _store.RestoreBackup(payload));
                    ArmAutoLockLocked();
                    return r;
                }
                case "vault:changeMasterPassword":
                {
                    var r = WithAuthRateLimit(() => _store.ChangeMasterPassword(payload));
                    ArmAutoLockLocked();
                    return r;
                }
                case "vault:resetSelfPassword":
                {
                    var r = WithAuthRateLimit(() => _store.ResetSelfPasswordWithRecovery(payload));
                    ArmAutoLockLocked();
                    return r;
                }
                case "vault:resetBackupDir":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    if (!_store.Unlocked) throw new VaultException("NOT_INITIALIZED", "密钥库已锁定，请先解锁");
                    var previousDir = _store.BackupDir;
                    var newDir = _store.ChangeBackupDirectory(_defaultBackupDir);
                    PersistBackupDirOrThrow(previousDir, newDir);
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = new JObject();
                    r["backupDir"] = _store.BackupDir;
                    r["isDefault"] = true;
                    return r;
                }
                case "vault:selectBackupDir":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    if (!_store.Unlocked) throw new VaultException("NOT_INITIALIZED", "密钥库已锁定，请先解锁");
                    var previousDir = _store.BackupDir;
                    var path = JsonUtil.Str(JsonUtil.Prop(payload, "path"));
                    var newDir = _store.ChangeBackupDirectory(path);
                    PersistBackupDirOrThrow(previousDir, newDir);
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = new JObject();
                    r["canceled"] = false;
                    r["backupDir"] = _store.BackupDir;
                    return r;
                }
                case "vault:openBackupFolder":
                {
                    var currentDir = _store.BackupDir;
                    try { Directory.CreateDirectory(currentDir); }
                    catch { throw new VaultException("BACKUP_FAILED", "无法创建或访问备份目录"); }
                    try
                    {
                        var psi = new ProcessStartInfo("explorer.exe", "\"" + currentDir + "\"");
                        psi.UseShellExecute = true;
                        Process.Start(psi);
                    }
                    catch
                    {
                        throw new VaultException("BACKUP_FAILED", "无法打开备份目录");
                    }
                    return new JObject();
                }
                case "vault:generatePassword":
                {
                    if (_store.Unlocked) ArmAutoLockLocked();
                    if (!_store.Unlocked) throw new VaultException("NOT_INITIALIZED", "密钥库已锁定，请先解锁");
                    var opts = new JObject();
                    foreach (var key in new[] { "length", "upper", "lower", "digits", "symbols" })
                    {
                        var prop = payload.Property(key, StringComparison.Ordinal);
                        if (prop != null) opts[key] = prop.Value.DeepClone();
                    }
                    var password = PasswordGenerator.Generate(opts);
                    if (_store.Unlocked) ArmAutoLockLocked();
                    var r = new JObject();
                    r["password"] = password;
                    return r;
                }
                case "vault:copySecret":
                case "vault:copyTransient":
                    throw new VaultException("NOT_INITIALIZED", "剪贴板操作由宿主处理");
                default:
                    throw new VaultException("VALIDATION_ERROR", "不支持的通道");
            }
        }

        private void PersistBackupDirOrThrow(string previousDir, string newDir)
        {
            try
            {
                AppSettings.WriteBackupDir(_store.DataDir, newDir);
            }
            catch
            {
                bool rollbackOk = true;
                try { _store.ChangeBackupDirectory(previousDir); }
                catch { rollbackOk = false; }
                throw new VaultException("BACKUP_FAILED", rollbackOk ? "无法保存备份目录设置，已恢复原备份目录" : "无法保存备份目录设置");
            }
        }
    }
}
