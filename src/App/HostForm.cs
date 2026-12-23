using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ZeroVault.Core;

namespace ZeroVault.App
{
    /// <summary>
    /// ZERO VAULT slim 原生命名宿主窗体：无边框 WinForms + WebView2，桥接 window.vaultAPI。
    ///
    /// 桥协议（与 wwwroot/bridge.js 严格对应）：
    ///   页面 -> 宿主：JSON 字符串 {"v":1,"id":"...","method":"vault:xxx|window:xxx","payload":{...}}
    ///   宿主 -> 页面（响应）：{"v":1,"type":"response","id":"...","result":&lt;原样 JSON&gt;}
    ///                        {"v":1,"type":"response","id":"...","error":{"code":"...","message":"..."}}
    ///   宿主 -> 页面（事件）：{"v":1,"type":"event","event":"vault:locked","payload":{"reason":"idle|system|manual"}}
    /// 请求 id 由页面生成并在响应中原样带回；window:beginDrag 为单向消息，无响应。
    /// 所有对页面的 PostWebMessageAsString 都在 UI 线程执行；耗时/可能阻塞的 Core.Invoke 在工作线程执行。
    /// </summary>
    internal sealed class HostForm : Form
    {
        /* ------------------------------ constants ------------------------------ */
        private const string VirtualHost = "zerovault.local";
        private const string IndexUrl = "https://zerovault.local/index.html";
        private const int MaxMessageChars = 2 * 1024 * 1024;
        private const int BaseWidth = 1240;
        private const int BaseHeight = 800;
        private const int MinWidth = 1040;
        private const int MinHeight = 700;

        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 2;
        private const int HTCLIENT = 1;
        private const int HTTRANSPARENT = -1;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WS_MAXIMIZEBOX = 0x00010000;
        private const int WS_SYSMENU = 0x00080000;
        private const int WS_CAPTION = 0x00C00000;
        private const int WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const int SM_CXICON = 11;
        private const int SM_CYICON = 12;
        private const int SM_CXSMICON = 49;
        private const int SM_CYSMICON = 50;
        private const string AppIconResourceName = "ZeroVault.App.app.ico";

