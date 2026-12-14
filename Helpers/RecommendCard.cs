using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using iMag.Services;
using Windows.UI;

namespace iMag.Helpers;

/// <summary>
/// 推荐 iMag 的分享图：白底不给，走彩色票根风格，中间是自己在这台电脑上的使用记录。
///
/// 「每一张都可以不一样」靠两处：
///   ① 四套配色（深海蓝 / 紫罗兰 / 青竹 / 落日橙）；
///   ② 三种版式（成绩单 / 大字报 / 小票），每次打开随机组合，不满意可以换一张。
/// 所有颜色写死，不跟深浅主题，发出去在任何聊天窗口里都是同一张图。
/// </summary>
public static class RecommendCard
{
    public const int Width = 1080;
    public const int Height = 1500;

    private sealed record Palette(string Name, Color Top, Color Bottom, Color Accent, Color Chip);

    private static readonly Palette[] Palettes =
    {
        new("深海蓝", C(255, 0x0B, 0x1E, 0x3A), C(255, 0x16, 0x40, 0x7A), C(255, 0x7C, 0xC4, 0xFF), C(0x2E, 0xFF, 0xFF, 0xFF)),
        new("紫罗兰", C(255, 0x22, 0x14, 0x3C), C(255, 0x55, 0x2C, 0x8A), C(255, 0xD5, 0xB4, 0xFF), C(0x2E, 0xFF, 0xFF, 0xFF)),
        new("青竹",   C(255, 0x08, 0x24, 0x22), C(255, 0x17, 0x5C, 0x50), C(255, 0x8F, 0xE8, 0xC8), C(0x2E, 0xFF, 0xFF, 0xFF)),
        new("落日橙", C(255, 0x33, 0x14, 0x08), C(255, 0x93, 0x44, 0x14), C(255, 0xFF, 0xC8, 0x8A), C(0x2E, 0xFF, 0xFF, 0xFF)),
    };

