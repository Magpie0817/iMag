using System;
using System.Runtime.InteropServices;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// DWM 级透明兜底：SetWindowCompositionAttribute
/// （Win10 用 ACCENT_ENABLE_BLURBEHIND，Win11 用 ACCENT_ENABLE_ACRYLICBLURBEHIND）。
///
/// 与 WS_EX_LAYERED / LWA_ALPHA 完全不同：那个会把整窗（含文字、图标）一起变透明，
/// 这里只让「窗口背景」透出桌面模糊，XAML 内容照常不透明绘制。
///
/// Win10 为什么不能用 accent 亚克力（state 4）：1903 之后拖动/缩放会卡住，而且那层模糊
/// 是 DWM 单独合成、**不跟随窗口**的，会留在旧位置 —— 表现就是「主窗口后面还挂着一块
/// 透明窗口，关不掉也缩不小」。state 3 是经典模糊，行为规矩得多。
///
/// 存在意义：WindowsAppSDK 的 DesktopAcrylicController 在 Win10、系统关闭
/// 「个性化 → 颜色 → 透明效果」、省电模式、或控制器挂接失败时不会画出任何材质。
/// 而 WinUI 3 在「窗口没有任何材质」时会把背景画成**主题纯色**
/// （浅色纯白 #FFFFFF / 深色近黑，见 MS 的 Materials in Windows apps 文档），
/// 于是 AppChromeBrush 的 alpha 拉到 0 以后看到的就是一块死白/死黑 —— 这就是
/// 「透明度始终为黑（浅色主题下是始终为白）」的真正来源。
///
/// 所以只要系统材质没挂上，就必须由这条兜底接管，并且**跟着透明度滑块实时重设**。
/// 调用失败一律静默忽略，不影响主流程。
/// </summary>
internal static class WindowTransparency
{
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_BLURBEHIND = 3;          // Win10 经典模糊：稳定、不拖影
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;   // 带着色的亚克力：Win10 1903+ 拖动会卡、会留残影

    /// <summary>Windows 11（build 22000）及以上。Win10 上不要用 accent 亚克力（state 4）。</summary>
    private static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;   // 注意是 AABBGGRR，不是 AARRGGBB
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    /// <summary>
    /// 按当前透明度与主题重设窗口背景模糊；t=0 表示完全不透明（关闭模糊）。
    /// 返回 false 表示这条兜底也没生效 —— 此时调用方应把窗口当成「不能透明」处理。
    /// </summary>
    public static bool Apply(IntPtr hwnd, int transparency, AppTheme theme)
    {
        if (hwnd == IntPtr.Zero) return false;

        int t = Math.Clamp(transparency, 0, 90);

        // Win10 只用 state 3（经典模糊），**不要**用 state 4（accent 亚克力）：
        // 从 1903 起 state 4 拖动/缩放会卡住，并且会在旧位置留下一块不跟随窗口的模糊层 ——
        // 表现就是「主窗口后面还吸附着一块透明窗口，关不掉、缩不小」。
        // Win11 上 state 4 表现正常且能带色调；不过 Win11 正常路径走的是
        // DesktopAcrylicController，只有控制器挂不上时才会落到这条兜底。
        bool win11 = IsWindows11;
        var policy = new AccentPolicy
        {
            AccentState = t <= 0
                ? ACCENT_DISABLED
                : (win11 ? ACCENT_ENABLE_ACRYLICBLURBEHIND : ACCENT_ENABLE_BLURBEHIND),
            AccentFlags = 0,
            // Win10 的 state 3 不吃 GradientColor（给 0 才是干净的模糊，着色由窗口自己的
            // AppChromeBrush 负责）；Win11 的 state 4 需要色调，否则整层发灰。
            GradientColor = t <= 0 ? 0u : (win11 ? Tint(t, theme) : 0u),
            AnimationId = 0
        };
        return SetPolicy(hwnd, policy);
    }

    /// <summary>清掉 accent 策略（系统材质接管时必须调用，否则两条路会互相打架）。</summary>
    public static void Clear(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetPolicy(hwnd, new AccentPolicy { AccentState = ACCENT_DISABLED, AccentFlags = 0, GradientColor = 0, AnimationId = 0 });
    }

    private static bool SetPolicy(IntPtr hwnd, AccentPolicy policy)
    {
        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size
            };
            return SetWindowCompositionAttribute(hwnd, ref data);
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>ABGR 着色：alpha 越小越透，t=90 时只剩很薄一层着色 + 桌面模糊。</summary>
    private static uint Tint(int t, AppTheme theme)
    {
        int a = (int)Math.Clamp(Math.Round(190 - t * 1.9), 8, 190);
        byte c = theme == AppTheme.Dark ? (byte)0x20 : (byte)0xF3;
        return ((uint)a << 24) | ((uint)c << 16) | ((uint)c << 8) | c;
    }
}
