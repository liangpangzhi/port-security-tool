using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PortSecurityTool
{
    // ============================================================
    //  局域网文件传输（远程桌面配套）
    //
    //  接收方：TCP 0.0.0.0:18763 监听；收到传输请求后弹窗征得本机用户同意，
    //          同意后逐文件写入保存目录（默认 下载\PST-Received）。
    //  发送方：连接对方 IP:18763，发送文件清单 → 等待对方同意 → 发送内容。
    //
    //  协议（纯文本头 + 二进制体，换行分隔）：
    //    C -> S  PSTFILE1\n
    //    C -> S  <文件数>\n
    //    C -> S  <base64(文件名)>\n<字节数>\n   （重复 N 次）
    //    C -> S  END\n
    //    S -> C  OK\n 或 NO\n
    //    C -> S  <文件内容二进制>                （按清单顺序）
    //    S -> C  DONE\n
    //
    //  安全约束：
    //   · 接收默认关闭，需手动开启；每次传输均弹窗确认，无口令依赖
    //   · 文件名只取 basename，杜绝路径穿越
    //   · 同名文件自动追加序号，不覆盖既有文件
    // ============================================================
    internal static class FileTransfer
    {
        public const int DefaultPort = 18763;
        private const string Magic = "PSTFILE1";
        private const string RuleName = "Allow_PST_File_in";
        private const int BufferSize = 81920;

        private static readonly object _lock = new object();
        private static TcpListener _srv;
        private static Thread _loop;
        private static volatile bool _run;
        private static MainForm _form;

        // 状态：0 空闲 / 1 等待对方确认 / 2 接收中 / 3 发送中 / 4 成功 / 5 失败
        private static int _state;
        private static int _progress;
        private static string _message = "空闲";
        private static readonly List<string> _history = new List<string>();

        public static bool Running { get { return _run; } }

        /// <summary>是否有进行中的文件传输任务（供宿主定时器决定是否继续推送）。</summary>
        public static bool HasActiveTask
        {
            get { lock (_lock) { return _state == 1 || _state == 2 || _state == 3; } }
        }

        public static void AttachForm(MainForm f) { _form = f; }

        public static int Port
        {
            get
            {
                int p = AppConfig.GetInt("file.port", DefaultPort);
                if (p < 1024 || p > 65535) p = DefaultPort;
                return p;
            }
        }

        public static string SaveDir
        {
            get
            {
                string d = AppConfig.Get("file.saveDir", "");
                if (d.Length == 0)
                    d = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "Downloads", "PST-Received");
                return d;
            }
            set { AppConfig.Set("file.saveDir", value ?? ""); }
        }

        // ---------------- 接收服务 ----------------

        public static string Start()
        {
            lock (_lock)
            {
                if (_run) return "";
                try
                {
                    var l = new TcpListener(IPAddress.Any, Port);
                    l.Start(32);
                    _srv = l;
                    _run = true;
                    _loop = new Thread(AcceptLoop) { IsBackground = true, Name = "PstFileAgent" };
                    _loop.Start();
                    AllowFirewall();
                    Log("文件接收已开启，端口 " + Port + "，保存目录：" + SaveDir, "ok");
                    return "";
                }
                catch (Exception ex)
                {
                    _run = false;
                    try { if (_srv != null) _srv.Stop(); } catch { }
                    _srv = null;
                    string hint = "";
                    if (ex is SocketException && ((SocketException)ex).ErrorCode == 10048)
                        hint = "（端口 " + Port + " 已被占用）";
                    return "文件接收启动失败：" + ex.Message + hint;
                }
            }
        }

        public static void Stop()
        {
            lock (_lock)
            {
                if (!_run) return;
                _run = false;
                try { if (_srv != null) _srv.Stop(); } catch { }
                _srv = null;
            }
            Log("文件接收已关闭", "warn");
        }

        private static void AcceptLoop()
        {
            while (_run)
            {
                TcpClient c = null;
                try { c = _srv.AcceptTcpClient(); }
                catch { break; }
                try { ThreadPool.QueueUserWorkItem(delegate { Receive(c); }); }
                catch { try { c.Close(); } catch { } }
            }
        }

        internal sealed class FileItem
        {
            public string Name;
            public long Size;
        }

        private static void Receive(TcpClient c)
        {
            string from = "";
            try { from = ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString(); }
            catch { from = "未知主机"; }

            try
            {
                c.ReceiveTimeout = 60000;
                c.SendTimeout = 30000;
                NetworkStream ns = c.GetStream();

                if (ReadLine(ns) != Magic) throw new IOException("协议头不匹配");
                int count;
                if (!int.TryParse(ReadLine(ns), out count) || count < 1 || count > 200)
                    throw new IOException("文件数量无效");

                var items = new List<FileItem>();
                for (int i = 0; i < count; i++)
                {
                    string name = Encoding.UTF8.GetString(Convert.FromBase64String(ReadLine(ns)));
                    name = Path.GetFileName(name.Replace('\\', '/'));
                    if (name.Length == 0) name = "unnamed.dat";
                    long size;
                    if (!long.TryParse(ReadLine(ns), out size) || size < 0)
                        throw new IOException("文件大小无效");
                    items.Add(new FileItem { Name = name, Size = size });
                }
                if (ReadLine(ns) != "END") throw new IOException("清单未正确结束");

                SetState(1, "收到来自 " + from + " 的 " + count + " 个文件，等待确认");
                Log("来自 " + from + " 的文件传输请求：" + Describe(items), "warn");

                if (!AskUser(from, items))
                {
                    WriteLine(ns, "NO");
                    SetState(0, "已拒绝来自 " + from + " 的文件");
                    Log("已拒绝来自 " + from + " 的文件传输", "warn");
                    return;
                }

                WriteLine(ns, "OK");
                Directory.CreateDirectory(SaveDir);

                long total = 0;
                foreach (var f in items) total += f.Size;
                long done = 0;

                SetState(2, "正在接收 " + count + " 个文件…");
                foreach (var f in items)
                {
                    string path = UniquePath(SaveDir, f.Name);
                    using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, true))
                    {
                        long remain = f.Size;
                        byte[] buf = new byte[BufferSize];
                        while (remain > 0)
                        {
                            int want = (int)Math.Min(buf.Length, remain);
                            int n = ns.Read(buf, 0, want);
                            if (n <= 0) throw new IOException("传输中断，文件不完整");
                            fs.Write(buf, 0, n);
                            remain -= n;
                            done += n;
                            SetProgress(total > 0 ? (int)(done * 100 / total) : 100);
                        }
                    }
                    AddHistory(f.Name + "  ← " + from + "  " + DateTime.Now.ToString("HH:mm:ss"));
                }

                WriteLine(ns, "DONE");
                SetState(4, "已接收 " + items.Count + " 个文件，保存于 " + SaveDir);
                Log("文件接收完成：" + items.Count + " 个文件，保存于 " + SaveDir, "ok");
            }
            catch (Exception ex)
            {
                SetState(5, "接收失败：" + ex.Message);
                Log("文件接收失败：" + ex.Message, "err");
            }
            finally
            {
                try { c.Close(); } catch { }
            }
        }

        // ---------------- 发送 ----------------

        /// <summary>paths 以 \u0001 分隔；立即返回，结果由 State() 轮询。</summary>
        public static string Send(string ip, string paths)
        {
            ip = (ip ?? "").Trim();
            if (ip.Length == 0) return "ERR|请先输入对方 IP 地址";
            if (paths == null || paths.Length == 0) return "ERR|请先选择要发送的文件";

            string[] arr = paths.Split('\u0001');
            var list = new List<string>();
            foreach (var p in arr)
            {
                string s = (p ?? "").Trim();
                if (s.Length > 0 && File.Exists(s) && !list.Contains(s)) list.Add(s);
            }
            if (list.Count == 0) return "ERR|所选文件不存在";

            lock (_lock)
            {
                if (_state == 1 || _state == 2 || _state == 3)
                    return "ERR|上一个传输任务尚未结束";
                _state = 3;
                _progress = 0;
                _message = "正在连接 " + ip + "…";
            }

            Task.Run(delegate { DoSend(ip, list); });
            return "OK|正在向 " + ip + " 发送 " + list.Count + " 个文件…";
        }

        private static void DoSend(string ip, List<string> paths)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(ip, Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(4000))
                        throw new IOException("连接超时，请确认对方已开启文件接受且 IP 正确");
                    c.EndConnect(ar);
                    c.ReceiveTimeout = 180000;
                    c.SendTimeout = 60000;

                    NetworkStream ns = c.GetStream();
                    WriteLine(ns, Magic);
                    WriteLine(ns, paths.Count.ToString());
                    long total = 0;
                    foreach (var p in paths)
                    {
                        var fi = new FileInfo(p);
                        WriteLine(ns, Convert.ToBase64String(Encoding.UTF8.GetBytes(fi.Name)));
                        WriteLine(ns, fi.Length.ToString());
                        total += fi.Length;
                    }
                    WriteLine(ns, "END");

                    SetState(1, "已发送清单，等待 " + ip + " 点击同意");
                    string reply = ReadLine(ns);
                    if (reply == "NO")
                    {
                        SetState(5, "对方拒绝了本次传输");
                        Log("对方 " + ip + " 拒绝了文件传输", "warn");
                        return;
                    }
                    if (reply != "OK")
                    {
                        SetState(5, "对方响应异常：" + reply);
                        return;
                    }

                    SetState(3, "对方已同意，正在发送…");
                    long sent = 0;
                    byte[] buf = new byte[BufferSize];
                    foreach (var p in paths)
                    {
                        using (var fs = File.OpenRead(p))
                        {
                            int n;
                            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                            {
                                ns.Write(buf, 0, n);
                                sent += n;
                                SetProgress(total > 0 ? (int)(sent * 100 / total) : 100);
                            }
                        }
                    }
                    ns.Flush();

                    string done = ReadLine(ns);
                    if (done != "DONE") throw new IOException("对方未完成接收确认");
                    SetState(4, "已发送 " + paths.Count + " 个文件到 " + ip);
                    Log("文件发送完成：" + paths.Count + " 个文件 → " + ip, "ok");
                }
            }
            catch (Exception ex)
            {
                SetState(5, "发送失败：" + ex.Message);
                Log("文件发送失败：" + ex.Message, "err");
            }
        }

        // ---------------- 界面查询 ----------------

        /// <summary>"状态|进度|说明|接收服务(0/1)"。</summary>
        public static string State()
        {
            lock (_lock)
            {
                return _state + "|" + _progress + "|" + _message + "|" + (_run ? "1" : "0");
            }
        }

        /// <summary>最近接收记录，\u0001 分隔（最新在前）。</summary>
        public static string History()
        {
            lock (_lock) { return string.Join("\u0001", _history.ToArray()); }
        }

        /// <summary>打开多选文件对话框；返回 \u0001 分隔的完整路径，取消返回空串。</summary>
        public static string PickFiles()
        {
            if (_form == null) return "";
            string result = "";
            try
            {
                if (_form.InvokeRequired)
                {
                    _form.Invoke(new Action(delegate { result = PickFilesOnUi(); }));
                }
                else result = PickFilesOnUi();
            }
            catch { }
            return result;
        }

        private static string PickFilesOnUi()
        {
            try
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Multiselect = true;
                    dlg.Title = "选择要发送的文件";
                    dlg.Filter = "所有文件 (*.*)|*.*";
                    if (dlg.ShowDialog(_form) != DialogResult.OK) return "";
                    return string.Join("\u0001", dlg.FileNames);
                }
            }
            catch { return ""; }
        }

        public static string OpenSaveDir()
        {
            try
            {
                Directory.CreateDirectory(SaveDir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + SaveDir + "\"")
                { UseShellExecute = true });
                return "OK|已打开 " + SaveDir;
            }
            catch (Exception ex) { return "ERR|打开目录失败：" + ex.Message; }
        }

        // ---------------- 内部工具 ----------------

        private static bool AskUser(string from, List<FileItem> items)
        {
            if (_form == null) return false;
            bool ok = false;
            try
            {
                _form.Invoke(new Action(delegate
                {
                    try
                    {
                        using (var dlg = new FilePromptForm(from, items))
                            ok = dlg.ShowDialog(_form) == DialogResult.OK;
                    }
                    catch { ok = false; }
                }));
            }
            catch { return false; }
            return ok;
        }

        private static string Describe(List<FileItem> items)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < items.Count && i < 5; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(items[i].Name).Append(" (").Append(SizeText(items[i].Size)).Append(")");
            }
            if (items.Count > 5) sb.Append(" 等 ").Append(items.Count).Append(" 个文件");
            return sb.ToString();
        }

        public static string SizeText(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("F1") + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
        }

        private static string UniquePath(string dir, string name)
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) return path;
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 1; i < 1000; i++)
            {
                path = Path.Combine(dir, stem + "(" + i + ")" + ext);
                if (!File.Exists(path)) return path;
            }
            return Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
        }

        private static string ReadLine(NetworkStream ns)
        {
            var ms = new MemoryStream();
            int b;
            while ((b = ns.ReadByte()) >= 0)
            {
                if (b == '\n') break;
                if (b != '\r') ms.WriteByte((byte)b);
                if (ms.Length > 65536) throw new IOException("数据头过长");
            }
            if (b < 0 && ms.Length == 0) throw new IOException("连接已关闭");
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static void WriteLine(NetworkStream ns, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s + "\n");
            ns.Write(b, 0, b.Length);
            ns.Flush();
        }

        private static void SetState(int state, string msg)
        {
            lock (_lock) { _state = state; _message = msg; if (state == 4 || state == 5) _progress = 100; }
            if (state == 3 || state == 4 || state == 5) NotifyTaskChanged();
        }

        private static void NotifyTaskChanged()
        {
            try { if (_form != null) _form.NotifyFileTaskChanged(); } catch { }
        }

        private static void SetProgress(int p)
        {
            lock (_lock) { _progress = p < 0 ? 0 : (p > 100 ? 100 : p); }
        }

        private static void AddHistory(string line)
        {
            lock (_lock)
            {
                _history.Insert(0, line);
                while (_history.Count > 30) _history.RemoveAt(_history.Count - 1);
            }
        }

        private static void Log(string text, string kind)
        {
            try { if (_form != null) _form.NotifyLog(kind, text); } catch { }
        }

        private static void AllowFirewall()
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo("netsh",
                    "advfirewall firewall delete rule name=\"" + RuleName + "\"")
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }))
                { if (p != null) p.WaitForExit(3000); }

                using (var p = Process.Start(new ProcessStartInfo("netsh",
                    "advfirewall firewall add rule name=\"" + RuleName +
                    "\" dir=in action=allow protocol=TCP localport=" + Port)
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }))
                { if (p != null) p.WaitForExit(3000); }
            }
            catch { }
        }
    }

    // ============================================================
    //  文件传输确认框：接收方看到的授权弹窗
    // ============================================================
    internal sealed class FilePromptForm : Form
    {
        private int _left = 60;

        public FilePromptForm(string from, List<FileTransfer.FileItem> items)
        {
            var desc = new StringBuilder();
            for (int i = 0; i < items.Count && i < 6; i++)
            {
                if (i > 0) desc.Append("\r\n");
                desc.Append("· ").Append(items[i].Name).Append("  (")
                    .Append(FileTransfer.SizeText(items[i].Size)).Append(")");
            }
            if (items.Count > 6) desc.Append("\r\n· 等共 ").Append(items.Count).Append(" 个文件");
            Init(from, desc.ToString());
        }

        private void Init(string from, string desc)
        {
            Text = "文件传输请求";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = true;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(470, 240);
            BackColor = Color.FromArgb(11, 26, 42);
            ForeColor = Color.FromArgb(214, 234, 248);
            Font = new Font("Microsoft YaHei UI", 9F);

            Controls.Add(new Label
            {
                Text = "收到文件传输请求",
                Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold),
                ForeColor = Color.FromArgb(34, 211, 238),
                AutoSize = true,
                Location = new Point(22, 18)
            });

            Controls.Add(new Label
            {
                Text = "来自：" + from + "\r\n\r\n" + desc + "\r\n\r\n点击「接受」后将保存到本机接收目录。",
                AutoSize = false,
                Size = new Size(426, 110),
                Location = new Point(22, 54),
                ForeColor = Color.FromArgb(190, 214, 232)
            });

            var countdown = new Label
            {
                Text = "",
                AutoSize = true,
                Location = new Point(22, 176),
                ForeColor = Color.FromArgb(120, 160, 190)
            };
            Controls.Add(countdown);

            var deny = new Button
            {
                Text = "拒绝",
                Size = new Size(100, 30),
                Location = new Point(240, 194),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(60, 24, 34),
                ForeColor = Color.FromArgb(255, 170, 180),
                DialogResult = DialogResult.Cancel
            };
            deny.FlatAppearance.BorderColor = Color.FromArgb(150, 60, 75);
            Controls.Add(deny);
            CancelButton = deny;

            var allow = new Button
            {
                Text = "接受文件",
                Size = new Size(112, 30),
                Location = new Point(348, 194),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(22, 78, 62),
                ForeColor = Color.FromArgb(140, 240, 200),
                DialogResult = DialogResult.OK
            };
            allow.FlatAppearance.BorderColor = Color.FromArgb(40, 150, 110);
            Controls.Add(allow);
            AcceptButton = allow;

            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += delegate
            {
                _left--;
                countdown.Text = _left > 0 ? (_left + " 秒后自动拒绝") : "已超时";
                if (_left <= 0)
                {
                    timer.Stop();
                    DialogResult = DialogResult.Cancel;
                    Close();
                }
            };
            timer.Start();
            FormClosed += delegate { timer.Stop(); timer.Dispose(); };

            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        }
    }
}
