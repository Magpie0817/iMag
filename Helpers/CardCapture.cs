using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace iMag.Helpers;

/// <summary>
/// 把固定尺寸的卡片按**原始像素**渲染成 PNG。
///
/// ★ 为什么不直接对预览里的那张卡片调 RenderTargetBitmap：
///
///   预览是把 1080×1620 的卡片塞进 Viewbox 缩到 300 宽显示的。RenderTargetBitmap
///   拍的是元素**当前合成结果**，也就是那张 300 宽的位图；随后按请求的 1080 放大，
///   于是文字边缘、二维码、设备图全部发虚 —— 这就是「生成的分享图分辨率过低」。
///
///   正确做法是让卡片以自然尺寸（1:1）出现在可视树里再拍。
///
/// ★ 宿主必须与卡片同尺寸（这一条踩过坑）：
///
///   最初的做法是「1×1 的 Canvas + 把卡片平移到 (-20000, -20000)」。实测截图出来
///   是一张 1080×1500 的图，卡片只占其中 846×1249 并偏在左上，周围一圈黑，
///   卡片外溢的背景装饰圆反而看得见 —— 即父级把卡片按「超出 1×1 边界」压了一轮，
///   而捕获区域仍按请求尺寸算。所以现在分两层：
///     stage（1×1，只为把东西送出屏幕）→ host（= 卡片尺寸）→ card（宿主内定位 0,0）。
///   卡片自己的父坐标是 (0,0)，布局与捕获都不再受「屏幕外」这件事影响。
///
///   另外这里会**显式强排**一次（Measure + Arrange 到精确尺寸），并在等待循环里重复，
///   避免某次父级布局把卡片压成别的大小。
/// </summary>
public static class CardCapture
{
    /// <summary>把卡片以 width×height 的输出尺寸渲染成 PNG 字节。</summary>
    public static async Task<byte[]> RenderAsync(FrameworkElement card, int width, int height)
    {
        if (card == null) throw new ArgumentNullException(nameof(card));
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));

        // 卡片必须挂在主窗口的可视树里才能被渲染。
        if (App.MainWindow?.Content is not Panel root)
            throw new InvalidOperationException("主窗口还没有内容，无法生成图片");

        // 尺寸锁死：调用方传进来的元素未必带显式宽高
        card.Width = width;
        card.Height = height;
        card.HorizontalAlignment = HorizontalAlignment.Left;
        card.VerticalAlignment = VerticalAlignment.Top;

        // 导出图不该带卡片外的装饰（背景圆按 1080×1500 定位，溢出部分必须裁掉）
        var oldClip = (card as Panel)?.Clip;
        try
        {
            if (card is Panel panel)
                panel.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        }
        catch { }

        var host = new Canvas
        {
            Width = width,
            Height = height,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Canvas.SetLeft(card, 0);
        Canvas.SetTop(card, 0);
        host.Children.Add(card);

        var stage = new Canvas
        {
            Width = 1,
            Height = 1,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Canvas.SetLeft(host, -40000);
        Canvas.SetTop(host, 0);
        stage.Children.Add(host);

        root.Children.Add(stage);
        try
        {
            // 等排版完成：ActualWidth 还是 0 时拍出来是一张全透明的空图。
            // 屏幕外的元素不会被系统跳过（文档明确：屏幕外可捕获），只是不会合成到屏幕上。
            for (int i = 0; i < 30; i++)
            {
                try
                {
                    // 显式强排到目标尺寸：只看 DesiredSize 的话，父级可能先把它压一轮
                    card.Measure(new Size(width, height));
                    card.Arrange(new Rect(0, 0, width, height));
                    stage.UpdateLayout();
                }
                catch { /* 布局异常下一轮再试 */ }

                if (card.XamlRoot != null && card.ActualWidth > 1 && card.ActualHeight > 1) break;
                await Task.Delay(16);
            }

            if (card.ActualWidth <= 1 || card.ActualHeight <= 1)
                throw new InvalidOperationException("卡片没有完成布局，无法生成图片");

            // 尺寸和请求不一致时，截出来就是「卡片被压小 + 周围一圈黑」。
            // 这一行留在 diag.log 里，下次再出这种图能直接看出是布局没排对。
            App.Log($"图片渲染：目标 {width}×{height}，卡片实排 " +
                    $"{card.ActualWidth:0}×{card.ActualHeight:0}");

            return await ShareCard.RenderPngAsync(card, width, height);
        }
        finally
        {
            // 不论成败都要摘掉，否则窗口里会一直挂着一张离屏卡片
            try { host.Children.Remove(card); } catch { /* 已移除 */ }
            try { stage.Children.Remove(host); } catch { /* 已移除 */ }
            try { root.Children.Remove(stage); } catch { /* 已移除 */ }
            try { if (card is Panel panel) panel.Clip = oldClip; } catch { }
        }
    }
}
