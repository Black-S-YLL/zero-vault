using System;
using System.Security.Cryptography;
using System.Text;

namespace ZeroVault.Core
{
    /// <summary>Windows DPAPI（CurrentUser）保护器；与 Node dpapi.js 的 Base64 文本契约一致。</summary>
    internal interface IAgentKeyProtector
    {
        string Protect(string plainTextUtf8);
        string Unprotect(string protectedBlobBase64);
    }

    internal sealed class DpapiProtector : IAgentKeyProtector
    {
        private static bool IsBase64(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length % 4 != 0) return false;
            bool pad = false;
            int padCount = 0;
            foreach (char c in text)
            {
                if (c == '=')
                {
                    pad = true;
                    padCount++;
                    if (padCount > 2) return false;
                    continue;
                }
                if (pad) return false;
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/')) return false;
            }
            return padCount < text.Length;
        }

        public string Protect(string plainText)
        {
            if (plainText == null) throw new VaultException("DPAPI_FAILED", "待保护的数据类型非法");
            try
            {
                var raw = Encoding.UTF8.GetBytes(plainText);
                var output = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(output);
            }
            catch (VaultException) { throw; }
            catch
            {
                throw new VaultException("DPAPI_FAILED", "Windows 密钥保护失败，请检查当前用户会话");
            }
        }

        public string Unprotect(string protectedBlob)
        {
            if (!IsBase64(protectedBlob))
            {
                throw new VaultException("DPAPI_FAILED", "受保护数据格式非法");
            }
            try
            {
                var raw = Convert.FromBase64String(protectedBlob);
                var output = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(output);
            }
            catch (VaultException) { throw; }
            catch
            {
                throw new VaultException("DPAPI_FAILED", "Windows 密钥保护失败，请检查当前用户会话");
            }
        }
    }
}