        /* ------------------------------ native ------------------------------ */
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        // 目录选择：.NET Framework 4.8 的 FolderBrowserDialog 没有 UseDescriptionForTitle
        // （该属性只在 .NET Core 3.0+ 存在），也不提供直接设置标题的属性。改用 Shell 原生
        // SHBrowseForFolder + BIF_NEWDIALOGSTYLE（新式对话框，lpszTitle 即标题栏文字“选择备份目录”）。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BROWSEINFO
        {
            public IntPtr hwndOwner;
            public IntPtr pidlRoot;
            public IntPtr pszDisplayName;
            public string lpszTitle;
            public uint ulFlags;
            public IntPtr lpfn;
            public IntPtr lParam;
            public int iImage;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHBrowseForFolderW")]
        private static extern IntPtr SHBrowseForFolder(ref BROWSEINFO lpbi);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetPathFromIDListW")]
        private static extern bool SHGetPathFromIDList(IntPtr pidl, StringBuilder pszPath);

        private const uint BIF_RETURNONLYFSDIRS = 0x0001;
        private const uint BIF_NEWDIALOGSTYLE = 0x0040;

        /// <summary>显示系统“选择备份目录”文件夹对话框（必须在 STA 线程调用，owner 为宿主 HWND）。返回 null 表示取消。</summary>
        private static string BrowseForFolderNative(IntPtr ownerHandle, string title)
        {
            var bi = new BROWSEINFO();
            bi.hwndOwner = ownerHandle;
            bi.lpszTitle = title;
            bi.ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE;
            IntPtr pidl = SHBrowseForFolder(ref bi);
            if (pidl == IntPtr.Zero) return null;
            try
            {
                var buffer = new StringBuilder(260);
                if (!SHGetPathFromIDList(pidl, buffer)) return null;
                string path = buffer.ToString();
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }

        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOSENDCHANGING = 0x0400;
        private const int HiddenX = -32000;
        private const int HiddenY = -32000;

        /* ------------------------------ state ------------------------------ */
        private readonly HostConfig _config;
        private readonly VaultService _service;
        private readonly ClipboardGuard _clipboard = new ClipboardGuard();
        private readonly WebView2 _webView;
        private Icon _appSmallIcon;
        private Icon _appLargeIcon;

        private CoreWebView2 _core;
        private string _wwwRoot;
        private float _scale = 1f;
        private bool _closing;
        private bool _cleanedUp;
        private int _exitCode;

        private string _lastStartedAppUrl;
        private string _committedAppUrl;
        private bool _firstLoadLogged;
        private FormWindowState _lastLoggedWindowState = (FormWindowState)(-1);
        // 无边框窗口用 WS_THICKFRAME 换取系统边缘拖拽尺寸，但 WM_NCCALCSIZE 清零了非客户区。
        // WinForms 自带的“最大化→还原”会按带边框语义把还原尺寸撑大 14px（7px×2 不可见边框），
        // 因此这里自己记录 Normal 状态下的真实外框矩形，还原时用 SetWindowPos 精确恢复。
        private RECT _restoreRect;
        private bool _hasRestoreRect;
        private bool _shown;
        private bool _inToggleMaximize;

        private bool _dialogOpen;
        private System.Windows.Forms.Timer _dialogTouchTimer;

        public int ExitCode { get { return _exitCode; } }

        /* ------------------------------ construction ------------------------------ */
        public HostForm(HostConfig config, VaultService service)
        {
            _config = config;
            _service = service;

            try { _scale = GetDpiForSystem() / 96f; } catch { _scale = 1f; }
            if (_scale <= 0f || float.IsNaN(_scale) || float.IsInfinity(_scale)) _scale = 1f;

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            Text = "ZERO VAULT · 零号密钥库";
            BackColor = Color.FromArgb(5, 7, 13);
            MaximizeBox = true;
            MinimizeBox = true;
            KeyPreview = false;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;

            MinimumSize = new Size((int)Math.Round(MinWidth * _scale), (int)Math.Round(MinHeight * _scale));
            Size = new Size((int)Math.Round(BaseWidth * _scale), (int)Math.Round(BaseHeight * _scale));

            if (_config.HideWindow)
            {
                // 隐藏测试模式：窗口放在屏幕外、不占任务栏、显示时不激活，绝不抢桌面焦点。
                ShowInTaskbar = false;
                Location = new Point(-32000, -32000);
            }
            else
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Location = new Point(
                    wa.Left + Math.Max(0, (wa.Width - Width) / 2),
                    wa.Top + Math.Max(0, (wa.Height - Height) / 2));
            }

            try { LoadAppIcons(); }
            catch (Exception ex)
            {
                HostLog.Write("app-icon-load-failed type=" + ex.GetType().Name);
                try
                {
                    Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                    if (exeIcon != null) Icon = exeIcon;
                }
                catch { }
            }

            _webView = new WebView2();
            _webView.Dock = DockStyle.Fill;
            _webView.DefaultBackgroundColor = Color.FromArgb(5, 7, 13);
            _webView.AllowExternalDrop = false;
            Controls.Add(_webView);

            try
            {
                SystemEvents.SessionSwitch += OnSessionSwitch;
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
            }
            catch (Exception ex)
            {
                HostLog.Write("system-events-subscribe-failed type=" + ex.GetType().Name);
            }

            try { _service.Locked += OnCoreLocked; }
            catch (Exception ex) { HostLog.Write("locked-subscribe-failed type=" + ex.GetType().Name); }
        }

        protected override bool ShowWithoutActivation
        {
            get { return _config.HideWindow; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // 加入 WS_THICKFRAME 让系统负责边缘拖拽尺寸/最大化动画；非客户区在 WM_NCCALCSIZE 中清零。
                cp.Style |= WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU;
                cp.Style &= ~WS_CAPTION;
                return cp;
            }
        }

        /* ------------------------------ lifecycle ------------------------------ */
        /// <summary>
        /// 任务栏 / Alt+Tab 使用 ICON_BIG，标题栏使用 ICON_SMALL。从内嵌的多尺寸 ICO 取最接近的
        /// 原生分辨率，并分别经 WM_SETICON 交给窗口，避免系统默认图标或把 32px 硬拉伸到高 DPI。
        /// </summary>
        private void LoadAppIcons()
        {
            using (Stream stream = typeof(HostForm).Assembly.GetManifestResourceStream(AppIconResourceName))
            {
                if (stream == null)
                {
                    HostLog.Write("app-icon-resource=missing fallback=extract");
                    Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                    if (exeIcon != null) Icon = exeIcon;
                    return;
                }
                int sx = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
                int sy = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
                int bx = Math.Max(32, GetSystemMetrics(SM_CXICON));
                int by = Math.Max(32, GetSystemMetrics(SM_CYICON));
                _appSmallIcon = new Icon(stream, new Size(sx, sy));
                stream.Position = 0;
                _appLargeIcon = new Icon(stream, new Size(bx, by));
                Icon = _appLargeIcon;
                HostLog.Write("app-icon-resource=embedded small=" + _appSmallIcon.Width + "x" + _appSmallIcon.Height
                    + " big=" + _appLargeIcon.Width + "x" + _appLargeIcon.Height);
            }
        }

        private void ApplyWindowIcons()
        {
            if (!IsHandleCreated) return;
            try
            {
                if (_appSmallIcon != null) SendMessage(Handle, WM_SETICON, new IntPtr(ICON_SMALL), _appSmallIcon.Handle);
                if (_appLargeIcon != null) SendMessage(Handle, WM_SETICON, new IntPtr(ICON_BIG), _appLargeIcon.Handle);
            }
            catch (Exception ex) { HostLog.Write("app-icon-apply-failed type=" + ex.GetType().Name); }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyWindowIcons();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _shown = true;
            ApplyWindowIcons();
            RememberNormalRect();
            HostLog.Write("host-start version=" + HostConfig.Version
                + " hidden=" + (_config.HideWindow ? "1" : "0")
                + " devtools=" + (_config.DevTools ? "1" : "0")
                + " debugPort=" + _config.DebugPort.ToString(CultureInfo.InvariantCulture)
                + " autoLockMs=" + _config.AutoLockMs.ToString("0", CultureInfo.InvariantCulture));
            HostLog.Write("window-bounds state=" + WindowState + " x=" + Left + " y=" + Top + " w=" + Width + " h=" + Height);
            LogWindowRect("startup");
            Task ignored = InitializeWebViewAsync();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            try
            {
                _scale = e.DeviceDpiNew / 96f;
                if (_scale <= 0f) _scale = 1f;
                MinimumSize = new Size((int)Math.Round(MinWidth * _scale), (int)Math.Round(MinHeight * _scale));
            }
            catch { }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_shown && !_inToggleMaximize && WindowState == FormWindowState.Normal) RememberNormalRect();
            if (WindowState != _lastLoggedWindowState)
            {
                _lastLoggedWindowState = WindowState;
                HostLog.Write("window-state state=" + WindowState + " w=" + Width + " h=" + Height + " x=" + Left + " y=" + Top);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _closing = true;
            Cleanup();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                try { if (_appSmallIcon != null) _appSmallIcon.Dispose(); } catch { }
                try { if (_appLargeIcon != null) _appLargeIcon.Dispose(); } catch { }
                _appSmallIcon = null;
                _appLargeIcon = null;
            }
        }

