using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace PortSecurityTool
{
    // ============================================================
    //  内置远程桌面：RustDesk 1.5.3（官方便携版）
    //
    //  · 以 zip 形式嵌入主 exe，首次运行解压到
    //    %LOCALAPPDATA%\PortSecurityTool\remote\RustDesk\<版本>
    //  · RustDesk 引导程序自行解压到 %LOCALAPPDATA%\rustdesk
    //  · 接受端：正常启动（带 UI 进程），后台监听 TCP 21118，收到申请时弹出接受窗口
    //    —— 不能用 --server：纯服务进程没有 connection manager，实测无法弹窗且连接约 6 秒后断开
    //  · 发起端：--connect <IP>:21118 --request-approval
    //  · 接受策略：approve-mode=click，对方只需点击弹出窗口的「接受」
    // ============================================================
    internal static class EmbeddedRemote
    {
        private const string ResourceName = "PortSecurityTool.rustdesk-remote.zip";
        private const string RemoteVersion = "2.0.0";
        private const string DirectPort = "21118";
        private const string ProcessName = "rustdesk";
        private static readonly object _lock = new object();

        /// <summary>
        /// 运行日志：记录 RustDesk 拉起 / 嵌入等关键动作，便于排查远程桌面问题。
        /// 写入 %LOCALAPPDATA%\PortSecurityTool\rdp-debug.log（超过 256KB 自动清空）。
        /// </summary>
        internal static void TraceLog(string msg)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PortSecurityTool");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "rdp-debug.log");
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                }
                catch { }
                File.AppendAllText(file,
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch { }
        }

        private static bool IsProcessOurs(Process p, string path)
        {
            // 路径可读：按目录归属判断
            if (path.Length > 0) return IsOwnedPath(path);
            // 路径读不到（权限不足 / 进程已退出）：无法证明不是我们的，
            // 此时按「已在运行」处理。误判的代价仅是不再自动拉起；
            // 反过来误判成「没运行」会让守护反复重启 RustDesk，
            // 而 RustDesk 是单实例应用，每次重启请求都会把已有实例的
            // 主窗口激活到前台，造成独立窗口反复弹出。
            return true;
        }

        /// <summary>是否随主程序启动自动拉起 RustDesk 接受端（默认开启）。</summary>
        public static bool AutoAccept
        {
            get { return AppConfig.GetBool("remote.accept.autostart", true); }
        }

        /// <summary>检测由本工具管理的 RustDesk 进程是否正在运行。</summary>
        public static bool IsRunning()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(ProcessName))
                {
                    try
                    {
                        string path = "";
                        try { path = p.MainModule != null ? p.MainModule.FileName : ""; } catch { }
                        if (IsProcessOurs(p, path)) return true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return false;
        }

        private static bool IsOwnedPath(string path)
        {
            string portable = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "rustdesk");
            string managed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PortSecurityTool", "remote", "RustDesk");
            string external = Path.Combine(AppContext.BaseDirectory, "remote", "RustDesk");
            string[] roots = { portable, managed, external };
            foreach (var root in roots)
                if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>启动 RustDesk；target 为空时作为接受端带界面运行，否则连接指定 IP。</summary>
        public static string Open(string target)
        {
            try
            {
                EnsureConfig();

                string ip = (target ?? "").Trim().Trim('"', ' ');
                // 接受端：已有实例在跑时不再重复启动。
                // RustDesk 是单实例应用，重复启动会让新实例接管界面，
                // 已嵌入客户端页面的窗口被顶掉，导致嵌入失效。
                if (ip.Length == 0 && IsRunning())
                {
                    TraceLog("Open: 已在运行，跳过启动");
                    return "OK|RustDesk 已在运行（接受端常驻，对方申请后弹出确认窗口）";
                }

                string externalDir = Path.Combine(AppContext.BaseDirectory, "remote", "RustDesk");
                string externalExe = Path.Combine(externalDir, "rustdesk.exe");
                if (File.Exists(externalExe))
                    return Launch(externalExe, externalDir, target);

                string dir = EnsureExtracted();
                string exe = Path.Combine(dir, "rustdesk.exe");
                if (!File.Exists(exe))
                    return "ERR|远程桌面不完整，缺少 rustdesk.exe（请检查 remote\\RustDesk 目录）";

                return Launch(exe, dir, target);
            }
            catch (Exception ex)
            {
                TraceLog("Open 异常: " + ex);
                return "ERR|启动 RustDesk 失败：" + ex.Message;
            }
        }

        private static string Launch(string exe, string dir, string target)
        {
            var psi = new ProcessStartInfo(exe);
            psi.WorkingDirectory = dir;
            psi.UseShellExecute = true;

            string ip = (target ?? "").Trim().Trim('"', ' ');
            if (ip.Length > 0)
            {
                // 局域网直连端口固定为 21118；用户已写端口时不重复追加。
                string peer = ip.IndexOf(':') >= 0 ? ip : ip + ":" + DirectPort;
                psi.Arguments = "--connect \"" + peer + "\" --request-approval";
            }
            else
            {
                // 接受端必须带 UI 进程运行：弹窗由 connection manager 提供，
                // 纯 --server 无 UI 时 IPC 连接失败，实测不弹窗且 6 秒后断开连接。
                // 正常启动带完整 UI，收到申请后弹出「接受」窗口，主进程仍监听 21118。
                psi.Arguments = "";
            }

            Process started = Process.Start(psi);
            TraceLog("Launch 完成 exe=" + exe + " pid=" + (started == null ? 0 : started.Id));
            if (started != null) { try { started.Dispose(); } catch { } }
            return "OK|已启动 RustDesk 远程桌面" +
                   (ip.Length > 0 ? "，正在连接：" + ip : "（接受端已启动，申请后弹出确认窗口）");
        }

        /// <summary>结束由本工具启动的 RustDesk 进程，不影响其他安装。</summary>
        public static string CloseAll()
        {
            try
            {
                int killed = 0;
                string[] names = { ProcessName, "RuntimeBroker_rustdesk" };
                foreach (var name in names)
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            string path = "";
                            try { path = p.MainModule != null ? p.MainModule.FileName : ""; } catch { }
                            if (!IsProcessOurs(p, path)) continue;

                            p.Kill(true);
                            try { p.WaitForExit(3000); } catch { }
                            killed++;
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }

                return killed > 0
                    ? "OK|已关闭 RustDesk（" + killed + " 个进程）"
                    : "OK|RustDesk 未在运行";
            }
            catch (Exception ex)
            {
                return "ERR|关闭 RustDesk 失败：" + ex.Message;
            }
        }

        // ---------------- 配置：直连 + 点击同意 ----------------

        private static void EnsureConfig()
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "RustDesk", "config");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "RustDesk2.toml");

                var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "direct-server", "Y" },
                    { "direct-access-port", DirectPort },
                    { "approve-mode", "click" },
                    { "allow-only-conn-window-open", "N" },
                    { "access-mode", "full" },
                    { "enable-keyboard", "Y" },
                    { "enable-clipboard", "Y" },
                    { "enable-file-transfer", "Y" }
                };

                var lines = File.Exists(file)
                    ? new List<string>(File.ReadAllLines(file))
                    : new List<string>();
                var result = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int section = 0; // 0=root, 1=[options], 2=other table

                foreach (var raw in lines)
                {
                    string line = raw.TrimEnd();
                    string t = line.Trim();
                    if (t.StartsWith("[", StringComparison.Ordinal) && t.EndsWith("]", StringComparison.Ordinal))
                    {
                        if (section == 1) AppendMissing(result, wanted, seen);
                        section = t.Equals("[options]", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                        result.Add(line);
                        continue;
                    }
                    if (section == 1)
                    {
                        int eq = t.IndexOf('=');
                        if (eq > 0)
                        {
                            string key = t.Substring(0, eq).Trim().Trim('"', '\'');
                            if (wanted.ContainsKey(key))
                            {
                                if (seen.Add(key)) result.Add(key + " = '" + wanted[key] + "'");
                                continue;
                            }
                        }
                    }
                    result.Add(line);
                }

                if (section == 1)
                {
                    AppendMissing(result, wanted, seen);
                }
                else
                {
                    while (result.Count > 0 && result[result.Count - 1].Trim().Length == 0)
                        result.RemoveAt(result.Count - 1);
                    if (result.Count > 0) result.Add("");
                    result.Add("[options]");
                    AppendMissing(result, wanted, seen);
                }

                File.WriteAllLines(file, result, new UTF8Encoding(false));
            }
            catch
            {
                // 配置写入失败不阻止启动，RustDesk 仍可用 IP/口令方式连接。
            }
        }

        private static void AppendMissing(List<string> lines,
            Dictionary<string, string> wanted, HashSet<string> seen)
        {
            foreach (var kv in wanted)
                if (seen.Add(kv.Key))
                    lines.Add(kv.Key + " = '" + kv.Value + "'");
        }

        private static string EnsureExtracted()
        {
            string baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PortSecurityTool", "remote", "RustDesk", RemoteVersion);
            string exe = Path.Combine(baseDir, "rustdesk.exe");
            if (File.Exists(exe)) return baseDir;

            lock (_lock)
            {
                if (File.Exists(exe)) return baseDir;

                string parent = Path.GetDirectoryName(baseDir);
                Directory.CreateDirectory(parent);

                string tmp = baseDir + ".tmp-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(tmp);
                try
                {
                    string zip = Path.Combine(tmp, "remote.zip");
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
                    {
                        if (s == null)
                            throw new InvalidOperationException("内置 RustDesk 资源不存在");
                        using (var f = File.Create(zip)) s.CopyTo(f);
                    }

                    string files = Path.Combine(tmp, "files");
                    Directory.CreateDirectory(files);
                    ZipFile.ExtractToDirectory(zip, files);
                    File.Delete(zip);

                    if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
                    Directory.Move(files, baseDir);
                }
                finally
                {
                    try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
                }
            }

            return baseDir;
        }
    }
}