    /// <summary>用这些数字生成一张推荐图。</summary>
    public static FrameworkElement Build(RecommendStats stats, BitmapImage? logo, int variant)
    {
        var p = Palettes[Math.Abs(variant) % Palettes.Length];
        int layout = (Math.Abs(variant) / Palettes.Length) % 3;

        var root = new Grid
        {
            Width = Width,
            Height = Height,
            // 背景装饰圆是按负 Margin 定位的，本来就会伸出卡片边界。
            // 不裁的话：预览里会糊到弹窗外，导出时也会被别的容器二次合成成毛边。
            Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, Width, Height) },
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = p.Top, Offset = 0 },
                    new GradientStop { Color = p.Bottom, Offset = 1 },
                },
            },
        };

        // 背景装饰：右上角一大一小两个半透明圆，纯几何，不需要图片资源
        root.Children.Add(new Ellipse
        {
            Width = 620,
            Height = 620,
            Fill = new SolidColorBrush(C(0x18, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -220, -180, 0),
        });
        root.Children.Add(new Ellipse
        {
            Width = 320,
            Height = 320,
            Fill = new SolidColorBrush(C(0x10, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(-120, 0, 0, -80),
        });

        var body = new Grid
        {
            Padding = new Thickness(84, 78, 84, 64),
            RowSpacing = 28,
        };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                      // 头部
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 主体
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                      // 底部

        body.Children.Add(BuildHeader(p, logo));

        var main = layout switch
        {
            1 => BuildBigNumber(p, stats),
            2 => BuildReceipt(p, stats),
            _ => BuildScoreCard(p, stats),
        };
        Grid.SetRow(main, 1);
        body.Children.Add(main);

        var footer = BuildFooter(p, stats);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        root.Children.Add(body);
        return root;
    }

    // ------------------------------------------------------------------ 头部

    private static FrameworkElement BuildHeader(Palette p, BitmapImage? logo)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        if (logo != null)
        {
            brand.Children.Add(new Border
            {
                Width = 64,
                Height = 64,
                CornerRadius = new CornerRadius(16),
                Background = new SolidColorBrush(C(0x22, 0xFF, 0xFF, 0xFF)),
                Child = new Image { Source = logo, Stretch = Stretch.UniformToFill },
            });
        }
        var name = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock
        {
            Text = "iMag",
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
        });
        name.Children.Add(new TextBlock
        {
            Text = L.T("RecommendCard.Text.db854de3", "iOS 设备管理工具"),
            FontSize = 18,
            Foreground = new SolidColorBrush(C(0xB4, 0xFF, 0xFF, 0xFF)),
        });
        brand.Children.Add(name);
        row.Children.Add(brand);

        var tag = new Border
        {
            Background = new SolidColorBrush(p.Chip),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(18, 7, 18, 7),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = L.T("RecommendCard.Text.c5ecc5b2", "使用记录"),
                FontSize = 18,
                Foreground = new SolidColorBrush(C(0xE6, 0xFF, 0xFF, 0xFF)),
            },
        };
        Grid.SetColumn(tag, 1);
        row.Children.Add(tag);

        return row;
    }

    // ------------------------------------------------------------------ 三种版式

    /// <summary>版式一：四格成绩单。</summary>
    private static FrameworkElement BuildScoreCard(Palette p, RecommendStats s)
    {
        var stack = new StackPanel { Spacing = 26, VerticalAlignment = VerticalAlignment.Center };

        stack.Children.Add(new TextBlock
        {
            Text = L.T("RecommendCard.Text.0a116df4", "我在这台电脑上"),
            FontSize = 26,
            Foreground = new SolidColorBrush(C(0xB4, 0xFF, 0xFF, 0xFF)),
        });
        stack.Children.Add(new TextBlock
        {
            Text = s.Connects > 0
                ? L.F("RecommendCard.F.70da42f0", "连接了 {0} 次 iOS 设备", "", s.Connects)
                : "连接过 iOS 设备",
            FontSize = 62,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Colors.White),
        });

        var grid = new Grid { ColumnSpacing = 18, RowSpacing = 18, Margin = new Thickness(0, 18, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        AddStat(grid, 0, 0, p, "等级", "Lv." + s.Level);
        AddStat(grid, 1, 0, p, "经验", s.Exp + " EXP");
        AddStat(grid, 0, 1, p, "管理设备", s.Devices + " 台");
        AddStat(grid, 1, 1, p, "全站排名", s.Rank > 0 ? "第 " + s.Rank + " 名" : "未上榜");

        stack.Children.Add(grid);
        return stack;
    }

    private static void AddStat(Grid grid, int col, int row, Palette p, string label, string value)
    {
        var box = new Border
        {
            Background = new SolidColorBrush(C(0x1E, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(22),
            Padding = new Thickness(26, 22, 26, 24),
        };
        var inner = new StackPanel { Spacing = 6 };
        inner.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 18,
            Foreground = new SolidColorBrush(C(0x9E, 0xFF, 0xFF, 0xFF)),
        });
        inner.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 40,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
        });
        box.Child = inner;

        Grid.SetColumn(box, col);
        Grid.SetRow(box, row);
        grid.Children.Add(box);
    }

    /// <summary>版式二：一个巨大数字当主角。</summary>
    private static FrameworkElement BuildBigNumber(Palette p, RecommendStats s)
    {
        var stack = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        stack.Children.Add(new TextBlock
        {
            Text = Math.Max(s.Connects, 0).ToString(),
            FontSize = 260,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Colors.White),
            LineHeight = 260,
        });
        stack.Children.Add(new TextBlock
        {
            Text = L.T("RecommendCard.Text.4fab15f9", "次设备连接"),
            FontSize = 40,
            Foreground = new SolidColorBrush(C(0xC8, 0xFF, 0xFF, 0xFF)),
        });

        var line = new Border
        {
            Height = 3,
            Width = 120,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(p.Accent),
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 26, 0, 26),
        };
        stack.Children.Add(line);

        stack.Children.Add(new TextBlock
        {
            Text = L.F("RecommendCard.F.492a59c0", "等级 Lv.{0}　｜　{1} 台设备　｜　全站第 {2} 名", "", s.Level, s.Devices, Math.Max(s.Rank, 1)),
            FontSize = 26,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(C(0xD2, 0xFF, 0xFF, 0xFF)),
        });

        return stack;
    }

    /// <summary>版式三：小票样式，用等宽字体逐行列出。</summary>
    private static FrameworkElement BuildReceipt(Palette p, RecommendStats s)
    {
        var paper = new Border
        {
            Background = new SolidColorBrush(C(0xF2, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(26),
            Padding = new Thickness(46, 40, 46, 40),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var inner = new StackPanel { Spacing = 16 };

        inner.Children.Add(new TextBlock
        {
            Text = L.T("RecommendCard.Text.cc5e6128", "iMAG 使用记录"),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(C(255, 0x1A, 0x1A, 0x1E)),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        inner.Children.Add(new TextBlock
        {
            Text = "--------------------------------",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 18,
            Foreground = new SolidColorBrush(C(255, 0xA0, 0xA0, 0xA8)),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        foreach (var (k, v) in new (string, string)[]
                 {
                     ("设备连接", Math.Max(s.Connects, 0) + " 次"),
                     ("管理设备", s.Devices + " 台"),
                     ("当前等级", "Lv." + s.Level),
                     ("累计经验", s.Exp + " EXP"),
                     ("全站排名", s.Rank > 0 ? "第 " + s.Rank + " 名" : "未上榜"),
                     ("已加入", Math.Max(s.JoinedDays, 1) + " 天"),
                 })
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = k,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 22,
                Foreground = new SolidColorBrush(C(255, 0x55, 0x55, 0x5E)),
            });
            var val = new TextBlock
            {
                Text = v,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(C(255, 0x1A, 0x1A, 0x1E)),
            };
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            inner.Children.Add(row);
        }

        inner.Children.Add(new TextBlock
        {
            Text = "------------------------------",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 18,
            Foreground = new SolidColorBrush(C(255, 0xA0, 0xA0, 0xA8)),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        var receiptTag = new TextBlock
        {
            Text = s.Nickname.Length > 0 ? s.Nickname : "iMag 用户",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 20,
            Foreground = new SolidColorBrush(C(255, 0x55, 0x55, 0x5E)),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        inner.Children.Add(receiptTag);

        paper.Child = inner;
        return paper;
    }

    // ------------------------------------------------------------------ 底部

    private static FrameworkElement BuildFooter(Palette p, RecommendStats s)
    {
        var grid = new Grid { ColumnSpacing = 24 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var words = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock
        {
            Text = L.T("RecommendCard.Text.b12c9e52", "iPhone 连上 Windows 就能用"),
            FontSize = 30,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Colors.White),
        });
        words.Children.Add(new TextBlock
        {
            Text = L.T("RecommendCard.Text.88b19887", "设备信息 / 验机报告 / 应用管理 / 数据管理"),
            FontSize = 20,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(C(0xB4, 0xFF, 0xFF, 0xFF)),
        });
        grid.Children.Add(words);

        var qr = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(12),
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, 172),
        };
        Grid.SetColumn(qr, 1);
        grid.Children.Add(qr);

        return grid;
    }

    private static Color C(byte a, byte r, byte g, byte b) => ColorHelper.FromArgb(a, r, g, b);
    private static Color C(int r, int g, int b) => ColorHelper.FromArgb(255, (byte)r, (byte)g, (byte)b);
}

/// <summary>推荐图上的数字。缺登录态时用本机兜底值。</summary>
public sealed class RecommendStats
{
    public int Connects { get; init; }
    public int Devices { get; init; }
    public int Level { get; init; }
    public int Exp { get; init; }
    public int Rank { get; init; }
    public int JoinedDays { get; init; }
    public string Nickname { get; init; } = "";
}
