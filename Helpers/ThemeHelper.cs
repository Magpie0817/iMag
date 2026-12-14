using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using iMag.Services;
using System;
using System.Collections.Generic;

namespace iMag.Helpers;

/// <summary>
/// 主题色集中管理：把「深浅色 → 三套画刷颜色」的计算与全局资源更新抽出来，
/// 供主窗口与「拖出去的独立工具窗口」共用，保证所有窗口深浅色一致。
/// 三套画刷（AppChromeBrush / AppAccentBrush / AppTextBrush）是定义在 App.xaml 资源字典里的
/// SolidColorBrush 实例，全局唯一：改它们的 Color 即可让所有引用处一并更新。
/// </summary>
public static class ThemeHelper
{
    /// <summary>
    /// 正在跑颜色动画的画刷 → 对应 Storyboard。
    /// 必须留着引用：Storyboard 默认 FillBehavior=HoldEnd，动画播完后动画值仍然「压」在
    /// 画刷上，此后直接赋 brush.Color 一律不生效。这是「透明度被锁死」的根因 ——
    /// 切过一次主题（带动画）之后，滑块怎么改都被那层残留动画盖回去。
    /// </summary>
    private static readonly Dictionary<SolidColorBrush, Storyboard> _brushAnimations = new();

    /// <summary>把全局画刷设为目标主题对应的颜色（瞬时，无动画）。供分离窗口在主题变化时调用。</summary>
    public static void ApplyThemeColors(AppTheme theme)
    {
        try
        {
            SetBrushColor(ResourceBrush("AppChromeBrush"), ChromeColor(theme));
            SetBrushColor(ResourceBrush("AppAccentBrush"), AccentColor(theme));
            SetBrushColor(ResourceBrush("AppTextBrush"),   TextColor(theme));

            ApplyControlFill(theme, animate: false);

            // 引导页卡片用的亚克力画刷：TintColor / FallbackColor 也必须跟着主题换，
            // 否则浅色模式下卡片还是深色底（#1B1B1B），配上深色文字就是"深底深字看不清"。
            ApplyGateAcrylicBrush(theme);
        }
        catch { }
    }

    /// <summary>带 350ms 颜色过渡的换主题（主窗口用）。分离窗口请直接用 ApplyThemeColors。</summary>
    public static void AnimateThemeColors(AppTheme theme)
    {
        try
        {
            AnimateBrushColor(ResourceBrush("AppChromeBrush"), ChromeColor(theme));
            AnimateBrushColor(ResourceBrush("AppAccentBrush"), AccentColor(theme));
            AnimateBrushColor(ResourceBrush("AppTextBrush"),   TextColor(theme));

            // 边栏控件底色也跟着一起过渡，否则换主题时窗口在渐变、那块按钮瞬间跳色。
            ApplyControlFill(theme, animate: true);

            // AcrylicBrush 的 TintColor 不适合参与颜色动画，直接瞬时切换更稳。
            ApplyGateAcrylicBrush(theme);
        }
        catch { }
    }

    /// <summary>取 App 级资源里的画刷（找不到返回 null，调用方全部按可空处理）。</summary>
    private static SolidColorBrush? ResourceBrush(string key)
    {
        try { return Application.Current.Resources[key] as SolidColorBrush; }
        catch { return null; }
    }

    /// <summary>
    /// 直接给画刷设色。★ 必须先停掉可能还挂着的颜色动画 ——
    /// 否则这次赋值会被动画的 HoldEnd 值压住，颜色（连同 alpha）根本不会变。
    /// </summary>
    public static void SetBrushColor(SolidColorBrush? brush, Color color)
    {
        if (brush == null) return;
        StopBrushAnimation(brush);
        brush.Color = color;
    }

