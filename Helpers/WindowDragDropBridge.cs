using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 让主窗口在「以管理员身份运行」时也能接住从资源管理器拖进来的文件。
///
/// 为什么需要它：XAML 的 DragEnter / DragOver / Drop 建在 OLE 拖放之上，
/// 而 UIPI 会拦掉低完整性进程（explorer.exe）对高完整性进程（本进程提权时）发起的调用，
/// 结果是鼠标一路显示禁止符号、三个事件一个都不触发 —— 事件代码写得再对也没用。
///
/// 办法：给窗口放行 WM_DROPFILES / WM_COPYDATA / WM_COPYGLOBALDATA 三条消息，
/// 再用 DragAcceptFiles 让资源管理器退回「老式」WM_DROPFILES 投递。这条路只能拿到文件路径，
/// 而装 IPA 恰好只需要路径。普通权限运行时 OLE 拖放本来就是通的，这里直接跳过，
/// 不改窗口过程，避免凭空多一层风险。
/// </summary>
internal static class WindowDragDropBridge
{
    private const uint WM_DROPFILES = 0x0233;
    private const uint WM_COPYDATA = 0x004A;
    private const uint WM_COPYGLOBALDATA = 0x0049;   // 未公开，但 OLE 拖放靠它搬运数据
    private const uint MSGFLT_ALLOW = 1;
    private const uint DragQueryAll = 0xFFFFFFFF;

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, IntPtr dwRefData);

    // ★ 必须用静态字段保活：API 只拿到函数指针，托管委托被 GC 掉之后窗口再来消息就是野指针。
    private static readonly SubclassProc Proc = WndProc;
    private static readonly UIntPtr SubclassId = (UIntPtr)0x1A46;   // 随便取的固定 id
    private static readonly List<IntPtr> Hooked = new();

    private static Action<IReadOnlyList<string>>? _onFiles;
    private static Func<IReadOnlyList<string>, bool>? _pageHandler;
    private static bool _logged;

    /// <summary>当前接管拖放的页面实例（用来避免页面切换时互相清掉对方的处理器）。</summary>
    private static object? _pageOwner;

    /// <summary>
    /// 页面级接管（例如「数据管理」要把拖进来的照片传到设备）。
    /// 返回 true 表示这一批文件已被页面消费，不再走默认的「当 IPA 安装」。
    /// 页面离开时记得传 null 释放，否则后续拖放会被一个已经不在的页面吃掉。
    /// </summary>
    public static void SetPageHandler(Func<IReadOnlyList<string>, bool>? handler)
    {
        _pageOwner = null;
        _pageHandler = handler;
    }

    /// <summary>
    /// 带归属的版本。Frame 导航时旧页 Unloaded 与新页 Loaded 的先后顺序并不固定，
    /// 若两边都用无归属版本，后到的「释放」会把新页面刚装上的处理器清掉 —— 表现为
    /// 「在签名页拖 IPA 还是跳去安装页」。所以按 owner 比对，只清自己的。
    /// </summary>
    public static void SetPageHandler(object owner, Func<IReadOnlyList<string>, bool>? handler)
    {
        if (handler == null)
        {
            if (!ReferenceEquals(_pageOwner, owner)) return;   // 不是自己的，别乱清
            _pageOwner = null;
            _pageHandler = null;
            return;
        }

        _pageOwner = owner;
        _pageHandler = handler;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass,
        UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass,
        UIntPtr uIdSubclass);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action,
        IntPtr pChangeFilterStruct);

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hwnd, bool accept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);

    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    /// <summary>
    /// 挂到窗口上（含窗口内的子 HWND）。回调在 UI 线程触发，参数是拖入文件的完整路径。
    /// 非提权进程直接跳过：OLE 拖放本来就好使，不需要动窗口过程。
    /// </summary>
    public static void Attach(IntPtr hwnd, Action<IReadOnlyList<string>> onFiles)
    {
        if (hwnd == IntPtr.Zero) return;

        _onFiles = onFiles;

        try
        {
            if (!Environment.IsPrivilegedProcess)
            {
                if (!_logged)
                {
                    _logged = true;
                    DiagTracer.Trace("拖放", "普通权限运行，OLE 拖放可用，跳过 WM_DROPFILES 桥接");
                }
                return;
            }

            if (Hooked.Contains(hwnd)) return;

            Hook(hwnd);

            // WinUI 3 的 XAML 内容挂在子窗口（DesktopChildSiteBridge）上，
            // 资源管理器是按「鼠标下那个 HWND」投递的，所以子窗口也得一起处理。
            try
            {
                EnumChildWindows(hwnd, (child, _) =>
                {
                    if (child != IntPtr.Zero && !Hooked.Contains(child)) Hook(child);
                    return true;   // 继续枚举
                }, IntPtr.Zero);
            }
            catch (Exception ex) { App.Log("枚举子窗口失败（忽略）: " + ex.Message); }

            DiagTracer.Trace("拖放", $"已挂接 WM_DROPFILES 桥接（提权进程，共 {Hooked.Count} 个窗口）");
        }
        catch (Exception ex)
        {
            App.Log("挂接拖放桥接失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>窗口关闭时撤掉。</summary>
    public static void Detach()
    {
        foreach (var hwnd in Hooked.ToArray())
        {
            try { DragAcceptFiles(hwnd, false); } catch { }
            try { RemoveWindowSubclass(hwnd, Proc, SubclassId); } catch { }
        }
        Hooked.Clear();
        _onFiles = null;
    }

    private static void Hook(IntPtr hwnd)
    {
        try
        {
            AllowMessage(hwnd, WM_DROPFILES);
            AllowMessage(hwnd, WM_COPYDATA);
            AllowMessage(hwnd, WM_COPYGLOBALDATA);
            DragAcceptFiles(hwnd, true);

            if (SetWindowSubclass(hwnd, Proc, SubclassId, IntPtr.Zero))
                Hooked.Add(hwnd);
            else
                App.Log($"给窗口 0x{hwnd.ToInt64():X} 挂拖放桥接失败: {Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex) { App.Log("挂接单个窗口失败（忽略）: " + ex.Message); }
    }

    private static void AllowMessage(IntPtr hwnd, uint message)
    {
        try { ChangeWindowMessageFilterEx(hwnd, message, MSGFLT_ALLOW, IntPtr.Zero); }
        catch (Exception ex) { App.Log($"放行窗口消息 0x{message:X} 失败: " + ex.Message); }
    }

    private static IntPtr WndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WM_DROPFILES)
        {
            try
            {
                var files = ReadFiles(wParam);
                DragFinish(wParam);
                Deliver(files);
            }
            catch (Exception ex) { App.Log("解析 WM_DROPFILES 失败: " + ex.Message); }
            return IntPtr.Zero;   // 已处理
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>不在窗口过程里直接做导航 / 弹层，派回消息队列再处理。</summary>
    private static void Deliver(List<string> files)
    {
        if (files.Count == 0) return;

        var callback = _onFiles;
        if (callback == null && _pageHandler == null) return;

        void Run()
        {
            try
            {
                // 先问当前页面：数据管理要接住照片 / 视频，别让它掉进「装 IPA」那条路
                var page = _pageHandler;
                if (page != null && page(files)) return;

                callback?.Invoke(files);
            }
            catch (Exception ex) { App.Log("处理拖入文件失败: " + ex.Message); }
        }

        var queue = App.MainWindow?.DispatcherQueue;
        if (queue != null) queue.TryEnqueue(Run);
        else Run();
    }

    private static List<string> ReadFiles(IntPtr hDrop)
    {
        var list = new List<string>();
        uint count = DragQueryFileW(hDrop, DragQueryAll, null, 0);
        for (uint i = 0; i < count; i++)
        {
            uint len = DragQueryFileW(hDrop, i, null, 0);
            if (len == 0) continue;

            var sb = new StringBuilder((int)len + 1);
            if (DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity) > 0)
                list.Add(sb.ToString());
        }
        return list;
    }
}
