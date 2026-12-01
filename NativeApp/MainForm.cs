using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PortSecurityTool
{
    public class MainForm : Form
    {
        private readonly WebBrowser _browser;
        private readonly Bridge _bridge;

        // 远程桌面：承载 RustDesk 原生界面的容器（覆盖在 WebBrowser 之上）
        private Panel _rdpHost;
        // 远程桌面容器顶部的客户端风格标题条（覆盖 RustDesk 自绘标题栏的位置）
        private Panel _rdpBar;
        private Timer _rdpAlignTimer;

        private static readonly Font RdpBarTitleFont =
            new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        private static readonly Font RdpBarHintFont =
            new Font("Microsoft YaHei UI", 8.25f);

        private NotifyIcon _tray;
        private ContextMenuStrip _trayMenu;
        private bool _reallyExit;
        private bool _trayHintShown;
        private readonly bool _startMinimized;
        private Timer _syncTimer;
        private Timer _acceptGuardTimer;
        private volatile bool _syncing;

        internal WebBrowser Browser { get { return _browser; } }

        public MainForm() : this(false) { }

        public MainForm(bool startMinimized)
        {
            _startMinimized = startMinimized;

            Text = SystemIntegration.WindowTitle;
            try
            {
                var iconStream = Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("PortSecurityTool.app.ico");
                if (iconStream != null)
                    using (iconStream) Icon = new Icon(iconStream);
            }
            catch { /* 图标加载失败不影响运行 */ }
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(6, 16, 29);
            ShowInTaskbar = true;
            int w = 1240, h = 820;
            Size = new Size(w, h);
            Location = new Point(
                Math.Max(0, (Screen.PrimaryScreen.Bounds.Width - w) / 2),
                Math.Max(0, (Screen.PrimaryScreen.Bounds.Height - h) / 2));

            _bridge = new Bridge(this);
            _browser = new WebBrowser
            {
                Dock = DockStyle.Fill,
                ObjectForScripting = _bridge,
                ScrollBarsEnabled = false,
                AllowWebBrowserDrop = false,
                // 必须保留编辑快捷键（Ctrl+A/C/V/X），否则输入框无法粘贴；
                // 右键菜单只在输入框内由脚本放行，其它区域仍由 oncontextmenu 拦截。
                WebBrowserShortcutsEnabled = true,
                IsWebBrowserContextMenuEnabled = true
            };
            Controls.Add(_browser);

            // 内嵌 HTML 直接加载，无外部文件依赖
            _browser.DocumentCompleted += Browser_DocumentCompleted;
            _browser.DocumentText = LoadEmbeddedHtml();

            InitTray();
            // 数据上传：启动局域网代理（供服务端扫描拉取）与自动上传定时器
            try { if (LanAgent.Enabled) LanAgent.Start(); } catch { }
            RestoreApiSync();

            // 远程桌面：随主程序启动自动拉起 RustDesk 接受端并常驻。
            // 接受方无需任何界面操作；对方发起连接时，RustDesk 自动弹窗，点「同意」即可。
            if (EmbeddedRemote.AutoAccept) StartAcceptGuard();
        }

        // ---------------- 远程桌面接受端守护 ----------------
        private const int AcceptGuardIntervalMs = 3000;
        private static readonly object _acceptGuardLock = new object();
        private static volatile bool s_exiting;

        /// <summary>
        /// 启动接受端并挂载守护：定期检测 RustDesk 是否存活，被关闭后自动重新拉起。
        /// 首次拉起放在后台线程执行，避免解压内置客户端阻塞首屏。
        /// </summary>
        private void StartAcceptGuard()
        {
            Task.Run(delegate { EnsureAcceptRunning(); });

            try
            {
                if (_acceptGuardTimer == null)
                {
                    _acceptGuardTimer = new Timer { Interval = AcceptGuardIntervalMs };
                    _acceptGuardTimer.Tick += AcceptGuardTick;
                }
                if (!_acceptGuardTimer.Enabled) _acceptGuardTimer.Start();
            }
            catch { }
        }

        private void AcceptGuardTick(object sender, EventArgs e)
        {
            if (_reallyExit) return;
            Task.Run(delegate { EnsureAcceptRunning(); });
        }

        private static void EnsureAcceptRunning()
        {
            // 加锁避免定时器节拍与启动任务并发时重复拉起多个实例
            if (!System.Threading.Monitor.TryEnter(_acceptGuardLock)) return;
            try
            {
                if (s_exiting) return;
                if (EmbeddedRemote.IsRunning()) return;
                EmbeddedRemote.Open("");   // 无 target：作为接受端待连接
            }
            catch { }
            finally { System.Threading.Monitor.Exit(_acceptGuardLock); }
        }

        // ---------------- 托盘 ----------------
        private void InitTray()
        {
            try
            {
                _trayMenu = new ContextMenuStrip();
                _trayMenu.Items.Add("显示主界面", null, delegate { ShowMain(); });
                _trayMenu.Items.Add("立即上传数据（供服务端拉取）", null, delegate { RunApiSync(false); });
                _trayMenu.Items.Add(new ToolStripSeparator());
                _trayMenu.Items.Add("退出", null, delegate { RealExit(); });

                _tray = new NotifyIcon
                {
                    Icon = Icon != null ? Icon : SystemIcons.Application,
                    Text = "网络信息采集和端口管理工具",
                    Visible = true,
                    ContextMenuStrip = _trayMenu
                };
                _tray.DoubleClick += delegate { ShowMain(); };
            }
            catch { }
        }

        public void ShowMain()
        {
            try
            {
                Show();
                WindowState = FormWindowState.Normal;
                ShowInTaskbar = true;
                Activate();
                BringToFront();
                // 托盘最小化期间窗口被隐藏，RustDesk 渲染面可能已失效，这里强制刷新一次
                if (_rdpHost != null && _rdpHost.Visible)
                    RemoteEmbed.Refresh(_rdpHost.ClientSize.Width, _rdpHost.ClientSize.Height);
            }
            catch { }
        }

        public void HideToTray()
        {
            // 最小化到托盘时保持 RustDesk 接受端常驻，对方仍可发起远程请求。
            try
            {
                Hide();
                ShowInTaskbar = false;
                if (!_trayHintShown && _tray != null)
                {
                    _trayHintShown = true;
                    _tray.ShowBalloonTip(4000, "已最小化到托盘",
                        "程序仍在后台运行，端口封堵与定时采集不受影响。\n双击托盘图标可重新打开。",
                        ToolTipIcon.Info);
                }
            }
            catch { }
        }

        /// <summary>界面「关闭」按钮 / 右上角 × 的统一入口。</summary>
        public void RequestClose()
        {
            if (AppConfig.GetBool("ui.tray", true)) HideToTray();
            else RealExit();
        }

        public void RealExit()
        {
            _reallyExit = true;
            s_exiting = true;
            // 先停守护，避免退出过程中又把 RustDesk 拉起
            try { if (_acceptGuardTimer != null) _acceptGuardTimer.Stop(); } catch { }
            try { if (_rdpAlignTimer != null) _rdpAlignTimer.Stop(); } catch { }
            try { RemoteEmbed.Shutdown(); } catch { }
            try { EmbeddedRemote.CloseAll(); } catch { }
            try { if (_syncTimer != null) _syncTimer.Stop(); } catch { }
            try { LanAgent.Stop(); } catch { }
            try
            {
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch { }
            try { Close(); } catch { }
            Application.ExitThread();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_reallyExit && e.CloseReason == CloseReason.UserClosing && AppConfig.GetBool("ui.tray", true))
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            // 第二个实例启动时发来的「显示主界面」消息（含托盘隐藏状态）
            try
            {
                if (m.Msg == (int)SystemIntegration.ShowMainMessage)
                {
                    ShowMain();
                    return;
                }
            }
            catch { }
            base.WndProc(ref m);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_startMinimized) HideToTray();
        }

        // ---------------- 定时自动同步（客户端主动推送到服务端） ----------------
        public void RestoreApiSync()
        {
            try
            {
                if (_syncTimer == null)
                {
                    _syncTimer = new Timer();
                    _syncTimer.Tick += delegate { RunApiSync(true); };
                }
                RestartApiSync();
            }
            catch { }
        }

        public void RestartApiSync()
        {
            try
            {
                if (_syncTimer == null) return;
                _syncTimer.Stop();
                bool on = AppConfig.GetBool("api.sync.enabled", true);
                int minutes = AppConfig.GetInt("api.sync.interval", 15);
                if (minutes < 1) minutes = 1;
                if (minutes > 10080) minutes = 10080;
                if (on)
                {
                    _syncTimer.Interval = minutes * 60 * 1000;
                    _syncTimer.Start();
                }
            }
            catch { }
        }

        /// <summary>执行一次采集并刷新可供服务端拉取的缓存，返回 "OK|说明"。</summary>
        internal string UploadNow()
        {
            try
            {
                string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                LanAgent.RefreshCache();
                AppConfig.Set("api.sync.lastTime", time);
                AppConfig.Set("api.lastTime", time);
                AppConfig.Set("api.lastResult", "数据已更新，服务端可直接拉取");
                return "OK|已重新采集并刷新数据（" + time + "），服务端扫描到本机后即可拉取最新快照。";
            }
            catch (Exception ex) { return "ERR|采集失败：" + ex.Message; }
        }

        private void RunApiSync(bool fromTimer)
        {
            if (_syncing) return;
            _syncing = true;
            Task.Run(delegate
            {
                string result = "";
                try { result = UploadNow(); }
                catch (Exception ex) { result = "ERR|同步异常：" + ex.Message; }
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        _syncing = false;
                        NotifyJs(result.StartsWith("OK|", StringComparison.Ordinal) ? "ok" : "warn",
                            "自动上传：" + result.Substring(result.IndexOf('|') + 1));
                        if (fromTimer && !Visible && _tray != null)
                            _tray.ShowBalloonTip(2500, "自动上传",
                                result.StartsWith("OK|", StringComparison.Ordinal) ? "数据已刷新，服务端可随时拉取" : "采集失败，详见日志",
                                result.StartsWith("OK|", StringComparison.Ordinal) ? ToolTipIcon.Info : ToolTipIcon.Warning);
                    }));
                }
                catch { _syncing = false; }
            });
        }

        /// <summary>旧版 RDP 桥接接口保留的兼容入口；自定义文件传输已移除，无需宿主定时器。</summary>
        public void BeginRdpTicks() { }

        // ---------------- 远程桌面：把 RustDesk 原生界面嵌入到页面容器 ----------------

        /// <summary>
        /// 把 RustDesk 主窗口嵌入到远程桌面页的容器。
        /// x/y/w/h 为容器在窗体客户区中的坐标，由 HTML 页面计算后传入。
        /// </summary>
        internal string RdpEmbedAttach(int x, int y, int w, int h)
        {
            try
            {
                if (InvokeRequired)
                {
                    string result = "ERR|尚未就绪";
                    BeginInvoke(new Action(() => { result = RdpEmbedAttach(x, y, w, h); }));
                    System.Threading.Thread.Sleep(80);
                    return result;
                }

                if (_rdpHost == null)
                {
                    _rdpHost = new Panel
                    {
                        BackColor = Color.FromArgb(8, 18, 31),
                        Dock = DockStyle.None,
                        Visible = false
                    };
                    Controls.Add(_rdpHost);

                    // 顶部标题条：压在 RustDesk 自绘标题栏的位置上，与客户端配色一致
                    _rdpBar = new Panel
                    {
                        BackColor = Color.FromArgb(11, 26, 43),
                        Dock = DockStyle.None,
                        Visible = false
                    };
                    _rdpBar.Paint += RdpBarPaint;
                    _rdpHost.Controls.Add(_rdpBar);

                    _rdpHost.BringToFront();
                }

                if (w < 200 || h < 160)
                    return "ERR|容器尺寸过小（" + w + "×" + h + "）";

                _rdpHost.Bounds = new Rectangle(x, y, w, h);
                _rdpHost.Show();
                _rdpHost.BringToFront();

                string r = RemoteEmbed.Embed(_rdpHost.Handle, w, h);

                if (r.StartsWith("OK", StringComparison.Ordinal))
                {
                    // 让客户端标题条正好盖住被裁掉的 RustDesk 标题栏
                    int th = RemoteEmbed.TitleHeight;
                    if (th > 0)
                    {
                        _rdpBar.Bounds = new Rectangle(0, 0, w, th);
                        _rdpBar.Visible = true;
                        _rdpBar.Invalidate();
                    }
                    else
                    {
                        _rdpBar.Visible = false;
                    }
                    _rdpHost.BringToFront();
                }
                else
                {
                    _rdpBar.Visible = false;
                    _rdpHost.Hide();
                }

                if (_rdpAlignTimer == null)
                {
                    _rdpAlignTimer = new Timer { Interval = 400 };
                    _rdpAlignTimer.Tick += RdpAlignTick;
                }
                if (!_rdpAlignTimer.Enabled) _rdpAlignTimer.Start();

                return r;
            }
            catch (Exception ex) { return "ERR|嵌入失败：" + ex.Message; }
        }

        /// <summary>绘制远程桌面容器顶部的客户端风格标题条。</summary>
        private void RdpBarPaint(object sender, PaintEventArgs e)
        {
            try
            {
                Graphics g = e.Graphics;
                int w = _rdpBar.Width, h = _rdpBar.Height;
                if (w <= 0 || h <= 0) return;

                using (var accent = new SolidBrush(Color.FromArgb(47, 129, 247)))
                    g.FillRectangle(accent, 0, 0, 3, h);
                using (var line = new Pen(Color.FromArgb(38, 92, 146)))
                    g.DrawLine(line, 0, h - 1, w, h - 1);

                TextRenderer.DrawText(g, "RustDesk 远程桌面", RdpBarTitleFont,
                    new Rectangle(14, 0, 260, h), Color.FromArgb(233, 241, 250),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

                TextRenderer.DrawText(g, "局域网直连 21118 · 对方弹窗同意即可连接", RdpBarHintFont,
                    new Rectangle(0, 0, w - 14, h), Color.FromArgb(112, 158, 200),
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            catch { }
        }

        /// <summary>容器尺寸/位置变化后同步 RustDesk 窗口。</summary>
        internal void RdpEmbedMove(int x, int y, int w, int h)
        {
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action(() => RdpEmbedMove(x, y, w, h))); return; }
                if (_rdpHost == null || !_rdpHost.Visible) return;
                _rdpHost.Bounds = new Rectangle(x, y, w, h);
                if (_rdpBar != null && _rdpBar.Visible)
                    _rdpBar.Bounds = new Rectangle(0, 0, w, _rdpBar.Height);
                RemoteEmbed.Resize(w, h);
            }
            catch { }
        }

        /// <summary>
        /// 离开远程桌面页：只隐藏容器面板，不解除嵌入。
        /// 实测把 RustDesk 窗口隐藏 / 脱离后，其 Flutter 渲染面会丢失，
        /// 再次进入页面只会出现空白；保持窗口留在容器里、仅隐藏容器即可正常复原。
        /// 真正脱离（还原为独立窗口）只在程序退出时进行。
        /// </summary>
        internal void RdpEmbedDetach()
        {
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action(RdpEmbedDetach)); return; }
                if (_rdpAlignTimer != null) _rdpAlignTimer.Stop();
                if (_rdpBar != null) _rdpBar.Visible = false;
                if (_rdpHost != null) _rdpHost.Hide();
            }
            catch { }
        }

        private void RdpAlignTick(object sender, EventArgs e)
        {
            try
            {
                if (_reallyExit) { if (_rdpAlignTimer != null) _rdpAlignTimer.Stop(); return; }
                if (_rdpHost == null || !_rdpHost.Visible) return;

                if (!RemoteEmbed.IsEmbedded)
                {
                    // RustDesk 界面窗口被重建 / 进程重启后，这里自动重新嵌入
                    RemoteEmbed.Embed(_rdpHost.Handle, _rdpHost.ClientSize.Width, _rdpHost.ClientSize.Height);
                    return;
                }
                RemoteEmbed.Resize(_rdpHost.ClientSize.Width, _rdpHost.ClientSize.Height);
            }
            catch { }
        }

        private void InvokeJs(string script)
        {
            try
            {
                if (_browser.Document == null) return;
                _browser.Document.InvokeScript("eval", new object[] { script });
            }
            catch { }
        }

        /// <summary>供原生模块往界面日志里写一行（被请求方弹窗、放行结果等）。</summary>
        public void NotifyLog(string kind, string text) { NotifyJs(kind, text); }

        /// <summary>把信息写入界面底部执行日志（界面未就绪时静默忽略）。</summary>
        private void NotifyJs(string kind, string text)
        {
            try
            {
                if (_browser.Document == null) return;
                var safe = (text ?? "")
                    .Replace("\\", "\\\\")
                    .Replace("'", "\\'")
                    .Replace("\r", "")
                    .Replace("\n", " ");
                _browser.Document.InvokeScript("eval", new object[]
                {
                    "typeof log==='function' && log('" + safe + "','" + kind + "');"
                });
            }
            catch { }
        }

        private bool _bridgeChecked;
        private void Browser_DocumentCompleted(object sender, WebBrowserDocumentCompletedEventArgs e)
        {
            if (_bridgeChecked) return;
            _bridgeChecked = true;
            try
            {
                // 验证 JS 可访问原生桥接层；失败时在日志区给出明确提示
                var ok = _browser.Document.InvokeScript("eval", new object[]
                {
                    "(function(){try{return !!(window.external && window.external.IsAdmin);}catch(e){return false;}})()"
                });
                var bridgeOk = ok != null && ok.ToString() == "True";
                if (!bridgeOk)
                    _browser.Document.InvokeScript("eval", new object[]
                    {
                        "typeof log==='function' && log('原生桥接层不可用，请检查运行环境。','err');"
                    });
            }
            catch { }
        }

        private static string LoadEmbeddedHtml()
        {
            // 目录版优先加载 exe 同级 ui.html，便于直接改 HTA/界面后免重编译；
            // 找不到外部文件时回退到编译进程序集的 ui.html。
            try
            {
                string external = Path.Combine(AppContext.BaseDirectory, "ui.html");
                if (File.Exists(external))
                    return File.ReadAllText(external, Encoding.UTF8);
            }
            catch { }

            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream("PortSecurityTool.ui.html"))
            {
                if (stream == null) return "<html><body>界面资源加载失败</body></html>";
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        // 无边框窗口的拖动由顶栏 mousedown → Bridge.StartDrag() 交给系统完成
        // （WM_NCHITTEST 方案不可行：WebBrowser 子窗口铺满客户区，主窗体收不到该消息）
    }
}
