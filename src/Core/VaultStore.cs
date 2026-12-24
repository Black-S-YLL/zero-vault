using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace KeyCoffer.Core
{
    /// <summary>
    /// 双区密钥库核心（移植自 Node v3 src/core/dual-store.js 的 DualVaultStore）。
    /// 所有核心方法同步；不依赖 UI；目录由构造参数传入；托管区使用 DPAPI CurrentUser 托管 DEK。
    /// </summary>
    internal sealed class VaultStore
    {
        public const string AgentKeyFormat = "keycoffer.agent-key";
        private const string LegacyAgentKeyFormat = "zerovault.agent-key";
        public const int AgentKeyVersion = 2;
        public const string AgentKeyProtection = "dpapi-currentuser";
        public const string VaultZeroFile = "vault-zero.json";
        public const string SelfVaultFile = "vault-self.json";
        public const string AgentKeyFile = "agent-key.dpapi";
        public const string DefaultVersion = "5.0.0";
        public const double DefaultAutoLockMs = 600000;
        public const int DefaultRetention = 3;

        private readonly string _dataDir;
        private string _backupDir;
        private readonly int _retention;
        private readonly double _autoLockMs;
        private readonly string _version;
        private readonly IAgentKeyProtector _protector;
        private readonly Func<DateTime> _nowUtc;

        private bool _unlocked;
        private bool _agentOnly;
        private byte[] _keyZero;
        private byte[] _keySelf;
        private VaultFileInfo _fileZero;
        private VaultFileInfo _fileSelf;
        private VaultData _vaultZero;
        private VaultData _vaultSelf;
        private bool _zeroAvailable;
        private string _zeroError;

        public VaultStore(string dataDir, string backupDir, string version, double autoLockMs, IAgentKeyProtector protector, Func<DateTime> nowUtc = null)
        {
            if (protector == null) throw new VaultException("VALIDATION_ERROR", "缺少托管区密钥保护器（agentKeyProtector）");
            _dataDir = ValidateDirectory(dataDir, "数据目录");
            _backupDir = ValidateDirectory(backupDir, "备份目录");
            _retention = DefaultRetention;
            _autoLockMs = (!double.IsNaN(autoLockMs) && !double.IsInfinity(autoLockMs) && autoLockMs > 0) ? autoLockMs : DefaultAutoLockMs;
            _version = !string.IsNullOrEmpty(version) ? version : DefaultVersion;
            _protector = protector;
            _nowUtc = nowUtc ?? (() => DateTime.UtcNow);
        }

        private static string ValidateDirectory(string value, string label)
        {
            if (string.IsNullOrEmpty(value) || value.Trim().Length == 0)
            {
                throw new VaultException("VALIDATION_ERROR", label + "不合法");
            }
            try
            {
                return PathUtil.Resolve(value);
            }
            catch
            {
                throw new VaultException("VALIDATION_ERROR", label + "不合法");
            }
        }

        public bool Unlocked { get { return _unlocked; } }
        public string DataDir { get { return _dataDir; } }
        public string BackupDir { get { return _backupDir; } }
        public string Version { get { return _version; } }
        public double AutoLockMs { get { return _autoLockMs; } }
        public int Retention { get { return _retention; } }

        private string NowIso()
        {
            return JsonUtil.ToIsoUtc(_nowUtc());
        }

        private string VaultZeroPath { get { return Path.Combine(_dataDir, VaultZeroFile); } }
        private string SelfVaultPath { get { return Path.Combine(_dataDir, SelfVaultFile); } }
        private string AgentKeyPath { get { return Path.Combine(_dataDir, AgentKeyFile); } }

        private string VaultPath(string category)
        {
            return category == "zero" ? VaultZeroPath : SelfVaultPath;
        }

        public bool IsInitialized()
        {
            return File.Exists(VaultZeroPath) || File.Exists(SelfVaultPath);
        }

        private void WipeAllKeys()
        {
            if (_keyZero != null) { Sodium.Zero(_keyZero); _keyZero = null; }
            if (_keySelf != null) { Sodium.Zero(_keySelf); _keySelf = null; }
        }

        private void ResetSession()
        {
            WipeAllKeys();
            _fileZero = null;
            _fileSelf = null;
            _vaultZero = null;
            _vaultSelf = null;
            _unlocked = false;
            _agentOnly = false;
            _zeroAvailable = false;
            _zeroError = null;
        }

        // ---------------------------------------------------------------------
        // 状态
        // ---------------------------------------------------------------------
        private JValue AutoLockMinutesJson()
        {
            long cents = (long)Math.Floor(_autoLockMs / 600.0 + 0.5); // Math.round(autoLockMs / 600) / 100
            if (cents % 100 == 0) return new JValue(cents / 100);
            return new JValue(cents / 100.0);
        }

        public double AutoLockMinutesValue()
        {
            long cents = (long)Math.Floor(_autoLockMs / 600.0 + 0.5);
            return cents / 100.0;
        }

        public JObject GetStatus()
        {
            var o = new JObject();
            o["initialized"] = IsInitialized();
            o["locked"] = !_unlocked;
            o["backupDir"] = _backupDir;
            o["retention"] = _retention;
            o["autoLockMinutes"] = AutoLockMinutesJson();
            o["version"] = _version;
            return o;
        }

        private void AssertUnlocked()
        {
            if (!_unlocked || _keySelf == null) throw new VaultException("NOT_INITIALIZED");
        }

        private void AssertAccess(string category)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            TextUtil.NormalizeCategory(category);
            if (category == "self")
            {
                if (!_unlocked || _keySelf == null) throw new VaultException("NOT_INITIALIZED");
                return;
            }
            if (!_zeroAvailable || _keyZero == null)
            {
                if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
        }

        private JObject BackupStatus(List<BackupMeta> list)
        {
            int zeroCount = 0, selfCount = 0;
            string zeroLast = null, selfLast = null;
            foreach (var item in list)
            {
                if (item.Category == "zero")
                {
                    zeroCount++;
                    if (zeroLast == null) zeroLast = item.CreatedAt;
                }
                else if (item.Category == "self")
                {
                    selfCount++;
                    if (selfLast == null) selfLast = item.CreatedAt;
                }
            }
            var o = new JObject();
            o["enabled"] = true;
            o["dir"] = _backupDir;
            o["retention"] = _retention;
            o["count"] = list.Count;
            o["lastBackupAt"] = list.Count > 0 ? new JValue(list[0].CreatedAt) : JValue.CreateNull();
            var by = new JObject();
            var zo = new JObject();
            zo["count"] = zeroCount;
            zo["lastBackupAt"] = zeroLast == null ? JValue.CreateNull() : new JValue(zeroLast);
            var so = new JObject();
            so["count"] = selfCount;
            so["lastBackupAt"] = selfLast == null ? JValue.CreateNull() : new JValue(selfLast);
            by["zero"] = zo;
            by["self"] = so;
            o["byCategory"] = by;
            return o;
        }

        private JObject EmptyVaultJson()
        {
            var o = new JObject();
            o["entries"] = new JArray();
            o["updatedAt"] = JValue.CreateNull();
            return o;
        }

        public JObject GetState()
        {
            if (_agentOnly && !_unlocked)
            {
                List<BackupMeta> zeroList;
                try { zeroList = ZoneBackups.ListZoneBackups(_backupDir, "zero"); }
                catch { zeroList = new List<BackupMeta>(); }
                var state = new JObject();
                var vaults = new JObject();
                vaults["zero"] = _vaultZero != null ? _vaultZero.ToStateJObject() : EmptyVaultJson();
                vaults["self"] = EmptyVaultJson();
                state["vaults"] = vaults;
                var zones = new JObject();
                var zz = new JObject();
                zz["unlocked"] = _zeroAvailable;
                zz["error"] = _zeroAvailable ? JValue.CreateNull() : new JValue(string.IsNullOrEmpty(_zeroError) ? "托管区尚未解锁" : _zeroError);
                var zs = new JObject();
                zs["unlocked"] = false;
                zs["error"] = "私人区未解锁";
                zones["zero"] = zz;
                zones["self"] = zs;
                state["zones"] = zones;
                state["backup"] = BackupStatus(zeroList);
                state["autoLockMinutes"] = AutoLockMinutesJson();
                return state;
            }
            if (!_unlocked) throw new VaultException("NOT_INITIALIZED");
            List<BackupMeta> all;
            try { all = ZoneBackups.ListAllZoneBackups(_backupDir); }
            catch { all = new List<BackupMeta>(); }
            var st = new JObject();
            var vaults2 = new JObject();
            vaults2["zero"] = _vaultZero != null ? _vaultZero.ToStateJObject() : EmptyVaultJson();
            vaults2["self"] = _vaultSelf != null ? _vaultSelf.ToStateJObject() : EmptyVaultJson();
            st["vaults"] = vaults2;
            var zones2 = new JObject();
            var zz2 = new JObject();
            zz2["unlocked"] = _zeroAvailable;
            zz2["error"] = _zeroAvailable ? JValue.CreateNull() : new JValue(string.IsNullOrEmpty(_zeroError) ? "托管区密钥不可用" : _zeroError);
            var zs2 = new JObject();
            zs2["unlocked"] = true;
            zs2["error"] = JValue.CreateNull();
            zones2["zero"] = zz2;
            zones2["self"] = zs2;
            st["zones"] = zones2;
            st["backup"] = BackupStatus(all);
            st["autoLockMinutes"] = AutoLockMinutesJson();
            return st;
        }

        // ---------------------------------------------------------------------
        // 托管区密钥（DPAPI）
        // ---------------------------------------------------------------------
        private string ProtectAgentKey(byte[] dek)
        {
            var plainBase64 = Convert.ToBase64String(dek);
            string output;
            try
            {
                output = _protector.Protect(plainBase64);
            }
            catch
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            if (string.IsNullOrEmpty(output)) throw new VaultException("AGENT_KEY_UNAVAILABLE");
            return output;
        }

        private byte[] UnprotectAgentKey(string protectedBlob)
        {
            if (string.IsNullOrEmpty(protectedBlob)) throw new VaultException("AGENT_KEY_UNAVAILABLE");
            string plain;
            try
            {
                plain = _protector.Unprotect(protectedBlob);
            }
            catch
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            if (plain == null) throw new VaultException("AGENT_KEY_UNAVAILABLE");
            byte[] bytes;
            try
            {
                bytes = Envelope.DecodeBase64Strict(plain, "protected-key", "AGENT_KEY_UNAVAILABLE");
            }
            catch
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            if (bytes.Length != Envelope.KeyBytes)
            {
                Sodium.Zero(bytes);
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            return bytes;
        }

        private static JObject BuildAgentShell(string protectedBlob)
        {
            var o = new JObject();
            o["format"] = AgentKeyFormat;
            o["version"] = AgentKeyVersion;
            o["category"] = "zero";
            o["protection"] = AgentKeyProtection;
            o["protected"] = protectedBlob;
            return o;
        }

        private static JObject ParseAgentShell(string raw)
        {
            JToken token;
            if (!JsonUtil.TryParse(raw, out token) || !JsonUtil.HasExactKeys(token, "format", "version", "category", "protection", "protected"))
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥文件损坏，请使用恢复码恢复");
            }
            var shell = (JObject)token;
            var format = JsonUtil.Str(shell, "format");
            if ((format != AgentKeyFormat && format != LegacyAgentKeyFormat) || !JsonUtil.NumEquals(shell["version"], AgentKeyVersion) ||
                JsonUtil.Str(shell, "category") != "zero" || JsonUtil.Str(shell, "protection") != AgentKeyProtection)
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥文件损坏，请使用恢复码恢复");
            }
            var prot = JsonUtil.Str(shell, "protected");
            if (string.IsNullOrEmpty(prot))
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥文件损坏，请使用恢复码恢复");
            }
            return shell;
        }

        private VaultFileInfo ReadZeroFileFromDiskForLoad(out string raw)
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(VaultZeroPath);
            }
            catch
            {
                throw new VaultException("CORRUPTED_VAULT", "托管区密钥库文件缺失或无法读取");
            }
            raw = TextUtil.FromUtf8(bytes);
            JToken token;
            if (!JsonUtil.TryParse(raw, out token))
            {
                throw new VaultException("CORRUPTED_VAULT", "托管区密钥库文件已损坏或格式非法：不是有效 JSON");
            }
            try
            {
                return Envelope.DecodeVaultFile(token, "zero");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "CORRUPTED_VAULT") throw;
                throw new VaultException("CORRUPTED_VAULT", "托管区密钥库文件已损坏或格式非法");
            }
        }

        private sealed class ZeroLoaded
        {
            public VaultFileInfo File;
            public byte[] Dek;
            public VaultData Vault;
        }

        private ZeroLoaded LoadZeroWithAgentKey()
        {
            string raw;
            var file = ReadZeroFileFromDiskForLoad(out raw);

            string agentRaw;
            try
            {
                agentRaw = AtomicFile.ReadAllTextUtf8(AgentKeyPath);
            }
            catch (FileNotFoundException)
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥缺失，请使用恢复码恢复");
            }
            catch (DirectoryNotFoundException)
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥缺失，请使用恢复码恢复");
            }
            catch
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            var shell = ParseAgentShell(agentRaw);
            var dek = UnprotectAgentKey(JsonUtil.Str(shell, "protected"));
            VaultData plain;
            try
            {
                plain = Envelope.DecryptPayload(file.Raw, dek, "zero", "AGENT_KEY_UNAVAILABLE", "托管区密钥不可用，请使用恢复码恢复");
            }
            catch (VaultException ex)
            {
                Sodium.Zero(dek);
                if (ex.Code == "CORRUPTED_VAULT" && ex.Message != null && ex.Message.StartsWith("密钥库文件格式非法", StringComparison.Ordinal))
                {
                    // 结构问题按 CORRUPTED_VAULT 抛出（与 Node 一致）
                    throw;
                }
                if (ex.Code == "AGENT_KEY_UNAVAILABLE") throw;
                throw;
            }
            catch
            {
                Sodium.Zero(dek);
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            return new ZeroLoaded { File = file, Dek = dek, Vault = new VaultData { Entries = plain.Entries, UpdatedAt = plain.UpdatedAt } };
        }

        private sealed class FreshZero
        {
            public string Raw;
            public VaultFileInfo File;
            public VaultData Vault;
        }

        private FreshZero RefreshZeroFromDisk()
        {
            if (_keyZero == null) throw new VaultException("AGENT_KEY_UNAVAILABLE");
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(VaultZeroPath);
            }
            catch
            {
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥库文件缺失或无法读取");
            }
            var raw = TextUtil.FromUtf8(bytes);
            JToken token;
            if (!JsonUtil.TryParse(raw, out token))
            {
                throw new VaultException("CORRUPTED_VAULT", "托管区密钥库文件已损坏或格式非法：不是有效 JSON");
            }
            VaultFileInfo file;
            try
            {
                file = Envelope.DecodeVaultFile(token, "zero");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "CORRUPTED_VAULT") throw;
                throw new VaultException("CORRUPTED_VAULT", "托管区密钥库文件已损坏或格式非法");
            }
            VaultData plain;
            try
            {
                plain = Envelope.DecryptPayload(file.Raw, _keyZero, "zero", "CORRUPTED_VAULT", "托管区密钥库数据已损坏或被篡改，无法读取");
            }
            catch (VaultException)
            {
                throw;
            }
            catch
            {
                throw new VaultException("CORRUPTED_VAULT");
            }
            return new FreshZero
            {
                Raw = raw,
                File = file,
                Vault = new VaultData { Entries = plain.Entries, UpdatedAt = plain.UpdatedAt }
            };
        }

        // ---------------------------------------------------------------------
        // 初始化 / 解锁 / 锁定
        // ---------------------------------------------------------------------
        public JObject Setup(JToken passwordToken)
        {
            if (IsInitialized()) throw new VaultException("ALREADY_INITIALIZED");
            var password = Validation.ValidateNewPassword(passwordToken);

            var nowIso = NowIso();
            byte[] zeroDek = null;
            byte[] selfDek = null;
            VaultFileInfo zeroFile = null;
            VaultFileInfo selfFile = null;
            JObject agentShell = null;
            string zeroCode = null;
            string selfCode = null;

            try
            {
                zeroDek = Envelope.GenerateDataKey();
                selfDek = Envelope.GenerateDataKey();
                zeroCode = Envelope.GenerateRecoveryCode();
                selfCode = Envelope.GenerateRecoveryCode();

                var zeroRecovery = Envelope.CreateRecoveryWrap("zero", zeroDek, zeroCode);
                var selfRecovery = Envelope.CreateRecoveryWrap("self", selfDek, selfCode);
                var selfProtection = Envelope.CreatePasswordProtection("self", selfDek, password);
                zeroFile = Envelope.BuildVaultFile("zero", zeroDek, new List<EntryInfo>(), nowIso, new JObject { ["type"] = "agent" }, zeroRecovery);
                selfFile = Envelope.BuildVaultFile("self", selfDek, new List<EntryInfo>(), nowIso, selfProtection, selfRecovery);

                var protectedBlob = ProtectAgentKey(zeroDek);
                agentShell = BuildAgentShell(protectedBlob);
            }
            catch (VaultException ex)
            {
                Sodium.Zero(zeroDek);
                Sodium.Zero(selfDek);
                if (ex.Code == "VALIDATION_ERROR" || ex.Code == "AGENT_KEY_UNAVAILABLE") throw;
                throw new VaultException("INTERNAL_ERROR", "初始化失败，未写入任何数据");
            }
            catch
            {
                Sodium.Zero(zeroDek);
                Sodium.Zero(selfDek);
                throw new VaultException("INTERNAL_ERROR", "初始化失败，未写入任何数据");
            }

            var touched = new List<Tuple<string, byte[]>>();
            var createdBackups = new List<string>();
            Action<string> rememberFile = targetPath =>
            {
                byte[] prev = null;
                try
                {
                    if (File.Exists(targetPath)) prev = File.ReadAllBytes(targetPath);
                }
                catch
                {
                    throw new VaultException("INTERNAL_ERROR", "初始化失败，请检查数据目录权限");
                }
                touched.Add(Tuple.Create(targetPath, prev));
            };

            try
            {
                Directory.CreateDirectory(_dataDir);

                rememberFile(AgentKeyPath);
                AtomicFile.WriteAtomic(AgentKeyPath, agentShell.ToString(Newtonsoft.Json.Formatting.Indented));

                rememberFile(VaultZeroPath);
                AtomicFile.WriteAtomic(VaultZeroPath, zeroFile.Raw.ToString(Newtonsoft.Json.Formatting.Indented));

                rememberFile(SelfVaultPath);
                AtomicFile.WriteAtomic(SelfVaultPath, selfFile.Raw.ToString(Newtonsoft.Json.Formatting.Indented));

                var zeroBackupObj = ZoneBackups.CreateZoneBackupObject("zero", zeroFile.Raw, nowIso);
                var zeroMeta = ZoneBackups.WriteZoneBackup(_backupDir, zeroBackupObj, _retention, false);
                createdBackups.Add(zeroMeta.FilePath);

                var selfBackupObj = ZoneBackups.CreateZoneBackupObject("self", selfFile.Raw, nowIso);
                var selfMeta = ZoneBackups.WriteZoneBackup(_backupDir, selfBackupObj, _retention, false);
                createdBackups.Add(selfMeta.FilePath);
            }
            catch (Exception ex)
            {
                for (int i = createdBackups.Count - 1; i >= 0; i--)
                {
                    try { if (File.Exists(createdBackups[i])) File.Delete(createdBackups[i]); } catch { }
                }
                for (int i = touched.Count - 1; i >= 0; i--)
                {
                    var item = touched[i];
                    try
                    {
                        if (item.Item2 == null)
                        {
                            if (File.Exists(item.Item1)) File.Delete(item.Item1);
                        }
                        else
                        {
                            AtomicFile.WriteAtomicBytes(item.Item1, item.Item2);
                        }
                    }
                    catch { }
                }
                Sodium.Zero(zeroDek);
                Sodium.Zero(selfDek);
                var vex = ex as VaultException;
                if (vex != null && (vex.Code == "BACKUP_FAILED" || vex.Code == "AGENT_KEY_UNAVAILABLE"))
                {
                    throw new VaultException(vex.Code, vex.Message);
                }
                throw new VaultException("INTERNAL_ERROR", "初始化失败，请检查数据目录权限");
            }

            foreach (var category in new[] { "zero", "self" })
            {
                try { ZoneBackups.RotateZoneBackups(ZoneBackups.GetZoneBackupDir(_backupDir, category), _retention); } catch { }
            }

            WipeAllKeys();
            _keyZero = zeroDek;
            _keySelf = selfDek;
            _fileZero = zeroFile;
            _fileSelf = selfFile;
            _vaultZero = new VaultData { Entries = new List<EntryInfo>(), UpdatedAt = nowIso };
            _vaultSelf = new VaultData { Entries = new List<EntryInfo>(), UpdatedAt = nowIso };
            _unlocked = true;
            _agentOnly = false;
            _zeroAvailable = true;
            _zeroError = null;

            var result = new JObject();
            result["state"] = GetState();
            var codes = new JObject();
            codes["zero"] = zeroCode;
            codes["self"] = selfCode;
            result["recoveryCodes"] = codes;
            return result;
        }

        public JObject Unlock(JToken passwordToken)
        {
            if (!IsInitialized()) throw new VaultException("NOT_INITIALIZED");
            var password = JsonUtil.Str(passwordToken);
            if (!Validation.IsValidUnlockPassword(password)) throw new VaultException("INVALID_PASSWORD");

            byte[] rawBytes;
            try { rawBytes = File.ReadAllBytes(SelfVaultPath); }
            catch { throw new VaultException("CORRUPTED_VAULT", "私人区密钥库文件缺失或无法读取"); }
            var raw = TextUtil.FromUtf8(rawBytes);
            JToken token;
            if (!JsonUtil.TryParse(raw, out token))
            {
                throw new VaultException("CORRUPTED_VAULT", "私人区密钥库文件已损坏或格式非法：不是有效 JSON");
            }
            VaultFileInfo file;
            try
            {
                file = Envelope.DecodeVaultFile(token, "self");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "CORRUPTED_VAULT") throw;
                throw new VaultException("CORRUPTED_VAULT");
            }

            byte[] selfDek = null;
            VaultData plain;
            try
            {
                try
                {
                    selfDek = Envelope.UnwrapPasswordProtection("self", file.KeyProtection, password);
                }
                catch (VaultException ex)
                {
                    if (ex.Code == "INVALID_PASSWORD") throw new VaultException("INVALID_PASSWORD", "主密码错误，请重试");
                    if (ex.Code == "CORRUPTED_VAULT") throw;
                    throw new VaultException("CORRUPTED_VAULT");
                }
                catch
                {
                    throw new VaultException("CORRUPTED_VAULT");
                }
                try
                {
                    plain = Envelope.DecryptPayload(file.Raw, selfDek, "self", "CORRUPTED_VAULT", "私人区密钥库数据已损坏或被篡改，无法解锁");
                }
                catch (VaultException)
                {
                    Sodium.Zero(selfDek);
                    throw;
                }
                catch
                {
                    Sodium.Zero(selfDek);
                    throw new VaultException("CORRUPTED_VAULT");
                }
            }
            catch (Exception ex)
            {
                Sodium.Zero(selfDek);
                var vex = ex as VaultException;
                if (vex != null) throw new VaultException(vex.Code, vex.Message);
                throw new VaultException("CORRUPTED_VAULT");
            }

            ZeroLoaded zeroLoaded = null;
            string zeroError = null;
            try
            {
                zeroLoaded = LoadZeroWithAgentKey();
            }
            catch (VaultException ex)
            {
                zeroError = !string.IsNullOrEmpty(ex.Message) ? ex.Message : "托管区密钥不可用，请使用恢复码恢复";
            }
            catch
            {
                zeroError = "托管区密钥不可用，请使用恢复码恢复";
            }

            WipeAllKeys();
            _keyZero = zeroLoaded != null ? zeroLoaded.Dek : null;
            _keySelf = selfDek;
            _fileZero = zeroLoaded != null ? zeroLoaded.File : null;
            _fileSelf = file;
            _vaultZero = zeroLoaded != null ? zeroLoaded.Vault : new VaultData { Entries = new List<EntryInfo>(), UpdatedAt = null };
            _vaultSelf = new VaultData { Entries = plain.Entries, UpdatedAt = plain.UpdatedAt };
            _unlocked = true;
            _agentOnly = false;
            _zeroAvailable = zeroLoaded != null;
            _zeroError = zeroLoaded != null ? null : zeroError;
            var result = new JObject();
            result["state"] = GetState();
            return result;
        }

        public JObject UnlockAgentOnly()
        {
            if (!File.Exists(VaultZeroPath))
            {
                throw new VaultException("NOT_INITIALIZED", "托管区尚未初始化");
            }
            var loaded = LoadZeroWithAgentKey();
            if (_unlocked)
            {
                if (_keyZero != null) Sodium.Zero(_keyZero);
                _keyZero = loaded.Dek;
                _fileZero = loaded.File;
                _vaultZero = loaded.Vault;
                _zeroAvailable = true;
                _zeroError = null;
            }
            else
            {
                WipeAllKeys();
                _keyZero = loaded.Dek;
                _keySelf = null;
                _fileZero = loaded.File;
                _fileSelf = null;
                _vaultZero = loaded.Vault;
                _vaultSelf = null;
                _agentOnly = true;
                _unlocked = false;
                _zeroAvailable = true;
                _zeroError = null;
            }
            var result = new JObject();
            result["state"] = GetState();
            return result;
        }

        public JObject GetAgentStatus()
        {
            List<BackupMeta> backupList;
            try { backupList = ListZoneBackups("zero"); }
            catch { backupList = new List<BackupMeta>(); }
            int backupCount = backupList.Count;
            string lastBackupAt = backupCount > 0 ? backupList[0].CreatedAt : null;
            bool initialized = false;
            try { initialized = PathUtil.IsRegularFile(VaultZeroPath); } catch { initialized = false; }

            var o = new JObject();
            o["initialized"] = initialized;
            o["keyAvailable"] = false;
            o["dpapiKeyAvailable"] = false;
            o["entryCount"] = JValue.CreateNull();
            o["backupCount"] = backupCount;
            o["lastBackupAt"] = lastBackupAt == null ? JValue.CreateNull() : new JValue(lastBackupAt);
            o["error"] = JValue.CreateNull();
            if (!initialized)
            {
                o["entryCount"] = 0;
                return o;
            }
            try
            {
                if (_zeroAvailable && _keyZero != null && _vaultZero != null)
                {
                    o["keyAvailable"] = true;
                    o["dpapiKeyAvailable"] = true;
                    o["entryCount"] = _vaultZero.Entries.Count;
                    return o;
                }
                var loaded = LoadZeroWithAgentKey();
                try
                {
                    o["keyAvailable"] = true;
                    o["dpapiKeyAvailable"] = true;
                    o["entryCount"] = loaded.Vault.Entries.Count;
                }
                finally
                {
                    Sodium.Zero(loaded.Dek);
                }
                return o;
            }
            catch (VaultException ex)
            {
                o["error"] = !string.IsNullOrEmpty(ex.Message) ? ex.Message : "托管区密钥不可用，请使用恢复码恢复";
                return o;
            }
            catch
            {
                o["error"] = "托管区密钥不可用，请使用恢复码恢复";
                return o;
            }
        }

        public void Lock()
        {
            ResetSession();
        }

        // ---------------------------------------------------------------------
        // 备份目录与维护
        // ---------------------------------------------------------------------
        public string ChangeBackupDirectory(string dir)
        {
            string newDir;
            try
            {
                newDir = AppSettings.ValidateBackupDirectory(dir);
                AtomicFile.ProbeWritableDirectory(newDir);
            }
            catch
            {
                throw new VaultException("BACKUP_FAILED", "无法使用所选备份目录，请检查路径与写入权限");
            }
            _backupDir = newDir;
            return newDir;
        }

        public List<string> PruneBackups()
        {
            var removed = new List<string>();
            foreach (var category in new[] { "zero", "self" })
            {
                try
                {
                    var names = ZoneBackups.RotateZoneBackups(ZoneBackups.GetZoneBackupDir(_backupDir, category), _retention);
                    removed.AddRange(names);
                }
                catch { }
            }
            return removed;
        }

        // ---------------------------------------------------------------------
        // 写入事务
        // ---------------------------------------------------------------------
        private sealed class CommitOptions
        {
            public string WriteFailCode;
            public string WriteFailMessage;
            public string BackupFailMessage;
            public string CreatedAt;
        }

        private void RollbackVault(string vaultPath, byte[] prevRaw)
        {
            try { AtomicFile.WriteAtomicBytes(vaultPath, prevRaw ?? new byte[0]); } catch { }
        }

        private void CommitZoneVault(string category, byte[] prevRaw, VaultFileInfo newFile, VaultData newVault, CommitOptions options)
        {
            options = options ?? new CommitOptions();
            var vaultPath = VaultPath(category);
            try
            {
                AtomicFile.WriteAtomic(vaultPath, newFile.Raw.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch
            {
                throw new VaultException(options.WriteFailCode ?? "INTERNAL_ERROR", options.WriteFailMessage);
            }
            var createdAt = options.CreatedAt ?? newFile.UpdatedAt;
            JObject backupObj;
            try
            {
                backupObj = ZoneBackups.CreateZoneBackupObject(category, newFile.Raw, createdAt);
            }
            catch
            {
                RollbackVault(vaultPath, prevRaw);
                throw new VaultException("INTERNAL_ERROR", options.WriteFailMessage);
            }
            try
            {
                ZoneBackups.WriteZoneBackup(_backupDir, backupObj, _retention, true);
            }
            catch (VaultException ex)
            {
                RollbackVault(vaultPath, prevRaw);
                if (ex.Code == "VALIDATION_ERROR") throw;
                throw new VaultException("BACKUP_FAILED", options.BackupFailMessage ?? "自动备份失败，已撤销本次修改，原数据仍然有效");
            }
            catch
            {
                RollbackVault(vaultPath, prevRaw);
                throw new VaultException("BACKUP_FAILED", options.BackupFailMessage ?? "自动备份失败，已撤销本次修改，原数据仍然有效");
            }
            if (category == "zero")
            {
                _fileZero = newFile;
                _vaultZero = newVault;
                _zeroAvailable = true;
                _zeroError = null;
            }
            else
            {
                _fileSelf = newFile;
                _vaultSelf = newVault;
            }
        }

        private byte[] ReadSelfRawForRollback()
        {
            var path = SelfVaultPath;
            try
            {
                return File.ReadAllBytes(path);
            }
            catch
            {
                throw new VaultException("CORRUPTED_VAULT", "私人区密钥库文件缺失或无法读取");
            }
        }

        private sealed class MutationResult
        {
            public string NowIso;
            public object Mutation;
        }

        private MutationResult MutateCategory(string category, Func<VaultData, string, object> mutate)
        {
            var nowIso = NowIso();
            VaultData baseVault;
            byte[] prevRaw;
            VaultFileInfo prevFile;
            if (category == "zero")
            {
                var fresh = RefreshZeroFromDisk();
                baseVault = fresh.Vault;
                prevRaw = TextUtil.Utf8(Encoding.UTF8.GetString(TextUtil.Utf8(fresh.Raw)));
                prevRaw = Encoding.UTF8.GetBytes(fresh.Raw);
                prevFile = fresh.File;
            }
            else
            {
                baseVault = _vaultSelf;
                prevRaw = ReadSelfRawForRollback();
                prevFile = _fileSelf;
            }
            var draft = baseVault.Clone();
            var mutation = mutate(draft, nowIso);
            draft.UpdatedAt = nowIso;
            var newFile = Envelope.BuildVaultFile(category, category == "zero" ? _keyZero : _keySelf, draft.Entries, nowIso, prevFile.KeyProtection, prevFile.Recovery);
            CommitZoneVault(category, prevRaw, newFile, new VaultData { Entries = draft.Entries, UpdatedAt = nowIso }, new CommitOptions());
            return new MutationResult { NowIso = nowIso, Mutation = mutation };
        }

        private static EntryInfo CloneEntry(EntryInfo e)
        {
            return e.Clone();
        }

        // ---------------------------------------------------------------------
        // CRUD
        // ---------------------------------------------------------------------
        public JObject AddEntry(JToken payload)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            var obj = payload as JObject;
            var category = obj == null ? null : JsonUtil.Str(obj, "category");
            var entryToken = obj == null ? null : JsonUtil.Prop(obj, "entry");
            TextUtil.NormalizeCategory(category);
            AssertAccess(category);
            var normalized = Validation.NormalizeNewEntry(entryToken);
            EntryInfo created = null;
            var mutated = MutateCategory(category, (draft, nowIso) =>
            {
                var newEntry = new EntryInfo
                {
                    Id = Guid.NewGuid().ToString("D"),
                    Title = normalized.Title,
                    Username = normalized.Username,
                    Password = normalized.Password,
                    Url = normalized.Url,
                    Notes = normalized.Notes,
                    CreatedAt = nowIso,
                    UpdatedAt = nowIso
                };
                draft.Entries.Add(newEntry);
                created = newEntry.Clone();
                return created;
            });
            var result = new JObject();
            result["state"] = GetState();
            result["entry"] = created.ToJObject();
            return result;
        }

        public JObject UpdateEntry(JToken payload)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            var obj = payload as JObject;
            var category = obj == null ? null : JsonUtil.Str(obj, "category");
            var id = obj == null ? null : JsonUtil.Str(obj, "id");
            var patch = obj == null ? null : JsonUtil.Prop(obj, "patch");
            TextUtil.NormalizeCategory(category);
            AssertAccess(category);
            if (string.IsNullOrEmpty(id)) throw new VaultException("VALIDATION_ERROR", "条目 ID 不合法");
            var changes = Validation.NormalizePatch(patch);
            EntryInfo updated = null;
            MutateCategory(category, (draft, nowIso) =>
            {
                EntryInfo found = null;
                foreach (var item in draft.Entries)
                {
                    if (item.Id == id) { found = item; break; }
                }
                if (found == null) throw new VaultException("NOT_FOUND");
                foreach (var kv in changes.Values)
                {
                    switch (kv.Key)
                    {
                        case "title": found.Title = kv.Value; break;
                        case "username": found.Username = kv.Value; break;
                        case "password": found.Password = kv.Value; break;
                        case "url": found.Url = kv.Value; break;
                        case "notes": found.Notes = kv.Value; break;
                    }
                }
                found.UpdatedAt = nowIso;
                updated = found.Clone();
                return updated;
            });
            var result = new JObject();
            result["state"] = GetState();
            result["entry"] = updated.ToJObject();
            return result;
        }

        public JObject DeleteEntry(JToken payload)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            var obj = payload as JObject;
            var category = obj == null ? null : JsonUtil.Str(obj, "category");
            var id = obj == null ? null : JsonUtil.Str(obj, "id");
            TextUtil.NormalizeCategory(category);
            AssertAccess(category);
            if (string.IsNullOrEmpty(id)) throw new VaultException("VALIDATION_ERROR", "条目 ID 不合法");
            MutateCategory(category, (draft, nowIso) =>
            {
                int index = -1;
                for (int i = 0; i < draft.Entries.Count; i++)
                {
                    if (draft.Entries[i].Id == id) { index = i; break; }
                }
                if (index < 0) throw new VaultException("NOT_FOUND");
                draft.Entries.RemoveAt(index);
                return id;
            });
            var result = new JObject();
            result["state"] = GetState();
            result["id"] = id;
            return result;
        }

        // ---------------------------------------------------------------------
        // 备份
        // ---------------------------------------------------------------------
        private sealed class BackupItem
        {
            public string Category;
            public VaultFileInfo File;
        }

        private JObject WriteBackupBatch(List<BackupItem> items, string createdAt, Action onSuccess)
        {
            var written = new List<BackupMeta>();
            try
            {
                foreach (var item in items)
                {
                    var backupObj = ZoneBackups.CreateZoneBackupObject(item.Category, item.File.Raw, createdAt);
                    var meta = ZoneBackups.WriteZoneBackup(_backupDir, backupObj, _retention, false);
                    written.Add(meta);
                }
            }
            catch
            {
                for (int i = written.Count - 1; i >= 0; i--)
                {
                    try { if (File.Exists(written[i].FilePath)) File.Delete(written[i].FilePath); } catch { }
                }
                throw new VaultException("BACKUP_FAILED");
            }
            foreach (var item in written)
            {
                try { ZoneBackups.RotateZoneBackups(ZoneBackups.GetZoneBackupDir(_backupDir, item.Category), _retention); } catch { }
            }
            if (onSuccess != null) onSuccess();
            var result = new JObject();
            result["state"] = GetState();
            return result;
        }

        public JObject BackupNow(JToken categoryToken)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            bool hasCategory = categoryToken != null && categoryToken.Type != JTokenType.Null && categoryToken.Type != JTokenType.Undefined;
            string category = null;
            if (hasCategory)
            {
                category = JsonUtil.Str(categoryToken);
                TextUtil.NormalizeCategory(category);
            }
            var nowIso = NowIso();

            if (_agentOnly && !_unlocked)
            {
                if (hasCategory && category == "self") throw new VaultException("NOT_INITIALIZED");
                AssertAccess("zero");
                var fresh = RefreshZeroFromDisk();
                return WriteBackupBatch(new List<BackupItem> { new BackupItem { Category = "zero", File = fresh.File } }, nowIso, () =>
                {
                    _fileZero = fresh.File;
                    _vaultZero = fresh.Vault;
                    _zeroAvailable = true;
                    _zeroError = null;
                });
            }

            if (hasCategory && category == "self")
            {
                AssertAccess("self");
                return WriteBackupBatch(new List<BackupItem> { new BackupItem { Category = "self", File = _fileSelf } }, nowIso, null);
            }
            if (hasCategory && category == "zero")
            {
                AssertAccess("zero");
                var fresh = RefreshZeroFromDisk();
                return WriteBackupBatch(new List<BackupItem> { new BackupItem { Category = "zero", File = fresh.File } }, nowIso, () =>
                {
                    _fileZero = fresh.File;
                    _vaultZero = fresh.Vault;
                    _zeroAvailable = true;
                    _zeroError = null;
                });
            }

            // 省略 category：备份所有当前可用且已解锁区；zero 不可用时只备份 self。
            var items = new List<BackupItem> { new BackupItem { Category = "self", File = _fileSelf } };
            FreshZero freshZero = null;
            if (_zeroAvailable && _keyZero != null)
            {
                try { freshZero = RefreshZeroFromDisk(); items.Add(new BackupItem { Category = "zero", File = freshZero.File }); }
                catch { freshZero = null; }
            }
            var fz = freshZero;
            return WriteBackupBatch(items, nowIso, () =>
            {
                if (fz != null)
                {
                    _fileZero = fz.File;
                    _vaultZero = fz.Vault;
                    _zeroAvailable = true;
                    _zeroError = null;
                }
            });
        }

        public List<BackupMeta> ListBackups(JToken categoryToken)
        {
            if (categoryToken == null || categoryToken.Type == JTokenType.Null || categoryToken.Type == JTokenType.Undefined)
            {
                return ZoneBackups.ListAllZoneBackups(_backupDir);
            }
            var category = JsonUtil.Str(categoryToken);
            TextUtil.NormalizeCategory(category);
            return ListZoneBackups(category);
        }

        public List<BackupMeta> ListZoneBackups(string category)
        {
            TextUtil.NormalizeCategory(category);
            return ZoneBackups.ListZoneBackups(_backupDir, category);
        }

        private VaultFileInfo ReadSelfFileForSnapshot(out byte[] raw)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(SelfVaultPath); }
            catch { throw new VaultException("CORRUPTED_VAULT"); }
            var text = TextUtil.FromUtf8(bytes);
            JToken token;
            VaultFileInfo file;
            try
            {
                if (!JsonUtil.TryParse(text, out token)) throw new VaultException("CORRUPTED_VAULT");
                file = Envelope.DecodeVaultFile(token, "self");
            }
            catch
            {
                throw new VaultException("CORRUPTED_VAULT");
            }
            raw = bytes;
            return file;
        }

        private BackupMeta RestoreZoneFile(string category, JObject targetFile, VaultFileInfo currentFile, DateTime nowUtc)
        {
            JObject backupObj;
            try
            {
                backupObj = ZoneBackups.CreateZoneBackupObject(category, currentFile.Raw, JsonUtil.ToIsoUtc(nowUtc));
            }
            catch
            {
                throw new VaultException("RESTORE_FAILED");
            }
            BackupMeta meta;
            try
            {
                meta = ZoneBackups.WriteZoneBackup(_backupDir, backupObj, _retention, false);
            }
            catch
            {
                throw new VaultException("BACKUP_FAILED", "恢复前自动备份当前数据失败，未做任何修改");
            }
            try
            {
                AtomicFile.WriteAtomic(VaultPath(category), targetFile.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch
            {
                try { if (File.Exists(meta.FilePath)) File.Delete(meta.FilePath); } catch { }
                throw new VaultException("RESTORE_FAILED", "写入恢复后的密钥库失败，当前数据未改动");
            }
            try { ZoneBackups.RotateZoneBackups(ZoneBackups.GetZoneBackupDir(_backupDir, category), _retention); } catch { }
            return meta;
        }

        public JObject RestoreBackup(JToken payload)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            if (payload == null || payload.Type != JTokenType.Object) throw new VaultException("VALIDATION_ERROR");
            var obj = (JObject)payload;
            var category = JsonUtil.Str(obj, "category");
            var id = JsonUtil.Str(obj, "id");
            var password = JsonUtil.Str(obj, "password");
            TextUtil.NormalizeCategory(category);
            AssertAccess(category);

            var record = ZoneBackups.ReadZoneBackup(_backupDir, category, id);
            var backup = record.Backup;
            var nowUtc = _nowUtc();

            if (category == "self")
            {
                if (!Validation.IsValidUnlockPassword(password))
                {
                    throw new VaultException("INVALID_PASSWORD", "主密码错误，无法恢复备份");
                }
                byte[] dek = null;
                VaultData plain;
                try
                {
                    try
                    {
                        dek = Envelope.UnwrapPasswordProtection("self", backup["vault"]["keyProtection"], password);
                    }
                    catch (VaultException ex)
                    {
                        if (ex.Code == "INVALID_PASSWORD") throw new VaultException("INVALID_PASSWORD", "主密码错误，无法恢复备份");
                        throw new VaultException("RESTORE_FAILED", "备份文件已损坏或格式非法，无法恢复");
                    }
                    catch
                    {
                        throw new VaultException("RESTORE_FAILED", "备份文件已损坏或格式非法，无法恢复");
                    }
                    try
                    {
                        plain = Envelope.DecryptPayload(backup["vault"], dek, "self", "RESTORE_FAILED", "备份文件已损坏或被篡改，无法恢复");
                    }
                    catch (VaultException ex)
                    {
                        if (ex.Code == "RESTORE_FAILED") throw;
                        throw new VaultException("RESTORE_FAILED", "备份文件已损坏或被篡改，无法恢复");
                    }
                    catch
                    {
                        throw new VaultException("RESTORE_FAILED", "备份文件已损坏或被篡改，无法恢复");
                    }
                    byte[] curRaw;
                    VaultFileInfo curFile;
                    try
                    {
                        curFile = ReadSelfFileForSnapshot(out curRaw);
                    }
                    catch
                    {
                        throw new VaultException("RESTORE_FAILED", "当前私人区密钥库文件异常，无法创建恢复前安全快照");
                    }
                    RestoreZoneFile("self", (JObject)backup["vault"], curFile, nowUtc);
                }
                catch (VaultException)
                {
                    Sodium.Zero(dek);
                    throw;
                }
                catch
                {
                    Sodium.Zero(dek);
                    throw new VaultException("RESTORE_FAILED");
                }
                if (_keySelf != null) Sodium.Zero(_keySelf);
                _keySelf = dek;
                _fileSelf = Envelope.DecodeVaultFile(backup["vault"], "self");
                _vaultSelf = new VaultData { Entries = plain.Entries, UpdatedAt = plain.UpdatedAt };
                var resultSelf = new JObject();
                resultSelf["state"] = GetState();
                return resultSelf;
            }

            // zero restore：无需主密码，使用当前 DPAPI 托管 DEK 验证备份并恢复。
            VaultData plainZero;
            try
            {
                plainZero = Envelope.DecryptPayload(backup["vault"], _keyZero, "zero", "RESTORE_FAILED", "备份文件无法用当前托管区密钥解密，恢复已取消");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "RESTORE_FAILED") throw;
                throw new VaultException("RESTORE_FAILED", "备份文件已损坏或被篡改，无法恢复");
            }
            catch
            {
                throw new VaultException("RESTORE_FAILED", "备份文件已损坏或被篡改，无法恢复");
            }
            FreshZero current;
            try
            {
                current = RefreshZeroFromDisk();
            }
            catch (VaultException)
            {
                throw;
            }
            catch
            {
                throw new VaultException("RESTORE_FAILED");
            }
            var targetFile = (JObject)backup["vault"];
            RestoreZoneFile("zero", targetFile, current.File, nowUtc);
            _fileZero = Envelope.DecodeVaultFile(targetFile, "zero");
            _vaultZero = new VaultData { Entries = plainZero.Entries, UpdatedAt = plainZero.UpdatedAt };
            _zeroAvailable = true;
            _zeroError = null;
            var resultZero = new JObject();
            resultZero["state"] = GetState();
            return resultZero;
        }

        // ---------------------------------------------------------------------
        // 主密码与恢复码
        // ---------------------------------------------------------------------
        private VaultFileInfo ReadSelfFileForPassword(out byte[] rawBytes)
        {
            try { rawBytes = File.ReadAllBytes(SelfVaultPath); }
            catch { throw new VaultException("CORRUPTED_VAULT", "私人区密钥库文件缺失或无法读取"); }
            var raw = TextUtil.FromUtf8(rawBytes);
            JToken token;
            if (!JsonUtil.TryParse(raw, out token))
            {
                throw new VaultException("CORRUPTED_VAULT", "私人区密钥库文件已损坏或格式非法：不是有效 JSON");
            }
            try
            {
                return Envelope.DecodeVaultFile(token, "self");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "CORRUPTED_VAULT") throw;
                throw new VaultException("CORRUPTED_VAULT");
            }
        }

        public JObject ChangeMasterPassword(JToken payload)
        {
            AssertUnlocked();
            var obj = payload as JObject;
            JToken oldToken = obj == null ? null : JsonUtil.Prop(obj, "oldPassword");
            JToken newToken = obj == null ? null : JsonUtil.Prop(obj, "newPassword");
            var newPassword = Validation.ValidateNewPassword(newToken);
            var oldPassword = JsonUtil.Str(oldToken);
            if (!Validation.IsValidUnlockPassword(oldPassword))
            {
                throw new VaultException("INVALID_PASSWORD", "当前主密码错误，无法修改");
            }
            byte[] rawBytes;
            var file = ReadSelfFileForPassword(out rawBytes);

            byte[] dek = null;
            try
            {
                VaultData plain;
                try
                {
                    try
                    {
                        dek = Envelope.UnwrapPasswordProtection("self", file.KeyProtection, oldPassword);
                    }
                    catch (VaultException ex)
                    {
                        if (ex.Code == "INVALID_PASSWORD") throw new VaultException("INVALID_PASSWORD", "当前主密码错误，无法修改");
                        throw new VaultException("CORRUPTED_VAULT");
                    }
                    catch
                    {
                        throw new VaultException("CORRUPTED_VAULT");
                    }
                    try
                    {
                        plain = Envelope.DecryptPayload(file.Raw, dek, "self", "CORRUPTED_VAULT", "私人区密钥库数据已损坏或被篡改，无法修改主密码");
                    }
                    catch (VaultException)
                    {
                        throw;
                    }
                    catch
                    {
                        throw new VaultException("CORRUPTED_VAULT");
                    }
                    if (oldPassword == newPassword)
                    {
                        throw new VaultException("VALIDATION_ERROR", "新主密码不能与当前主密码相同");
                    }
                    var nowIso = NowIso();
                    var newProtection = Envelope.CreatePasswordProtection("self", dek, newPassword);
                    var newFile = Envelope.BuildVaultFile("self", dek, plain.Entries, nowIso, newProtection, file.Recovery);
                    CommitZoneVault("self", rawBytes, newFile, new VaultData { Entries = plain.Entries, UpdatedAt = nowIso },
                        new CommitOptions { BackupFailMessage = "自动备份失败，已撤销修改主密码，原主密码仍然有效" });
                }
                catch (VaultException)
                {
                    Sodium.Zero(dek);
                    throw;
                }
                catch
                {
                    Sodium.Zero(dek);
                    throw new VaultException("INTERNAL_ERROR", "修改主密码失败，原主密码仍然有效，请重试");
                }
            }
            catch (VaultException ex)
            {
                if (ex.Code == "INTERNAL_ERROR") throw;
                throw;
            }
            if (_keySelf != null) Sodium.Zero(_keySelf);
            _keySelf = dek;
            var result = new JObject();
            result["state"] = GetState();
            return result;
        }

        public JObject ResetSelfPasswordWithRecovery(JToken payload)
        {
            var obj = payload as JObject;
            JToken codeToken = obj == null ? null : JsonUtil.Prop(obj, "recoveryCode");
            JToken newToken = obj == null ? null : JsonUtil.Prop(obj, "newPassword");
            var newPassword = Validation.ValidateNewPassword(newToken);
            if (!IsInitialized()) throw new VaultException("NOT_INITIALIZED");
            byte[] rawBytes;
            var file = ReadSelfFileForPassword(out rawBytes);

            byte[] dek = null;
            VaultData plain;
            try
            {
                try
                {
                    dek = Envelope.UnwrapRecoveryWrap("self", file.Recovery, JsonUtil.Str(codeToken));
                }
                catch (VaultException ex)
                {
                    if (ex.Code == "CORRUPTED_VAULT") throw;
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                catch
                {
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                try
                {
                    plain = Envelope.DecryptPayload(file.Raw, dek, "self", "INVALID_RECOVERY_CODE", "恢复码不正确或数据已损坏");
                }
                catch (VaultException ex)
                {
                    if (ex.Code == "INVALID_RECOVERY_CODE") throw;
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                catch
                {
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                var nowIso = NowIso();
                var newProtection = Envelope.CreatePasswordProtection("self", dek, newPassword);
                var newFile = Envelope.BuildVaultFile("self", dek, plain.Entries, nowIso, newProtection, file.Recovery);
                CommitZoneVault("self", rawBytes, newFile, new VaultData { Entries = plain.Entries, UpdatedAt = nowIso },
                    new CommitOptions { BackupFailMessage = "自动备份失败，未重置主密码，原密码仍然有效" });
            }
            catch (VaultException ex)
            {
                Sodium.Zero(dek);
                if (ex.Code == "WEAK_PASSWORD" || ex.Code == "VALIDATION_ERROR" || ex.Code == "NOT_INITIALIZED") throw;
                if (ex.Code == "CORRUPTED_VAULT" && ex.Message != null && ex.Message.StartsWith("私人区密钥库文件", StringComparison.Ordinal)) throw;
                throw;
            }
            catch
            {
                Sodium.Zero(dek);
                throw new VaultException("INTERNAL_ERROR", "重置主密码失败，未做任何修改");
            }

            if (_keySelf != null) Sodium.Zero(_keySelf);
            if (_keyZero != null) Sodium.Zero(_keyZero);
            _keySelf = dek;
            _keyZero = null;
            _fileZero = null;
            _vaultZero = new VaultData { Entries = new List<EntryInfo>(), UpdatedAt = null };
            _unlocked = true;
            _agentOnly = false;
            _zeroAvailable = false;
            _zeroError = null;
            try
            {
                var loaded = LoadZeroWithAgentKey();
                _keyZero = loaded.Dek;
                _fileZero = loaded.File;
                _vaultZero = loaded.Vault;
                _zeroAvailable = true;
                _zeroError = null;
            }
            catch (VaultException ex)
            {
                _zeroError = !string.IsNullOrEmpty(ex.Message) ? ex.Message : "托管区密钥不可用，请使用恢复码恢复";
            }
            catch
            {
                _zeroError = "托管区密钥不可用，请使用恢复码恢复";
            }
            var result = new JObject();
            result["state"] = GetState();
            return result;
        }

        public JObject ResetRecoveryCode(string category)
        {
            if (!_unlocked && !_agentOnly) throw new VaultException("NOT_INITIALIZED");
            TextUtil.NormalizeCategory(category);
            AssertAccess(category);

            VaultFileInfo baseFile;
            byte[] prevRaw;
            VaultData baseVault;
            if (category == "zero")
            {
                var fresh = RefreshZeroFromDisk();
                baseFile = fresh.File;
                prevRaw = Encoding.UTF8.GetBytes(fresh.Raw);
                baseVault = fresh.Vault;
            }
            else
            {
                baseFile = _fileSelf;
                prevRaw = ReadSelfRawForRollback();
                baseVault = _vaultSelf;
            }

            string newRecoveryCode = null;
            try
            {
                newRecoveryCode = Envelope.GenerateRecoveryCode();
                var newRecovery = Envelope.CreateRecoveryWrap(category, category == "zero" ? _keyZero : _keySelf, newRecoveryCode);
                var nowIso = NowIso();
                var newFile = Envelope.BuildVaultFile(category, category == "zero" ? _keyZero : _keySelf, baseVault.Entries, nowIso, baseFile.KeyProtection, newRecovery);
                CommitZoneVault(category, prevRaw, newFile, new VaultData { Entries = baseVault.Entries, UpdatedAt = nowIso },
                    new CommitOptions { BackupFailMessage = "自动备份失败，恢复码未重置，原恢复码仍然有效" });
            }
            catch (VaultException)
            {
                throw;
            }
            catch
            {
                throw new VaultException("INTERNAL_ERROR", "重置恢复码失败，原恢复码仍然有效");
            }
            var result = new JObject();
            result["state"] = GetState();
            result["recoveryCode"] = newRecoveryCode;
            return result;
        }

        public bool RecoverAgentKey(string recoveryCode)
        {
            if (!IsInitialized()) throw new VaultException("NOT_INITIALIZED");
            string raw;
            VaultFileInfo file = ReadZeroFileFromDiskForLoad(out raw);

            byte[] dek = null;
            VaultData plain;
            try
            {
                try
                {
                    dek = Envelope.UnwrapRecoveryWrap("zero", file.Recovery, recoveryCode);
                }
                catch (VaultException ex)
                {
                    if (ex.Code == "CORRUPTED_VAULT") throw;
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                catch
                {
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                try
                {
                    plain = Envelope.DecryptPayload(file.Raw, dek, "zero", "INVALID_RECOVERY_CODE", "恢复码不正确或数据已损坏");
                }
                catch (VaultException ex)
                {
                    if (ex.Code == "INVALID_RECOVERY_CODE") throw;
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
                catch
                {
                    throw new VaultException("INVALID_RECOVERY_CODE");
                }
            }
            catch (VaultException ex)
            {
                Sodium.Zero(dek);
                throw;
            }
            catch
            {
                Sodium.Zero(dek);
                throw new VaultException("INVALID_RECOVERY_CODE");
            }

            string protectedBlob;
            try
            {
                protectedBlob = ProtectAgentKey(dek);
            }
            catch (VaultException)
            {
                Sodium.Zero(dek);
                throw;
            }
            catch
            {
                Sodium.Zero(dek);
                throw new VaultException("AGENT_KEY_UNAVAILABLE");
            }
            var shell = BuildAgentShell(protectedBlob);
            try
            {
                Directory.CreateDirectory(_dataDir);
                AtomicFile.WriteAtomic(AgentKeyPath, shell.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch
            {
                Sodium.Zero(dek);
                throw new VaultException("AGENT_KEY_UNAVAILABLE", "托管区密钥保存失败，请检查数据目录");
            }

            if ((_unlocked || _agentOnly))
            {
                if (_keyZero != null) Sodium.Zero(_keyZero);
                _keyZero = dek;
                _fileZero = file;
                _vaultZero = new VaultData { Entries = plain.Entries, UpdatedAt = plain.UpdatedAt };
                _zeroAvailable = true;
                _zeroError = null;
            }
            else
            {
                Sodium.Zero(dek);
            }
            return true;
        }
    }
}
