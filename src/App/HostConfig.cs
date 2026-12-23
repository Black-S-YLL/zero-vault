using System;
using System.Globalization;
using System.IO;

namespace ZeroVault.App
{
    /// <summary>
    /// 宿主启动配置。全部来自环境变量，默认值对齐 Electron 版 src/main.js。
    /// </summary>
    internal sealed class HostConfig
    {
        public const string Version = "4.0.0";
        public const double DefaultAutoLockMs = 600000d;

        public string DataDir;
        public string BackupDirEnv;      // null 表示使用 Core 默认备份目录
        public double AutoLockMs;
        public bool HideWindow;
        public string WebViewDir;
        public int DebugPort;            // 0 = 关闭（默认必须关闭）
        public bool DevTools;
        public string LogFile;

        private static string Env(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return v == null ? null : v.Trim();
        }

        public static HostConfig FromEnvironment()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var cfg = new HostConfig();

            string dataDir = Env("ZERO_VAULT_DATA_DIR");
            cfg.DataDir = string.IsNullOrEmpty(dataDir)
                ? Path.Combine(appData, "ZeroVault")
                : Path.GetFullPath(dataDir);

            string backupDir = Env("ZERO_VAULT_BACKUP_DIR");
            cfg.BackupDirEnv = string.IsNullOrEmpty(backupDir) ? null : Path.GetFullPath(backupDir);

            cfg.AutoLockMs = DefaultAutoLockMs;
            string rawLock = Env("ZERO_VAULT_AUTO_LOCK_MS");
            if (!string.IsNullOrEmpty(rawLock))
            {
                double parsed;
                if (double.TryParse(rawLock, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                    && !double.IsNaN(parsed) && !double.IsInfinity(parsed) && parsed >= 1d)
                {
                    cfg.AutoLockMs = Math.Floor(parsed);
                }
            }

            cfg.HideWindow = Env("ZERO_VAULT_HIDE_WINDOW") == "1";

            // WebView2 用户数据只能落在 LocalAppData（或显式覆盖目录），绝不写程序目录。
            string webviewDir = Env("ZERO_VAULT_WEBVIEW_DIR");
            cfg.WebViewDir = string.IsNullOrEmpty(webviewDir)
                ? Path.Combine(localAppData, "ZeroVault", "WebView2")
                : Path.GetFullPath(webviewDir);

            cfg.DebugPort = 0;
            string rawPort = Env("ZERO_VAULT_DEBUG_PORT");
            int port;
            if (!string.IsNullOrEmpty(rawPort) && int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                && port >= 1 && port <= 65535)
            {
                cfg.DebugPort = port;
            }

            cfg.DevTools = Env("ZERO_VAULT_DEVTOOLS") == "1";

            string logFile = Env("ZERO_VAULT_LOG_FILE");
            cfg.LogFile = string.IsNullOrEmpty(logFile)
                ? Path.Combine(localAppData, "ZeroVault", "logs", "host.log")
                : Path.GetFullPath(logFile);

            return cfg;
        }
    }
}
