using System;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace iMag.Helpers;

/// <summary>
/// 把二维码矩阵画成 XAML 画布（宽度 = 高度）。
///
/// 为什么不用位图：WinUI 3 里给 WriteableBitmap 逐像素写内容需要额外的 WinRT 互操作，
/// 而这里最终要么直接显示、要么被 RenderTargetBitmap 截图 —— 画成矩形既能显示也能被截，
/// 一套代码两处用。同一行连续的黑色模块合并成一个矩形，25×25 的码只剩几十个元素。
/// </summary>
public static class QrVisual
{
    public static Canvas Create(string text, double size, Windows.UI.Color? dark = null)
    {
        var matrix = QrCode.Encode(text);
        int modules = matrix.GetLength(0);
        const int quiet = 4;                       // 静区：扫描器需要留白
        int total = modules + quiet * 2;

        double cell = Math.Max(2, Math.Floor(size / total));
        double edge = cell * total;

        var canvas = new Canvas
        {
            Width = edge,
            Height = edge,
            Background = new SolidColorBrush(Colors.White),
        };
        var brush = new SolidColorBrush(dark ?? Colors.Black);

        for (int row = 0; row < modules; row++)
        {
            int col = 0;
            while (col < modules)
            {
                if (!matrix[row, col]) { col++; continue; }
                int start = col;
                while (col < modules && matrix[row, col]) col++;

                var rect = new Rectangle
                {
                    Width = (col - start) * cell,
                    Height = cell,
                    Fill = brush,
                };
                Canvas.SetLeft(rect, (start + quiet) * cell);
                Canvas.SetTop(rect, (row + quiet) * cell);
                canvas.Children.Add(rect);
            }
        }

        return canvas;
    }
}
