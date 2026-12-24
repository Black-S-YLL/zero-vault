using System;
using System.Globalization;
using System.IO;

namespace KeyCoffer.App
{
    /// <summary>
    /// 宿主启动配置。全部来自环境变量，默认值对齐 Electron 版 src/main.js。
    /// </summary>
    internal sealed class HostConfig
    {
        public const string Version = "5.0.0";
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

            string dataDir = Env("KEYCOFFER_DATA_DIR");
            cfg.DataDir = string.IsNullOrEmpty(dataDir)
                ? Path.Combine(appData, "KeyCoffer")
                : Path.GetFullPath(dataDir);

            string backupDir = Env("KEYCOFFER_BACKUP_DIR");
            cfg.BackupDirEnv = string.IsNullOrEmpty(backupDir) ? null : Path.GetFullPath(backupDir);

            cfg.AutoLockMs = DefaultAutoLockMs;
            string rawLock = Env("KEYCOFFER_AUTO_LOCK_MS");
            if (!string.IsNullOrEmpty(rawLock))
            {
                double parsed;
                if (double.TryParse(rawLock, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                    && !double.IsNaN(parsed) && !double.IsInfinity(parsed) && parsed >= 1d)
                {
                    cfg.AutoLockMs = Math.Floor(parsed);
                }
            }

            cfg.HideWindow = Env("KEYCOFFER_HIDE_WINDOW") == "1";

            // WebView2 用户数据只能落在 LocalAppData（或显式覆盖目录），绝不写程序目录。
            string webviewDir = Env("KEYCOFFER_WEBVIEW_DIR");
            cfg.WebViewDir = string.IsNullOrEmpty(webviewDir)
                ? Path.Combine(localAppData, "KeyCoffer", "WebView2")
                : Path.GetFullPath(webviewDir);

            cfg.DebugPort = 0;
            string rawPort = Env("KEYCOFFER_DEBUG_PORT");
            int port;
            if (!string.IsNullOrEmpty(rawPort) && int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                && port >= 1 && port <= 65535)
            {
                cfg.DebugPort = port;
            }

            cfg.DevTools = Env("KEYCOFFER_DEVTOOLS") == "1";

            string logFile = Env("KEYCOFFER_LOG_FILE");
            cfg.LogFile = string.IsNullOrEmpty(logFile)
                ? Path.Combine(localAppData, "KeyCoffer", "logs", "host.log")
                : Path.GetFullPath(logFile);

            return cfg;
        }
    }
}
