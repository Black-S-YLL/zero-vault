using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KeyCoffer.Core
{
    internal static class JsonUtil
    {
        public static JToken Parse(string text)
        {
            if (text == null) throw new JsonReaderException("null input");
            using (var sr = new StringReader(text))
            using (var reader = new JsonTextReader(sr))
            {
                reader.DateParseHandling = DateParseHandling.None;
                reader.FloatParseHandling = FloatParseHandling.Double;
                var token = JToken.ReadFrom(reader);
                // 与 JSON.parse 一致：末尾只允许空白
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.Comment) throw new JsonReaderException("Additional text encountered after finished reading JSON content");
                }
                return token;
            }
        }

        public static bool TryParse(string text, out JToken token)
        {
            try
            {
                token = Parse(text);
                return true;
            }
            catch
            {
                token = null;
                return false;
            }
        }

        public static string Compact(JToken token)
        {
            return token.ToString(Formatting.None);
        }

        public static string Indented(JToken token)
        {
            return token.ToString(Formatting.Indented);
        }

        public static bool IsPlainObject(JToken token)
        {
            return token != null && token.Type == JTokenType.Object;
        }

        public static bool HasExactKeys(JObject obj, params string[] keys)
        {
            if (obj == null) return false;
            if (obj.Count != keys.Length) return false;
            foreach (var key in keys)
            {
                if (obj.Property(key, StringComparison.Ordinal) == null) return false;
            }
            return true;
        }

        public static bool HasExactKeys(JToken token, params string[] keys)
        {
            return token != null && token.Type == JTokenType.Object && HasExactKeys((JObject)token, keys);
        }

        public static string Str(JToken token)
        {
            if (token == null || token.Type != JTokenType.String) return null;
            return token.Value<string>();
        }

        public static string Str(JObject obj, string key)
        {
            if (obj == null) return null;
            JToken t;
            if (!obj.TryGetValue(key, out t)) return null;
            return Str(t);
        }

        public static JToken Prop(JObject obj, string key)
        {
            if (obj == null) return null;
            JToken t;
            return obj.TryGetValue(key, out t) ? t : null;
        }

        /// <summary>JS 的 === 数值比较（3 与 3.0 相等）。</summary>
        public static bool NumEquals(JToken token, double expected)
        {
            if (token == null) return false;
            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float) return false;
            try
            {
                double v = token.Value<double>();
                return v == expected;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsInteger(JToken token)
        {
            if (token == null) return false;
            if (token.Type == JTokenType.Integer) return true;
            if (token.Type == JTokenType.Float)
            {
                double d;
                if (!double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return false;
                return !double.IsNaN(d) && !double.IsInfinity(d) && Math.Floor(d) == d && d >= long.MinValue && d <= long.MaxValue;
            }
            return false;
        }

        public static bool BoolEquals(JToken token, bool expected)
        {
            return token != null && token.Type == JTokenType.Boolean && token.Value<bool>() == expected;
        }

        public static JValue NullValue()
        {
            return JValue.CreateNull();
        }

        public static string ToIsoUtc(DateTime utc)
        {
            return utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        /// <summary>解析 JS Date 可接受的日期时间字符串（ISO 8601 为主），返回本地时间。</summary>
        public static bool TryParseDate(string text, out DateTime localTime)
        {
            localTime = default(DateTime);
            if (string.IsNullOrEmpty(text)) return false;
            DateTimeOffset dto;
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out dto))
            {
                return false;
            }
            localTime = dto.ToLocalTime().DateTime;
            return true;
        }

        /// <summary>解析为 UTC 毫秒时间戳（用于排序）。</summary>
        public static bool TryParseDateUtc(string text, out DateTime utc)
        {
            utc = default(DateTime);
            DateTimeOffset dto;
            if (string.IsNullOrEmpty(text)) return false;
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out dto))
            {
                return false;
            }
            utc = dto.UtcDateTime;
            return true;
        }

        public static bool IsValidIso(string text)
        {
            DateTime ignored;
            return TryParseDate(text, out ignored);
        }

        /// <summary>与 JSON.stringify（ES2019 良构字符串）对单个字符串的编码完全一致。</summary>
        public static void AppendJsString(StringBuilder sb, string s)
        {
            sb.Append('"');
            if (s == null) { sb.Append('"'); return; }
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); continue;
                    case '\\': sb.Append("\\\\"); continue;
                    case '\b': sb.Append("\\b"); continue;
                    case '\f': sb.Append("\\f"); continue;
                    case '\n': sb.Append("\\n"); continue;
                    case '\r': sb.Append("\\r"); continue;
                    case '\t': sb.Append("\\t"); continue;
                }
                if (c < 0x20)
                {
                    sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                }
                else if (c >= 0xD800 && c <= 0xDBFF)
                {
                    if (i + 1 < s.Length && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF)
                    {
                        sb.Append(c).Append(s[i + 1]);
                        i++;
                    }
                    else
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                }
                else if (c >= 0xDC00 && c <= 0xDFFF)
                {
                    sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append(c);
                }
            }
            sb.Append('"');
        }

        public static string EscapeJsString(string s)
        {
            var sb = new StringBuilder(s == null ? 2 : s.Length + 2);
            AppendJsString(sb, s);
            return sb.ToString();
        }
    }
}
