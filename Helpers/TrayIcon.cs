using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace iMag.Helpers;

/// <summary>
/// 系统托盘图标（纯 Win32 Shell_NotifyIcon，不引入第三方包）。
///
/// 设计要点：
/// - 用**隐藏的普通窗口**（不是 HWND_MESSAGE 消息窗口）承载托盘回调，因为
///   TrackPopupMenu 需要窗口能成为前台窗口，消息窗口做不到，菜单会点不掉。
/// - 所有原生调用都包在 try/catch 里：托盘失败绝不能影响主程序运行。
/// - 必须从 UI 线程 Init（Win32 窗口属于创建它的线程，回调也在该线程的泵里派发）。
/// </summary>
public static class TrayIcon
{
    // ---- 事件：由 MainWindow 订阅 ----
    /// <summary>托盘菜单「打开主页面」或左键单击/双击图标。</summary>
    public static event Action? OpenRequested;
    /// <summary>托盘菜单「退出程序」。</summary>
    public static event Action? ExitRequested;
    /// <summary>用户点了气泡正文（不是托盘图标本身）。</summary>
    public static event Action? BalloonClicked;
    /// <summary>气泡被系统收走（自动消失或被下一条替换），用来复位「点它就做什么」。</summary>
    public static event Action? BalloonClosed;
    /// <summary>托盘菜单「静音模式」切换，参数为新的静音状态。</summary>
    public static event Action<bool>? MuteChanged;

    private const uint WM_APP = 0x8000;
    private const uint WM_TRAY_CALLBACK = WM_APP + 1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint NIN_BALLOONUSERCLICK = 0x0405;   // 用户点了气泡正文
    private const uint NIN_BALLOONTIMEOUT = 0x0403;     // 气泡超时自动消失
    private const uint NIN_BALLOONHIDE = 0x0404;        // 气泡被系统收走（含被下一条替换）

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_WARNING = 0x00000002;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_UNCHECKED = 0x00000000;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;

    private const uint ID_OPEN = 1;
    private const uint ID_MUTE = 2;
    private const uint ID_EXIT = 3;
    private const uint TRAY_UID = 0x1A4D;   // 任意固定 ID

    // ChangeWindowMessageFilterEx 的 action
    private const uint MSGFLT_ALLOW = 1;

    private const int IDI_APPLICATION = 32512;
    private const int SM_CXSMICON = 49;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    private static IntPtr _hwnd;
    private static IntPtr _hIcon;
    private static string _className = "iMagTrayWnd";
    private static bool _added;
    private static bool _muted;
    private static bool _iconOwned;   // 只有自取图标（ExtractIconEx / LoadImage）才需要 DestroyIcon
    private static bool _darkIcon;    // 是否使用「浅色字形」（深色主题下用）
    private static string _tip = "iMag - iOS 设备管理工具";

    // WndProc 委托必须保存为静态字段，否则会被 GC 回收后回调直接崩
    private static WndProcDelegate? _wndProc;
    private static bool _classRegistered;
    private static uint _taskbarCreatedMsg;   // Explorer 重启广播（"TaskbarCreated"）

