using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace iMag.Helpers;

/// <summary>
/// 分享图 / 推荐图预览的构造：把固定像素尺寸的卡片缩成弹窗里放得下的一块。
///
/// ★ 为什么必须把宽高算成死值，而不是只给 Viewbox 一个 MaxWidth：
///
///   Viewbox 的高度 = 宽度 × 卡片高宽比。宽度一旦再受别的约束影响（滚动条占位、
///   ContentDialog 按内容自适应宽度），宽高就会互相追着改：
///     宽度变小 → 高度变小 → 不再需要滚动条 → 宽度复原 → 高度变大 → 又需要滚动条 → ……
///   高度刚好卡在 MaxHeight 阈值上时，这个循环**不收敛**，XAML 布局管理器重试若干次后
///   抛 LayoutCycleException（0x802B0014），整次布局被中断 —— 界面停在半成品状态，
///   背景材质（亚克力 target）又在异常的弹层里被摘掉，用户看到的就是
///   「崩一次之后再也没有透明度」。
///
///   实测数据：分享图 1080×1620，预览宽 300 → 高 450；MaxHeight=440 时，
///   出现滚动条的宽度阈值是 293.3px —— 只要预览宽度在 280-300 之间摆动就会踩进去。
///
///   这里一次性把宽高算成确定的像素值，Viewbox 不再依赖可用宽度；调用方也不再套
///   ScrollViewer，嵌套滚动条这一层反馈彻底去掉。
/// </summary>
public static class SharePreview
{
    /// <summary>按卡片原始比例算出预览的确定尺寸，返回一个宽高固定、内容居中的 Viewbox。</summary>
    public static Viewbox Create(FrameworkElement card, double cardWidth, double cardHeight,
                                 double maxWidth, double maxHeight)
    {
        if (cardWidth <= 0) cardWidth = 1;
        if (cardHeight <= 0) cardHeight = 1;
        if (maxWidth < 48) maxWidth = 48;
        if (maxHeight < 48) maxHeight = 48;

        double scale = Math.Min(maxWidth / cardWidth, maxHeight / cardHeight);
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0) scale = 1;

        return new Viewbox
        {
            Child = card,
            Stretch = Stretch.Uniform,
            Width = Math.Round(cardWidth * scale),
            Height = Math.Round(cardHeight * scale),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
    }

    /// <summary>
    /// 按窗口高度收紧预览高度：弹窗里除了图，还有标题、按钮行与提示行。
    /// 结果不会小于 180，避免小窗口下算出 0 高度把内容挤没。
    /// </summary>
    public static double AvailableHeight(XamlRoot? root, double preferred, double reserved)
    {
        double windowH = 0;
        try { windowH = root?.Size.Height ?? 0; } catch { }
        if (windowH <= 0) return preferred;
        return Math.Max(180, Math.Min(preferred, windowH - reserved));
    }
}
