using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace iMag.Helpers;

/// <summary>
/// 横向排列、排满一行自动换到下一行的面板。
///
/// 为什么不用 WrapGrid：
///   WrapGrid 是给 ListView 用的虚拟化面板，要么要求固定 ItemWidth/ItemHeight，
///   要么拿第一块当格子尺寸；更关键的是它的父级一旦给到无限宽度（ScrollViewer 开着
///   横向滚动时就是这样），它永远不换行，磁贴就一路排到窗口外面去。
///
/// 这里按每个子元素自己的 DesiredSize 排：放得下就横着放，放不下就另起一行，
/// 因此宽度不同的磁贴也能正常换行，右侧不会留固定宽度的空档。
///
/// 布局循环（LayoutCycleException）：
///   以前在 ArrangeOverride 里发现「排版宽度 != 测量宽度」就 InvalidateMeasure()，
///   而两者天然不相等 —— 测量时可用宽度是父级给的（比如 900），报回去的期望宽度
///   只到最后一块的右边缘（比如 348），父级就按 348 排列。于是每一轮都判不等、
///   每一轮都重新测量，WinUI 转够圈数就抛 0x802B0014，进程直接没。
///   现在改成：**排列只用测量时那个宽度**，排列阶段绝不触发重新测量；
///   只有在测量时根本拿不到宽度（无穷大）的情况下，才在布局结束后补一次异步重排。
/// </summary>
public sealed class WrapPanel : Panel
{
    private double _limit = double.PositiveInfinity;   // 最近一次测量用的换行宽度
    private bool _reflowQueued;
    private bool _reflowedForInfinite;   // 已经为「测量时没宽度」补过一次，不再无限补

    protected override Size MeasureOverride(Size availableSize)
    {
        double limit = ResolveLimit(availableSize.Width);
        _limit = limit;
        if (!double.IsInfinity(limit) && !double.IsNaN(limit)) _reflowedForInfinite = false;

        var (maxRight, height) = Flow(limit, arrange: false);

        // 宽度报「最宽的一行」而不是可用宽度：父级是 StackPanel 时不会把面板拉满，
        // 磁贴自然靠左，行末不留空白。
        double w = double.IsInfinity(limit) ? maxRight : Math.Min(limit, maxRight);
        return new Size(w, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double limit = _limit;

        // 测量时拿到的是无限宽度（还没进布局，或外层开了横向滚动）：
        // 这里能拿到真实宽度，按它排一次，并在本轮布局结束后补一次测量，
        // 让父级知道正确的行数与高度。用 DispatcherQueue 延后，绝不递归。
        if (double.IsInfinity(limit) || double.IsNaN(limit))
        {
            double real = ResolveLimit(finalSize.Width);
            if (!double.IsInfinity(real) && !double.IsNaN(real) && real > 0)
            {
                limit = real;
                QueueReflow();
            }
            else
            {
                limit = double.IsInfinity(finalSize.Width) ? double.PositiveInfinity : finalSize.Width;
            }
        }

        Flow(limit, arrange: true);
        return finalSize;
    }

    /// <summary>按给定宽度排一遍：<paramref name="arrange"/> 为 false 时只测量、返回行宽与总高。</summary>
    private (double MaxRight, double Height) Flow(double limit, bool arrange)
    {
        double x = 0, y = 0, rowHeight = 0, maxRight = 0;

        foreach (var child in Children)
        {
            if (!arrange) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var d = child.DesiredSize;

            // 换行判定：这一行已经有东西，再放就超出可用宽度
            if (x > 0 && x + d.Width > limit + 0.5)
            {
                y += rowHeight;
                x = 0;
                rowHeight = 0;
            }

            if (arrange) child.Arrange(new Rect(x, y, d.Width, d.Height));

            x += d.Width;
            if (x > maxRight) maxRight = x;
            if (d.Height > rowHeight) rowHeight = d.Height;
        }

        return (maxRight, y + rowHeight);
    }

    /// <summary>布局结束后补一次测量。同一时刻只排一次，避免连点／连改时堆请求。</summary>
    private void QueueReflow()
    {
        if (_reflowQueued || _reflowedForInfinite) return;
        var queue = DispatcherQueue;
        if (queue == null) return;

        _reflowQueued = true;
        _reflowedForInfinite = true;
        bool posted = queue.TryEnqueue(() =>
        {
            _reflowQueued = false;
            InvalidateMeasure();
        });
        if (!posted) { _reflowQueued = false; _reflowedForInfinite = false; }
    }

    /// <summary>
    /// 换行要以「看得见的宽度」为界。可用宽度是无限时（还没进布局、或父级开了横向滚动），
    /// 依次退回自己的上一次宽度、外层 ScrollViewer 的视口宽度，最后才放弃换行。
    /// </summary>
    private double ResolveLimit(double available)
    {
        if (!double.IsInfinity(available) && !double.IsNaN(available) && available > 0)
            return available;

        if (ActualWidth > 0) return ActualWidth;

        var parent = VisualTreeHelper.GetParent(this);
        while (parent != null)
        {
            if (parent is ScrollViewer sv && sv.ViewportWidth > 0) return sv.ViewportWidth;
            if (parent is FrameworkElement fe && fe.ActualWidth > 0) return fe.ActualWidth;
            parent = VisualTreeHelper.GetParent(parent);
        }

        return double.PositiveInfinity;
    }
}