    public static bool IsActive => _added;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>初始化并显示托盘图标。重复调用安全（不会产生第二个图标）。</summary>
    public static void Init(bool muted, bool darkIcon)
    {
        _muted = muted;
        _darkIcon = darkIcon;

        if (_added) { SetMuted(muted); SetTheme(darkIcon); return; }
        try
        {
            var hInstance = GetModuleHandleW(null);

            if (!_classRegistered)
            {
                _wndProc = StaticWndProc;
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    style = 0,
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    cbClsExtra = 0,
                    cbWndExtra = 0,
                    hInstance = hInstance,
                    hIcon = IntPtr.Zero,
                    hCursor = IntPtr.Zero,
                    hbrBackground = IntPtr.Zero,
                    lpszMenuName = null,
                    lpszClassName = _className,
                    hIconSm = IntPtr.Zero
                };
                if (RegisterClassExW(ref wc) == 0)
                {
                    App.Log("托盘：RegisterClassEx 失败 code=" + Marshal.GetLastWin32Error());
                    return;
                }
                _classRegistered = true;
            }

            // Explorer 重启后托盘区会重建，需要重新添加图标；广播消息名固定
            if (_taskbarCreatedMsg == 0)
                _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

            // 隐藏窗口只创建一次：重复创建会让 Shell_NotifyIcon 认为是不同来源，
            // 结果是任务栏出现多个图标（或旧图标变「幽灵」删不掉）。
            if (_hwnd == IntPtr.Zero)
            {
                _hwnd = CreateWindowExW(0, _className, "iMagTray", 0, 0, 0, 0, 0,
                    IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                {
                    App.Log("托盘：CreateWindowEx 失败 code=" + Marshal.GetLastWin32Error());
                    return;
                }
                AllowTrayMessages();
            }

            if (_hIcon == IntPtr.Zero)
                _hIcon = LoadAppIcon(_darkIcon);

            AddIcon();
        }
        catch (Exception ex) { App.Log("托盘初始化失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 添加托盘图标：**先删后加**。同一个 (hWnd, uID) 先 NIM_DELETE 再 NIM_ADD，
    /// 可以清掉上次运行 / Explorer 重启留下的幽灵图标，确保任务栏只有一个。
    /// </summary>
    private static bool AddIcon()
    {
        try
        {
            if (_hwnd == IntPtr.Zero) return false;

            var del = BuildData();
            Shell_NotifyIconW(NIM_DELETE, ref del);   // 忽略返回值：本来就没有也算正常

            var data = BuildData();
            if (!Shell_NotifyIconW(NIM_ADD, ref data))
            {
                App.Log("托盘：Shell_NotifyIcon(NIM_ADD) 失败 code=" + Marshal.GetLastWin32Error());
                _added = false;
                return false;
            }
            _added = true;
            return true;
        }
        catch (Exception ex)
        {
            App.Log("托盘：添加图标失败（忽略）: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 切换托盘图标的明暗（深色主题用浅色字形，反之用深色字形）。
    /// 与上一次相同则直接返回，避免每次主题刷新都重建图标。
    ///
    /// 注意：这里必须 **NIM_DELETE + NIM_ADD**，不能只用 NIM_MODIFY。
    /// 用 NIM_MODIFY 换 hIcon 时，任务栏经常沿用旧的位图缓存（表现就是
    /// 「切了深浅色，托盘图标颜色要重启程序才变」）。AddIcon 内部已经是先删后加。
    /// </summary>
    public static void SetTheme(bool darkIcon)
    {
        if (_darkIcon == darkIcon && _hIcon != IntPtr.Zero) return;

        bool prevDark = _darkIcon;
        _darkIcon = darkIcon;
        if (!_added) return;
        try
        {
            var old = _hIcon;
            bool oldOwned = _iconOwned;

            var fresh = LoadAppIcon(_darkIcon);
            if (fresh == IntPtr.Zero)
            {
                // 取不到新图标就别把旧的弄丢，并回滚状态以便下次重试
                _darkIcon = prevDark;
                return;
            }
            _hIcon = fresh;

            // 先删后加，强制任务栏重新读取图标
            if (!AddIcon())
            {
                // 加不回来就退化为 NIM_MODIFY，至少不至于没有图标
                var data = BuildData();
                Shell_NotifyIconW(NIM_MODIFY, ref data);
            }

            // 新图标已生效后再释放旧图标，避免任务栏短暂显示空白
            if (old != IntPtr.Zero && oldOwned && old != _hIcon) DestroyIcon(old);
        }
        catch (Exception ex) { App.Log("托盘图标明暗切换失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 放行来自 explorer 的托盘回调消息。
    ///
    /// 这是「点了气泡毫无反应」的真正开关：程序以**管理员权限**运行时，本进程是
    /// 高完整性级别（high IL），而托盘气泡是 explorer.exe（medium IL）画的，
    /// 用户点气泡后由 explorer 往本窗口 PostMessage 一条 <see cref="WM_TRAY_CALLBACK"/>。
    /// **UIPI 会静默丢弃低完整性进程发给高完整性窗口的消息**（不报错、不提示），
    /// 于是气泡看得见、点下去却什么都不会发生 —— 左键/右键图标也是一样。
    ///
    /// ChangeWindowMessageFilterEx 是官方给这种情况留的出口：把这一条消息加进白名单。
    /// 必须在窗口创建之后、显示托盘图标之前调用。
    /// </summary>
    private static void AllowTrayMessages()
    {
        try
        {
            if (_hwnd == IntPtr.Zero) return;
            if (ChangeWindowMessageFilterEx(_hwnd, WM_TRAY_CALLBACK, MSGFLT_ALLOW, IntPtr.Zero))
                App.Log("托盘：已放行 UIPI（WM_TRAY_CALLBACK 可跨完整性级别送达）");
            else
                App.Log("托盘：放行 UIPI 失败 code=" + Marshal.GetLastWin32Error() + "（提权下气泡可能点不动）");

            // Explorer 重启后托盘区重建，这条广播同样会被 UIPI 拦掉
            if (_taskbarCreatedMsg != 0)
                ChangeWindowMessageFilterEx(_hwnd, _taskbarCreatedMsg, MSGFLT_ALLOW, IntPtr.Zero);
        }
        catch (Exception ex) { App.Log("托盘：放行消息例外（忽略）: " + ex.Message); }
    }

    /// <summary>更新静音状态（只影响菜单勾选与提示文字，不弹通知由调用方判断）。</summary>
    public static void SetMuted(bool muted)
    {
        _muted = muted;
        if (!_added) return;
        try
        {
            var data = BuildData();
            Shell_NotifyIconW(NIM_MODIFY, ref data);
        }
        catch (Exception ex) { App.Log("托盘更新失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 弹一条托盘气泡（NIF_INFO）。
    ///
    /// 为什么需要它：本程序经常以管理员权限运行（调试 / 提权启动），
    /// 这种进程发系统 toast 会被通知平台直接丢弃 —— Register 成功、Show 不报错、
    /// 屏幕上什么都没有。托盘气泡由 explorer 负责绘制，不经过本进程的通知通道，
    /// 提权下同样能弹出来，所以拿它当兜底。
    ///
    /// 文本按 NOTIFYICONDATAW 的固定缓冲区截断：标题 63 字符、正文 255 字符。
    /// </summary>
    public static bool ShowBalloon(string title, string body, bool warning = false)
    {
        if (!_added || _hwnd == IntPtr.Zero) return false;
        try
        {
            var data = BuildData();
            data.uFlags = NIF_INFO | NIF_ICON | NIF_TIP;
            data.szInfoTitle = Clip(title, 63);
            data.szInfo = Clip(body, 255);
            data.dwInfoFlags = warning ? NIIF_WARNING : NIIF_INFO;

            if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
            {
                App.Log("托盘气泡：Shell_NotifyIcon(NIM_MODIFY) 失败 code=" + Marshal.GetLastWin32Error());
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            App.Log("托盘气泡发送失败（忽略）: " + ex.Message);
            return false;
        }
    }

    /// <summary>按字符截断并压掉换行（气泡只有一行正文，换行会被吞成空白）。</summary>
    private static string Clip(string? text, int max)
    {
        var v = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (v.Length <= max) return v;
        return v[..(max - 1)] + "…";
    }

    /// <summary>移除托盘图标并销毁隐藏窗口（退出程序前调用）。</summary>
    public static void Dispose()
    {
        try
        {
            // 无论 _added 是否为真都尝试删一次：清掉可能残留的幽灵图标
            if (_hwnd != IntPtr.Zero)
            {
                var data = BuildData();
                Shell_NotifyIconW(NIM_DELETE, ref data);
            }
            _added = false;
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (_classRegistered)
            {
                UnregisterClassW(_className, GetModuleHandleW(null));
                _classRegistered = false;
            }
            if (_hIcon != IntPtr.Zero && _iconOwned)
            {
                DestroyIcon(_hIcon);
            }
            _hIcon = IntPtr.Zero;
            _iconOwned = false;
        }
        catch { }
    }

    // ---- 内部 ----

    private static NOTIFYICONDATAW BuildData()
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TRAY_UID,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAY_CALLBACK,
            hIcon = _hIcon,
            szTip = _tip,
            szInfo = "",
            szInfoTitle = ""
        };
        return data;
    }

    /// <summary>
    /// 取托盘图标：优先用 Assets\tray-dark.ico / tray-light.ico（单色字形，深浅各一版），
    /// 取不到再退回 exe 自带图标，最后退回系统默认图标。
    /// </summary>
    private static IntPtr LoadAppIcon(bool darkIcon)
    {
        try
        {
            var fileName = darkIcon ? "tray-light.ico" : "tray-dark.ico";
            foreach (var root in new[] { AppContext.BaseDirectory, AppDomain.CurrentDomain.BaseDirectory })
            {
                if (string.IsNullOrEmpty(root)) continue;
                var path = System.IO.Path.Combine(root, "Assets", fileName);
                if (!System.IO.File.Exists(path)) continue;

                // 按系统小图标尺寸取，任务栏显示最清晰
                int cx = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
                var h = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, cx, cx, LR_LOADFROMFILE);
                if (h != IntPtr.Zero) { _iconOwned = true; return h; }
            }
        }
        catch { }

        try
        {
            // 优先用 exe 自带图标（打包运行时 ProcessPath 指向 WindowsApps 下的 exe）
            var exe = Process.GetCurrentProcess().MainModule?.FileName ?? Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) &&
                ExtractIconExW(exe, 0, out var large, out var small, 1) > 0)
            {
                if (small != IntPtr.Zero) { _iconOwned = true; return small; }
                if (large != IntPtr.Zero) { _iconOwned = true; return large; }
            }
        }
        catch { }
        _iconOwned = false;
        return LoadIconW(IntPtr.Zero, (IntPtr)IDI_APPLICATION);
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            // Explorer 重启：托盘区被清空，必须重新添加图标，否则图标消失或残留成幽灵
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                App.Log("托盘：收到 TaskbarCreated，重新添加图标");
                _added = false;
                AddIcon();
                return IntPtr.Zero;
            }

            if (msg == WM_TRAY_CALLBACK)
            {
                uint mouse = (uint)(lParam.ToInt64() & 0xFFFF);
                // 气泡点击和图标点击必须分开：气泡自带「点我就执行某个动作」（比如退出程序），
                // 图标点击永远是「打开主页面」。混在一起会让点图标也触发退出。
                if (mouse == NIN_BALLOONUSERCLICK)
                {
                    // 这条日志是排查「点了没反应」的唯一依据：有它就是上层动作没接住，
                    // 没有它就是消息根本没送到（UIPI / explorer 异常）。
                    App.Log("托盘回调：气泡被点击");
                    SafeInvoke(BalloonClicked);
                    return IntPtr.Zero;
                }
                if (mouse == NIN_BALLOONHIDE || mouse == NIN_BALLOONTIMEOUT)
                {
                    // 气泡没了：告诉上层可以复位「点通知做什么」了。
                    // 这条回调在「被下一条替换」时也会来，所以上层要按序号判断是不是过期事件。
                    SafeInvoke(BalloonClosed);
                    return IntPtr.Zero;
                }
                if (mouse == WM_LBUTTONUP || mouse == WM_LBUTTONDBLCLK)
                {
                    SafeInvoke(OpenRequested);
                    return IntPtr.Zero;
                }
                if (mouse == WM_RBUTTONUP || mouse == WM_CONTEXTMENU)
                {
                    ShowMenu();
                    return IntPtr.Zero;
                }
            }
        }
        catch (Exception ex) { App.Log("托盘回调异常（忽略）: " + ex.Message); }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MF_STRING, (UIntPtr)ID_OPEN, "打开主页面");
            AppendMenuW(menu, MF_STRING | (_muted ? MF_CHECKED : MF_UNCHECKED), (UIntPtr)ID_MUTE,
                "静音模式（不推送通知）");
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, (UIntPtr)ID_EXIT, "退出程序");

            GetCursorPos(out var pt);
            // 必须先把自己设为前台，否则点菜单外部时菜单不会消失
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON,
                pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, 0 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case ID_OPEN:
                    SafeInvoke(OpenRequested);
                    break;
                case ID_MUTE:
                    _muted = !_muted;
                    SetMuted(_muted);
                    MuteChanged?.Invoke(_muted);
                    break;
                case ID_EXIT:
                    SafeInvoke(ExitRequested);
                    break;
            }
        }
        catch (Exception ex) { App.Log("托盘菜单异常（忽略）: " + ex.Message); }
        finally { DestroyMenu(menu); }
    }

    private static void SafeInvoke(Action? a)
    {
        try { a?.Invoke(); }
        catch (Exception ex) { App.Log("托盘事件处理失败（忽略）: " + ex.Message); }
    }

    // ---- Win32 声明 ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInstance, string lpszName, uint uType,
        int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action,
        IntPtr pChangeFilterStruct);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex,
        out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
}
