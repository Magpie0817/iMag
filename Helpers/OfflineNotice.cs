using iMag.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace iMag.Helpers;

/// <summary>
/// 离线占位：wifi 加一道斜杠的图标，下面是「需要Internet连接」。
///
/// 图标用几何图形现画，不依赖字体：Segoe 图标集里没有「wifi 断开」这个字形，
/// 用某个近义字形会在不同系统版本上变成别的图案。
/// </summary>
public static class OfflineNotice
{
    static string Message => L.T("OfflineNotice.Message.1153caa9", "需要Internet连接");

    /// <summary>占位颜色：深浅主题下都够清楚的次级灰。</summary>
    private static readonly Color Ink = Color.FromArgb(255, 0x8A, 0x8A, 0x8E);

    /// <summary>建一块「图标 + 文案」的占位，外面按需放进容器里居中。</summary>
    public static FrameworkElement Create(double iconWidth = 56)
    {
        var panel = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(BuildIcon(iconWidth));
        panel.Children.Add(new TextBlock
        {
            Text = Message,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Ink)
        });
        return panel;
    }

    /// <summary>40×40 的画布：三层弧 + 圆点构成 wifi，再压一道斜杠。</summary>
    private static FrameworkElement BuildIcon(double width)
    {
        var brush = new SolidColorBrush(Ink);
        const double thickness = 2.6;

        var canvas = new Canvas { Width = 48, Height = 42 };
        canvas.Children.Add(Arc(new Point(5, 15), new Point(24, 0), new Point(43, 15), brush, thickness));
        canvas.Children.Add(Arc(new Point(13, 24), new Point(24, 12), new Point(35, 24), brush, thickness));

        var dot = new Ellipse { Width = 6, Height = 6, Fill = brush };
        Canvas.SetLeft(dot, 21);
        Canvas.SetTop(dot, 32);
        canvas.Children.Add(dot);

        // 斜杠：从左下到右上反着来，和系统里「禁止」符号的方向一致（左上到右下）
        canvas.Children.Add(new Line
        {
            X1 = 8, Y1 = 3, X2 = 41, Y2 = 39,
            Stroke = brush,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });

        return new Viewbox
        {
            Width = width,
            Height = width * 42 / 48,
            Child = canvas,
            HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    /// <summary>一段二次贝塞尔弧（wifi 的一层）。</summary>
    private static Path Arc(Point from, Point control, Point to, Brush brush, double thickness)
    {
        var figure = new PathFigure { StartPoint = from, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = control, Point2 = to });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return new Path
        {
            Data = geometry,
            Stroke = brush,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
    }
}
