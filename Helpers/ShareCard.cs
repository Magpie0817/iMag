using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 云验机的分享卡片：固定 1080×1620，专为微信 / 聊天窗口里「保存后直接发」设计。
///
/// 「每一张都可以不一样」靠六套完全不同的视觉方案（不只是换颜色，版式也不同）：
///   ① 极简白   —— 白底、留白、信息分层，最稳的一张
///   ② 午夜霓虹 —— 近黑底 + 青色描边，适合发到群里
///   ③ 渐变海报 —— 蓝紫渐变 + 超大标题，像电影海报
///   ④ 小票     —— 米色纸 + 等宽字体，把参数打成一张小票
///   ⑤ 蓝图     —— 深蓝网格 + 标注线，工程图纸的感觉
///   ⑥ 杂志     —— 珊瑚色大色块 + 超大刊名，封面化
///
/// 所有颜色写死，不跟随深浅主题 —— 图片发出去以后在任何聊天窗口里都是同一张。
/// </summary>
public static class ShareCard
{
    public const int Width = 1080;
    public const int Height = 1620;

    // ---------------------------------------------------------------- 配色 / 版式表

    private sealed record Style(
        string Name,
        Color BgTop, Color BgBottom,
        Color Ink, Color Muted,
        Color Panel, Color Line,
        Color Accent, Color AccentInk,
        int Layout);

    private static readonly Style[] Styles =
    {
        // 0 极简白
        new("极简白",
            C(255, 0xFF, 0xFF, 0xFF), C(255, 0xF7, 0xF7, 0xF9),
            C(255, 0x11, 0x11, 0x13), C(255, 0x6B, 0x6B, 0x72),
            C(255, 0xF3, 0xF3, 0xF5), C(255, 0xE5, 0xE5, 0xEA),
            C(255, 0x11, 0x11, 0x13), C(255, 0xFF, 0xFF, 0xFF), 0),

        // 1 午夜霓虹
        new("午夜霓虹",
            C(255, 0x05, 0x06, 0x0F), C(255, 0x12, 0x16, 0x2A),
            C(255, 0xFF, 0xFF, 0xFF), C(255, 0x9A, 0xA4, 0xC8),
            C(0x14, 0xFF, 0xFF, 0xFF), C(0x3A, 0x7C, 0xE8, 0xFF),
            C(255, 0x38, 0xE8, 0xD0), C(255, 0x02, 0x12, 0x18), 1),

        // 2 渐变海报
        new("渐变海报",
            C(255, 0x1B, 0x14, 0x4B), C(255, 0xC2, 0x2D, 0x6E),
            C(255, 0xFF, 0xFF, 0xFF), C(0xC8, 0xFF, 0xFF, 0xFF),
            C(0x22, 0xFF, 0xFF, 0xFF), C(0x44, 0xFF, 0xFF, 0xFF),
            C(255, 0xFF, 0xD1, 0x66), C(255, 0x2A, 0x14, 0x2E), 2),

        // 3 小票
        new("小票",
            C(255, 0xEC, 0xE7, 0xDD), C(255, 0xDF, 0xD8, 0xCA),
            C(255, 0x1A, 0x1A, 0x1E), C(255, 0x6E, 0x67, 0x5C),
            C(255, 0xFD, 0xFB, 0xF4), C(255, 0xD6, 0xCE, 0xBE),
            C(255, 0x1A, 0x1A, 0x1E), C(255, 0xFF, 0xFF, 0xFF), 3),

        // 4 蓝图
        new("蓝图",
            C(255, 0x07, 0x2A, 0x4A), C(255, 0x03, 0x18, 0x2E),
            C(255, 0xE8, 0xF4, 0xFF), C(255, 0x7E, 0xA8, 0xC8),
            C(0x10, 0x9F, 0xD8, 0xFF), C(0x44, 0x6F, 0xB6, 0xE8),
            C(255, 0x51, 0xD0, 0xFF), C(255, 0x02, 0x14, 0x24), 4),

        // 5 杂志
        new("杂志",
            C(255, 0xFF, 0xFF, 0xFF), C(255, 0xFB, 0xF7, 0xF2),
            C(255, 0x14, 0x14, 0x14), C(255, 0x70, 0x6A, 0x64),
            C(255, 0xF3, 0xEE, 0xE8), C(255, 0xE2, 0xDA, 0xD0),
            C(255, 0xFF, 0x5A, 0x3C), C(255, 0xFF, 0xFF, 0xFF), 5),
    };

    public static int VariantCount => Styles.Length;

    public static string VariantName(int variant) => Styles[Mod(variant)].Name;

    private static int Mod(int v) => ((v % Styles.Length) + Styles.Length) % Styles.Length;

    // ---------------------------------------------------------------- 入口