        private void Cleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { StopDialogTouch(); } catch { }
            try { _clipboard.Cancel(); } catch { }        // 退出尽力清：仅当剪贴板仍是本应用写入的内容
            try { _clipboard.Dispose(); } catch { }
            try { _service.Locked -= OnCoreLocked; } catch { }
            try
            {
                if (_core != null)
                {
                    _core.WebMessageReceived -= OnWebMessageReceived;
                    _core.NewWindowRequested -= OnNewWindowRequested;
                    _core.NavigationStarting -= OnNavigationStarting;
                    _core.NavigationCompleted -= OnNavigationCompleted;
                    _core.PermissionRequested -= OnPermissionRequested;
                    _core.DownloadStarting -= OnDownloadStarting;
                    _core.ProcessFailed -= OnProcessFailed;
                    _core.LaunchingExternalUriScheme -= OnLaunchingExternalUriScheme;
                    _core.WebResourceRequested -= OnWebResourceRequested;
                }
            }
            catch { }
            try { _webView.Dispose(); } catch { }
            HostLog.Write("host-cleanup-done");
        }

        public void NotifySecondInstance()
        {
            RunOnUi(() =>
            {
                if (_config.HideWindow || _closing || IsDisposed) return;
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                try { Show(); Activate(); } catch { }
            });
        }

