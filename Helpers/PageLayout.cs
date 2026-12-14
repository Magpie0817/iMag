using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace iMag.Helpers;

/// <summary>
/// 页面高度兜底：把 Page 的显式高度钉成「从它在窗口中的顶边到窗口底边」。
///
/// 背景：Frame 里的 Page 如果没有被约束高度（`*` 行在无限高下会塌陷），
/// 会导致 ListView 不虚拟化、整页溢出窗口、底部按钮被推到可视区之外。
/// 这里用 XamlRoot 的实际尺寸反推一个确定高度，让 Grid 的 `*` 行正常工作。
/// </summary>
public static class PageLayout
{
    /// <summary>让页面高度始终等于窗口可用高度（页面顶边 → 窗口底边）。</summary>
    public static void FitToWindow(Page page)
    {
        if (page == null) return;

        void Apply()
        {
            try
            {
                var xr = page.XamlRoot;
                if (xr == null) return;

                double windowH = xr.Size.Height;
                if (windowH <= 0) return;

                double top = 0;
                try
                {
                    var t = page.TransformToVisual(null);
                    top = t.TransformPoint(new Point(0, 0)).Y;
                }
                catch { top = 0; }

                double h = windowH - Math.Max(0, top);
                if (h <= 1) return;

                // 只在差距明显时才改，避免每次布局都写入造成抖动
                if (double.IsNaN(page.Height) || Math.Abs(page.Height - h) > 1)
                    page.Height = h;
            }
            catch { }
        }

        page.Loaded += (_, _) =>
        {
            // ★ Loaded 是在布局过程里触发的：此时直接给 page.Height 赋值，等于在布局管理器
            //   测量这棵树时再把它标脏一次，属于布局循环（LayoutCycleException 0x802B0014）
            //   的典型燃料。排到下一次低优先级回调再做，等这一轮布局彻底结束。
            try
            {
                var dq = page.DispatcherQueue;
                if (dq != null) dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Apply);
                else Apply();
            }
            catch { Apply(); }

            try
            {
                if (page.XamlRoot != null)
                    page.XamlRoot.Changed += (_, _) => Apply();
            }
            catch { }
        };
    }
}
