using System;
using System.Collections.Generic;

namespace KeyCoffer.Core
{
    /// <summary>统一对外错误（与 Node v3 src/core/errors.js 的错误码/默认文案保持一致）。</summary>
    public sealed class VaultException : Exception
    {
        public string Code { get; private set; }
        public int? RetryAfterSeconds { get; private set; }

        private static readonly Dictionary<string, string> Messages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "ALREADY_INITIALIZED", "密钥库已初始化，请直接解锁" },
            { "NOT_INITIALIZED", "密钥库尚未初始化或已锁定，请先解锁" },
            { "INVALID_PASSWORD", "主密码错误，请重试" },
            { "WEAK_PASSWORD", "主密码需为 10–256 个字符，且不能全部为空白" },
            { "RATE_LIMITED", "密码尝试次数过多，请稍后再试" },
            { "CORRUPTED_VAULT", "密钥库文件已损坏或被篡改，无法读取" },
            { "VALIDATION_ERROR", "输入内容不合法，请检查后重试" },
            { "NOT_FOUND", "未找到对应条目" },
            { "BACKUP_NOT_FOUND", "未找到该备份文件" },
            { "BACKUP_FAILED", "备份失败，请检查备份目录" },
            { "RESTORE_FAILED", "恢复备份失败，当前数据未改动" },
            { "AGENT_KEY_UNAVAILABLE", "托管区密钥不可用，请使用「托管区」恢复码恢复" },
            { "INVALID_RECOVERY_CODE", "恢复码不正确或数据已损坏" },
            { "DPAPI_FAILED", "Windows 密钥保护失败" },
            { "ZONE_UNAVAILABLE", "该区域当前不可用" },
            { "AMBIGUOUS_ENTRY", "找到多个同名条目，请改用条目 ID" },
            { "INTERNAL_ERROR", "发生内部错误，请稍后重试" }
        };

        public VaultException(string code, string message = null, int? retryAfterSeconds = null)
            : base(Resolve(code, message))
        {
            Code = Messages.ContainsKey(code ?? string.Empty) ? code : "INTERNAL_ERROR";
            if (retryAfterSeconds.HasValue && retryAfterSeconds.Value > 0) RetryAfterSeconds = retryAfterSeconds.Value;
        }

        private static string Resolve(string code, string message)
        {
            if (!string.IsNullOrEmpty(code) && Messages.ContainsKey(code))
            {
                return !string.IsNullOrEmpty(message) ? message : Messages[code];
            }
            return Messages["INTERNAL_ERROR"];
        }

        public static string DefaultMessage(string code)
        {
            return Messages.ContainsKey(code ?? string.Empty) ? Messages[code] : Messages["INTERNAL_ERROR"];
        }

        public static string MessageOf(string code)
        {
            return DefaultMessage(code);
        }
    }

    internal static class Errors
    {
        public const string InternalMessage = "发生内部错误，请稍后重试";

        public static VaultException Validation(string message = null)
        {
            return new VaultException("VALIDATION_ERROR", message);
        }

        public static VaultException Corrupted(string message = null)
        {
            return new VaultException("CORRUPTED_VAULT", message);
        }
    }
}
