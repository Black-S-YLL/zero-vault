using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace ZeroVault.App
{
    /// <summary>
    /// 极简运行日志。只允许写事件名、方法名、错误码/异常类型；绝不写请求载荷、密码、明文、剪贴板内容。
    /// </summary>
    internal static class HostLog
    {
        private static readonly object Gate = new object();
        private static string _path;

        public static void Init(string path)
        {
            _path = path;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch
            {
                // 日志目录不可用时静默降级（不影响应用启动）。
            }
        }

        public static void Write(string message)
        {
            try
            {
                string path = _path;
                if (string.IsNullOrEmpty(path)) return;
                string line = "[" + DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture)
                    + "] [pid " + System.Diagnostics.Process.GetCurrentProcess().Id + "] " + message + "\r\n";
                lock (Gate)
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // 日志失败不能影响宿主。
            }
        }
    }
}
