using System;
using System.Runtime.InteropServices;

namespace ZeroVault.Core
{
    /// <summary>
    /// 原生 libsodium 1.0.23 P/Invoke：argon2id13 (opslimit=3, memlimit=64MiB)、
    /// XChaCha20-Poly1305-IETF (nonce 24, tag 16)、randombytes_buf、sodium_memzero、sodium_memcmp。
    /// 参数与 Node v3 (libsodium-wrappers-sumo) 完全一致。
    /// </summary>
    internal static class Sodium
    {
        public const int KeyBytes = 32;
        public const int NonceBytes = 24;
        public const int TagBytes = 16;
        public const int SaltBytes = 16;
        public const ulong KdfOpsLimit = 3;
        private static readonly UIntPtr KdfMemLimit = new UIntPtr(64UL * 1024UL * 1024UL); // 67108864
        public const int PwHashAlgArgon2id13 = 2;

        private const string Lib = "libsodium.dll";
        private static readonly object InitLock = new object();
        private static bool _initialized;

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sodium_init();

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void randombytes_buf(byte[] buf, UIntPtr size);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int crypto_pwhash(
            byte[] @out, ulong outlen, byte[] passwd, ulong passwdlen,
            byte[] salt, ulong opslimit, UIntPtr memlimit, int alg);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int crypto_aead_xchacha20poly1305_ietf_encrypt(
            byte[] c, out ulong clen,
            byte[] m, ulong mlen,
            byte[] ad, ulong adlen,
            byte[] nsec, byte[] npub, byte[] k);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int crypto_aead_xchacha20poly1305_ietf_decrypt(
            byte[] m, out ulong mlen,
            byte[] nsec,
            byte[] c, ulong clen,
            byte[] ad, ulong adlen,
            byte[] npub, byte[] k);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sodium_memzero(byte[] pnt, UIntPtr len);

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sodium_memcmp(byte[] b1, byte[] b2, UIntPtr len);

        public static void EnsureInit()
        {
            if (_initialized) return;
            lock (InitLock)
            {
                if (_initialized) return;
                try
                {
                    int rc = sodium_init();
                    if (rc < 0) throw new VaultException("INTERNAL_ERROR", "加密组件初始化失败");
                }
                catch (DllNotFoundException)
                {
                    throw new VaultException("INTERNAL_ERROR", "加密组件初始化失败");
                }
                catch (BadImageFormatException)
                {
                    throw new VaultException("INTERNAL_ERROR", "加密组件初始化失败");
                }
                _initialized = true;
            }
        }

        public static byte[] RandomBytes(int length)
        {
            EnsureInit();
            var buf = new byte[length];
            if (length > 0) randombytes_buf(buf, (UIntPtr)length);
            return buf;
        }

        public static byte[] DeriveKey(byte[] passwordUtf8, byte[] salt)
        {
            EnsureInit();
            if (passwordUtf8 == null || passwordUtf8.Length == 0) throw new VaultException("INTERNAL_ERROR", "派生密钥需要非空主密码");
            if (salt == null || salt.Length != SaltBytes) throw new VaultException("CORRUPTED_VAULT", "salt 长度非法");
            var key = new byte[KeyBytes];
            int rc = crypto_pwhash(key, (ulong)key.Length, passwordUtf8, (ulong)passwordUtf8.Length,
                salt, KdfOpsLimit, KdfMemLimit, PwHashAlgArgon2id13);
            if (rc != 0)
            {
                Zero(key);
                throw new VaultException("INTERNAL_ERROR", "密钥派生失败");
            }
            return key;
        }

        /// <summary>XChaCha20-Poly1305-IETF 加密；输出 = 密文 || 16 字节 tag。</summary>
        public static byte[] AeadEncrypt(byte[] plaintext, byte[] aad, byte[] nonce, byte[] key)
        {
            EnsureInit();
            if (nonce == null || nonce.Length != NonceBytes) throw new VaultException("INTERNAL_ERROR", "nonce 长度非法");
            if (key == null || key.Length != KeyBytes) throw new VaultException("INTERNAL_ERROR", "加密密钥长度非法");
            int clen = plaintext.Length + TagBytes;
            var c = new byte[clen];
            ulong written;
            int rc = crypto_aead_xchacha20poly1305_ietf_encrypt(
                c, out written,
                plaintext.Length == 0 ? new byte[1] : plaintext, (ulong)plaintext.Length,
                aad == null || aad.Length == 0 ? null : aad, (ulong)(aad == null ? 0 : aad.Length),
                null, nonce, key);
            if (rc != 0) throw new VaultException("INTERNAL_ERROR", "加密失败");
            return c;
        }

        /// <summary>XChaCha20-Poly1305-IETF 解密；失败返回 null（调用方决定错误码）。</summary>
        public static byte[] AeadDecrypt(byte[] ciphertext, byte[] aad, byte[] nonce, byte[] key)
        {
            EnsureInit();
            if (ciphertext == null || ciphertext.Length < TagBytes) return null;
            if (nonce == null || nonce.Length != NonceBytes) return null;
            if (key == null || key.Length != KeyBytes) return null;
            int mlen = ciphertext.Length - TagBytes;
            var m = new byte[mlen == 0 ? 1 : mlen];
            ulong written;
            int rc = crypto_aead_xchacha20poly1305_ietf_decrypt(
                m, out written,
                null,
                ciphertext, (ulong)ciphertext.Length,
                aad == null || aad.Length == 0 ? null : aad, (ulong)(aad == null ? 0 : aad.Length),
                nonce, key);
            if (rc != 0)
            {
                Zero(m);
                return null;
            }
            if (mlen == 0) return new byte[0];
            var result = new byte[mlen];
            Buffer.BlockCopy(m, 0, result, 0, mlen);
            Zero(m);
            return result;
        }

        public static void Zero(byte[] buf)
        {
            if (buf == null || buf.Length == 0) return;
            try
            {
                if (_initialized) sodium_memzero(buf, (UIntPtr)buf.Length);
            }
            catch
            {
                // 退回手动清零
            }
            try { Array.Clear(buf, 0, buf.Length); } catch { }
        }

        public static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            if (a.Length == 0) return true;
            try
            {
                EnsureInit();
                return sodium_memcmp(a, b, (UIntPtr)a.Length) == 0;
            }
            catch
            {
                int diff = 0;
                for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
                return diff == 0;
            }
        }
    }
}