    /// <summary>组装卡片（默认第一套「极简白」，兼容旧调用）。</summary>
    public static FrameworkElement Build(string code, long expiresAt, string deviceName,
                                        BitmapImage? deviceImage, BitmapImage? logo)
        => Build(code, expiresAt, deviceName, deviceImage, logo, 0);

    /// <summary>按 variant 选一套视觉方案组装卡片（越界自动回绕）。</summary>
    public static FrameworkElement Build(string code, long expiresAt, string deviceName,
                                        BitmapImage? deviceImage, BitmapImage? logo, int variant)
    {
        var s = Styles[Mod(variant)];
        string expiry = expiresAt > 0
            ? "有效期至 " + DateTimeOffset.FromUnixTimeSeconds(expiresAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "分享码长期有效";

        var root = new Grid
        {
            Width = Width,
            Height = Height,
            Background = Gradient(s.BgTop, s.BgBottom, s.Layout),
        };

        FrameworkElement body = s.Layout switch
        {
            1 => Neon(s, code, expiry, deviceName, deviceImage, logo),
            2 => Poster(s, code, expiry, deviceName, deviceImage, logo),
            3 => Receipt(s, code, expiry, deviceName, deviceImage, logo),
            4 => Blueprint(s, code, expiry, deviceName, deviceImage, logo),
            5 => Magazine(s, code, expiry, deviceName, deviceImage, logo),
            _ => Minimal(s, code, expiry, deviceName, deviceImage, logo),
        };
        root.Children.Add(body);
        return root;
    }

    // ---------------------------------------------------------------- 0 极简白

    private static FrameworkElement Minimal(Style s, string code, string expiry,
                                            string deviceName, BitmapImage? img, BitmapImage? logo)
    {
        var root = new Grid { Padding = new Thickness(72, 60, 72, 52), RowSpacing = 22 };
        root.RowDefinitions.Add(Auto());
        root.RowDefinitions.Add(Auto());
        root.RowDefinitions.Add(Auto());
        root.RowDefinitions.Add(Star());
        root.RowDefinitions.Add(Auto());

        root.Children.Add(Brand(s, logo, "iMag", "iOS 设备管理工具", 66, 34, 19));

        var words = new StackPanel { Spacing = 8 };
        words.Children.Add(Text("打开 iMag 输入分享码", 44, s.Ink, FontWeights.SemiBold));
        words.Children.Add(Text("查看这台设备的完整验机报告", 26, s.Muted));
        Grid.SetRow(words, 1);
        root.Children.Add(words);

        var codeBox = new Border
        {
            Background = Solid(s.Panel),
            CornerRadius = new CornerRadius(22),
            Padding = new Thickness(36, 14, 36, 20),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var codeStack = new StackPanel { Spacing = 2 };
        codeStack.Children.Add(CodeText(code, 82, s.Ink, 150));
        codeStack.Children.Add(Text(expiry, 22, s.Muted));
        codeBox.Child = codeStack;
        Grid.SetRow(codeBox, 2);
        root.Children.Add(codeBox);

        var stage = new Grid { VerticalAlignment = VerticalAlignment.Center, RowSpacing = 10 };
        stage.RowDefinitions.Add(Star());
        stage.RowDefinitions.Add(Auto());
        stage.Children.Add(Device(img, 420, 470, s, withPanel: true, tablet: IsTablet(deviceName)));
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var nameText = Text(deviceName, 30, s.Ink, FontWeights.SemiBold);
            nameText.HorizontalAlignment = HorizontalAlignment.Center;
            nameText.TextAlignment = TextAlignment.Center;
            Grid.SetRow(nameText, 1);
            stage.Children.Add(nameText);
        }
        Grid.SetRow(stage, 3);
        root.Children.Add(stage);

        var qr = FooterQr(s, 216, "扫码下载 iMag", "Microsoft Store 搜索 iMag");
        Grid.SetRow(qr, 4);
        root.Children.Add(qr);
        return root;
    }

    // ---------------------------------------------------------------- 1 午夜霓虹

    private static FrameworkElement Neon(Style s, string code, string expiry,
                                         string deviceName, BitmapImage? img, BitmapImage? logo)
    {
        var outer = new Grid { Padding = new Thickness(46) };

        // 细描边外框
        outer.Children.Add(new Border
        {
            BorderBrush = Solid(s.Line),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(36),
        });

        var root = new Grid { Padding = new Thickness(56, 52, 56, 48), RowSpacing = 18 };
        root.RowDefinitions.Add(Auto());   // 品牌 + 标签
        root.RowDefinitions.Add(Auto());   // 分享码
        root.RowDefinitions.Add(Star());   // 设备
        root.RowDefinitions.Add(Auto());   // 底部

        var head = new Grid();
        head.ColumnDefinitions.Add(AutoCol());
        head.ColumnDefinitions.Add(StarCol());
        head.Children.Add(Brand(s, logo, "iMag", "iOS 设备管理工具", 60, 32, 18));
        var tag = new Border
        {
            Background = Solid(s.Accent),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(20, 8, 20, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = Text("验机报告", 20, s.AccentInk, FontWeights.SemiBold),
        };
        Grid.SetColumn(tag, 1);
        head.Children.Add(tag);
        root.Children.Add(head);

        var codeStack = new StackPanel { Spacing = 4 };
        codeStack.Children.Add(CodeText(code, 132, s.Accent, 220));
        codeStack.Children.Add(Text(expiry, 22, s.Muted));
        Grid.SetRow(codeStack, 1);
        root.Children.Add(codeStack);

        // 设备 + 背后的光晕
        var stage = new Grid { VerticalAlignment = VerticalAlignment.Center };
        stage.Children.Add(new Ellipse
        {
            Width = 620,
            Height = 620,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop { Color = C(0x3A, 0x38, 0xE8, 0xD0), Offset = 0 },
                    new GradientStop { Color = C(0x00, 0x38, 0xE8, 0xD0), Offset = 1 },
                },
            },
        });
        var stack = new StackPanel { Spacing = 14, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Device(img, 400, 470, s, withPanel: false, tablet: IsTablet(deviceName)));
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var t = Text(deviceName, 34, s.Ink, FontWeights.SemiBold);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.TextAlignment = TextAlignment.Center;
            stack.Children.Add(t);
        }
        stage.Children.Add(stack);
        Grid.SetRow(stage, 2);
        root.Children.Add(stage);

