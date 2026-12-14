using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 越狱「查看详情」弹层：把检测命中的每一条证据都列出来。
///
/// 信息网格只有一格宽，塞不下 5 个以上的名字，所以那里只显示「已越狱（Sileo、Zebra、Cydia、TrollStore 等）」，
/// 完整清单（含 Bundle ID / 可读路径）放到这里。
/// 全部用代码构建，不新增 XAML 资源，两个页面（设备信息 / 设备详情）共用。
/// </summary>
public static class JailbreakDetailsDialog
{
    /// <summary>图标槽：拿到真实应用图标后就地替换掉字形占位。</summary>
    private sealed class IconSlot
    {
        public string? BundleId { get; init; }
        public ContentControl Host { get; init; } = null!;
    }

    public static async Task ShowAsync(XamlRoot? root, JailbreakResult? result, string? udid = null)
    {
        if (root == null || result == null) return;

        var panel = new StackPanel { Spacing = 10 };
        var slots = new List<IconSlot>();

        if (result.Detected)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.F("JailbreakDetailsDialog.F.2c566c62", "共 {0} 项", "", result.Items.Count),
                FontSize = 12,
                Opacity = 0.72,
            });
        }
        else
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.T("JailbreakDetailsDialog.Text.9ce95664", "本次没有命中任何越狱特征。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.72,
            });
        }

        foreach (var item in result.Items)
            panel.Children.Add(BuildRow(item, slots));

        var dialog = new AppDialogContent
        {
            Title = L.T("JailbreakDetailsDialog.Title.159d3938", "越狱证据"),
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
            },
            CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };

        // 弹窗先出来，图标在后台逐个补：sbservices 一次只能要一张，
        // 放在显示之前取会让对话框白等几百毫秒。
        if (!string.IsNullOrEmpty(udid) && slots.Count > 0)
            dialog.Opened += (s, args) => { _ = FillIconsAsync(slots, udid!); };

        try { await dialog.ShowAsync(); }
        catch (Exception ex) { App.Log("显示越狱证据失败（忽略）: " + ex.Message); }
    }

    /// <summary>按 Bundle ID 取设备上的真实图标，取不到就保留字形。</summary>
    private static async Task FillIconsAsync(IReadOnlyList<IconSlot> slots, string udid)
    {
        foreach (var slot in slots)
        {
            if (string.IsNullOrEmpty(slot.BundleId)) continue;

            byte[]? bytes = null;
            try { bytes = await Task.Run(() => AppIconService.Shared.GetIcon(udid, slot.BundleId)); }
            catch (Exception ex) { App.Log($"越狱证据取图标失败（{slot.BundleId}）: {ex.Message}"); }
            if (bytes == null || bytes.Length == 0) continue;

            try
            {
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);

                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);
                slot.Host.Content = new Image { Source = bmp, Stretch = Stretch.Uniform };
            }
            catch (Exception ex)
            {
                App.Log($"越狱证据图标解码失败（{slot.BundleId}）: {ex.Message}");
            }
        }
    }

    private static UIElement BuildRow(JailbreakEvidence item, List<IconSlot> slots)
    {
        var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // App 类证据先用字形占位，拿到设备图标后换成真图；路径类证据没有图标，一直用字形
        var host = new ContentControl
        {
            Width = 32,
            Height = 32,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = new FontIcon
            {
                Glyph = GlyphFor(item.Kind),
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = AccentBrush(),
            },
        };
        Grid.SetColumn(host, 0);
        slots.Add(new IconSlot { BundleId = item.BundleId, Host = host });

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = item.Name,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(item.Detail) ? item.KindText : $"{item.KindText} ｜ {item.Detail}",
            FontSize = 11,
            Opacity = 0.68,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,   // 方便用户复制 Bundle ID 去查
        });
        Grid.SetColumn(text, 1);

        row.Children.Add(host);
        row.Children.Add(text);
        return row;
    }

    private static Brush AccentBrush()
    {
        try { return (Brush)Application.Current.Resources["AppAccentBrush"]; }
        catch { return new SolidColorBrush(Microsoft.UI.Colors.Gray); }
    }

    private static string GlyphFor(JailbreakEvidenceKind kind) => kind switch
    {
        JailbreakEvidenceKind.Store => "\uE719",        // Shop
        JailbreakEvidenceKind.TrollStore => "\uE896",   // Download
        JailbreakEvidenceKind.Bootstrap => "\uE7B8",    // Package
        JailbreakEvidenceKind.Patcher => "\uE90F",      // Repair
        JailbreakEvidenceKind.JailbreakApp => "\uE7BA", // Warning
        _ => "\uE8B7",                                  // Folder
    };
}
