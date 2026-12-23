using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ZeroVault.Core;

namespace ZeroVault.App
{
    internal static class Program
    {
        private static string MutexNameFor(string dataDir)
        {
            string normalized = dataDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
            using (SHA1 sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                var sb = new StringBuilder();
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
                // Local\ 命名空间：同一登录会话内按数据目录隔离（不同 ZERO_VAULT_DATA_DIR 互不影响）。
                return "Local\\ZeroVault.Slim." + sb.ToString();
            }
        }

        private static void Fail(HostConfig config, string message, string logCode, Exception ex)
        {
            HostLog.Write("startup-failure code=" + logCode + (ex != null ? " type=" + ex.GetType().Name : ""));
            if (!config.HideWindow)
            {
                try { MessageBox.Show(message, "ZERO VAULT 无法启动", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            HostConfig config;
            try
            {
                config = HostConfig.FromEnvironment();
            }
            catch
            {
                return 2;
            }
            HostLog.Init(config.LogFile);
            HostLog.Write("host-main version=" + HostConfig.Version);

            // DPI 感知由 app.manifest 声明（PerMonitorV2）；.NET Framework 4.8 无需代码调用。
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string mutexName = MutexNameFor(config.DataDir);
            bool createdNew;
            Mutex mutex = null;
            try
            {
                mutex = new Mutex(true, mutexName, out createdNew);
            }
            catch
            {
                createdNew = true; // 命名互斥体不可用时仍允许启动
            }

            if (!createdNew)
            {
                // 已有同数据目录实例：唤醒它的窗口后退出（对齐 Electron second-instance 行为）。
                try
                {
                    EventWaitHandle existing;
                    if (EventWaitHandle.TryOpenExisting(mutexName + ".wake", out existing))
                    {
                        using (existing) { existing.Set(); }
                    }
                }
                catch { }
                HostLog.Write("host-second-instance-exit");
                try { if (mutex != null) mutex.Dispose(); } catch { }
                return 0;
            }

            EventWaitHandle wake = null;
            try { wake = new EventWaitHandle(false, EventResetMode.AutoReset, mutexName + ".wake"); } catch { }

            VaultService service = null;
            int exitCode = 0;
            try
            {
                try
                {
                    Directory.CreateDirectory(config.DataDir);
                }
                catch (Exception ex)
                {
                    Fail(config, "无法创建 ZERO VAULT 数据目录，请检查路径与权限。", "DATA_DIR_CREATE_FAILED", ex);
                    return 1;
                }

                try
                {
                    service = new VaultService(config.DataDir, config.BackupDirEnv, HostConfig.Version, config.AutoLockMs);
                }
                catch (Exception ex)
                {
                    Fail(config, "无法初始化本地密钥库服务（" + ex.GetType().Name + "）。请检查数据目录是否可读写，或重新启动应用。", "CORE_INIT_FAILED", ex);
                    return 1;
                }

                using (var form = new HostForm(config, service))
                {
                    RegisteredWaitHandle registered = null;
                    if (wake != null)
                    {
                        try
                        {
                            registered = ThreadPool.RegisterWaitForSingleObject(
                                wake,
                                (state, timedOut) => { if (!timedOut) form.NotifySecondInstance(); },
                                null, Timeout.Infinite, false);
                        }
                        catch { }
                    }
                    try
                    {
                        Application.Run(form);
                    }
                    finally
                    {
                        if (registered != null) { try { registered.Unregister(null); } catch { } }
                    }
                    exitCode = form.ExitCode;
                }
                return exitCode;
            }
            catch (Exception ex)
            {
                Fail(config, "ZERO VAULT 启动失败（" + ex.GetType().Name + "）。请查看日志或重新安装。", "HOST_FATAL", ex);
                return 1;
            }
            finally
            {
                if (service != null)
                {
                    try { service.Dispose(); } catch { }
                }
                HostLog.Write("host-exit code=" + exitCode);
                try { if (wake != null) wake.Dispose(); } catch { }
                try { if (mutex != null) { mutex.ReleaseMutex(); } } catch { }
                try { if (mutex != null) mutex.Dispose(); } catch { }
            }
        }
    }
}
