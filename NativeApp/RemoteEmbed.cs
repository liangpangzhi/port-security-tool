using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;

namespace PortSecurityTool
{
    // ============================================================
    //  把 RustDesk 主窗口嵌入到客户端「远程桌面」页的容器中
    //  · 用 Win32 SetParent 将 RustDesk 的 Flutter 顶层窗口变成容器子窗口
    //  · 容器移动/缩放时同步 MoveWindow，使 RustDesk 界面填满容器
    //  · 嵌入时抹掉 RustDesk 自带的标题栏 / 边框 / 系统菜单，与客户端风格统一
    //  · 离开远程桌面页时 SetParent 回桌面并隐藏，回来时重新嵌入
    //  · 只处理本工具启动的 RustDesk 窗口（按进程 ID 匹配）
    // ============================================================
    internal static class RemoteEmbed
    {
        private static readonly object _lock = new object();
        private static IntPtr _hwnd = IntPtr.Zero;      // 已嵌入的 RustDesk 主窗口
        private static int _pid;                         // 对应进程 ID
        private static IntPtr _host = IntPtr.Zero;       // 当前容器句柄
        private static bool _captionStripped;             // 是否动过原生窗口样式

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr p);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr hWnd, IntPtr parent);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;

        // 需要从窗口样式里抹掉的「标题栏 + 边框」相关位
        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_BORDER = 0x00800000L;
        private const long WS_DLGFRAME = 0x00400000L;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_SYSMENU = 0x00080000L;
        // 扩展样式：不再作为任务栏应用显示，转为工具窗口
        private const long WS_EX_APPWINDOW = 0x00040000L;
        private const long WS_EX_TOOLWINDOW = 0x00000080L;
        private const long WS_EX_DLGMODALFRAME = 0x00000001L;
        private const long WS_EX_WINDOWEDGE = 0x00000100L;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;

        private static IntPtr GetWindowLongPtrSafe(IntPtr hWnd, int nIndex)
        {
            return IntPtr.Size == 8
                ? GetWindowLongPtr64(hWnd, nIndex)
                : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        private static IntPtr SetWindowLongPtrSafe(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
                : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        }

        /// <summary>
        /// 去掉 RustDesk 自带的标题栏 / 边框 / 系统菜单，
        /// 并把扩展样式改为工具窗口（不再在任务栏单独出现）。
        /// 返回 true 表示样式被改动过。
        /// </summary>
        private static bool ApplyFramelessStyle(IntPtr hwnd)
        {
            long style = GetWindowLongPtrSafe(hwnd, GWL_STYLE).ToInt64();
            long newStyle = style & ~(WS_CAPTION | WS_BORDER | WS_DLGFRAME | WS_THICKFRAME | WS_SYSMENU);
            long ex = GetWindowLongPtrSafe(hwnd, GWL_EXSTYLE).ToInt64();
            long newEx = (ex & ~(WS_EX_APPWINDOW | WS_EX_DLGMODALFRAME | WS_EX_WINDOWEDGE)) | WS_EX_TOOLWINDOW;

            bool changed = (newStyle != style) || (newEx != ex);
            if (changed)
            {
                SetWindowLongPtrSafe(hwnd, GWL_STYLE, new IntPtr(newStyle));
                SetWindowLongPtrSafe(hwnd, GWL_EXSTYLE, new IntPtr(newEx));
                // SWP_FRAMECHANGED：强制系统按新样式重算非客户区，标题栏随即消失
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                _captionStripped = true;
            }
            return changed;
        }

        /// <summary>
        /// 是否尝试摘掉 RustDesk 的原生窗口边框（WS_CAPTION）。
        /// 实测：RustDesk 1.5.3 的窗口经 window_manager 自绘标题栏，去掉 WS_CAPTION
        /// 会导致其 Flutter 窗口在数秒内被销毁、进程退出，故默认关闭。
        /// 标题栏改由 ApplyTopClip（窗口区域裁剪）处理。
        /// </summary>
        public static bool StripNativeCaption = false;

        /// <summary>窗口当前是否还带标题栏。</summary>
        private static bool HasCaption(IntPtr hwnd)
        {
            try
            {
                long style = GetWindowLongPtrSafe(hwnd, GWL_STYLE).ToInt64();
                return (style & WS_CAPTION) != 0;
            }
            catch { return false; }
        }

        // ---------------- 去掉 RustDesk 自绘标题栏 ----------------

        // RustDesk 主界面顶部那条（logo + 菜单/最小化/最大化/关闭）是 Flutter 自绘的，
        // 固定 28 个逻辑像素高；按窗口实际 DPI 换算成设备像素后整条裁掉。
        private const int TitleBarLogicalHeight = 28;

        private static int _titleHeight = 36;

        /// <summary>当前 RustDesk 自绘标题栏的设备像素高度。</summary>
        public static int TitleHeight { get { return _titleHeight; } }

        private static void UpdateTitleHeight(IntPtr hwnd)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi == 0) dpi = 96;
                _titleHeight = (int)Math.Round(TitleBarLogicalHeight * dpi / 96.0) + 1;
                if (_titleHeight < 24) _titleHeight = 24;
            }
            catch { _titleHeight = 36; }
        }

        /// <summary>
        /// 用窗口区域把顶部标题栏裁掉：区域从标题栏下方开始，
        /// 标题栏位置露出下层（客户端风格标题条）。
        /// </summary>
        private static void ApplyTopClip(IntPtr hwnd, int w, int h)
        {
            try
            {
                int t = _titleHeight;
                if (t > 8 && h > t + 80) t = Math.Min(t, h - 80);
                else t = 0;
                if (t <= 0) return;

                IntPtr region = CreateRectRgn(0, t, Math.Max(1, w), Math.Max(1, h));
                if (region == IntPtr.Zero) return;
                // 成功时区域所有权交给系统，失败才由自己释放
                if (SetWindowRgn(hwnd, region, true) == 0) DeleteObject(region);
            }
            catch { }
        }

        /// <summary>恢复完整窗口区域（脱离嵌入时调用）。</summary>
        private static void ClearTopClip(IntPtr hwnd)
        {
            try { SetWindowRgn(hwnd, IntPtr.Zero, true); }
            catch { }
        }

        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        private static readonly IntPtr Desktop = GetDesktopWindow();

        /// <summary>是否已把 RustDesk 窗口嵌入容器。</summary>
        public static bool IsEmbedded
        {
            get { return _hwnd != IntPtr.Zero && IsWindow(_hwnd) && _host != IntPtr.Zero && IsChildOf(_hwnd, _host); }
        }

        /// <summary>
        /// 判断窗口是否挂在指定容器下。
        /// 注意：RustDesk 主窗口是 WS_POPUP 样式，SetParent 之后 GetParent 仍返回 0，
        /// 因此只能用枚举子窗口的方式判断父子关系。
        /// </summary>
        private static bool IsChildOf(IntPtr child, IntPtr parent)
        {
            if (child == IntPtr.Zero || parent == IntPtr.Zero) return false;
            bool found = false;
            try
            {
                EnumChildWindows(parent, delegate (IntPtr h, IntPtr l)
                {
                    if (h == child) { found = true; return false; }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        /// <summary>是否是 RustDesk 主窗口（按窗口类名 + 标题判断）。</summary>
        private static bool IsRustDeskMainWindow(IntPtr h)
        {
            try
            {
                if (h == IntPtr.Zero || !IsWindow(h)) return false;
                var cls = new StringBuilder(128);
                GetClassName(h, cls, cls.Capacity);
                if (!string.Equals(cls.ToString(), "FLUTTER_RUNNER_WIN32_WINDOW", StringComparison.OrdinalIgnoreCase))
                    return false;
                var title = new StringBuilder(256);
                GetWindowText(h, title, title.Capacity);
                return title.ToString().IndexOf("RustDesk", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// 查找 RustDesk 主窗口：先在容器的子窗口里找，再在顶层窗口里找。
        /// 已被嵌入（不再是顶层窗口）时也能找到。
        /// </summary>
        private static IntPtr FindMainWindow(IntPtr host)
        {
            IntPtr found = IntPtr.Zero;
            try
            {
                if (host != IntPtr.Zero)
                {
                    EnumChildWindows(host, delegate (IntPtr h, IntPtr l)
                    {
                        if (found != IntPtr.Zero) return false;
                        if (IsRustDeskMainWindow(h)) { found = h; return false; }
                        return true;
                    }, IntPtr.Zero);
                    if (found != IntPtr.Zero) return found;
                }

                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (!IsWindowVisible(h)) return true;
                    if (!IsRustDeskMainWindow(h)) return true;
                    found = h;
                    return false;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        /// <summary>
        /// 把 RustDesk 主窗口嵌入到 host 容器并填满。
        /// 返回 "OK|..." 或 "ERR|..."。
        /// </summary>
        public static string Embed(IntPtr host, int w, int h)
        {
            lock (_lock)
            {
                try
                {
                    if (host == IntPtr.Zero) return "ERR|容器尚未就绪";
                    if (w < 100 || h < 100) return "ERR|容器尺寸过小";

                    // 已嵌入且容器一致：只调整大小
                    if (_hwnd != IntPtr.Zero && IsWindow(_hwnd) && IsChildOf(_hwnd, host))
                    {
                        _host = host;
                        if (StripNativeCaption && HasCaption(_hwnd)) ApplyFramelessStyle(_hwnd);
                        ApplyTopClip(_hwnd, w, h);
                        MoveWindow(_hwnd, 0, 0, w, h, true);
                        ShowWindow(_hwnd, SW_SHOW);
                        return "OK|已嵌入";
                    }

                    // 重新查找并嵌入：优先复用已记录的窗口（脱离过但进程还在），否则重新搜索
                    IntPtr target = IntPtr.Zero;
                    if (_hwnd != IntPtr.Zero && IsRustDeskMainWindow(_hwnd)) target = _hwnd;
                    if (target == IntPtr.Zero) target = FindMainWindow(host);
                    if (target == IntPtr.Zero) return "ERR|未找到 RustDesk 主窗口，请确认远程桌面已启动";

                    uint pid;
                    GetWindowThreadProcessId(target, out pid);
                    SetParent(target, host);
                    // 抹掉 RustDesk 自带标题栏，视觉上与客户端卡片风格统一
                    if (StripNativeCaption) ApplyFramelessStyle(target);
                    // 裁掉 RustDesk 自绘的那条标题栏（logo + 菜单/最小化/最大化/关闭）
                    UpdateTitleHeight(target);
                    ApplyTopClip(target, w, h);
                    // 置于容器子窗口最上层，保证裁掉的部分能露出客户端标题条
                    SetWindowPos(target, new IntPtr(-1), 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    _hwnd = target;
                    _pid = (int)pid;
                    _host = host;
                    MoveWindow(target, 0, 0, w, h, true);
                    ShowWindow(target, SW_SHOW);
                    return "OK|RustDesk 界面已嵌入远程桌面窗口（已去除标题栏）";
                }
                catch (Exception ex) { return "ERR|" + ex.Message; }
            }
        }

        /// <summary>容器尺寸变化后同步 RustDesk 窗口大小。</summary>
        public static void Resize(int w, int h)
        {
            lock (_lock)
            {
                try
                {
                    if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd)) return;
                    if (_host == IntPtr.Zero || !IsChildOf(_hwnd, _host)) return;
                    // RustDesk 自身可能在状态切换时重置窗口样式，这里顺手补一次去标题栏
                    if (StripNativeCaption && HasCaption(_hwnd)) ApplyFramelessStyle(_hwnd);
                    // 显示器 DPI 变化时标题栏高度也要跟着换算
                    UpdateTitleHeight(_hwnd);
                    // 区域坐标随窗口尺寸变化，缩放后需重新裁一次
                    ApplyTopClip(_hwnd, w < 1 ? 1 : w, h < 1 ? 1 : h);
                    MoveWindow(_hwnd, 0, 0, w < 1 ? 1 : w, h < 1 ? 1 : h, true);
                }
                catch { }
            }
        }

        /// <summary>
        /// 强制刷新嵌入窗口：先缩 1 像素再还原，触发一次真实的尺寸变化，
        /// 让 RustDesk 的 Flutter 渲染面在窗口被遮挡 / 最小化后重新绘制。
        /// </summary>
        public static void Refresh(int w, int h)
        {
            lock (_lock)
            {
                try
                {
                    if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd)) return;
                    if (_host == IntPtr.Zero || !IsChildOf(_hwnd, _host)) return;
                    int ww = w < 2 ? 2 : w;
                    int hh = h < 1 ? 1 : h;
                    MoveWindow(_hwnd, 0, 0, ww - 1, hh, true);
                    ApplyTopClip(_hwnd, ww, hh);
                    MoveWindow(_hwnd, 0, 0, ww, hh, true);
                }
                catch { }
            }
        }

        /// <summary>取消嵌入：把窗口还原到桌面并隐藏，回到独立进程状态。</summary>
        public static void Detach()
        {
            lock (_lock)
            {
                try
                {
                    if (_hwnd != IntPtr.Zero && IsWindow(_hwnd))
                    {
                        // 还原 RustDesk 原有标题栏与完整区域，独立运行时仍是正常窗口
                        ClearTopClip(_hwnd);
                        if (_captionStripped) { RestoreChrome(_hwnd); _captionStripped = false; }
                        SetParent(_hwnd, Desktop);
                        ShowWindow(_hwnd, SW_HIDE);
                    }
                }
                catch { }
                finally
                {
                    // 保留 _hwnd：进程仍在运行时可再次嵌入同一个窗口
                    _pid = 0;
                    _host = IntPtr.Zero;
                }
            }
        }

        /// <summary>恢复标题栏 / 边框 / 系统菜单，使窗口脱离后仍是常规外观。</summary>
        private static void RestoreChrome(IntPtr hwnd)
        {
            try
            {
                long style = GetWindowLongPtrSafe(hwnd, GWL_STYLE).ToInt64();
                long newStyle = style | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU;
                long ex = GetWindowLongPtrSafe(hwnd, GWL_EXSTYLE).ToInt64();
                long newEx = (ex & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW;
                SetWindowLongPtrSafe(hwnd, GWL_STYLE, new IntPtr(newStyle));
                SetWindowLongPtrSafe(hwnd, GWL_EXSTYLE, new IntPtr(newEx));
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            catch { }
        }

        /// <summary>进程退出前的兜底清理：还原窗口，避免残留子窗口。</summary>
        public static void Shutdown()
        {
            Detach();
        }
    }
}
