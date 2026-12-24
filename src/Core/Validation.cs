using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;

namespace KeyCoffer.Core
{
    internal sealed class EntryChanges
    {
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal);
        public int Count { get { return Values.Count; } }
    }

    /// <summary>移植自 Node v3 src/core/store.js 的字段校验（UTF-16 码元长度，不做 Unicode 归一化）。</summary>
    internal static class Validation
    {
        public const int PasswordMin = 10;
        public const int PasswordMax = 256;

        private static readonly Dictionary<string, int> EntryLimits = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            { "title", 120 }, { "username", 200 }, { "password", 512 }, { "url", 2048 }, { "notes", 4000 }
        };
        private static readonly string[] EntryFields = { "title", "username", "password", "url", "notes" };

        public static string ValidateNewPassword(JToken token)
        {
            const string msg = "主密码需为 10–256 个字符，且不能全部为空白";
            if (token == null || token.Type != JTokenType.String) throw new VaultException("WEAK_PASSWORD", msg);
            var password = token.Value<string>();
            var length = password.Length;
            if (length < PasswordMin || length > PasswordMax || password.Trim().Length == 0 || TextUtil.HasLoneSurrogate(password))
            {
                throw new VaultException("WEAK_PASSWORD", msg);
            }
            return password;
        }

        public static string ValidateNewPassword(string password)
        {
            const string msg = "主密码需为 10–256 个字符，且不能全部为空白";
            if (password == null) throw new VaultException("WEAK_PASSWORD", msg);
            var length = password.Length;
            if (length < PasswordMin || length > PasswordMax || password.Trim().Length == 0 || TextUtil.HasLoneSurrogate(password))
            {
                throw new VaultException("WEAK_PASSWORD", msg);
            }
            return password;
        }

        public static bool IsValidUnlockPasswordToken(JToken token)
        {
            if (token == null || token.Type != JTokenType.String) return false;
            return IsValidUnlockPassword(token.Value<string>());
        }

        public static bool IsValidUnlockPassword(string password)
        {
            return password != null && password.Length > 0 && password.Length <= PasswordMax && !TextUtil.HasLoneSurrogate(password);
        }

        private static string NormalizeTitle(JToken value)
        {
            if (value == null || value.Type != JTokenType.String)
            {
                throw new VaultException("VALIDATION_ERROR", "名称必填，且需为文本");
            }
            var trimmed = value.Value<string>().Trim();
            if (trimmed.Length < 1 || trimmed.Length > EntryLimits["title"])
            {
                throw new VaultException("VALIDATION_ERROR", "名称必填，去除首尾空白后需为 1–120 个字符");
            }
            return trimmed;
        }

        private static string NormalizePasswordField(JToken value)
        {
            if (value == null || value.Type != JTokenType.String)
            {
                throw new VaultException("VALIDATION_ERROR", "密码必填，且需为文本");
            }
            var s = value.Value<string>();
            if (s.Length < 1 || s.Length > EntryLimits["password"])
            {
                throw new VaultException("VALIDATION_ERROR", "密码必填，长度需为 1–512 个字符（不会去除空格）");
            }
            return s;
        }

        private static bool IsNullish(JToken value)
        {
            return value == null || value.Type == JTokenType.Null || value.Type == JTokenType.Undefined;
        }

        private static string NormalizeOptionalText(JToken value, string field, bool trim)
        {
            if (IsNullish(value)) return string.Empty;
            if (value.Type != JTokenType.String)
            {
                throw new VaultException("VALIDATION_ERROR", "字段 " + field + " 需为文本");
            }
            var result = value.Value<string>();
            if (trim) result = result.Trim();
            if (result.Length > EntryLimits[field])
            {
                throw new VaultException("VALIDATION_ERROR", "字段 " + field + " 超出长度限制（最多 " + EntryLimits[field].ToString(CultureInfo.InvariantCulture) + " 个字符）");
            }
            return result;
        }

        /// <summary>校验并规范化新增条目输入（未知字段忽略）。</summary>
        public static EntryInfo NormalizeNewEntry(JToken entryToken)
        {
            if (entryToken == null || entryToken.Type != JTokenType.Object)
            {
                throw new VaultException("VALIDATION_ERROR", "条目内容格式不正确");
            }
            var entry = (JObject)entryToken;
            var result = new EntryInfo();
            result.Title = NormalizeTitle(JsonUtil.Prop(entry, "title"));
            result.Username = NormalizeOptionalText(JsonUtil.Prop(entry, "username"), "username", true);
            result.Password = NormalizePasswordField(JsonUtil.Prop(entry, "password"));
            result.Url = NormalizeOptionalText(JsonUtil.Prop(entry, "url"), "url", true);
            result.Notes = NormalizeOptionalText(JsonUtil.Prop(entry, "notes"), "notes", false);
            return result;
        }

        public static EntryChanges NormalizePatch(JToken patchToken)
        {
            if (patchToken == null || patchToken.Type != JTokenType.Object)
            {
                throw new VaultException("VALIDATION_ERROR", "修改内容格式不正确");
            }
            var patch = (JObject)patchToken;
            var changes = new EntryChanges();
            foreach (var field in EntryFields)
            {
                var prop = patch.Property(field, StringComparison.Ordinal);
                if (prop == null) continue;
                var value = prop.Value;
                if (value == null || value.Type == JTokenType.Undefined) continue;
                if (field == "title")
                {
                    changes.Values["title"] = NormalizeTitle(value);
                }
                else if (field == "password")
                {
                    changes.Values["password"] = NormalizePasswordField(value);
                }
                else if (field == "username" || field == "url")
                {
                    if (value.Type == JTokenType.Null) throw new VaultException("VALIDATION_ERROR", "字段 " + field + " 需为文本");
                    changes.Values[field] = NormalizeOptionalText(value, field, true);
                }
                else if (field == "notes")
                {
                    if (value.Type == JTokenType.Null) throw new VaultException("VALIDATION_ERROR", "字段 notes 需为文本");
                    changes.Values["notes"] = NormalizeOptionalText(value, field, false);
                }
            }
            if (changes.Count == 0)
            {
                throw new VaultException("VALIDATION_ERROR", "至少提供一个可修改的字段");
            }
            return changes;
        }
    }

    internal sealed class RateLimiter
    {
        public const int DefaultMaxAttempts = 5;
        public const int DefaultCooldownMs = 30000;
        private readonly int _maxAttempts;
        private readonly long _cooldownMs;
        private readonly Func<long> _now;
        private int _failures;
        private long _lockedUntil;

        public RateLimiter() : this(DefaultMaxAttempts, DefaultCooldownMs, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { }

        public RateLimiter(int maxAttempts, long cooldownMs, Func<long> now)
        {
            _maxAttempts = maxAttempts;
            _cooldownMs = cooldownMs;
            _now = now;
        }

        public void Check()
        {
            long now = _now();
            if (_lockedUntil != 0 && now < _lockedUntil)
            {
                double remaining = _lockedUntil - now;
                int retryAfter = Math.Max(1, (int)Math.Ceiling(remaining / 1000.0));
                throw new VaultException("RATE_LIMITED", "密码尝试次数过多，请在 " + retryAfter.ToString(CultureInfo.InvariantCulture) + " 秒后重试", retryAfter);
            }
            if (_lockedUntil != 0 && now >= _lockedUntil)
            {
                _lockedUntil = 0;
                _failures = 0;
            }
        }

        public void RecordFailure()
        {
            long now = _now();
            _failures += 1;
            if (_failures >= _maxAttempts)
            {
                _failures = 0;
                _lockedUntil = now + _cooldownMs;
            }
        }

        public void RecordSuccess()
        {
            _failures = 0;
            _lockedUntil = 0;
        }

        public void Reset()
        {
            _failures = 0;
            _lockedUntil = 0;
        }
    }

    /// <summary>移植自 Node v3 crypto.js 的 CSPRNG 密码生成器。</summary>
    internal static class PasswordGenerator
    {
        private static readonly Dictionary<string, string> Sets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "upper", "ABCDEFGHIJKLMNOPQRSTUVWXYZ" },
            { "lower", "abcdefghijklmnopqrstuvwxyz" },
            { "digits", "0123456789" },
            { "symbols", "!@#$%^&*()-_=+[]{};:,.?" }
        };

        private static uint RandomUInt32()
        {
            var buf = Sodium.RandomBytes(4);
            return ((uint)buf[0] << 24) | ((uint)buf[1] << 16) | ((uint)buf[2] << 8) | buf[3];
        }

        public static uint RandomInt(uint upperBound)
        {
            if (upperBound == 0) throw new VaultException("INTERNAL_ERROR", "随机数上界非法");
            ulong limit = (0x100000000UL / upperBound) * upperBound;
            for (int attempt = 0; attempt < 100000; attempt++)
            {
                uint value = RandomUInt32();
                if (value < limit) return value % upperBound;
            }
            // 概率上不可达：退回拒绝采样直至成功
            while (true)
            {
                uint value = RandomUInt32();
                if (value < limit) return value % upperBound;
            }
        }

        private static char RandomCharFrom(string alphabet)
        {
            return alphabet[(int)RandomInt((uint)alphabet.Length)];
        }

        public static string Generate(JObject opts)
        {
            if (opts == null) throw new VaultException("VALIDATION_ERROR", "密码生成参数格式不正确");
            int length = 20;
            var lengthProp = opts.Property("length", StringComparison.Ordinal);
            var lengthToken = lengthProp == null ? null : lengthProp.Value;
            if (lengthToken != null)
            {
                if (lengthToken.Type != JTokenType.Integer && lengthToken.Type != JTokenType.Float)
                {
                    throw new VaultException("VALIDATION_ERROR", "密码长度需为 8–64 的整数");
                }
                double d;
                if (!double.TryParse(lengthToken.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ||
                    double.IsNaN(d) || double.IsInfinity(d) || Math.Floor(d) != d || d < 8 || d > 64)
                {
                    throw new VaultException("VALIDATION_ERROR", "密码长度需为 8–64 的整数");
                }
                length = (int)d;
            }
            var selected = new List<string>();
            foreach (var key in new[] { "upper", "lower", "digits", "symbols" })
            {
                var flagProp = opts.Property(key, StringComparison.Ordinal);
                var token = flagProp == null ? null : flagProp.Value;
                bool flag = true;
                if (token != null)
                {
                    if (token.Type != JTokenType.Boolean)
                    {
                        throw new VaultException("VALIDATION_ERROR", "字符类型开关 " + key + " 需为布尔值");
                    }
                    flag = token.Value<bool>();
                }
                if (flag) selected.Add(key);
            }
            if (selected.Count == 0)
            {
                throw new VaultException("VALIDATION_ERROR", "至少选择一种字符类型（大写、小写、数字、符号）");
            }
            var chars = new List<char>();
            foreach (var key in selected) chars.Add(RandomCharFrom(Sets[key]));
            var pool = new StringBuilder();
            foreach (var key in selected) pool.Append(Sets[key]);
            var poolStr = pool.ToString();
            while (chars.Count < length) chars.Add(RandomCharFrom(poolStr));
            for (int i = chars.Count - 1; i > 0; i--)
            {
                int j = (int)RandomInt((uint)(i + 1));
                char tmp = chars[i];
                chars[i] = chars[j];
                chars[j] = tmp;
            }
            return new string(chars.ToArray());
        }
    }
}