    /// <summary>
    /// 350ms 颜色过渡。
    /// ★ Storyboard 默认 FillBehavior=HoldEnd：动画播完后动画值仍然生效，直接赋 Color 无效。
    ///   所以完成回调里主动 Stop（把基值还回来）再把终值写进基值，动画不留在画刷上。
    ///   不这么做就会出现「切主题 → 透明度锁死不动」。
    /// </summary>
    public static void AnimateBrushColor(SolidColorBrush? brush, Color to)
    {
        if (brush == null) return;
        StopBrushAnimation(brush);

        try
        {
            // Windows App SDK 1.5 里：
            //   - Storyboard 没有 AllowDependentAnimation（不继承 Timeline）→ 写 sb 上会 CS1061
            //   - 实例开关叫 ColorAnimation.EnableDependentAnimation（不是 AllowDependentAnimation）
            //   - Timeline.AllowDependentAnimations（复数）是全局静态开关，不要动它
            // 不打开的话 dependent animation 被禁用，切深浅色时画刷颜色根本不会变。
            var ca = new ColorAnimation
            {
                From = brush.Color,
                To = to,
                Duration = TimeSpan.FromMilliseconds(350),
                EnableDependentAnimation = true
            };
            var sb = new Storyboard();
            Storyboard.SetTarget(ca, brush);
            Storyboard.SetTargetProperty(ca, "Color");
            sb.Children.Add(ca);

            _brushAnimations[brush] = sb;
            sb.Completed += (s, e) =>
            {
                // 期间又起了新动画的话，旧回调不能把新动画停掉 / 把颜色写回去。
                if (!_brushAnimations.TryGetValue(brush, out var current) || !ReferenceEquals(current, sb))
                    return;
                _brushAnimations.Remove(brush);
                try { sb.Stop(); } catch { }
                brush.Color = to;
            };
            sb.Begin();
        }
        catch
        {
            // 动画起不来（依赖动画被系统禁用等）就直接落到终值，别让主题停在半路。
            try { brush.Color = to; } catch { }
        }
    }

    private static void StopBrushAnimation(SolidColorBrush brush)
    {
        if (!_brushAnimations.TryGetValue(brush, out var sb)) return;
        _brushAnimations.Remove(brush);
        try { sb.Stop(); } catch { }
    }

    /// <summary>
    /// 边栏控件底色（设备选择器按钮的常规/悬停/按下 + 描边）跟着「透明度」滑块一起变。
    /// 系统默认值在浅色下是一块 70% 白，窗口透了它不透 —— 看着就像这一块的透明度没生效。
    /// 这里按窗口底色的 alpha（ChromeColor）等比缩放；悬停/按下留一个下限，
    /// 窗口拉到最透时鼠标移上去仍有可见反馈。
    /// </summary>
    private static void ApplyControlFill(AppTheme theme, bool animate)
    {
        bool dark = theme == AppTheme.Dark;

        // 与 ChromeColor 完全同一个映射：t=0 → 255（不透明），t=90 → 0（全透）
        double k = ChromeColor(theme).A / 255.0;

        // 基准值取系统默认按钮底色：浅色 常规#B3 / 悬停#D9 / 按下#8C，深色按比例小得多。
        byte normalA  = ScaleAlpha(dark ? 0x0F : 0xB3, k, 0x00);
        byte hoverA   = ScaleAlpha(dark ? 0x1F : 0xD9, k, dark ? 0x14 : 0x28);
        byte pressedA = ScaleAlpha(dark ? 0x17 : 0x8C, k, dark ? 0x10 : 0x1E);
        byte borderA  = ScaleAlpha(dark ? 0x18 : 0x1A, k, 0x0A);

        var normal  = ColorHelper.FromArgb(normalA,  0xFF, 0xFF, 0xFF);
        var hover   = ColorHelper.FromArgb(hoverA,   0xFF, 0xFF, 0xFF);
        var pressed = ColorHelper.FromArgb(pressedA, 0xFF, 0xFF, 0xFF);
        // 描边：浅色用黑、深色用白，跟系统 ControlElevationBorderBrush 一个思路
        var border  = dark
            ? ColorHelper.FromArgb(borderA, 0xFF, 0xFF, 0xFF)
            : ColorHelper.FromArgb(borderA, 0x00, 0x00, 0x00);

        var normalBrush  = ResourceBrush("AppControlFillBrush");
        var hoverBrush   = ResourceBrush("AppControlFillHoverBrush");
        var pressedBrush = ResourceBrush("AppControlFillPressedBrush");
        var borderBrush  = ResourceBrush("AppControlBorderBrush");

        if (animate)
        {
            AnimateBrushColor(normalBrush,  normal);
            AnimateBrushColor(hoverBrush,   hover);
            AnimateBrushColor(pressedBrush, pressed);
            AnimateBrushColor(borderBrush,  border);
        }
        else
        {
            SetBrushColor(normalBrush,  normal);
            SetBrushColor(hoverBrush,   hover);
            SetBrushColor(pressedBrush, pressed);
            SetBrushColor(borderBrush,  border);
        }
    }

    private static byte ScaleAlpha(int baseAlpha, double k, int floor)
        => (byte)Math.Clamp((int)Math.Round(baseAlpha * k), floor, 255);

