using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace KeyCoffer.Core
{
    internal static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool MoveFileExW(string existingFileName, string newFileName, int flags);

        public const int MOVEFILE_REPLACE_EXISTING = 0x1;
        public const int MOVEFILE_WRITE_THROUGH = 0x8;
    }

    internal static class PathUtil
    {
        public static string Resolve(string value)
        {
            var full = Path.GetFullPath(value);
            // 与 Node path.resolve 一致：去掉非根路径末尾的分隔符
            while (full.Length > 3 && (full.EndsWith("\\", StringComparison.Ordinal) || full.EndsWith("/", StringComparison.Ordinal)))
            {
                var root = Path.GetPathRoot(full);
                if (full.Length <= (root == null ? 0 : root.Length)) break;
                full = full.Substring(0, full.Length - 1);
            }
            return full;
        }

        public static bool SamePath(string a, string b)
        {
            try
            {
                var left = Resolve(a);
                var right = Resolve(b);
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsRegularFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.Directory) != 0) return false;
                if ((attrs & FileAttributes.ReparsePoint) != 0) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    internal static class AtomicFile
    {
        private static int Pid
        {
            get
            {
                try { return System.Diagnostics.Process.GetCurrentProcess().Id; }
                catch { return 0; }
            }
        }

        /// <summary>同目录临时文件 → 写 UTF-8 → fsync → 原子替换；失败清理临时文件并抛出原异常。</summary>
        public static void WriteAtomic(string filePath, string data)
        {
            var dir = Path.GetDirectoryName(filePath);
            var baseName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(dir)) dir = ".";
            var tmpPath = Path.Combine(dir, "." + baseName + "." + Pid.ToString(CultureInfo.InvariantCulture) + "." + TextUtil.RandomHex(6) + ".tmp");
            FileStream fs = null;
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(data ?? string.Empty);
                fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.Write(bytes, 0, bytes.Length);
                try { fs.Flush(true); } catch { }
                fs.Dispose();
                fs = null;
                if (!NativeMethods.MoveFileExW(tmpPath, filePath, NativeMethods.MOVEFILE_REPLACE_EXISTING | NativeMethods.MOVEFILE_WRITE_THROUGH))
                {
                    throw new IOException("atomic rename failed", Marshal.GetLastWin32Error());
                }
            }
            catch
            {
                if (fs != null)
                {
                    try { fs.Dispose(); } catch { }
                }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        public static void WriteAtomicBytes(string filePath, byte[] data)
        {
            if (data == null) data = new byte[0];
            var dir = Path.GetDirectoryName(filePath);
            var baseName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(dir)) dir = ".";
            var tmpPath = Path.Combine(dir, "." + baseName + "." + Pid.ToString(CultureInfo.InvariantCulture) + "." + TextUtil.RandomHex(6) + ".tmp");
            FileStream fs = null;
            try
            {
                fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.Write(data, 0, data.Length);
                try { fs.Flush(true); } catch { }
                fs.Dispose();
                fs = null;
                if (!NativeMethods.MoveFileExW(tmpPath, filePath, NativeMethods.MOVEFILE_REPLACE_EXISTING | NativeMethods.MOVEFILE_WRITE_THROUGH))
                {
                    throw new IOException("atomic rename failed", Marshal.GetLastWin32Error());
                }
            }
            catch
            {
                if (fs != null)
                {
                    try { fs.Dispose(); } catch { }
                }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        /// <summary>创建目录并用临时探测文件验证可写，探测文件随即删除。</summary>
        public static void ProbeWritableDirectory(string dir)
        {
            string probePath = null;
            try
            {
                Directory.CreateDirectory(dir);
                if (!Directory.Exists(dir)) throw new IOException("not a directory");
                probePath = Path.Combine(dir, ".keycoffer-write-probe-" + Pid.ToString(CultureInfo.InvariantCulture) + "-" + TextUtil.RandomHex(8) + ".tmp");
                using (var fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var data = Encoding.UTF8.GetBytes("keycoffer-write-probe");
                    fs.Write(data, 0, data.Length);
                    try { fs.Flush(true); } catch { }
                }
                File.Delete(probePath);
                probePath = null;
            }
            catch
            {
                if (probePath != null)
                {
                    try { if (File.Exists(probePath)) File.Delete(probePath); } catch { }
                }
                throw;
            }
        }

        public static string ReadAllTextUtf8(string path)
        {
            var bytes = File.ReadAllBytes(path);
            return new UTF8Encoding(false, false).GetString(bytes);
        }
    }

    internal static class AppSettings
    {
        public const int SettingsVersion = 1;
        public const string SettingsFileName = "settings.json";
        public const long MaxSettingsBytes = 64 * 1024;

        public static string ValidateDataDir(string dataDir)
        {
            if (dataDir == null || dataDir.IndexOf('\0') >= 0 || dataDir.Trim().Length == 0)
            {
                throw new VaultException("VALIDATION_ERROR", "数据目录不合法");
            }
            try
            {
                return PathUtil.Resolve(dataDir.Trim());
            }
            catch
            {
                throw new VaultException("VALIDATION_ERROR", "数据目录不合法");
            }
        }

        public static string ValidateBackupDirectory(string value)
        {
            if (value == null)
            {
                throw new VaultException("VALIDATION_ERROR", "备份目录必须是字符串");
            }
            if (value.IndexOf('\0') >= 0)
            {
                throw new VaultException("VALIDATION_ERROR", "备份目录包含非法空字符");
            }
            var trimmed = value.Trim();
            if (trimmed.Length == 0)
            {
                throw new VaultException("VALIDATION_ERROR", "备份目录不能为空");
            }
            try
            {
                return PathUtil.Resolve(trimmed);
            }
            catch
            {
                throw new VaultException("VALIDATION_ERROR", "备份目录不合法");
            }
        }

        public static string GetSettingsPath(string dataDir)
        {
            return Path.Combine(ValidateDataDir(dataDir), SettingsFileName);
        }

        /// <summary>读取 settings.json 的 backupDir；任何异常/缺失/非法都安全回退为空字符串。</summary>
        public static string ReadBackupDir(string dataDir)
        {
            try
            {
                var path = GetSettingsPath(dataDir);
                if (!PathUtil.IsRegularFile(path)) return string.Empty;
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxSettingsBytes) return string.Empty;
                var raw = AtomicFile.ReadAllTextUtf8(path);
                JToken token;
                if (!JsonUtil.TryParse(raw, out token)) return string.Empty;
                if (!JsonUtil.HasExactKeys(token, "version", "backupDir")) return string.Empty;
                var obj = (JObject)token;
                if (!JsonUtil.NumEquals(obj["version"], SettingsVersion)) return string.Empty;
                var backupDir = JsonUtil.Str(obj, "backupDir");
                if (backupDir == null || backupDir.Length == 0) return string.Empty;
                return ValidateBackupDirectory(backupDir);
            }
            catch
            {
                return string.Empty;
            }
        }

        public static void WriteBackupDir(string dataDir, string backupDir)
        {
            var dir = ValidateDataDir(dataDir);
            var normalized = ValidateBackupDirectory(backupDir);
            var obj = new JObject();
            obj["version"] = SettingsVersion;
            obj["backupDir"] = normalized;
            var targetPath = Path.Combine(dir, SettingsFileName);
            try
            {
                Directory.CreateDirectory(dir);
                AtomicFile.WriteAtomic(targetPath, obj.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch (VaultException)
            {
                throw;
            }
            catch
            {
                throw new VaultException("BACKUP_FAILED", "无法保存应用设置");
            }
        }
    }

    internal sealed class BackupName
    {
        public string FileName;
        public string Stamp;
        public long Seq;
        public long StampKey;
    }

    internal static class ZoneBackups
    {
        public const string ZoneBackupFormat = "keycoffer.zone-backup";
        private const string LegacyZoneBackupFormat = "zerovault.zone-backup";
        public const int ZoneBackupVersion = 2;
        public const string ZoneBackupExt = ".zvb";
        public const int DefaultRetention = 3;
        public const long MaxBackupBytes = 16L * 1024L * 1024L;

        private static readonly Regex NameRe = new Regex(
            @"^(?:keycoffer|zerovault)-(\d{4})(\d{2})(\d{2})-(\d{2})(\d{2})(\d{2})-(\d{3})(?:-(\d+))?\.zvb$",
            RegexOptions.CultureInvariant);

        public static BackupName ParseBackupName(string fileName)
        {
            if (fileName == null) return null;
            Match m;
            try { m = NameRe.Match(fileName); }
            catch { return null; }
            if (!m.Success) return null;
            long seq = 1;
            bool hasSuffix = m.Groups[8].Success;
            if (hasSuffix)
            {
                if (!long.TryParse(m.Groups[8].Value, NumberStyles.None, CultureInfo.InvariantCulture, out seq)) return null;
                if (seq < 1 || seq > 9007199254740991L) return null;
                if (seq < 2) return null;
            }
            long stampKey;
            var keyText = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + m.Groups[4].Value + m.Groups[5].Value + m.Groups[6].Value + m.Groups[7].Value;
            if (!long.TryParse(keyText, NumberStyles.None, CultureInfo.InvariantCulture, out stampKey)) return null;
            return new BackupName
            {
                FileName = fileName,
                Stamp = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + "-" + m.Groups[4].Value + m.Groups[5].Value + m.Groups[6].Value + "-" + m.Groups[7].Value,
                Seq = seq,
                StampKey = stampKey
            };
        }

        public static bool IsValidBackupName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (fileName.IndexOf('\\') >= 0 || fileName.IndexOf('/') >= 0 || fileName.IndexOf(':') >= 0) return false;
            if (Path.GetFileName(fileName) != fileName) return false;
            return ParseBackupName(fileName) != null;
        }

        public static string FormatLocalStamp(DateTime localTime)
        {
            return localTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        }

        public static string NormalizeRoot(string backupRoot)
        {
            if (string.IsNullOrEmpty(backupRoot) || backupRoot.Trim().Length == 0)
            {
                throw new VaultException("VALIDATION_ERROR", "备份目录不合法");
            }
            return PathUtil.Resolve(backupRoot);
        }

        public static string GetZoneBackupDir(string backupRoot, string category)
        {
            TextUtil.NormalizeCategory(category);
            return Path.Combine(NormalizeRoot(backupRoot), category);
        }

        private static VaultException MakeCorrupt(string detail, string code)
        {
            if (code == "CORRUPTED_VAULT") return new VaultException("CORRUPTED_VAULT", "备份文件格式非法：" + detail);
            return new VaultException(code ?? "RESTORE_FAILED", "备份文件已损坏或格式非法：" + detail);
        }

        public static JObject CreateZoneBackupObject(string category, JObject vault, string createdAt)
        {
            TextUtil.NormalizeCategory(category);
            if (string.IsNullOrEmpty(createdAt) || !JsonUtil.IsValidIso(createdAt))
            {
                throw new VaultException("INTERNAL_ERROR", "备份创建时间不合法");
            }
            var o = new JObject();
            o["format"] = ZoneBackupFormat;
            o["version"] = ZoneBackupVersion;
            o["category"] = category;
            o["createdAt"] = createdAt;
            o["vault"] = vault.DeepClone();
            return o;
        }

        public static JObject AssertZoneBackupObject(JToken backupToken, string expectedCategory, string errorCode = "RESTORE_FAILED")
        {
            if (expectedCategory != null && !TextUtil.IsCategory(expectedCategory))
            {
                throw new VaultException("VALIDATION_ERROR", "备份区域类别不合法");
            }
            if (!JsonUtil.HasExactKeys(backupToken, "format", "version", "category", "createdAt", "vault"))
            {
                throw MakeCorrupt("顶层字段不完整或存在多余字段", errorCode);
            }
            var backup = (JObject)backupToken;
            var format = JsonUtil.Str(backup, "format");
            if (format != ZoneBackupFormat && format != LegacyZoneBackupFormat) throw MakeCorrupt("format 不受支持", errorCode);
            if (!JsonUtil.NumEquals(backup["version"], ZoneBackupVersion)) throw MakeCorrupt("version 不受支持", errorCode);
            var category = JsonUtil.Str(backup, "category");
            if (!TextUtil.IsCategory(category)) throw MakeCorrupt("category 不合法", errorCode);
            if (expectedCategory != null && category != expectedCategory) throw MakeCorrupt("备份分类与所在区域不匹配", errorCode);
            var createdAt = JsonUtil.Str(backup, "createdAt");
            if (string.IsNullOrEmpty(createdAt) || !JsonUtil.IsValidIso(createdAt)) throw MakeCorrupt("createdAt 不合法", errorCode);
            try
            {
                Envelope.DecodeVaultFile(backup["vault"], category, "CORRUPTED_VAULT");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "VALIDATION_ERROR") throw new VaultException("VALIDATION_ERROR", ex.Message);
                throw MakeCorrupt(ex.Message, errorCode);
            }
            return backup;
        }

        public static BackupMeta WriteZoneBackup(string backupRoot, JObject backupObj, int retention, bool rotate)
        {
            if (retention <= 0) retention = DefaultRetention;
            var category = backupObj == null ? null : JsonUtil.Str(backupObj, "category");
            if (!TextUtil.IsCategory(category)) throw new VaultException("BACKUP_FAILED", "备份区域类别不合法");
            try
            {
                AssertZoneBackupObject(backupObj, category, "BACKUP_FAILED");
            }
            catch (VaultException ex)
            {
                if (ex.Code == "VALIDATION_ERROR") throw;
                throw new VaultException("BACKUP_FAILED", "待写入的备份数据格式非法");
            }
            string root;
            string zoneDir;
            string stamp;
            try
            {
                root = NormalizeRoot(backupRoot);
                zoneDir = Path.Combine(root, category);
                DateTime local;
                if (!JsonUtil.TryParseDate(JsonUtil.Str(backupObj, "createdAt"), out local)) throw new VaultException("BACKUP_FAILED");
                stamp = FormatLocalStamp(local);
                Directory.CreateDirectory(zoneDir);
            }
            catch (VaultException) { throw; }
            catch
            {
                throw new VaultException("BACKUP_FAILED");
            }

            long seq = 1;
            string fileName = "";
            string filePath = "";
            for (; seq <= 1000000; seq++)
            {
                fileName = seq == 1 ? "keycoffer-" + stamp + ".zvb" : "keycoffer-" + stamp + "-" + seq.ToString(CultureInfo.InvariantCulture) + ".zvb";
                filePath = Path.Combine(zoneDir, fileName);
                if (!File.Exists(filePath) && !Directory.Exists(filePath)) break;
            }
            if (seq > 1000000) throw new VaultException("BACKUP_FAILED");

            var serialized = backupObj.ToString(Newtonsoft.Json.Formatting.None);
            try
            {
                AtomicFile.WriteAtomic(filePath, serialized);
            }
            catch
            {
                throw new VaultException("BACKUP_FAILED");
            }

            if (rotate)
            {
                try { RotateZoneBackups(zoneDir, retention); } catch { }
            }

            var bytes = new UTF8Encoding(false).GetBytes(serialized);
            return new BackupMeta
            {
                Id = category + ":" + fileName,
                Category = category,
                FileName = fileName,
                FilePath = filePath,
                CreatedAt = JsonUtil.Str(backupObj, "createdAt"),
                SizeBytes = bytes.LongLength,
                IncludeFilePath = true
            };
        }

        private static BackupMeta ReadBackupMetadataFromFile(string category, string fileName, string filePath)
        {
            try
            {
                if (!PathUtil.IsRegularFile(filePath)) return null;
                var info = new FileInfo(filePath);
                long size = info.Length;
                if (size <= 0 || size > MaxBackupBytes) return null;
                var raw = AtomicFile.ReadAllTextUtf8(filePath);
                JToken parsed;
                if (!JsonUtil.TryParse(raw, out parsed)) return null;
                AssertZoneBackupObject(parsed, category, "CORRUPTED_VAULT");
                return new BackupMeta
                {
                    Id = category + ":" + fileName,
                    Category = category,
                    FileName = fileName,
                    CreatedAt = JsonUtil.Str((JObject)parsed, "createdAt"),
                    SizeBytes = size,
                    IncludeFilePath = false
                };
            }
            catch
            {
                return null;
            }
        }

        private static DateTime ParseUtcOrMin(string text)
        {
            DateTime utc;
            if (JsonUtil.TryParseDateUtc(text, out utc)) return utc;
            return DateTime.MinValue;
        }

        public static List<BackupMeta> ListZoneBackups(string backupRoot, string category)
        {
            var zoneDir = GetZoneBackupDir(backupRoot, category);
            var result = new List<BackupMeta>();
            string[] names;
            try
            {
                if (!Directory.Exists(zoneDir)) return result;
                names = Directory.GetFiles(zoneDir, "*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return result;
            }
            var items = new List<Tuple<BackupMeta, BackupName, DateTime>>();
            foreach (var full in names)
            {
                var name = Path.GetFileName(full);
                var parsedName = ParseBackupName(name);
                if (parsedName == null) continue;
                if (!PathUtil.IsRegularFile(full)) continue;
                var meta = ReadBackupMetadataFromFile(category, name, full);
                if (meta == null) continue;
                items.Add(Tuple.Create(meta, parsedName, ParseUtcOrMin(meta.CreatedAt)));
            }
            items.Sort((a, b) =>
            {
                int c = b.Item3.CompareTo(a.Item3);
                if (c != 0) return c;
                c = b.Item2.StampKey.CompareTo(a.Item2.StampKey);
                if (c != 0) return c;
                c = b.Item2.Seq.CompareTo(a.Item2.Seq);
                if (c != 0) return c;
                return string.CompareOrdinal(b.Item1.FileName, a.Item1.FileName);
            });
            foreach (var it in items) result.Add(it.Item1);
            return result;
        }

        public static List<BackupMeta> ListAllZoneBackups(string backupRoot)
        {
            var merged = new List<Tuple<BackupMeta, int, BackupName, DateTime>>();
            foreach (var cat in new[] { "zero", "self" })
            {
                var list = ListZoneBackups(backupRoot, cat);
                for (int i = 0; i < list.Count; i++)
                {
                    merged.Add(Tuple.Create(list[i], i, ParseBackupName(list[i].FileName), ParseUtcOrMin(list[i].CreatedAt)));
                }
            }
            merged.Sort((a, b) =>
            {
                int c = b.Item4.CompareTo(a.Item4);
                if (c != 0) return c;
                long aStamp = a.Item3 == null ? 0 : a.Item3.StampKey;
                long bStamp = b.Item3 == null ? 0 : b.Item3.StampKey;
                if (aStamp != bStamp) return aStamp < bStamp ? 1 : -1;
                long aSeq = a.Item3 == null ? 0 : a.Item3.Seq;
                long bSeq = b.Item3 == null ? 0 : b.Item3.Seq;
                if (aSeq != bSeq) return bSeq.CompareTo(aSeq);
                if (a.Item1.Category != b.Item1.Category) return a.Item1.Category == "zero" ? -1 : 1;
                return a.Item2.CompareTo(b.Item2);
            });
            var result = new List<BackupMeta>(merged.Count);
            foreach (var m in merged) result.Add(m.Item1);
            return result;
        }

        public static List<string> RotateZoneBackups(string zoneDir, int retention)
        {
            int keep = retention > 0 ? retention : DefaultRetention;
            var removed = new List<string>();
            if (string.IsNullOrEmpty(zoneDir)) return removed;
            string[] names;
            try
            {
                if (!Directory.Exists(zoneDir)) return removed;
                names = Directory.GetFiles(zoneDir, "*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return removed;
            }
            var baseName = Path.GetFileName(zoneDir.TrimEnd('\\', '/'));
            var expectedCategory = TextUtil.IsCategory(baseName) ? baseName : null;
            var valid = new List<Tuple<string, string, BackupName>>();
            foreach (var full in names)
            {
                var name = Path.GetFileName(full);
                var parsed = ParseBackupName(name);
                if (parsed == null) continue;
                try
                {
                    if (!PathUtil.IsRegularFile(full)) continue;
                    long size = new FileInfo(full).Length;
                    if (size <= 0 || size > MaxBackupBytes) continue;
                    var raw = AtomicFile.ReadAllTextUtf8(full);
                    JToken obj;
                    if (!JsonUtil.TryParse(raw, out obj)) continue;
                    AssertZoneBackupObject(obj, expectedCategory, "CORRUPTED_VAULT");
                    valid.Add(Tuple.Create(name, full, parsed));
                }
                catch
                {
                    // 损坏或无法读取的备份不纳入轮转
                }
            }
            valid.Sort((a, b) =>
            {
                int c = b.Item3.StampKey.CompareTo(a.Item3.StampKey);
                if (c != 0) return c;
                c = b.Item3.Seq.CompareTo(a.Item3.Seq);
                if (c != 0) return c;
                return string.CompareOrdinal(b.Item1, a.Item1);
            });
            for (int i = keep; i < valid.Count; i++)
            {
                try
                {
                    File.Delete(valid[i].Item2);
                    removed.Add(valid[i].Item1);
                }
                catch
                {
                    // 单个旧备份删除失败不影响其余轮转
                }
            }
            return removed;
        }

        public static ZoneBackupRecord ReadZoneBackup(string backupRoot, string category, string id)
        {
            var zoneDir = GetZoneBackupDir(backupRoot, category);
            if (string.IsNullOrEmpty(id) || id.IndexOf('\0') >= 0) throw new VaultException("BACKUP_NOT_FOUND");
            var fileName = id;
            int colon = id.IndexOf(':');
            if (colon >= 0)
            {
                var prefix = id.Substring(0, colon);
                fileName = id.Substring(colon + 1);
                if (prefix != category) throw new VaultException("BACKUP_NOT_FOUND");
            }
            if (!IsValidBackupName(fileName)) throw new VaultException("BACKUP_NOT_FOUND");
            var filePath = Path.Combine(zoneDir, fileName);
            try
            {
                if (!PathUtil.SamePath(Path.GetDirectoryName(Path.GetFullPath(filePath)), zoneDir)) throw new VaultException("BACKUP_NOT_FOUND");
            }
            catch (VaultException) { throw; }
            catch { throw new VaultException("BACKUP_NOT_FOUND"); }

            if (!File.Exists(filePath))
            {
                if (Directory.Exists(filePath)) throw new VaultException("BACKUP_NOT_FOUND");
                throw new VaultException("BACKUP_NOT_FOUND");
            }
            if (!PathUtil.IsRegularFile(filePath))
            {
                // 目录或其他非普通文件
                try
                {
                    if ((File.GetAttributes(filePath) & FileAttributes.Directory) != 0) throw new VaultException("BACKUP_NOT_FOUND");
                }
                catch (VaultException) { throw; }
                catch { throw new VaultException("BACKUP_NOT_FOUND"); }
                throw new VaultException("BACKUP_NOT_FOUND");
            }
            long size;
            try { size = new FileInfo(filePath).Length; }
            catch { throw new VaultException("RESTORE_FAILED"); }
            if (size <= 0 || size > MaxBackupBytes)
            {
                throw new VaultException("RESTORE_FAILED", "备份文件已损坏或格式非法：文件大小异常");
            }
            string raw;
            try { raw = AtomicFile.ReadAllTextUtf8(filePath); }
            catch { throw new VaultException("RESTORE_FAILED"); }
            JToken token;
            if (!JsonUtil.TryParse(raw, out token))
            {
                throw new VaultException("RESTORE_FAILED", "备份文件已损坏或格式非法：不是有效 JSON");
            }
            var obj = AssertZoneBackupObject(token, category, "RESTORE_FAILED");
            return new ZoneBackupRecord
            {
                Id = category + ":" + fileName,
                Category = category,
                FileName = fileName,
                FilePath = filePath,
                CreatedAt = JsonUtil.Str(obj, "createdAt"),
                SizeBytes = size,
                Backup = obj
            };
        }
    }
}
