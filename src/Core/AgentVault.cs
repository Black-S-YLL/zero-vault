using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;

namespace ZeroVault.Core
{
    /// <summary>
    /// 零号区 only 会话（zvcli.exe 使用，语义等同 Node v3 的 DualVaultStore agent-only + getAgentStatus）。
    /// 只触碰 vault-zero.json、agent-key.dpapi 与 backupDir/zero/；绝不读取 vault-self.json、backupDir/self/ 或主密码。
    /// </summary>
    public sealed class AgentVault : IDisposable
    {
        private readonly VaultStore _store;
        private bool _disposed;

        public AgentVault(string dataDir, string backupDirEnv, string version, double autoLockMs)
        {
            Sodium.EnsureInit();
            var resolvedDataDir = ResolveDataDir(dataDir);
            var resolvedBackupDir = ResolveBackupDir(resolvedDataDir, backupDirEnv);
            _store = new VaultStore(resolvedDataDir, resolvedBackupDir, string.IsNullOrEmpty(version) ? "4.0.1" : version,
                autoLockMs > 0 && !double.IsNaN(autoLockMs) && !double.IsInfinity(autoLockMs) ? autoLockMs : VaultStore.DefaultAutoLockMs,
                new DpapiProtector());
        }

        private static string ResolveDataDir(string dataDir)
        {
            if (!string.IsNullOrEmpty(dataDir) && dataDir.Trim().Length > 0) return dataDir;
            var env = Environment.GetEnvironmentVariable("ZERO_VAULT_DATA_DIR");
            if (!string.IsNullOrEmpty(env) && env.Trim().Length > 0) return env;
            var appData = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(appData)) appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "ZeroVault");
        }

        private static string ResolveBackupDir(string dataDir, string backupDirEnv)
        {
            if (!string.IsNullOrEmpty(backupDirEnv) && backupDirEnv.Trim().Length > 0)
            {
                return PathUtil.Resolve(backupDirEnv.Trim());
            }
            var saved = AppSettings.ReadBackupDir(dataDir);
            if (!string.IsNullOrEmpty(saved)) return PathUtil.Resolve(saved);
            var overrideDir = Environment.GetEnvironmentVariable("ZERO_VAULT_DEFAULT_BACKUP_DIR");
            if (!string.IsNullOrEmpty(overrideDir) && overrideDir.Trim().Length > 0)
            {
                return PathUtil.Resolve(overrideDir.Trim());
            }
            string docs = null;
            try { docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); } catch { }
            if (string.IsNullOrEmpty(docs))
            {
                var profile = Environment.GetEnvironmentVariable("USERPROFILE");
                if (string.IsNullOrEmpty(profile)) profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                docs = Path.Combine(profile, "Documents");
            }
            return PathUtil.Resolve(Path.Combine(docs, "ZeroVault", "Backups"));
        }

        private void EnsureOpen()
        {
            if (_disposed) throw new VaultException("INTERNAL_ERROR", "服务已关闭");
        }

        public void Dispose()
        {
            try
            {
                if (_disposed) return;
                _disposed = true;
                _store.Lock();
            }
            catch { }
        }

        public JObject GetStatus()
        {
            EnsureOpen();
            return _store.GetAgentStatus();
        }

        public JArray ListBackups()
        {
            EnsureOpen();
            var arr = new JArray();
            foreach (var meta in _store.ListZoneBackups("zero")) arr.Add(meta.ToJObject());
            return arr;
        }

        public JObject Unlock()
        {
            EnsureOpen();
            return _store.UnlockAgentOnly();
        }

        public JArray ListEntries()
        {
            EnsureOpen();
            var state = _store.UnlockAgentOnly();
            var arr = new JArray();
            foreach (var token in (JArray)state["state"]["vaults"]["zero"]["entries"])
            {
                arr.Add(ToSummary((JObject)token));
            }
            return arr;
        }

        private static JObject ToSummary(JObject entry)
        {
            var o = new JObject();
            o["id"] = entry["id"];
            o["title"] = entry["title"];
            o["username"] = entry["username"];
            o["url"] = entry["url"];
            o["createdAt"] = entry["createdAt"];
            o["updatedAt"] = entry["updatedAt"];
            return o;
        }

        public JObject GetEntry(string query, bool byId)
        {
            EnsureOpen();
            var state = _store.UnlockAgentOnly();
            var entries = (JArray)state["state"]["vaults"]["zero"]["entries"];
            JObject found = null;
            foreach (var token in entries)
            {
                var item = (JObject)token;
                if (JsonUtil.Str(item, "id") == query) { found = item; break; }
            }
            if (found == null && !byId)
            {
                var matches = new List<JObject>();
                foreach (var token in entries)
                {
                    var item = (JObject)token;
                    if (JsonUtil.Str(item, "title") == query) matches.Add(item);
                }
                if (matches.Count > 1) throw new VaultException("AMBIGUOUS_ENTRY");
                if (matches.Count == 1) found = matches[0];
            }
            if (found == null) throw new VaultException("NOT_FOUND");
            return (JObject)found.DeepClone();
        }

        public JObject Add(JObject entry)
        {
            EnsureOpen();
            _store.UnlockAgentOnly();
            var payload = new JObject();
            payload["category"] = "zero";
            payload["entry"] = entry.DeepClone();
            var result = _store.AddEntry(payload);
            return ToSummary((JObject)result["entry"]);
        }

        public JObject Update(string id, JObject patch)
        {
            EnsureOpen();
            _store.UnlockAgentOnly();
            var payload = new JObject();
            payload["category"] = "zero";
            payload["id"] = id;
            payload["patch"] = patch.DeepClone();
            var result = _store.UpdateEntry(payload);
            return ToSummary((JObject)result["entry"]);
        }

        public JObject Delete(string id)
        {
            EnsureOpen();
            _store.UnlockAgentOnly();
            var payload = new JObject();
            payload["category"] = "zero";
            payload["id"] = id;
            var result = _store.DeleteEntry(payload);
            var o = new JObject();
            o["id"] = result["id"];
            return o;
        }

        public JObject Backup()
        {
            EnsureOpen();
            _store.UnlockAgentOnly();
            _store.BackupNow(new JValue("zero"));
            var list = _store.ListZoneBackups("zero");
            if (list.Count == 0) throw new VaultException("BACKUP_FAILED");
            return list[0].ToJObject();
        }

        public JObject Restore(string fileName)
        {
            EnsureOpen();
            _store.UnlockAgentOnly();
            var payload = new JObject();
            payload["category"] = "zero";
            payload["id"] = fileName;
            var result = _store.RestoreBackup(payload);
            var count = ((JArray)result["state"]["vaults"]["zero"]["entries"]).Count;
            var o = new JObject();
            o["restored"] = true;
            o["category"] = "zero";
            o["id"] = fileName;
            o["entryCount"] = count;
            return o;
        }

        public JObject Recover(string recoveryCode)
        {
            EnsureOpen();
            var recovered = _store.RecoverAgentKey(recoveryCode);
            var o = new JObject();
            o["recovered"] = recovered;
            return o;
        }

        public JObject ResetRecovery()
        {
            EnsureOpen();
            _store.UnlockAgentOnly();
            var result = _store.ResetRecoveryCode("zero");
            var o = new JObject();
            o["category"] = "zero";
            o["recoveryCode"] = result["recoveryCode"];
            return o;
        }
    }
}