        /* ------------------------------ WebView2 init ------------------------------ */
        private string ResolveWwwRoot()
        {
            string candidate = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (File.Exists(Path.Combine(candidate, "index.html"))) return candidate;
            // 开发期回退：<slim>/build/app/ZeroVault.exe -> <slim>/wwwroot
            string devCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "wwwroot"));
            if (File.Exists(Path.Combine(devCandidate, "index.html"))) return devCandidate;
            return candidate;
        }

        private void ReportStartupFailure(string userMessage, string logCode)
        {
            _exitCode = 1;
            HostLog.Write("startup-failure code=" + logCode);
            if (!_config.HideWindow)
            {
                try { MessageBox.Show(this, userMessage, "ZERO VAULT 无法启动", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            }
            try { BeginInvoke(new Action(Close)); } catch { }
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                string runtimeVersion;
                try
                {
                    runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
                }
                catch (WebView2RuntimeNotFoundException)
                {
                    ReportStartupFailure("未检测到 Microsoft Edge WebView2 Runtime。\r\n\r\n请先安装 WebView2 Runtime（Evergreen 或 Fixed Version），然后重新启动 ZERO VAULT。", "WEBVIEW2_RUNTIME_MISSING");
                    return;
                }
                if (string.IsNullOrEmpty(runtimeVersion))
                {
                    ReportStartupFailure("未检测到可用的 Microsoft Edge WebView2 Runtime。请安装后重新启动 ZERO VAULT。", "WEBVIEW2_RUNTIME_MISSING");
                    return;
                }
                HostLog.Write("webview2-runtime version=" + runtimeVersion);

                _wwwRoot = ResolveWwwRoot();
                if (!File.Exists(Path.Combine(_wwwRoot, "index.html")))
                {
                    ReportStartupFailure("应用资源缺失：找不到 wwwroot\\index.html。请重新安装完整的 ZERO VAULT。", "WWWROOT_MISSING");
                    return;
                }

                Directory.CreateDirectory(_config.WebViewDir);
                string browserArgs = null;
                if (_config.DebugPort > 0)
                {
                    browserArgs = "--remote-debugging-port=" + _config.DebugPort.ToString(CultureInfo.InvariantCulture);
                }
                var options = new CoreWebView2EnvironmentOptions(browserArgs);
                HostLog.Write("webview2-env-create userData=" + _config.WebViewDir + " debugPort=" + _config.DebugPort.ToString(CultureInfo.InvariantCulture));
                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, _config.WebViewDir, options);
                if (_closing || IsDisposed) return;

                await _webView.EnsureCoreWebView2Async(environment);
                if (_closing || IsDisposed) return;

                CoreWebView2 core = _webView.CoreWebView2;
                if (core == null)
                {
                    ReportStartupFailure("WebView2 初始化失败：未能创建渲染环境。请确认已安装 WebView2 Runtime。", "WEBVIEW2_INIT_FAILED");
                    return;
                }
                ConfigureWebView(core);
                core.Navigate(IndexUrl);
                HostLog.Write("webview2-navigate");

                if (_config.DevTools)
                {
                    try { core.OpenDevToolsWindow(); HostLog.Write("devtools-opened"); }
                    catch (Exception ex) { HostLog.Write("devtools-open-failed type=" + ex.GetType().Name); }
                }
            }
            catch (WebView2RuntimeNotFoundException)
            {
                ReportStartupFailure("未检测到 Microsoft Edge WebView2 Runtime。请先安装 WebView2 Runtime，然后重新启动 ZERO VAULT。", "WEBVIEW2_RUNTIME_MISSING");
            }
            catch (Exception ex)
            {
                // 只记录异常类型与 HRESULT，不记录任何可能含敏感信息的消息正文。
                string hr = "0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture);
                HostLog.Write("webview2-init-failed type=" + ex.GetType().Name + " hr=" + hr);
                ReportStartupFailure("WebView2 初始化失败（错误码 " + hr + "）。\r\n\r\n请确认已安装 Microsoft Edge WebView2 Runtime，且本地用户数据目录可写。", "WEBVIEW2_INIT_FAILED");
            }
        }

        private static void SafeSet(Action action)
        {
            try { action(); } catch { }
        }

        private void ConfigureWebView(CoreWebView2 core)
        {
            _core = core;
            CoreWebView2Settings s = core.Settings;
            s.IsScriptEnabled = true;
            s.IsWebMessageEnabled = true;
            s.AreHostObjectsAllowed = false;
            s.AreDevToolsEnabled = _config.DevTools;
            s.AreDefaultContextMenusEnabled = _config.DevTools;
            s.AreBrowserAcceleratorKeysEnabled = _config.DevTools;
            s.AreDefaultScriptDialogsEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.IsBuiltInErrorPageEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsReputationCheckingRequired = false;

            // 只从本地 wwwroot 目录提供页面；不经过网络，也没有 file:// 的宽松源。
            core.SetVirtualHostNameToFolderMapping(VirtualHost, _wwwRoot, CoreWebView2HostResourceAccessKind.DenyCors);

            core.WebMessageReceived += OnWebMessageReceived;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.PermissionRequested += OnPermissionRequested;
            core.DownloadStarting += OnDownloadStarting;
            core.ProcessFailed += OnProcessFailed;
            core.LaunchingExternalUriScheme += OnLaunchingExternalUriScheme;

            // 宿主层兜底：除本地虚拟主机（及 data: 内联资源）外，一切网络请求直接 403。
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;

            HostLog.Write("webview2-configured devtools=" + (_config.DevTools ? "1" : "0") + " source=virtual-host");
        }

        /* ------------------------------ WebView2 security events ------------------------------ */
        private static bool IsAppUrl(string raw, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrEmpty(raw)) return false;
            Uri parsed;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out parsed)) return false;
            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(parsed.Host, VirtualHost, StringComparison.OrdinalIgnoreCase)) return false;
            if (!parsed.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;
            if (!string.Equals(parsed.AbsolutePath, "/index.html", StringComparison.Ordinal)) return false;
            uri = parsed;
            return true;
        }

        private static string NormalizeNoFragment(Uri uri)
        {
            return uri.GetLeftPart(UriPartial.Path);
        }

        private bool IsTrustedSender(string source)
        {
            Uri uri;
            if (!IsAppUrl(source, out uri)) return false;
            return true;
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            Uri uri;
            if (e.IsRedirected || !IsAppUrl(e.Uri, out uri))
            {
                e.Cancel = true;
                HostLog.Write("navigation-blocked");
                return;
            }
            string target = NormalizeNoFragment(uri);
            _lastStartedAppUrl = target;
            bool isRepeat = _committedAppUrl != null && (
                e.NavigationKind == CoreWebView2NavigationKind.Reload
                || e.NavigationKind == CoreWebView2NavigationKind.BackOrForward
                || string.Equals(target, _committedAppUrl, StringComparison.OrdinalIgnoreCase));
            HostLog.Write("navigation-start kind=" + e.NavigationKind + " repeat=" + (isRepeat ? "1" : "0"));
            if (isRepeat)
            {
                // 页面重载/后退前进：一次性恢复码展示态作废并重新锁定（对应 Electron did-start-navigation 的恢复态清理）。
                try { _service.LockExternal("reload"); }
                catch (Exception ex) { HostLog.Write("reload-lock-failed type=" + ex.GetType().Name); }
            }
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                HostLog.Write("navigation-failed status=" + e.WebErrorStatus);
                return;
            }
            string started = _lastStartedAppUrl;
            _committedAppUrl = started ?? IndexUrl;
            HostLog.Write("page-loaded first=" + (_firstLoadLogged ? "0" : "1"));
            _firstLoadLogged = true;
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            HostLog.Write("popup-blocked");
        }

        private void OnPermissionRequested(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            e.State = CoreWebView2PermissionState.Deny;
            HostLog.Write("permission-denied");
        }

        private void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            e.Cancel = true;
            HostLog.Write("download-blocked");
        }

        private void OnLaunchingExternalUriScheme(object sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
        {
            e.Cancel = true;
            HostLog.Write("external-scheme-blocked");
        }

        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            string raw = null;
            try { raw = e.Request.Uri; } catch { }
            Uri uri;
            if (raw != null && Uri.TryCreate(raw, UriKind.Absolute, out uri))
            {
                if (string.Equals(uri.Scheme, "data", StringComparison.OrdinalIgnoreCase)) return;
                if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            try
            {
                e.Response = _core.Environment.CreateWebResourceResponse(new MemoryStream(new byte[0]), 403, "Forbidden", "Content-Type: text/plain; charset=utf-8");
                HostLog.Write("remote-resource-blocked");
            }
            catch (Exception ex)
            {
                HostLog.Write("resource-filter-error type=" + ex.GetType().Name);
            }
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            // 仅记录失败种类与错误码，不输出任何页面/请求内容。
            string extra = "";
            try { extra = " reason=" + e.Reason + " exitCode=" + e.ExitCode; } catch { }
            HostLog.Write("webview-process-failed kind=" + e.ProcessFailedKind + extra);
            if (_config.HideWindow) return;
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                _exitCode = 1;
                RunOnUi(() =>
                {
                    try
                    {
                        MessageBox.Show(this, "WebView2 渲染进程已退出（错误码 " + e.ProcessFailedKind + "），应用将关闭。", "ZERO VAULT", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    catch { }
                    try { Close(); } catch { }
                });
            }
            else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                // 渲染进程崩溃：重新加载本地页面；重载会经 NavigationStarting 触发重新锁定。
                RunOnUi(() =>
                {
                    try { if (_core != null && !_closing) _core.Reload(); } catch { }
                });
            }
        }

        /* ------------------------------ window plumbing ------------------------------ */
        private int EdgeThickness()
        {
            return Math.Max(4, (int)Math.Round(6 * _scale));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                // 去掉 WS_THICKFRAME 的非客户区：客户区等于整窗矩形（无边框）。
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_GETMINMAXINFO)
            {
                base.WndProc(ref m);
                if (m.LParam != IntPtr.Zero)
                {
                    MINMAXINFO info = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                    IntPtr monitor = MonitorFromWindow(Handle, 2 /* MONITOR_DEFAULTTONEAREST */);
                    if (monitor != IntPtr.Zero)
                    {
                        MONITORINFO mi = new MONITORINFO();
                        mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                        if (GetMonitorInfo(monitor, ref mi))
                        {
                            // 最大化只铺满工作区（不遮挡任务栏），对齐 Electron 行为。
                            info.ptMaxPosition.X = mi.rcWork.Left - mi.rcMonitor.Left;
                            info.ptMaxPosition.Y = mi.rcWork.Top - mi.rcMonitor.Top;
                            info.ptMaxSize.X = mi.rcWork.Right - mi.rcWork.Left;
                            info.ptMaxSize.Y = mi.rcWork.Bottom - mi.rcWork.Top;
                        }
                    }
                    info.ptMinTrackSize.X = MinimumSize.Width;
                    info.ptMinTrackSize.Y = MinimumSize.Height;
                    Marshal.StructureToPtr(info, m.LParam, true);
                }
                return;
            }
            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = (IntPtr)HitTestWindow(m.LParam);
                return;
            }
            base.WndProc(ref m);
        }

        /// <summary>由窗体/被拦截的 WebView2 子窗口调用的命中测试：窗口边缘 6 DIP 返回系统尺寸边框代码。</summary>
        private int HitTestWindow(IntPtr lParam)
        {
            if (WindowState != FormWindowState.Normal) return HTCLIENT;
            long lp = lParam.ToInt64();
            int sx = unchecked((short)(lp & 0xFFFF));
            int sy = unchecked((short)((lp >> 16) & 0xFFFF));
            Point client = PointToClient(new Point(sx, sy));
            return HitTestClientPoint(client);
        }

        private int HitTestClientPoint(Point client)
        {
            if (WindowState != FormWindowState.Normal) return HTCLIENT;
            int edge = EdgeThickness();
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            bool inside = client.X >= 0 && client.Y >= 0 && client.X < w && client.Y < h;
            if (!inside) return HTCLIENT;
            bool left = client.X < edge;
            bool right = client.X >= w - edge;
            bool top = client.Y < edge;
            bool bottom = client.Y >= h - edge;
            if (top && left) return HTTOPLEFT;
            if (top && right) return HTTOPRIGHT;
            if (bottom && left) return HTBOTTOMLEFT;
            if (bottom && right) return HTBOTTOMRIGHT;
            if (left) return HTLEFT;
            if (right) return HTRIGHT;
            if (top) return HTTOP;
            if (bottom) return HTBOTTOM;
            return HTCLIENT;
        }

        private void DoMinimize()
        {
            HostLog.Write("window:minimize");
            WindowState = FormWindowState.Minimized;
            LogWindowRect("after-minimize");
        }

        private void DoToggleMaximize()
        {
            HostLog.Write("window:toggleMaximize");
            if (WindowState == FormWindowState.Maximized)
            {
                _inToggleMaximize = true;
                try
                {
                    WindowState = FormWindowState.Normal;
                    if (_hasRestoreRect)
                    {
                        int rw = _restoreRect.Right - _restoreRect.Left;
                        int rh = _restoreRect.Bottom - _restoreRect.Top;
                        SetWindowPos(Handle, IntPtr.Zero, _restoreRect.Left, _restoreRect.Top, rw, rh, SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                }
                finally { _inToggleMaximize = false; }
            }
            else
            {
                if (WindowState == FormWindowState.Normal) RememberNormalRect();
                WindowState = FormWindowState.Maximized;
                if (_config.HideWindow && WindowState == FormWindowState.Maximized)
                {
                    // 仅测试隐藏模式：真实完成最大化状态切换（WS_MAXIMIZE），但把窗口本体留在屏幕外，
                    // 避免自动化测试把最大化窗口盖到用户桌面/抢焦点。
                    bool ok = SetWindowPos(Handle, IntPtr.Zero, HiddenX, HiddenY, Width, Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
                    HostLog.Write("window-hidden-offscreen ok=" + (ok ? "1" : "0"));
                }
            }
            LogWindowRect("after-toggleMaximize");
        }

        private void RememberNormalRect()
        {
            if (!IsHandleCreated || WindowState != FormWindowState.Normal) return;
            RECT r;
            if (GetWindowRect(Handle, out r))
            {
                _restoreRect = r;
                _hasRestoreRect = true;
            }
        }

        private void LogWindowRect(string tag)
        {
            try
            {
                RECT r;
                if (GetWindowRect(Handle, out r))
                {
                    HostLog.Write("window-rect tag=" + tag + " state=" + WindowState
                        + " x=" + r.Left + " y=" + r.Top + " w=" + (r.Right - r.Left) + " h=" + (r.Bottom - r.Top));
                }
            }
            catch { }
        }

        /// <summary>
        /// 标题栏拖动：bridge.js 检测到在 .titlebar 上按下并移动后发送 window:beginDrag，
        /// 这里释放页面捕获并让系统进入标准窗口移动循环。
        /// </summary>
        private void DoBeginDrag()
        {
            if (WindowState == FormWindowState.Minimized) return;
            HostLog.Write("window:beginDrag");
            try
            {
                ReleaseCapture();
                POINT pt;
                if (!GetCursorPos(out pt))
                {
                    pt.X = unchecked((short)(Cursor.Position.X & 0xFFFF));
                    pt.Y = unchecked((short)(Cursor.Position.Y & 0xFFFF));
                }
                IntPtr lParam = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, lParam);
            }
            catch (Exception ex)
            {
                HostLog.Write("beginDrag-failed type=" + ex.GetType().Name);
            }
        }

        /* ------------------------------ system events ------------------------------ */
        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock
                || e.Reason == SessionSwitchReason.ConsoleDisconnect
                || e.Reason == SessionSwitchReason.RemoteDisconnect)
            {
                HostLog.Write("system-session-switch reason=" + e.Reason);
                RunOnUi(LockForSystem);
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                HostLog.Write("system-power-suspend");
                RunOnUi(LockForSystem);
            }
        }

        private void LockForSystem()
        {
            if (_closing) return;
            try { _service.LockExternal("system"); }
            catch (Exception ex) { HostLog.Write("lock-external-failed type=" + ex.GetType().Name); }
        }

        /* ------------------------------ core events ------------------------------ */
        private void OnCoreLocked(string reason)
        {
            string safe = (reason == "system" || reason == "idle" || reason == "manual") ? reason : "idle";
            HostLog.Write("core-locked reason=" + safe);
            RunOnUi(() =>
            {
                if (_closing || IsDisposed) return;
                try { _clipboard.Cancel(); } catch { }
                var evt = new JObject();
                evt["v"] = 1;
                evt["type"] = "event";
                evt["event"] = "vault:locked";
                var payload = new JObject();
                payload["reason"] = safe;
                evt["payload"] = payload;
                PostEnvelope(evt);
            });
        }

        /* ------------------------------ bridge: receive/dispatch ------------------------------ */
        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string source = null;
            try { source = e.Source; } catch { }
            if (!IsTrustedSender(source))
            {
                HostLog.Write("bridge-reject-source");
                return;
            }
            string text;
            try { text = e.TryGetWebMessageAsString(); }
            catch
            {
                HostLog.Write("bridge-reject-type");
                return;
            }
            if (string.IsNullOrEmpty(text) || text.Length > MaxMessageChars)
            {
                HostLog.Write("bridge-reject-size");
                return;
            }
            JObject msg;
            try { msg = JObject.Parse(text); }
            catch
            {
                HostLog.Write("bridge-reject-json");
                return;
            }
            JToken version = msg["v"];
            if (version == null || version.Type != JTokenType.Integer || (long)version != 1)
            {
                HostLog.Write("bridge-reject-version");
                return;
            }
            string id = msg["id"] != null && msg["id"].Type == JTokenType.String ? (string)msg["id"] : null;
            string method = msg["method"] != null && msg["method"].Type == JTokenType.String ? (string)msg["method"] : null;
            if (string.IsNullOrEmpty(id) || id.Length > 80 || string.IsNullOrEmpty(method) || method.Length > 80)
            {
                HostLog.Write("bridge-reject-frame");
                return;
            }
            JObject payload = msg["payload"] as JObject;
            if (payload == null) payload = new JObject();
            try
            {
                HandleRequest(id, method, payload);
            }
            catch (Exception ex)
            {
                HostLog.Write("bridge-handler-exception method=" + method + " type=" + ex.GetType().Name);
                if (method != "window:beginDrag") SendErrorEnvelope(id, "INTERNAL_ERROR", "内部错误，请稍后重试");
            }
        }

        private void HandleRequest(string id, string method, JObject payload)
        {
            switch (method)
            {
                case "window:minimize":
                    DoMinimize();
                    RespondOk(id);
                    break;
                case "window:toggleMaximize":
                    DoToggleMaximize();
                    RespondOk(id);
                    break;
                case "window:close":
                    HostLog.Write("window:close");
                    RespondOk(id);
                    try { BeginInvoke(new Action(Close)); } catch { }
                    break;
                case "window:beginDrag":
                    DoBeginDrag();
                    break;
                case "vault:getStatus":
                    HandleGetStatus(id);
                    break;
                case "vault:copySecret":
                    HandleCopySecret(id, payload, false);
                    break;
                case "vault:copyTransient":
                    HandleCopySecret(id, payload, true);
                    break;
                case "vault:chooseBackupDir":
                    HandleChooseBackupDir(id);
                    break;
                default:
                    if (method.StartsWith("vault:", StringComparison.Ordinal))
                    {
                        ForwardToCore(id, method, payload.ToString(Formatting.None));
                    }
                    else
                    {
                        HostLog.Write("bridge-unknown-method");
                        RespondErrorResult(id, "VALIDATION_ERROR", "不支持的操作");
                    }
                    break;
            }
        }

        /* ------------------------------ bridge: sending ------------------------------ */
        private void PostEnvelope(JObject envelope)
        {
            if (_closing || IsDisposed) return;
            CoreWebView2 core = _core;
            if (core == null) return;
            try
            {
                core.PostWebMessageAsString(envelope.ToString(Formatting.None));
            }
            catch (Exception ex)
            {
                HostLog.Write("bridge-post-failed type=" + ex.GetType().Name);
            }
        }

        private void SendResponse(string id, JToken result)
        {
            var envelope = new JObject();
            envelope["v"] = 1;
            envelope["type"] = "response";
            envelope["id"] = id;
            envelope["result"] = result;
            PostEnvelope(envelope);
        }

        private void SendErrorEnvelope(string id, string code, string message)
        {
            var envelope = new JObject();
            envelope["v"] = 1;
            envelope["type"] = "response";
            envelope["id"] = id;
            var error = new JObject();
            error["code"] = code;
            error["message"] = message;
            envelope["error"] = error;
            PostEnvelope(envelope);
        }

        private static JObject ErrorResult(string code, string message)
        {
            var error = new JObject();
            error["code"] = code;
            error["message"] = message;
            var result = new JObject();
            result["ok"] = false;
            result["error"] = error;
            return result;
        }

        private void RespondOk(string id)
        {
            var result = new JObject();
            result["ok"] = true;
            SendResponse(id, result);
        }

        private void RespondErrorResult(string id, string code, string message)
        {
            SendResponse(id, ErrorResult(code, message));
        }

        private void RespondResult(string id, JToken result)
        {
            SendResponse(id, result);
        }

        private void RunOnUi(Action action)
        {
            try
            {
                if (IsDisposed || Disposing) return;
                if (InvokeRequired)
                {
                    if (!IsHandleCreated) return;
                    BeginInvoke((MethodInvoker)(() =>
                    {
                        if (IsDisposed || Disposing) return;
                        try { action(); }
                        catch (Exception ex) { HostLog.Write("ui-action-exception type=" + ex.GetType().Name); }
                    }));
                }
                else
                {
                    action();
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        /* ------------------------------ bridge: host handlers ------------------------------ */
        private void HandleGetStatus(string id)
        {
            try
            {
                string json = _service.GetStatusJson();
                JToken token = JToken.Parse(json);
                if (token.Type != JTokenType.Object)
                {
                    HostLog.Write("getStatus-invalid");
                    SendErrorEnvelope(id, "INTERNAL_ERROR", "无法读取密钥库状态，请稍后重试");
                    return;
                }
                SendResponse(id, token);
            }
            catch (Exception ex)
            {
                HostLog.Write("getStatus-failed type=" + ex.GetType().Name);
                SendErrorEnvelope(id, "INTERNAL_ERROR", "无法读取密钥库状态，请稍后重试");
            }
        }

        private void ForwardToCore(string id, string method, string payloadJson)
        {
            HostLog.Write("core-invoke method=" + method);
            Task.Run(() =>
            {
                string resultJson = null;
                try
                {
                    resultJson = _service.Invoke(method, payloadJson);
                }
                catch (Exception ex)
                {
                    HostLog.Write("core-invoke-exception method=" + method + " type=" + ex.GetType().Name);
                }
                JToken token = null;
                if (!string.IsNullOrEmpty(resultJson))
                {
                    try { token = JToken.Parse(resultJson); }
                    catch { token = null; }
                }
                if (token == null || token.Type == JTokenType.Null)
                {
                    HostLog.Write("core-invoke-invalid-result method=" + method);
                    token = ErrorResult("INTERNAL_ERROR", "内部错误，请稍后重试");
                }
                // 手动 vault:lock 不触发 Locked 事件（契约）：在工作线程确认 Core 已锁定后，
                // 回到 UI 线程取消/清理受控剪贴板，避免锁屏后定时器仍持有旧内容。
                bool stillUnlocked = false;
                try { stillUnlocked = _service.IsUnlocked; } catch { stillUnlocked = false; }
                RunOnUi(() =>
                {
                    if (!stillUnlocked)
                    {
                        try { _clipboard.Cancel(); } catch { }
                    }
                    SendResponse(id, token);
                });
            });
        }

        private const string CopyTextInvalidMessage = "要复制的内容需为 1–4096 个字符的文本";
        private const string CopySecondsInvalidMessage = "剪贴板清理时间需为 1–600 秒的整数";
        private const string LockedMessage = "密钥库已锁定，请先解锁";

        private void HandleCopySecret(string id, JObject payload, bool transient)
        {
            HostLog.Write(transient ? "host-copyTransient" : "host-copySecret");
            bool unlocked;
            try { unlocked = _service.IsUnlocked; }
            catch (Exception ex)
            {
                HostLog.Write("clipboard-unlock-check-failed type=" + ex.GetType().Name);
                unlocked = false;
            }
            if (!unlocked)
            {
                RespondErrorResult(id, "NOT_INITIALIZED", LockedMessage);
                return;
            }

            JToken textTok = payload["text"];
            if (textTok == null || textTok.Type != JTokenType.String)
            {
                RespondErrorResult(id, "VALIDATION_ERROR", CopyTextInvalidMessage);
                return;
            }
            string text = (string)textTok;
            if (text.Length < 1 || text.Length > 4096)
            {
                RespondErrorResult(id, "VALIDATION_ERROR", CopyTextInvalidMessage);
                return;
            }

            int seconds = 30;
            if (!transient)
            {
                JToken secTok = payload["clearAfterSeconds"];
                if (secTok != null && secTok.Type != JTokenType.Null && secTok.Type != JTokenType.Undefined)
                {
                    long val = 0;
                    bool valid = false;
                    if (secTok.Type == JTokenType.Integer)
                    {
                        try { val = secTok.Value<long>(); valid = val >= 1 && val <= 600; }
                        catch { valid = false; }
                    }
                    else if (secTok.Type == JTokenType.Float)
                    {
                        double d = secTok.Value<double>();
                        if (!double.IsNaN(d) && !double.IsInfinity(d) && d == Math.Floor(d) && d >= 1 && d <= 600)
                        {
                            val = (long)d;
                            valid = true;
                        }
                    }
                    if (!valid)
                    {
                        RespondErrorResult(id, "VALIDATION_ERROR", CopySecondsInvalidMessage);
                        return;
                    }
                    seconds = (int)val;
                }
            }

            try
            {
                _clipboard.CopySecretWithAutoClear(text, seconds);
            }
            catch (Exception ex)
            {
                HostLog.Write("clipboard-write-failed type=" + ex.GetType().Name + " hr=0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture));
                RespondErrorResult(id, "INTERNAL_ERROR", "无法写入剪贴板，请稍后重试");
                return;
            }

            try { _service.Touch(); }
            catch (Exception ex) { HostLog.Write("touch-failed type=" + ex.GetType().Name); }
            HostLog.Write("clipboard-write-ok seconds=" + seconds.ToString(CultureInfo.InvariantCulture));

            var result = new JObject();
            result["ok"] = true;
            result["clearAfterSeconds"] = seconds;
            RespondResult(id, result);
        }

        private sealed class OwnerWindow : IWin32Window
        {
            private readonly IntPtr _handle;
            public OwnerWindow(long handle) { _handle = new IntPtr(handle); }
            public IntPtr Handle { get { return _handle; } }
        }

        private void StartDialogTouch()
        {
            StopDialogTouch();
            int interval = 1000;
            double third = _config.AutoLockMs / 3.0;
            if (!double.IsNaN(third) && third >= 100d) interval = (int)Math.Min(5000d, Math.Floor(third));
            else interval = 100;
            _dialogTouchTimer = new System.Windows.Forms.Timer();
            _dialogTouchTimer.Interval = interval;
            _dialogTouchTimer.Tick += (sender, args) =>
            {
                if (!_dialogOpen || _closing) return;
                try
                {
                    if (_service.IsUnlocked) _service.Touch();
                }
                catch (Exception ex)
                {
                    HostLog.Write("dialog-touch-failed type=" + ex.GetType().Name);
                }
            };
            _dialogTouchTimer.Start();
            HostLog.Write("dialog-hold-start intervalMs=" + interval.ToString(CultureInfo.InvariantCulture));
        }

        private void StopDialogTouch()
        {
            System.Windows.Forms.Timer timer = _dialogTouchTimer;
            _dialogTouchTimer = null;
            if (timer != null)
            {
                try { timer.Stop(); } catch { }
                try { timer.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// 选择备份目录。FolderBrowserDialog 在独立 STA 线程上以模态方式运行（以主窗体为 owner），
        /// 主 UI 线程在此期间持续运行“活动心跳”定时器调用 service.Touch()，使 Core 的空闲自动锁
        /// 不会因为用户正在系统目录对话框里挑选目录而误锁；对话框关闭后停止心跳并按结果继续。
        /// </summary>
        private void HandleChooseBackupDir(string id)
        {
            HostLog.Write("host-chooseBackupDir");
            bool unlocked = false;
            try { unlocked = _service.IsUnlocked; } catch { }
            if (!unlocked)
            {
                RespondErrorResult(id, "NOT_INITIALIZED", LockedMessage);
                return;
            }
            if (_dialogOpen)
            {
                RespondErrorResult(id, "VALIDATION_ERROR", "目录选择窗口已打开，请先完成当前选择");
                return;
            }
            _dialogOpen = true;
            try { _service.Touch(); } catch (Exception ex) { HostLog.Write("touch-failed type=" + ex.GetType().Name); }
            StartDialogTouch();

            long ownerHandle = Handle.ToInt64();
            var thread = new Thread(() =>
            {
                bool canceled = true;
                string selected = null;
                try
                {
#if STUB_CORE
                    // 仅 stub 测试构建存在：用可控延时模拟“用户在系统对话框里停留”，返回取消或指定路径。
                    int waitMs = 0;
                    int.TryParse(Environment.GetEnvironmentVariable("ZERO_VAULT_TEST_DIALOG_MS"), out waitMs);
                    if (waitMs > 0) Thread.Sleep(Math.Min(waitMs, 120000));
                    string testPath = Environment.GetEnvironmentVariable("ZERO_VAULT_TEST_DIALOG_PATH");
                    if (!string.IsNullOrEmpty(testPath))
                    {
                        canceled = false;
                        selected = testPath;
                    }
#else
                    string picked = BrowseForFolderNative(new IntPtr(ownerHandle), "选择备份目录");
                    if (!string.IsNullOrWhiteSpace(picked))
                    {
                        canceled = false;
                        selected = picked;
                    }
#endif
                }
                catch (Exception ex)
                {
                    HostLog.Write("chooseDir-dialog-exception type=" + ex.GetType().Name);
                    canceled = true;
                    selected = null;
                }
                RunOnUi(() => OnChooseBackupDirClosed(id, canceled, selected));
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Name = "ZeroVault-FolderDialog";
            thread.Start();
        }

        private void OnChooseBackupDirClosed(string id, bool canceled, string selected)
        {
            _dialogOpen = false;
            StopDialogTouch();
            HostLog.Write("dialog-hold-stop");
            try { _service.Touch(); } catch (Exception ex) { HostLog.Write("touch-failed type=" + ex.GetType().Name); }
            if (_closing || IsDisposed) return;
            if (canceled || string.IsNullOrEmpty(selected))
            {
                HostLog.Write("chooseBackupDir-canceled");
                var result = new JObject();
                result["ok"] = true;
                result["canceled"] = true;
                RespondResult(id, result);
                return;
            }
            HostLog.Write("chooseBackupDir-selected");
            var payload = new JObject();
            payload["path"] = selected;
            ForwardToCore(id, "vault:selectBackupDir", payload.ToString(Formatting.None));
        }
    }
}