    /// <summary>
    /// 引导页提示卡片背景：浅色主题用浅灰半透明底（近白、深字可读），
    /// 深色主题用深灰半透明底（浅字可读）。与 AppChromeBrush 的透明度联动，保持视觉一致。
    /// 独立成 public，供主窗口在「带动画切主题」路径里单独调用（AcrylicBrush 的 TintColor
    /// 不适合参与颜色动画，直接瞬时切换更稳）。
    /// </summary>
    public static void ApplyGateAcrylicBrush(AppTheme theme)
    {
        try
        {
            if (Application.Current.Resources["GateAcrylicBrush"] is not AcrylicBrush gate) return;

            int t = AppSettings.Instance.Transparency;              // 0..90

            // ★ AcrylicBrush 的通透度由 TintOpacity 决定，TintColor 的 alpha 通道会被忽略。
            //   以前 App.xaml 里把 TintOpacity 写死 0.55、代码只改 TintColor 的 alpha，
            //   所以引导页卡片对「背景透明度」滑块毫无反应。这里让它跟着滑块一起变。
            //   保留 0.30 的下限，卡片始终比窗口底稍实一点，文字才不会失去对比度。
            gate.TintOpacity = Math.Clamp(0.85 - (t / 90.0) * 0.55, 0.30, 0.85);

            // 卡片比窗口底更"实"一点：浅色下用带一点灰的浅底，深色下用带一点亮的深底
            byte cardAlpha = (byte)Math.Clamp(200 - (int)Math.Round(t * 0.6), 60, 200);
            byte fallbackAlpha = (byte)Math.Clamp(255 - (int)Math.Round(t * 1.6), 100, 255);

            if (theme == AppTheme.Dark)
            {
                gate.TintColor = ColorHelper.FromArgb(cardAlpha, 0x30, 0x30, 0x30);
                gate.FallbackColor = ColorHelper.FromArgb(fallbackAlpha, 0x2B, 0x2B, 0x2B);
            }
            else
            {
                gate.TintColor = ColorHelper.FromArgb(cardAlpha, 0xF5, 0xF5, 0xF5);
                gate.FallbackColor = ColorHelper.FromArgb(fallbackAlpha, 0xF5, 0xF5, 0xF5);
            }
        }
        catch { }
    }

    /// <summary>把某个可视元素（窗口根）的 RequestedTheme 设成当前主题，使其下的 ThemeResource 正确解析。</summary>
    public static void SetRequestedTheme(FrameworkElement root, AppTheme theme)
    {
        try { root.RequestedTheme = ToElementTheme(theme); } catch { }
    }

    public static ElementTheme ToElementTheme(AppTheme theme)
        => theme == AppTheme.Dark ? ElementTheme.Dark : ElementTheme.Light;

    /// <summary>
    /// 弹层（ContentDialog / Flyout 内容）专用主题值。
    /// 这些元素在 XamlRoot 的 popup 层里，**不会**继承主窗口 RootGrid.RequestedTheme，
    /// 必须显式赋给它们的 RequestedTheme，否则浅色模式下弹窗会跟着系统深浅跑到深色（看起来是黑的）。
    /// </summary>
    public static ElementTheme DialogTheme() => ToElementTheme(AppSettings.Instance.Theme);

    public static Color ChromeColor(AppTheme theme)
    {
        int t = AppSettings.Instance.Transparency;             // 0..90
        // 0 → 255（不透明）；90 → 0（完全透明，只剩系统亚克力/桌面）。
        // 以前 90 时还留 20/255(≈8%)，用户觉得"拉满也不够透"，这里把区间拉满。
        byte alpha = (byte)Math.Clamp(255 - (int)Math.Round(t * 2.84), 0, 255);
        return theme == AppTheme.Dark
            ? ColorHelper.FromArgb(alpha, 0x20, 0x20, 0x20)
            : ColorHelper.FromArgb(alpha, 0xF3, 0xF3, 0xF3);
    }

    public static Color AccentColor(AppTheme theme)
        => theme == AppTheme.Dark
            ? ColorHelper.FromArgb(255, 0x4C, 0xC2, 0xFF)
            : ColorHelper.FromArgb(255, 0x00, 0x78, 0xD4);

    /// <summary>主题文字色：浅色=近黑，深色=白，保证任何时候都和背景高对比。</summary>
    public static Color TextColor(AppTheme theme)
        => theme == AppTheme.Dark
            ? Colors.White
            : ColorHelper.FromArgb(255, 0x1B, 0x1B, 0x1B);
}