        var foot = new Grid();
        foot.ColumnDefinitions.Add(StarCol());
        foot.ColumnDefinitions.Add(AutoCol());

        var left = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Text("打开 iMag 输入上方分享码", 28, s.Ink, FontWeights.SemiBold));
        left.Children.Add(Text("看完整验机报告：序列号 / 电池 / 部件 / 激活锁", 20, s.Muted));
        left.Children.Add(Text("扫码下载 iMag", 20, s.Accent));
        foot.Children.Add(left);

        var qr = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(12),
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, 188),
        };
        Grid.SetColumn(qr, 1);
        foot.Children.Add(qr);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        outer.Children.Add(root);
        return outer;
    }

    // ---------------------------------------------------------------- 2 渐变海报

    private static FrameworkElement Poster(Style s, string code, string expiry,
                                           string deviceName, BitmapImage? img, BitmapImage? logo)
    {
        var root = new Grid { Padding = new Thickness(72, 64, 72, 56), RowSpacing = 8 };
        root.RowDefinitions.Add(Auto());   // 顶部品牌行
        root.RowDefinitions.Add(Auto());   // 大标题
        root.RowDefinitions.Add(Star());   // 设备
        root.RowDefinitions.Add(Auto());   // 码 + 二维码

        var head = new Grid();
        head.ColumnDefinitions.Add(AutoCol());
        head.ColumnDefinitions.Add(StarCol());
        head.Children.Add(Brand(s, logo, "iMag", "", 56, 30, 0));
        var year = Text(DateTime.Now.ToString("yyyy.MM.dd"), 20, s.Muted);
        year.HorizontalAlignment = HorizontalAlignment.Right;
        year.VerticalAlignment = VerticalAlignment.Center;
        year.FontFamily = Mono;
        year.CharacterSpacing = 60;
        Grid.SetColumn(year, 1);
        head.Children.Add(year);
        root.Children.Add(head);

        var title = new StackPanel { Spacing = 2, Margin = new Thickness(0, 8, 0, 0) };
        title.Children.Add(Text("验机报告", 132, s.Ink, FontWeights.Bold));
        var sub = Text("DEVICE INSPECTION", 26, s.Muted);
        sub.FontFamily = Mono;
        sub.CharacterSpacing = 220;
        title.Children.Add(sub);
        Grid.SetRow(title, 1);
        root.Children.Add(title);

        var stage = new Grid { VerticalAlignment = VerticalAlignment.Center };
        stage.Children.Add(new Ellipse
        {
            Width = 560,
            Height = 90,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 60),
            Fill = new SolidColorBrush(C(0x33, 0x00, 0x00, 0x00)),
        });
        var stack = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(Device(img, 420, 480, s, withPanel: false, tablet: IsTablet(deviceName)));
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var t = Text(deviceName, 36, s.Ink, FontWeights.SemiBold);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.TextAlignment = TextAlignment.Center;
            stack.Children.Add(t);
        }
        stage.Children.Add(stack);
        Grid.SetRow(stage, 2);
        root.Children.Add(stage);

        var foot = new Grid();
        foot.ColumnDefinitions.Add(StarCol());
        foot.ColumnDefinitions.Add(AutoCol());

        var left = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        left.Children.Add(Text("分享码", 20, s.Muted));
        left.Children.Add(CodeText(code, 96, s.Accent, 150));
        left.Children.Add(Text(expiry, 20, s.Muted));
        left.Children.Add(Text("扫码下载 iMag", 22, s.Ink));
        foot.Children.Add(left);

        var qr = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(14),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, 208),
        };
        Grid.SetColumn(qr, 1);
        foot.Children.Add(qr);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        return root;
    }

    // ---------------------------------------------------------------- 3 小票

    private static FrameworkElement Receipt(Style s, string code, string expiry,
                                            string deviceName, BitmapImage? img, BitmapImage? logo)
    {
        var root = new Grid { Padding = new Thickness(96, 84, 96, 84) };

        var paper = new Border
        {
            Background = Solid(s.Panel),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(58, 42, 58, 42),
        };

        var inner = new StackPanel { Spacing = 14 };

        // 顶部的「撕口」虚线
        inner.Children.Add(new Rectangle
        {
            Height = 2,
            Fill = Solid(s.Line),
            Margin = new Thickness(0, 0, 0, 6),
        });

        if (logo != null)
        {
            inner.Children.Add(new Image
            {
                Source = logo,
                Width = 62,
                Height = 62,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }

        inner.Children.Add(Center(Text("iMAG 验机报告", 34, s.Ink, FontWeights.Bold), Mono, 120));
        inner.Children.Add(Center(Text("· · · · · · · · · · · · · · · · · ·", 20, s.Muted), Mono, 0));

        if (!string.IsNullOrWhiteSpace(deviceName))
            inner.Children.Add(ReceiptRow(s, "设备", deviceName));
        inner.Children.Add(ReceiptRow(s, "分享码", code));
        inner.Children.Add(ReceiptRow(s, "有效期", expiry.Replace("有效期至 ", "").Replace("分享码", "")));

        inner.Children.Add(Center(Text("· · · · · · · · · · · · · · · · · ·", 20, s.Muted), Mono, 0));

        // 小票上的设备图：黑白剪影感，缩小放在中间
        var shot = Device(img, 320, 380, s, withPanel: false, tablet: IsTablet(deviceName));
        shot.Margin = new Thickness(0, 6, 0, 6);
        inner.Children.Add(shot);

        inner.Children.Add(Center(Text("打开 iMag 输入分享码查看完整报告", 22, s.Ink), null, 0));
        inner.Children.Add(Center(Text("扫码下载 iMag ｜ Microsoft Store", 20, s.Muted), null, 0));

        var qr = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = Solid(s.Line),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, 172),
        };
        inner.Children.Add(qr);
        inner.Children.Add(new Rectangle
        {
            Height = 2,
            Fill = Solid(s.Line),
            Margin = new Thickness(0, 10, 0, 0),
        });

        paper.Child = inner;
        root.Children.Add(paper);
        return root;
    }

    /// <summary>小票里的「标签 —— 值」行。</summary>
    private static FrameworkElement ReceiptRow(Style s, string label, string value)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        row.ColumnDefinitions.Add(StarCol());

        var l = Text(label, 24, s.Muted);
        l.FontFamily = Mono;
        row.Children.Add(l);

        var v = Text(value, 24, s.Ink, FontWeights.SemiBold);
        v.FontFamily = Mono;
        v.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(v, 1);
        row.Children.Add(v);
        return row;
    }

    // ---------------------------------------------------------------- 4 蓝图

    private static FrameworkElement Blueprint(Style s, string code, string expiry,
                                              string deviceName, BitmapImage? img, BitmapImage? logo)
    {
        var root = new Grid { Padding = new Thickness(64, 56, 64, 52) };

        // 网格底纹
        var grid = new Grid();
        for (int x = 0; x <= Width; x += 60)
        {
            grid.Children.Add(new Rectangle
            {
                Width = 1,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(x, 0, 0, 0),
                Fill = new SolidColorBrush(C(0x12, 0x7F, 0xC4, 0xFF)),
            });
        }
        for (int y = 0; y <= Height; y += 60)
        {
            grid.Children.Add(new Rectangle
            {
                Height = 1,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, y, 0, 0),
                Fill = new SolidColorBrush(C(0x12, 0x7F, 0xC4, 0xFF)),
            });
        }
        root.Children.Add(grid);

        var body = new Grid { RowSpacing = 16 };
        body.RowDefinitions.Add(Auto());   // 顶部
        body.RowDefinitions.Add(Auto());   // 标题
        body.RowDefinitions.Add(Star());   // 设备
        body.RowDefinitions.Add(Auto());   // 底部

        var head = new Grid();
        head.ColumnDefinitions.Add(AutoCol());
        head.ColumnDefinitions.Add(StarCol());
        head.Children.Add(Brand(s, logo, "iMag", "DEVICE INSPECTION", 54, 28, 16));
        var rev = Text("REV 1.0", 18, s.Muted);
        rev.FontFamily = Mono;
        rev.HorizontalAlignment = HorizontalAlignment.Right;
        rev.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rev, 1);
        head.Children.Add(rev);
        body.Children.Add(head);

        var label = Text("MODEL / " + (string.IsNullOrWhiteSpace(deviceName) ? "UNKNOWN" : deviceName.ToUpperInvariant()),
                         24, s.Accent);
        label.FontFamily = Mono;
        label.CharacterSpacing = 40;
        label.TextWrapping = TextWrapping.Wrap;
        Grid.SetRow(label, 1);
        body.Children.Add(label);

        // 设备 + 四个角标
        var stage = new Grid { VerticalAlignment = VerticalAlignment.Center };
        stage.Children.Add(Device(img, 380, 452, s, withPanel: false, tablet: IsTablet(deviceName)));

        foreach (var (h, v, m) in new (HorizontalAlignment, VerticalAlignment, Thickness)[]
                 {
                     (HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(-46, 20, 0, 0)),
                     (HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(0, 20, -46, 0)),
                     (HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(-46, 0, 0, 20)),
                     (HorizontalAlignment.Right, VerticalAlignment.Bottom, new Thickness(0, 0, -46, 20)),
                 })
        {
            stage.Children.Add(new Border
            {
                Width = 40,
                Height = 40,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Margin = m,
                BorderBrush = Solid(s.Accent),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(4),
            });
        }
        Grid.SetRow(stage, 2);
        body.Children.Add(stage);

        var foot = new Grid();
        foot.ColumnDefinitions.Add(StarCol());
        foot.ColumnDefinitions.Add(AutoCol());

        var left = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
        left.Children.Add(Text("SHARE CODE", 18, s.Muted));
        left.Children.Add(CodeText(code, 88, s.Accent, 160));
        left.Children.Add(Text(expiry, 20, s.Muted));
        left.Children.Add(Text("扫码下载 iMag", 22, s.Ink));
        foot.Children.Add(left);

        var qr = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, 192),
        };
        Grid.SetColumn(qr, 1);
        foot.Children.Add(qr);
        Grid.SetRow(foot, 3);
        body.Children.Add(foot);

        root.Children.Add(body);
        return root;
    }

    // ---------------------------------------------------------------- 5 杂志

    private static FrameworkElement Magazine(Style s, string code, string expiry,
                                             string deviceName, BitmapImage? img, BitmapImage? logo)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(640) });
        root.RowDefinitions.Add(Star());

        // 上半：珊瑚色块 + 超大刊名
        var block = new Grid { Background = Solid(s.Accent), Padding = new Thickness(62, 56, 62, 56) };
        var top = new Grid();
        top.RowDefinitions.Add(Auto());
        top.RowDefinitions.Add(Star());
        top.Children.Add(Brand(s, logo, "iMag", "iOS 设备管理工具", 56, 28, 16, onAccent: true));

        var title = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Bottom };
        title.Children.Add(Text("验机", 150, s.AccentInk, FontWeights.Bold));
        title.Children.Add(Text("报告", 150, s.AccentInk, FontWeights.Bold));
        var issue = Text("DEVICE REPORT ｜ " + DateTime.Now.ToString("yyyy.MM"), 20, C(0xCC, 0xFF, 0xFF, 0xFF));
        issue.FontFamily = Mono;
        issue.CharacterSpacing = 80;
        title.Children.Add(issue);
        Grid.SetRow(title, 1);
        top.Children.Add(title);

        block.Children.Add(top);
        root.Children.Add(block);

        // 下半：设备骑在色块分界线上
        var lower = new Grid { Padding = new Thickness(62, 0, 62, 52), RowSpacing = 12 };
        lower.RowDefinitions.Add(Star());
        lower.RowDefinitions.Add(Auto());

        var stage = new Grid { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -210, 0, 0) };
        stage.Children.Add(new Border
        {
            Background = new SolidColorBrush(Colors.White),
            CornerRadius = new CornerRadius(48),
            Padding = new Thickness(34, 28, 34, 28),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = Device(img, 320, 400, s, withPanel: false, tablet: IsTablet(deviceName)),
        });
        var nameBlock = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Bottom };
        nameBlock.Children.Add(Text("本机型号", 20, s.Muted));
        nameBlock.Children.Add(Text(string.IsNullOrWhiteSpace(deviceName) ? "iOS 设备" : deviceName,
                                    40, s.Ink, FontWeights.SemiBold));
        stage.Children.Add(nameBlock);
        Grid.SetRow(stage, 0);
        lower.Children.Add(stage);

        var foot = new Grid();
        foot.ColumnDefinitions.Add(StarCol());
        foot.ColumnDefinitions.Add(AutoCol());
        var left = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Bottom };
        left.Children.Add(Text("打开 iMag 输入分享码", 26, s.Muted));
        left.Children.Add(CodeText(code, 96, s.Ink, 160));
        left.Children.Add(Text(expiry, 20, s.Muted));
        foot.Children.Add(left);

        var qr = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = Solid(s.Line),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(12),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, 176),
        };
        Grid.SetColumn(qr, 1);
        foot.Children.Add(qr);

        Grid.SetRow(foot, 1);
        lower.Children.Add(foot);

        Grid.SetRow(lower, 1);
        root.Children.Add(lower);
        return root;
    }

    // ---------------------------------------------------------------- 公共零件

    private static readonly FontFamily Mono = new("Consolas");

    private static FrameworkElement Brand(Style s, BitmapImage? logo, string name, string tagline,
                                          double logoSize, double nameSize, double taglineSize,
                                          bool onAccent = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        if (logo != null)
        {
            row.Children.Add(new Border
            {
                Width = logoSize,
                Height = logoSize,
                CornerRadius = new CornerRadius(logoSize * 0.26),
                Child = new Image { Source = logo, Stretch = Stretch.UniformToFill },
            });
        }

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Text(name, nameSize, onAccent ? s.AccentInk : s.Ink, FontWeights.SemiBold));
        if (!string.IsNullOrEmpty(tagline) && taglineSize > 0)
        {
            text.Children.Add(Text(tagline, taglineSize,
                onAccent ? C(0xD0, 0xFF, 0xFF, 0xFF) : s.Muted));
        }
        row.Children.Add(text);
        return row;
    }

    private static FrameworkElement FooterQr(Style s, double size, string title, string sub)
    {
        var footer = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
        footer.Children.Add(new Border
        {
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = Solid(s.Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = QrVisual.Create(AppEnvironment.StoreWebUrl, size),
        });
        footer.Children.Add(Center(Text(title, 28, s.Ink, FontWeights.SemiBold), null, 0));
        footer.Children.Add(Center(Text(sub, 22, s.Muted), null, 0));
        return footer;
    }

    /// <summary>
    /// 设备渲染图；没有图时画一个中性机身轮廓。
    /// withPanel=true 时给一层浅色圆角底，避免白底上的机器边缘糊在一起。
    /// </summary>
    private static FrameworkElement Device(BitmapImage? img, double maxW, double maxH, Style s, bool withPanel,
                                          bool tablet = false)
    {
        if (img != null)
        {
            var picture = new Image
            {
                Source = img,
                Stretch = Stretch.Uniform,
                MaxWidth = maxW,
                MaxHeight = maxH,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (!withPanel) return picture;

            return new Border
            {
                Background = Solid(s.Panel),
                CornerRadius = new CornerRadius(40),
                Padding = new Thickness(30, 24, 30, 24),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = picture,
            };
        }

        // 机身轮廓：手机是「听筒条 + 细长机身」，平板是「宽屏比例 + 顶部摄像头点」。
        // iPad 用手机轮廓画出来是一台怪模怪样的长条，所以按机型名分开画。
        if (tablet)
        {
            double tw = Math.Min(maxW, maxH / 1.4);
            double th = tw * 1.4;
            var shell = new Border
            {
                Width = tw,
                Height = th,
                CornerRadius = new CornerRadius(tw * 0.06),
                BorderBrush = Solid(s.Line),
                BorderThickness = new Thickness(4),
                Background = withPanel ? new SolidColorBrush(Colors.White) : null,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Border
                {
                    Width = tw * 0.06,
                    Height = tw * 0.06,
                    CornerRadius = new CornerRadius(tw * 0.03),
                    Margin = new Thickness(0, tw * 0.022, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Background = Solid(s.Line),
                },
            };
            return shell;
        }

        // 手机轮廓：圆角矩形 + 顶部听筒条
        double w = Math.Min(maxW, maxH * 0.49);
        double h = Math.Min(maxH, maxW * 1.9);
        return new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(w * 0.13),
            BorderBrush = Solid(s.Line),
            BorderThickness = new Thickness(3),
            Background = withPanel ? new SolidColorBrush(Colors.White) : null,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border
            {
                Width = w * 0.24,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 14, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = Solid(s.Line),
            },
        };
    }

    private static TextBlock Text(string text, double size, Color color, Windows.UI.Text.FontWeight? weight = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = new SolidColorBrush(color),
            TextWrapping = TextWrapping.Wrap,
        };
        if (weight != null) tb.FontWeight = weight.Value;
        return tb;
    }

    private static TextBlock CodeText(string code, double size, Color color, int spacing)
    {
        var tb = Text(code, size, color, FontWeights.Bold);
        tb.FontFamily = Mono;
        tb.CharacterSpacing = spacing;
        return tb;
    }

    private static TextBlock Center(TextBlock tb, FontFamily? mono, int spacing)
    {
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        tb.TextAlignment = TextAlignment.Center;
        if (mono != null) tb.FontFamily = mono;
        tb.CharacterSpacing = spacing;
        return tb;
    }

    private static RowDefinition Auto() => new() { Height = GridLength.Auto };
    private static RowDefinition Star() => new() { Height = new GridLength(1, GridUnitType.Star) };
    private static ColumnDefinition AutoCol() => new() { Width = GridLength.Auto };
    private static ColumnDefinition StarCol() => new() { Width = new GridLength(1, GridUnitType.Star) };

    private static SolidColorBrush Solid(Color c) => new(c);

    /// <summary>机型名 / ProductType 看起来是平板（取不到设备图时用来选轮廓形状）。</summary>
    private static bool IsTablet(string? deviceName)
        => !string.IsNullOrEmpty(deviceName)
           && deviceName!.Contains("ipad", StringComparison.OrdinalIgnoreCase);

    private static LinearGradientBrush Gradient(Color top, Color bottom, int layout)
    {
        // 版式 2（海报）用对角渐变，其余用竖向渐变
        bool diagonal = layout == 2;
        return new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = diagonal ? new Windows.Foundation.Point(1, 1) : new Windows.Foundation.Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = top, Offset = 0 },
                new GradientStop { Color = bottom, Offset = 1 },
            },
        };
    }

    private static Color C(byte a, byte r, byte g, byte b) => ColorHelper.FromArgb(a, r, g, b);
    private static Color C(int r, int g, int b) => ColorHelper.FromArgb(255, (byte)r, (byte)g, (byte)b);

    // ---------------------------------------------------------------- 渲染

    /// <summary>把卡片渲染成 PNG 字节。</summary>
    public static Task<byte[]> RenderPngAsync(FrameworkElement card)
        => RenderPngAsync(card, Width, Height);

    /// <summary>
    /// 把任意尺寸的卡片渲染成 PNG 字节（推荐图与分享图共用这套渲染）。
    ///
    /// ★ 调用前卡片**必须已经显示在界面上**（放进弹窗预览里即可）：
    ///   RenderTargetBitmap 只认可视树里的元素，对游离元素（或祖先被 Collapsed 的元素）
    ///   直接抛 ArgumentException 0x80070057 "Value does not fall within the expected range"。
    /// </summary>
    public static async Task<byte[]> RenderPngAsync(FrameworkElement card, int width, int height)
    {
        await WaitRenderableAsync(card);

        var rtb = new RenderTargetBitmap();

        try
        {
            // 不传尺寸：按元素的**自然像素尺寸**（含 DPI 缩放）渲染，再由下面的
            // BitmapTransform 缩到设计尺寸。这样源始终是 1:1 的原始像素，最清晰。
            //
            // ★ 之前传的是 (width, height)。那个重载名义上是「缩放目标」，但在不同
            //   DPI 下行为并不一致 —— 真机上截出来是「卡片只占左上 846×1249、周围一圈黑」，
            //   而输出的 PNG 偏偏又是 1080×1500，正好对得上「按请求尺寸裁了一块」。
            await rtb.RenderAsync(card);
        }
        catch (ArgumentException)
        {
            // 极少数情况下无参重载也被拒，退回指定尺寸
            await rtb.RenderAsync(card, width, height);
        }

        // ★ 捕获出来的位图常常比卡片本身大（实测 1080×1500 的卡片落在约 1377×1798 的
        //   缓冲里，卡片实排仍是 1080×1500），多出来的部分是透明的。这里不能直接缩到
        //   设计尺寸 —— 那样卡片会被一起缩掉，四周留一圈黑边，边长还被拉伸（100% 不可能
        //   非等比，是因为把「缓冲」当成了「卡片」）。先在像素层面把内容框裁出来，
        //   再缩放，黑边与形变一起消失。判据是 alpha：卡片背景永远不透明，卡片外永远是 0。

        // ★ 实际像素尺寸以 PixelWidth/PixelHeight 为准：高 DPI 下 RenderAsync 会按
        //   缩放比例放大（150% 时请求 1080 得到的是 1620），按请求值编码会写进错误尺寸。
        int pw = (int)rtb.PixelWidth, ph = (int)rtb.PixelHeight;
        if (pw <= 0 || ph <= 0) throw new InvalidOperationException("渲染尺寸无效");

        var pixels = await rtb.GetPixelsAsync();
        byte[] data = new byte[pixels.Length];
        using (var reader = DataReader.FromBuffer(pixels))
        {
            reader.ReadBytes(data);
        }
        if (data.Length < (long)pw * ph * 4) throw new InvalidOperationException("渲染结果不完整");

        // 裁掉卡片外的透明区域（见上面的说明）。日志里同时记「捕获尺寸」与「内容尺寸」，
        // 下次再出现黑边/形变，直接看这一行就知道是缓冲大了还是卡片排小了。
        int capW = pw, capH = ph;
        if (TryCropToContent(data, capW, capH, out int cx, out int cy, out int cw, out int ch))
        {
            data = CropBgra(data, capW, capH, cx, cy, cw, ch);
            pw = cw;
            ph = ch;
            App.Log($"图片渲染：捕获 {capW}×{capH}，内容 {cw}×{ch} @({cx},{cy})，输出 {width}×{height}");
        }

        var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                             (uint)pw, (uint)ph, 96, 96, data);

        // 再缩回卡片的设计尺寸：输出必须是 1080×1620，与屏幕缩放无关
        if (pw != width || ph != height)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)width;
            encoder.BitmapTransform.ScaledHeight = (uint)height;
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync();

        stream.Seek(0);
        using var read = stream.AsStreamForRead();
        using var ms = new System.IO.MemoryStream();
        await read.CopyToAsync(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// 找出位图里真正画了东西的范围（alpha &gt; 8）。
    ///
    /// 存在意义只有一个：<c>RenderTargetBitmap.RenderAsync(element)</c> 在元素位于窗口之外
    /// （卡片是送到屏幕外渲染的）时，给出的缓冲比元素本身大，元素画在中间某处、四周透明。
    /// 直接把这块缓冲缩到设计尺寸，得到的就是「卡片变小 + 一圈黑边 + 轻微拉伸」。
    ///
    /// 只有「确实有冗余」且「内容仍占 30% 以上」才裁，避免把卡片边缘误当空白裁掉一块。
    /// </summary>
    private static bool TryCropToContent(byte[] bgra, int w, int h,
                                         out int x0, out int y0, out int cw, out int ch)
    {
        x0 = 0; y0 = 0; cw = w; ch = h;
        if (w <= 2 || h <= 2) return false;

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            for (int x = 0; x < w; x++, row += 4)
            {
                // 卡片外的像素是「未绘制」：alpha=0（Bgra8 预乘后 rgb 也是 0）。
                // 同时按 rgb 判一次，是因为 PNG 编码器有时会把 alpha 通道丢掉，
                // 那些像素到了像素缓冲里就是纯黑 —— 两种形态都当背景。
                if (bgra[row + 3] <= 8) continue;
                if (bgra[row] + bgra[row + 1] + bgra[row + 2] <= 12) continue;

                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (maxX < minX || maxY < minY) return false;             // 整张全透明
        int w2 = maxX - minX + 1, h2 = maxY - minY + 1;
        if (w2 == w && h2 == h) return false;                      // 没有冗余，不必裁
        if (w2 < w * 0.3 || h2 < h * 0.3) return false;            // 裁完只剩一小块，判定异常

        x0 = minX; y0 = minY; cw = w2; ch = h2;
        return true;
    }

    /// <summary>把 BGRA8 缓冲里的指定矩形拷出来。</summary>
    private static byte[] CropBgra(byte[] src, int w, int h, int x0, int y0, int cw, int ch)
    {
        var dst = new byte[(long)cw * ch * 4];
        int rowBytes = cw * 4;
        for (int y = 0; y < ch; y++)
        {
            int sy = y + y0;
            if (sy < 0 || sy >= h) continue;
            System.Buffer.BlockCopy(src, (sy * w + x0) * 4, dst, y * rowBytes, rowBytes);
        }
        return dst;
    }

    /// <summary>
    /// 等卡片真的进树并排好版。ActualWidth 还是 0 时截图会得到一张空白图，
    /// 而 XamlRoot 为 null 时连截图都调不了。
    /// </summary>
    private static async Task WaitRenderableAsync(FrameworkElement card)
    {
        for (int i = 0; i < 20; i++)
        {
            if (card.XamlRoot != null && card.ActualWidth > 1 && card.ActualHeight > 1) return;
            try { card.UpdateLayout(); } catch { }
            await Task.Delay(16);
        }

        if (card.XamlRoot == null)
            throw new InvalidOperationException("卡片还没有显示在界面上，无法生成图片");
    }

    /// <summary>
    /// 预加载应用图标。不能直接把 UriSource 塞给 Image 就截图 —— 解码是异步的，
    /// RenderTargetBitmap 很可能在图标就位之前就把画面拍下来了（分享图上留一块空白）。
    /// </summary>
    public static async Task<BitmapImage?> LoadLogoAsync()
    {
        if (_logo != null) return _logo;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(
                new Uri("ms-appx:///Assets/Square150x150Logo.scale-200.png"));
            using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.Read);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            _logo = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            App.Log("分享图：应用图标加载失败（留空）: " + ex.Message);
            return null;
        }
    }

    private static BitmapImage? _logo;

    /// <summary>
    /// 取设备渲染图；失败返回 null，卡片会退回机身轮廓，不会留一块空白。
    /// 下载 / 缓存 / 重试都在 <see cref="DeviceImageLoader"/> 里（引导页共用同一套）。
    /// </summary>
    public static Task<BitmapImage?> LoadRemoteAsync(string url) => DeviceImageLoader.GetAsync(url);
}
