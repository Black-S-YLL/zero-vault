using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;

namespace KeyCoffer.Core
{
    internal static class TextUtil
    {
        public static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, true);

        public static byte[] Utf8(string s)
        {
            return new UTF8Encoding(false, false).GetBytes(s ?? string.Empty);
        }

        public static string FromUtf8(byte[] bytes, int offset, int count)
        {
            // 与 Node Buffer.toString('utf8') 一致：非法序列以 U+FFFD 替换而非抛错
            return new UTF8Encoding(false, false).GetString(bytes, offset, count);
        }

        public static string FromUtf8(byte[] bytes)
        {
            return new UTF8Encoding(false, false).GetString(bytes);
        }

        public static bool HasLoneSurrogate(string value)
        {
            if (value == null) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c >= 0xD800 && c <= 0xDBFF)
                {
                    char next = i + 1 < value.Length ? value[i + 1] : '\0';
                    if (next >= 0xDC00 && next <= 0xDFFF) { i++; continue; }
                    return true;
                }
                if (c >= 0xDC00 && c <= 0xDFFF) return true;
            }
            return false;
        }

        public static string NormalizeCategory(string category)
        {
            if (category != "zero" && category != "self")
            {
                throw new VaultException("VALIDATION_ERROR", "区域类别不合法，只能是 zero 或 self");
            }
            return category;
        }

        public static bool IsCategory(string category)
        {
            return category == "zero" || category == "self";
        }

        public static string NowIso()
        {
            return JsonUtil.ToIsoUtc(DateTime.UtcNow);
        }

        public static string RandomHex(int bytes)
        {
            var buf = Sodium.RandomBytes(bytes);
            var sb = new StringBuilder(bytes * 2);
            foreach (var b in buf) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    internal static class Envelope
    {
        public const string VaultFormat = "keycoffer.vault";
        public const int VaultVersion = 2;
        public const string KdfAlgorithm = "argon2id13";
        public const int KdfOpsLimit = 3;
        public const long KdfMemLimit = 64L * 1024L * 1024L;
        public const string CipherAlgorithm = "xchacha20poly1305-ietf";
        public const int SaltBytes = 16;
        public const int NonceBytes = 24;
        public const int KeyBytes = 32;
        public const int WrapCiphertextBytes = KeyBytes + 16;
        public const int RecoveryBytes = 20;
        public const string RecoveryAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        public const int RecoveryLength = 32;
        public const string AadPayloadPrefix = "keycoffer.vault.v2:";
        public const string AadPasswordWrapPrefix = "keycoffer.keywrap.v2:";
        public const string AadRecoveryWrapPrefix = "keycoffer.recovery.v2:";
        // Previous release's persisted wire markers. Read-only compatibility so existing
        // vaults and backups stay decryptable; all new or rewritten data uses KeyCoffer markers.
        private const string LegacyVaultFormat = "zerovault.vault";
        private const string LegacyAadPayloadPrefix = "zerovault.vault.v2:";
        private const string LegacyAadPasswordWrapPrefix = "zerovault.keywrap.v2:";
        private const string LegacyAadRecoveryWrapPrefix = "zerovault.recovery.v2:";

        private static readonly string[] VaultKeys = { "format", "version", "category", "updatedAt", "keyProtection", "recovery", "cipher", "ciphertext" };
        private static readonly string[] KdfKeys = { "algorithm", "opslimit", "memlimit", "salt" };
        private static readonly string[] WrapKeys = { "algorithm", "nonce", "ciphertext" };

        public static byte[] AadPayload(string category)
        {
            TextUtil.NormalizeCategory(category);
            return Encoding.UTF8.GetBytes(AadPayloadPrefix + category);
        }

        public static byte[] AadPasswordWrap(string category)
        {
            TextUtil.NormalizeCategory(category);
            return Encoding.UTF8.GetBytes(AadPasswordWrapPrefix + category + ":password");
        }

        public static byte[] AadRecoveryWrap(string category)
        {
            TextUtil.NormalizeCategory(category);
            return Encoding.UTF8.GetBytes(AadRecoveryWrapPrefix + category);
        }

        private static byte[] LegacyAadPayload(string category)
        {
            TextUtil.NormalizeCategory(category);
            return Encoding.UTF8.GetBytes(LegacyAadPayloadPrefix + category);
        }

        private static byte[] LegacyAadPasswordWrap(string category)
        {
            TextUtil.NormalizeCategory(category);
            return Encoding.UTF8.GetBytes(LegacyAadPasswordWrapPrefix + category + ":password");
        }

        private static byte[] LegacyAadRecoveryWrap(string category)
        {
            TextUtil.NormalizeCategory(category);
            return Encoding.UTF8.GetBytes(LegacyAadRecoveryWrapPrefix + category);
        }

        public static string ToBase64(byte[] bytes)
        {
            return Convert.ToBase64String(bytes);
        }

        private static readonly char[] Base64Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/".ToCharArray();

        public static byte[] DecodeBase64Strict(string text, string fieldName, string code = "CORRUPTED_VAULT")
        {
            bool ok = !string.IsNullOrEmpty(text) && text.Length % 4 == 0;
            if (ok)
            {
                int pad = 0;
                int i = 0;
                // 与 /^[A-Za-z0-9+/]+={0,2}$/ 完全一致
                for (; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '=')
                    {
                        pad++;
                        if (pad > 2) { ok = false; break; }
                    }
                    else
                    {
                        if (pad > 0) { ok = false; break; }
                        if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/')) { ok = false; break; }
                    }
                }
                if (ok && pad > 0 && text.Length - pad == 0) ok = false; // 需要至少一个数据字符
            }
            if (!ok)
            {
                throw new VaultException(code, "密钥库文件格式非法：" + fieldName + " 不是合法的 Base64");
            }
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(text);
            }
            catch
            {
                throw new VaultException(code, "密钥库文件格式非法：" + fieldName + " 不是合法的 Base64");
            }
            if (bytes.Length == 0 || Convert.ToBase64String(bytes) != text)
            {
                throw new VaultException(code, "密钥库文件格式非法：" + fieldName + " 不是规范的 Base64");
            }
            return bytes;
        }

        private static byte[] DecodeKdf(JToken kdf, string fieldName, string code)
        {
            Action<string> corrupt = detail => { throw new VaultException(code, "密钥库文件格式非法：" + fieldName + "." + detail); };
            if (!JsonUtil.HasExactKeys(kdf, KdfKeys)) corrupt("kdf 字段不完整或多余");
            var o = (JObject)kdf;
            if (JsonUtil.Str(o, "algorithm") != KdfAlgorithm) corrupt("algorithm 不受支持");
            if (!JsonUtil.NumEquals(o["opslimit"], KdfOpsLimit)) corrupt("opslimit 非法");
            if (!JsonUtil.NumEquals(o["memlimit"], KdfMemLimit)) corrupt("memlimit 非法");
            var salt = DecodeBase64Strict(JsonUtil.Str(o, "salt"), fieldName + ".salt", code);
            if (salt.Length != SaltBytes) corrupt("salt 长度非法");
            return salt;
        }

        private sealed class WrapParts
        {
            public byte[] Nonce;
            public byte[] Ciphertext;
        }

        private static WrapParts DecodeWrap(JToken wrap, string fieldName, string code)
        {
            Action<string> corrupt = detail => { throw new VaultException(code, "密钥库文件格式非法：" + fieldName + "." + detail); };
            if (!JsonUtil.HasExactKeys(wrap, WrapKeys)) corrupt("wrap 字段不完整或多余");
            var o = (JObject)wrap;
            if (JsonUtil.Str(o, "algorithm") != CipherAlgorithm) corrupt("algorithm 不受支持");
            var nonce = DecodeBase64Strict(JsonUtil.Str(o, "nonce"), fieldName + ".nonce", code);
            if (nonce.Length != NonceBytes) corrupt("nonce 长度非法");
            var ct = DecodeBase64Strict(JsonUtil.Str(o, "ciphertext"), fieldName + ".ciphertext", code);
            if (ct.Length != WrapCiphertextBytes) corrupt("ciphertext 长度非法");
            return new WrapParts { Nonce = nonce, Ciphertext = ct };
        }

        /// <summary>严格校验 v2 vault 文件壳并返回解码后的视图；结构问题抛 CORRUPTED_VAULT（或指定 code）。</summary>
        public static VaultFileInfo DecodeVaultFile(JToken fileToken, string expectedCategory, string code = "CORRUPTED_VAULT")
        {
            Action<string> corrupt = detail => { throw new VaultException(code, "密钥库文件格式非法：" + detail); };
            if (expectedCategory != null && !TextUtil.IsCategory(expectedCategory))
            {
                throw new VaultException("VALIDATION_ERROR", "区域类别不合法");
            }
            if (!JsonUtil.HasExactKeys(fileToken, VaultKeys)) corrupt("顶层字段不完整或存在多余字段");
            var file = (JObject)fileToken;
            var format = JsonUtil.Str(file, "format");
            if (format != VaultFormat && format != LegacyVaultFormat) corrupt("format 不受支持");
            if (!JsonUtil.NumEquals(file["version"], VaultVersion)) corrupt("version 不受支持");
            var category = JsonUtil.Str(file, "category");
            if (!TextUtil.IsCategory(category)) corrupt("category 不合法");
            if (expectedCategory != null && category != expectedCategory) corrupt("category 与区域不匹配");
            var updatedAt = JsonUtil.Str(file, "updatedAt");
            if (!JsonUtil.IsValidIso(updatedAt)) corrupt("updatedAt 不合法");

            JObject keyProtection;
            if (category == "zero")
            {
                if (!JsonUtil.HasExactKeys(file["keyProtection"], "type") || JsonUtil.Str((JObject)file["keyProtection"], "type") != "agent")
                {
                    corrupt("托管区 keyProtection 必须为 agent");
                }
                keyProtection = new JObject { ["type"] = "agent" };
            }
            else
            {
                if (!JsonUtil.HasExactKeys(file["keyProtection"], "type", "kdf", "wrap") ||
                    JsonUtil.Str((JObject)file["keyProtection"], "type") != "password")
                {
                    corrupt("私人区 keyProtection 必须为 password");
                }
                var kp = (JObject)file["keyProtection"];
                DecodeKdf(kp["kdf"], "keyProtection.kdf", code);
                DecodeWrap(kp["wrap"], "keyProtection.wrap", code);
                keyProtection = new JObject();
                keyProtection["type"] = "password";
                keyProtection["kdf"] = kp["kdf"].DeepClone();
                keyProtection["wrap"] = kp["wrap"].DeepClone();
            }

            if (!JsonUtil.HasExactKeys(file["recovery"], "kdf", "wrap")) corrupt("recovery 字段不完整或多余");
            var rec = (JObject)file["recovery"];
            DecodeKdf(rec["kdf"], "recovery.kdf", code);
            DecodeWrap(rec["wrap"], "recovery.wrap", code);
            var recovery = new JObject();
            recovery["kdf"] = rec["kdf"].DeepClone();
            recovery["wrap"] = rec["wrap"].DeepClone();

            if (!JsonUtil.HasExactKeys(file["cipher"], "algorithm", "nonce")) corrupt("cipher 字段不完整或多余");
            var cipher = (JObject)file["cipher"];
            if (JsonUtil.Str(cipher, "algorithm") != CipherAlgorithm) corrupt("cipher.algorithm 不受支持");
            var nonce2 = DecodeBase64Strict(JsonUtil.Str(cipher, "nonce"), "cipher.nonce", code);
            if (nonce2.Length != NonceBytes) corrupt("cipher.nonce 长度非法");
            var ciphertext = DecodeBase64Strict(JsonUtil.Str(file, "ciphertext"), "ciphertext", code);
            if (ciphertext.Length < 16) corrupt("ciphertext 长度非法");

            return new VaultFileInfo
            {
                Raw = file,
                Category = category,
                UpdatedAt = updatedAt,
                KeyProtection = keyProtection,
                Recovery = recovery,
                Nonce = nonce2,
                Ciphertext = ciphertext
            };
        }

        // ------------------------------------------------------------------
        // 恢复码
        // ------------------------------------------------------------------
        public static string EncodeRecoveryBase32(byte[] bytes)
        {
            if (bytes == null || bytes.Length != RecoveryBytes) throw new VaultException("INTERNAL_ERROR", "恢复码原始字节长度非法");
            var sb = new StringBuilder();
            int buffer = 0;
            int bits = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                buffer = (buffer << 8) | bytes[i];
                bits += 8;
                while (bits >= 5)
                {
                    bits -= 5;
                    sb.Append(RecoveryAlphabet[(buffer >> bits) & 31]);
                }
                buffer &= (1 << bits) - 1;
            }
            if (bits != 0 || sb.Length != RecoveryLength) throw new VaultException("INTERNAL_ERROR", "恢复码编码失败");
            return sb.ToString();
        }

        public static string NormalizeRecoveryCode(string input)
        {
            if (input == null) throw new VaultException("INVALID_RECOVERY_CODE");
            var sb = new StringBuilder(input.Length);
            foreach (char c in input)
            {
                if (char.IsWhiteSpace(c) || c == '-') continue;
                sb.Append(c);
            }
            // 注意：JS 的 /\s/ 与 .toUpperCase() 对 Unicode 的处理；恢复码仅含 ASCII 字母数字
            var compact = sb.ToString().ToUpperInvariant();
            if (compact.Length != RecoveryLength) throw new VaultException("INVALID_RECOVERY_CODE");
            for (int i = 0; i < compact.Length; i++)
            {
                if (RecoveryAlphabet.IndexOf(compact[i]) < 0) throw new VaultException("INVALID_RECOVERY_CODE");
            }
            return compact;
        }

        public static string FormatRecoveryCode(string canonical)
        {
            if (canonical == null || canonical.Length != RecoveryLength) throw new VaultException("INVALID_RECOVERY_CODE");
            for (int i = 0; i < canonical.Length; i++)
            {
                if (RecoveryAlphabet.IndexOf(canonical[i]) < 0) throw new VaultException("INVALID_RECOVERY_CODE");
            }
            var groups = new List<string>();
            for (int i = 0; i < canonical.Length; i += 4) groups.Add(canonical.Substring(i, 4));
            return string.Join("-", groups);
        }

        public static string GenerateRecoveryCode()
        {
            var bytes = Sodium.RandomBytes(RecoveryBytes);
            try
            {
                return FormatRecoveryCode(EncodeRecoveryBase32(bytes));
            }
            finally
            {
                Sodium.Zero(bytes);
            }
        }

        // ------------------------------------------------------------------
        // 密钥派生与包裹
        // ------------------------------------------------------------------
        public static byte[] GenerateDataKey()
        {
            return Sodium.RandomBytes(KeyBytes);
        }

        private static byte[] DeriveKeyFromPassword(string password, byte[] salt)
        {
            if (string.IsNullOrEmpty(password)) throw new VaultException("INTERNAL_ERROR", "派生密钥的主密码非法");
            if (salt == null || salt.Length != SaltBytes) throw new VaultException("INTERNAL_ERROR", "派生密钥的 salt 长度非法");
            var bytes = Encoding.UTF8.GetBytes(password);
            try
            {
                return Sodium.DeriveKey(bytes, salt);
            }
            finally
            {
                Sodium.Zero(bytes);
            }
        }

        private static byte[] DeriveKeyFromRecoveryCode(string recoveryCode, byte[] salt)
        {
            var canonical = NormalizeRecoveryCode(recoveryCode);
            if (salt == null || salt.Length != SaltBytes) throw new VaultException("INTERNAL_ERROR", "恢复码派生参数非法");
            var bytes = Encoding.UTF8.GetBytes(canonical);
            try
            {
                return Sodium.DeriveKey(bytes, salt);
            }
            finally
            {
                Sodium.Zero(bytes);
            }
        }

        public static JObject WrapKey(byte[] wrappingKey, byte[] dek, byte[] aad)
        {
            if (dek == null || dek.Length != KeyBytes) throw new VaultException("INTERNAL_ERROR", "数据密钥长度非法");
            if (wrappingKey == null || wrappingKey.Length != KeyBytes) throw new VaultException("INTERNAL_ERROR", "包裹密钥长度非法");
            var nonce = Sodium.RandomBytes(NonceBytes);
            var ct = Sodium.AeadEncrypt(dek, aad, nonce, wrappingKey);
            var o = new JObject();
            o["algorithm"] = CipherAlgorithm;
            o["nonce"] = ToBase64(nonce);
            o["ciphertext"] = ToBase64(ct);
            return o;
        }

        public static byte[] UnwrapKey(JToken wrap, byte[] wrappingKey, byte[] aad, string failureCode = "CORRUPTED_VAULT", string failureMessage = null)
        {
            var parts = DecodeWrap(wrap, "wrap", "CORRUPTED_VAULT");
            if (wrappingKey == null || wrappingKey.Length != KeyBytes) throw new VaultException("INTERNAL_ERROR", "解包密钥长度非法");
            var dek = Sodium.AeadDecrypt(parts.Ciphertext, aad, parts.Nonce, wrappingKey);
            if (dek == null)
            {
                throw new VaultException(failureCode ?? "CORRUPTED_VAULT", failureMessage);
            }
            if (dek.Length != KeyBytes)
            {
                Sodium.Zero(dek);
                throw new VaultException("CORRUPTED_VAULT");
            }
            return dek;
        }

        public static JObject CreatePasswordProtection(string category, byte[] dek, string password)
        {
            TextUtil.NormalizeCategory(category);
            byte[] kek = null;
            var salt = Sodium.RandomBytes(SaltBytes);
            try
            {
                kek = DeriveKeyFromPassword(password, salt);
                var wrap = WrapKey(kek, dek, AadPasswordWrap(category));
                var kdf = new JObject();
                kdf["algorithm"] = KdfAlgorithm;
                kdf["opslimit"] = KdfOpsLimit;
                kdf["memlimit"] = KdfMemLimit;
                kdf["salt"] = ToBase64(salt);
                var o = new JObject();
                o["type"] = "password";
                o["kdf"] = kdf;
                o["wrap"] = wrap;
                return o;
            }
            catch (VaultException)
            {
                throw;
            }
            catch
            {
                throw new VaultException("INTERNAL_ERROR", "主密码密钥保护生成失败");
            }
            finally
            {
                Sodium.Zero(kek);
                Sodium.Zero(salt);
            }
        }

        public static byte[] UnwrapPasswordProtection(string category, JToken keyProtection, string password)
        {
            TextUtil.NormalizeCategory(category);
            if (!JsonUtil.HasExactKeys(keyProtection, "type", "kdf", "wrap") ||
                JsonUtil.Str((JObject)keyProtection, "type") != "password")
            {
                throw new VaultException("CORRUPTED_VAULT", "密钥库文件格式非法：keyProtection 必须为 password");
            }
            var kp = (JObject)keyProtection;
            var salt = DecodeKdf(kp["kdf"], "keyProtection.kdf", "CORRUPTED_VAULT");
            DecodeWrap(kp["wrap"], "keyProtection.wrap", "CORRUPTED_VAULT");
            if (string.IsNullOrEmpty(password)) throw new VaultException("INVALID_PASSWORD");
            byte[] kek = null;
            try
            {
                kek = DeriveKeyFromPassword(password, salt);
                try
                {
                    return UnwrapKey(kp["wrap"], kek, AadPasswordWrap(category), "INVALID_PASSWORD", "主密码错误，请重试");
                }
                catch (VaultException ex)
                {
                    if (ex.Code != "INVALID_PASSWORD") throw;
                    return UnwrapKey(kp["wrap"], kek, LegacyAadPasswordWrap(category), "INVALID_PASSWORD", "主密码错误，请重试");
                }
            }
            finally
            {
                Sodium.Zero(kek);
            }
        }

        public static JObject CreateRecoveryWrap(string category, byte[] dek, string recoveryCode)
        {
            TextUtil.NormalizeCategory(category);
            var canonical = NormalizeRecoveryCode(recoveryCode);
            var salt = Sodium.RandomBytes(SaltBytes);
            byte[] kek = null;
            try
            {
                kek = DeriveKeyFromRecoveryCode(canonical, salt);
                var wrap = WrapKey(kek, dek, AadRecoveryWrap(category));
                var kdf = new JObject();
                kdf["algorithm"] = KdfAlgorithm;
                kdf["opslimit"] = KdfOpsLimit;
                kdf["memlimit"] = KdfMemLimit;
                kdf["salt"] = ToBase64(salt);
                var o = new JObject();
                o["kdf"] = kdf;
                o["wrap"] = wrap;
                return o;
            }
            finally
            {
                Sodium.Zero(kek);
                Sodium.Zero(salt);
            }
        }

        public static byte[] UnwrapRecoveryWrap(string category, JToken recovery, string recoveryCode)
        {
            TextUtil.NormalizeCategory(category);
            if (!JsonUtil.HasExactKeys(recovery, "kdf", "wrap"))
            {
                throw new VaultException("CORRUPTED_VAULT", "密钥库文件格式非法：recovery 字段不完整或多余");
            }
            var rec = (JObject)recovery;
            var salt = DecodeKdf(rec["kdf"], "recovery.kdf", "CORRUPTED_VAULT");
            DecodeWrap(rec["wrap"], "recovery.wrap", "CORRUPTED_VAULT");
            var canonical = NormalizeRecoveryCode(recoveryCode);
            byte[] kek = null;
            try
            {
                kek = DeriveKeyFromRecoveryCode(canonical, salt);
                try
                {
                    return UnwrapKey(rec["wrap"], kek, AadRecoveryWrap(category), "INVALID_RECOVERY_CODE", null);
                }
                catch (VaultException ex)
                {
                    if (ex.Code != "INVALID_RECOVERY_CODE") throw;
                    return UnwrapKey(rec["wrap"], kek, LegacyAadRecoveryWrap(category), "INVALID_RECOVERY_CODE", null);
                }
            }
            finally
            {
                Sodium.Zero(kek);
            }
        }

        // ------------------------------------------------------------------
        // payload 加解密与整壳构造
        // ------------------------------------------------------------------
        public static string BuildPayloadJson(string category, IList<EntryInfo> entries, string updatedAt)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"version\":").Append(VaultVersion.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"category\":"); JsonUtil.AppendJsString(sb, category);
            sb.Append(",\"updatedAt\":"); JsonUtil.AppendJsString(sb, updatedAt);
            sb.Append(",\"entries\":[");
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var e = entries[i];
                sb.Append("{\"id\":"); JsonUtil.AppendJsString(sb, e.Id);
                sb.Append(",\"title\":"); JsonUtil.AppendJsString(sb, e.Title);
                sb.Append(",\"username\":"); JsonUtil.AppendJsString(sb, e.Username);
                sb.Append(",\"password\":"); JsonUtil.AppendJsString(sb, e.Password);
                sb.Append(",\"url\":"); JsonUtil.AppendJsString(sb, e.Url);
                sb.Append(",\"notes\":"); JsonUtil.AppendJsString(sb, e.Notes);
                sb.Append(",\"createdAt\":"); JsonUtil.AppendJsString(sb, e.CreatedAt);
                sb.Append(",\"updatedAt\":"); JsonUtil.AppendJsString(sb, e.UpdatedAt);
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static void EncryptPayload(string category, byte[] dek, IList<EntryInfo> entries, string updatedAt, out JObject cipher, out string ciphertextBase64)
        {
            TextUtil.NormalizeCategory(category);
            if (dek == null || dek.Length != KeyBytes) throw new VaultException("INTERNAL_ERROR", "加密密钥长度非法");
            if (entries == null || !JsonUtil.IsValidIso(updatedAt)) throw new VaultException("INTERNAL_ERROR", "待加密的密钥库数据格式非法");
            var plaintext = Encoding.UTF8.GetBytes(BuildPayloadJson(category, entries, updatedAt));
            var nonce = Sodium.RandomBytes(NonceBytes);
            var ct = Sodium.AeadEncrypt(plaintext, AadPayload(category), nonce, dek);
            cipher = new JObject();
            cipher["algorithm"] = CipherAlgorithm;
            cipher["nonce"] = ToBase64(nonce);
            ciphertextBase64 = ToBase64(ct);
        }

        public static VaultData DecryptPayload(JToken fileToken, byte[] dek, string expectedCategory, string failureCode = "CORRUPTED_VAULT", string failureMessage = null, string structureCode = "CORRUPTED_VAULT")
        {
            TextUtil.NormalizeCategory(expectedCategory);
            if (dek == null || dek.Length != KeyBytes) throw new VaultException("INTERNAL_ERROR", "数据密钥长度非法");
            var decoded = DecodeVaultFile(fileToken, expectedCategory, structureCode);
            var plaintext = Sodium.AeadDecrypt(decoded.Ciphertext, AadPayload(expectedCategory), decoded.Nonce, dek);
            if (plaintext == null)
            {
                plaintext = Sodium.AeadDecrypt(decoded.Ciphertext, LegacyAadPayload(expectedCategory), decoded.Nonce, dek);
            }
            if (plaintext == null)
            {
                throw new VaultException(failureCode ?? "CORRUPTED_VAULT", failureMessage);
            }
            JToken plain;
            try
            {
                var json = TextUtil.FromUtf8(plaintext);
                plain = JsonUtil.Parse(json);
            }
            catch
            {
                throw new VaultException("CORRUPTED_VAULT");
            }
            finally
            {
                Sodium.Zero(plaintext);
            }
            return AssertPayloadPlain(plain, expectedCategory);
        }

        public static VaultData AssertPayloadPlain(JToken plainToken, string expectedCategory)
        {
            Action<string> corrupt = detail => { throw new VaultException("CORRUPTED_VAULT", "密钥库明文内容损坏：" + detail); };
            if (!JsonUtil.HasExactKeys(plainToken, "version", "category", "updatedAt", "entries")) corrupt("明文字段非法");
            var plain = (JObject)plainToken;
            if (!JsonUtil.NumEquals(plain["version"], VaultVersion)) corrupt("明文 version 不受支持");
            var cat = JsonUtil.Str(plain, "category");
            if (!TextUtil.IsCategory(cat) || cat != expectedCategory) corrupt("明文 category 不匹配");
            var updatedAt = JsonUtil.Str(plain, "updatedAt");
            if (!JsonUtil.IsValidIso(updatedAt)) corrupt("明文 updatedAt 不合法");
            var arr = plain["entries"] as JArray;
            if (arr == null) corrupt("entries 不是数组");
            var list = new List<EntryInfo>(arr.Count);
            foreach (var item in arr)
            {
                if (item == null || item.Type != JTokenType.Object) corrupt("条目不是对象");
                var eo = (JObject)item;
                var e = new EntryInfo();
                foreach (var field in new[] { "id", "title", "username", "password", "url", "notes", "createdAt", "updatedAt" })
                {
                    var s = JsonUtil.Str(eo, field);
                    if (s == null) corrupt("条目字段 " + field + " 类型非法");
                    switch (field)
                    {
                        case "id": e.Id = s; break;
                        case "title": e.Title = s; break;
                        case "username": e.Username = s; break;
                        case "password": e.Password = s; break;
                        case "url": e.Url = s; break;
                        case "notes": e.Notes = s; break;
                        case "createdAt": e.CreatedAt = s; break;
                        case "updatedAt": e.UpdatedAt = s; break;
                    }
                }
                list.Add(e);
            }
            return new VaultData { Entries = list, UpdatedAt = updatedAt };
        }

        public static VaultFileInfo BuildVaultFile(string category, byte[] dek, IList<EntryInfo> entries, string updatedAt,
            JToken keyProtection, JToken recovery)
        {
            TextUtil.NormalizeCategory(category);
            JObject cipher;
            string ciphertext;
            EncryptPayload(category, dek, entries, updatedAt, out cipher, out ciphertext);
            var file = new JObject();
            file["format"] = VaultFormat;
            file["version"] = VaultVersion;
            file["category"] = category;
            file["updatedAt"] = updatedAt;
            file["keyProtection"] = keyProtection.DeepClone();
            file["recovery"] = recovery.DeepClone();
            file["cipher"] = cipher;
            file["ciphertext"] = ciphertext;
            return DecodeVaultFile(file, category, "CORRUPTED_VAULT");
        }
    }
}
