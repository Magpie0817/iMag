using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 把本进程当前所有顶层窗口（类名 / 是否可见 / 位置大小 / owner）写进诊断日志。
///
/// 存在的意义：WinUI 3 在个别情况下会在主窗口之外多出一个 HWND
/// （弹层宿主、ContentDialog 的遮罩窗口、XAML 岛），一旦它没被正常收回，
/// 用户看到的就是「窗口后面还挂着一块透明窗口，关不掉也缩不小」。
/// 光靠肉眼看不出这是哪个窗口，日志里把类名和矩形列出来，一眼就能定位。
/// </summary>
internal static class WindowInventory
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private const uint GW_OWNER = 4;

    /// <summary>记一条日志。调用失败一律忽略（纯诊断，不能影响功能）。</summary>
    public static void Log(string tag)
    {
        try
        {
            uint me = (uint)Environment.ProcessId;
            var items = new List<string>();

            EnumWindows((h, _) =>
            {
                try
                {
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid != me) return true;

                    var sb = new StringBuilder(256);
                    GetClassNameW(h, sb, sb.Capacity);
                    GetWindowRect(h, out var r);
                    string owner = GetWindow(h, GW_OWNER) == IntPtr.Zero ? "-" : "有";
                    items.Add($"{sb}(visible={IsWindowVisible(h)},owner={owner},{r.Right - r.Left}x{r.Bottom - r.Top}@{r.Left},{r.Top})");
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            App.Log($"窗口清单[{tag}]（{items.Count} 个顶层窗口）：" + string.Join(" | ", items));
        }
        catch (Exception ex) { App.Log("枚举进程窗口失败（忽略）: " + ex.Message); }
    }
}
