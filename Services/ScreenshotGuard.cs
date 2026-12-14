using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace iMag.Services;

/// <summary>
/// 截图防护：检测到用户在截图时，把窗口里的序列号 / IMEI / MAC 临时换成掩码，
/// 让截图拿到的是「看不出中间段」的文本，松手后自动恢复。
///
/// 为什么不是「禁止截屏」：Win32 的 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)
/// 会让截图里整窗全黑，用户根本没法分享界面；这里要的是能分享、但不泄露关键信息。
///
/// 检测分两路，都是「尽力而为」，不追求 100%：
///   1) 低级键盘钩子：PrintScreen / Alt+PrintScreen / Win+Shift+S / Ctrl+Alt+A（QQ）/ Alt+A（微信）
///   2) 每 250ms 看一眼前台窗口的进程名：SnippingTool / ScreenClippingHost / Snipaste / PixPin …
/// 任一路命中就把掩码态维持 3 秒，覆盖截图工具弹窗、框选、保存的整个过程。
/// </summary>
public static class ScreenshotGuard
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_SNAPSHOT = 0x2C;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;   // Alt
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    /// <summary>掩码保持时长：够覆盖截图工具从按下热键到保存的整个过程。</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(3);

    /// <summary>截图工具的进程名（统一转小写比较，不带 .exe）。</summary>
    private static readonly HashSet<string> Tools = new(StringComparer.OrdinalIgnoreCase)
    {
        "SnippingTool", "ScreenClippingHost", "ScreenSketch", "SnipAndSketch", "SnippingToolSetup",
        "WeChat", "Weixin", "QQ", "QQNT", "TIM", "DingTalk", "Feishu", "Lark",
        "Snipaste", "PixPin", "Greenshot", "ShareX", "FastStoneCapture", "FSCapture",
        "Lightshot", "Screenpresso", "PicPick", "WinSnap", "ScreenshotCaptor", "SnipDo",
        "WindowsCamera", "ScreenRecorder",
    };

    private static DispatcherQueue? _queue;
    private static DispatcherQueueTimer? _poll;
    private static DispatcherQueueTimer? _apply;
    private static IntPtr _hook;
    private static LowLevelKeyboardProc? _proc;   // 必须静态保活，否则被 GC 回收后钩子回调直接崩
    private static DateTime _maskUntil = DateTime.MinValue;
    private static bool _applied;

    /// <summary>掩码态变化（true=开始掩码）。只在 UI 线程触发。</summary>
    public static event Action<bool>? MaskingChanged;

    public static bool IsMasking => DateTime.UtcNow < _maskUntil;

    /// <summary>在 UI 线程调用一次即可；之后跟随设置自动启停。</summary>
    public static void Start(DispatcherQueue queue)
    {
        if (_queue != null) return;
        _queue = queue;

        _poll = queue.CreateTimer();
        _poll.Interval = TimeSpan.FromMilliseconds(250);
        _poll.Tick += (_, _) => PollForeground();
        _poll.Start();

        // 状态同步独立成一个 300ms 的计时器：钩子回调里不能碰 UI，
        // 真正的换文本统一在这里按 _applied 的变化做一次。
        _apply = queue.CreateTimer();
        _apply.Interval = TimeSpan.FromMilliseconds(300);
        _apply.Tick += (_, _) => SyncState();
        _apply.Start();

        AppSettings.Instance.PropertyChanged += (_, e) =>
        {
            if (e?.PropertyName == nameof(AppSettings.HideOnScreenshot)) ApplyEnabled();
        };
    }

    /// <summary>按当前设置安装 / 卸载键盘钩子。</summary>
    private static void ApplyEnabled()
    {
        if (!_queue.HasThreadAccess)
        {
            _queue.TryEnqueue(ApplyEnabled);
            return;
        }

        if (AppSettings.Instance.HideOnScreenshot)
        {
            if (_hook != IntPtr.Zero) return;
            try
            {
                _proc ??= HookProc;
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
                DiagTracer.Trace("Shot", _hook != IntPtr.Zero
                    ? "截图防护已开启（键盘钩子就绪）"
                    : "截图防护：键盘钩子安装失败，仅靠前台进程检测");
            }
            catch (Exception ex) { App.Log("安装截图防护键盘钩子失败: " + ex.Message); }
        }
        else
        {
            if (_hook != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hook); } catch { }
                _hook = IntPtr.Zero;
            }
            _maskUntil = DateTime.MinValue;
            SyncState();
        }
    }

    private static void SyncState()
    {
        bool now = IsMasking;
        if (now == _applied) return;
        _applied = now;
        try { MaskingChanged?.Invoke(now); }
        catch (Exception ex) { App.Log("截图防护切换掩码态失败: " + ex.Message); }
    }

    /// <summary>前台窗口是截图工具，或截图工具刚被拉起来 —— 都算「正在截图」。</summary>
    private static void PollForeground()
    {
        if (!AppSettings.Instance.HideOnScreenshot) return;
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return;

            string name;
            using (var p = Process.GetProcessById((int)pid))
                name = p.ProcessName;

            if (Tools.Contains(name)) _maskUntil = DateTime.UtcNow + Hold;
        }
        catch { /* 进程已退出 / 无权限：忽略 */ }
    }

    private static IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN) &&
                AppSettings.Instance.HideOnScreenshot)
            {
                int vk = Marshal.ReadInt32(lParam);
                if (IsScreenshotKey(vk)) _maskUntil = DateTime.UtcNow + Hold;
            }
        }
        catch { }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>截图热键：PrintScreen 单按 / Alt+PrintScreen / Win+Shift+S / Ctrl+Alt+A / Alt+A。</summary>
    private static bool IsScreenshotKey(int vk)
    {
        if (vk == VK_SNAPSHOT) return true;

        bool shift = KeyDown(VK_SHIFT), ctrl = KeyDown(VK_CONTROL), alt = KeyDown(VK_MENU);
        bool win = KeyDown(VK_LWIN) || KeyDown(VK_RWIN);

        if (win && shift && vk == 'S') return true;      // Win+Shift+S（系统截图）
        if (ctrl && alt && vk == 'A') return true;       // QQ 截图默认热键
        if (alt && vk == 'A') return true;               // 微信截图默认热键
        if (shift && ctrl && vk == 'X') return true;     // 钉钉/部分工具的默认热键
        return false;
    }

    private static bool KeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    // ---------------------------------------------------------------- 视觉树掩码

    private static readonly List<WeakReference<TextBlock>> Touched = new();
    private static readonly Dictionary<TextBlock, string> Originals = new();

    private static readonly Regex MacLike =
        new(@"^([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}$", RegexOptions.Compiled);

    private static readonly Regex ImeiLike = new(@"^\d{14,16}$", RegexOptions.Compiled);
    private static readonly Regex UdidLike = new(@"^[0-9A-Fa-f]{24,40}$", RegexOptions.Compiled);
    private static readonly Regex SerialLike =
        new(@"^(?=.*\d)(?=.*[A-Z])(?=.*[A-Z0-9])[A-Z0-9]{10,14}$", RegexOptions.Compiled);
    private static readonly Regex EcidLike = new(@"^\d{10,19}$", RegexOptions.Compiled);

    /// <summary>
    /// 扫描整棵视觉树，把「看起来是序列号 / IMEI / MAC / UDID」的文本换成掩码。
    /// 用文本特征识别而不是让每个页面自己登记，改动面小、新页面自动生效。
    /// </summary>
    public static void MaskTree(DependencyObject root)
    {
        if (root == null) return;
        try
        {
            foreach (var tb in Enumerate<TextBlock>(root))
            {
                var text = (tb.Text ?? "").Trim();
                if (text.Length < 6 || Originals.ContainsKey(tb)) continue;
                if (!LooksSensitive(text)) continue;

                Originals[tb] = tb.Text;
                Touched.Add(new WeakReference<TextBlock>(tb));
                tb.Text = Helpers.SensitiveMask.Mask(text);
            }
        }
        catch (Exception ex) { App.Log("截图防护：扫描视觉树失败（忽略）: " + ex.Message); }
    }

    /// <summary>把掩码换回原文（页面已卸载的控件直接跳过）。</summary>
    public static void RestoreTree()
    {
        foreach (var wr in Touched)
        {
            if (!wr.TryGetTarget(out var tb)) continue;
            if (Originals.TryGetValue(tb, out var original)) tb.Text = original;
        }
        Touched.Clear();
        Originals.Clear();
    }

    private static bool LooksSensitive(string text)
    {
        if (text.Contains('•')) return false;     // 已经是掩码，别二次处理
        return MacLike.IsMatch(text)
            || ImeiLike.IsMatch(text)
            || UdidLike.IsMatch(text)
            || EcidLike.IsMatch(text)
            || SerialLike.IsMatch(text);
    }

    private static IEnumerable<T> Enumerate<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self) yield return self;
        int count;
        try { count = VisualTreeHelper.GetChildrenCount(root); }
        catch { yield break; }

        for (int i = 0; i < count; i++)
        {
            DependencyObject child;
            try { child = VisualTreeHelper.GetChild(root, i); }
            catch { continue; }
            foreach (var item in Enumerate<T>(child)) yield return item;
        }
    }

    // ---------------------------------------------------------------- P/Invoke

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
