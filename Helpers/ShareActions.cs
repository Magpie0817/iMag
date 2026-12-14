using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 云验机分享的公共动作：分享链接、分享图预览、自动复制到剪贴板、保存 PNG。
///
/// 云验机页和账号主页的「云验机」列表都要用同一套，逻辑放这里，
/// 免得两处各写一份、行为不一致（比如一处复制了链接、另一处只复制了码）。
/// </summary>
public static class ShareActions
{
    /// <summary>分享链接协议前缀。浏览器 / 运行对话框里输入可直接拉起 iMag。</summary>
    public const string LinkScheme = "imag://check?code=";

    public static string LinkFor(string code) => LinkScheme + (code ?? "").Trim().ToUpperInvariant();

    /// <summary>把 imag:// 分享链接写进剪贴板。</summary>
    public static bool CopyLink(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        try
        {
            var dp = new DataPackage();
            dp.SetText(LinkFor(code));
            Clipboard.SetContent(dp);
            Clipboard.Flush();
            return true;
        }
        catch (Exception ex)
        {
            App.Log("复制分享链接失败（忽略）: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 把 PNG 写进剪贴板（可直接粘到聊天窗口）。
    /// 必须 Flush：剪贴板默认只持引用，进程一退出图就没了。
    ///
    /// ★ 两个坑：
    ///   ① 不能用 <c>AsStreamForWrite()</c> 包一层再 using —— 那个包装器释放时会把底层
    ///      InMemoryRandomAccessStream 一起关掉，剪贴板取图时就是 ObjectDisposedException
    ///      （日志里的「复制分享图失败: Cannot access a disposed object.」）。
    ///      改用 DataWriter + DetachStream()。
    ///   ② 剪贴板是**按需读取**的：Flush 之后系统仍可能回头来找这个流，
    ///      所以流不能马上被回收。用一个静态字段按住最近一次的那个流。
    /// </summary>
    public static async Task<bool> CopyImageAsync(byte[] png)
    {
        if (png == null || png.Length == 0) return false;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(png);
                    await writer.StoreAsync();
                    await writer.FlushAsync();
                    writer.DetachStream();   // 断开后释放 writer 不会连带关闭 stream
                }
                stream.Seek(0);

                var dp = new DataPackage();
                dp.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
                Clipboard.SetContent(dp);
                Clipboard.Flush();

                _clipboardStreams.Add(stream);
                while (_clipboardStreams.Count > 4) _clipboardStreams.RemoveAt(0);   // 保活，见上面的 ②
                _lastPackage = dp;
                return true;
            }
            catch (Exception ex)
            {
                // 0x800401D0：剪贴板正被别的程序占用。等一拍重试一次，别让用户以为图坏了。
                if (attempt == 0)
                {
                    App.Log("复制分享图第一次失败，重试: " + ex.Message);
                    await Task.Delay(180);
                    continue;
                }
                App.Log("复制分享图失败（忽略）: " + ex.Message);
                return false;
            }
        }
        return false;
    }

    // 剪贴板内容是按需读取的，流被 GC 掉就只剩一个空壳。按住最近几份。
    private static readonly List<InMemoryRandomAccessStream> _clipboardStreams = new();
    private static DataPackage? _lastPackage;

    /// <summary>
    /// 生成并展示分享图。图片生成后**自动进剪贴板**，弹窗里再给「换一张 / 保存图片」。
    ///
    /// 每次打开换一套视觉方案（极简白 / 午夜霓虹 / 渐变海报 / 小票 / 蓝图 / 杂志），
    /// 「换一张」在六套之间轮转 —— 同一份报告也能发出六种完全不同的图。
    /// </summary>
    /// <param name="root">用于 ContentDialog 的 XamlRoot（null 时用主窗口根内容）。</param>
    /// <param name="onStatus">状态文案回调（页面上那一行小字）。</param>
    public static async Task ShowAsync(XamlRoot? root, string code, long expiresAt,
                                       string? productType, string deviceName,
                                       Action<string>? onStatus = null)
    {
        code = (code ?? "").Trim().ToUpperInvariant();
        if (code.Length != 6)
        {
            onStatus?.Invoke("分享码不完整，无法生成分享图。");
            return;
        }

        try
        {
            onStatus?.Invoke("正在生成分享图…");

            var image = await LoadDeviceImageAsync(productType, deviceName);
            var logo = await ShareCard.LoadLogoAsync();

            // 每打开一次就前进一格：连续给同一台设备出图，也不会两张一样
            int variant = _variantCursor++ % ShareCard.VariantCount;

            var card = ShareCard.Build(code, expiresAt, deviceName, image, logo, variant);

            // ★ 预览尺寸必须是死值：Viewbox 的高度由宽度决定，宽度一旦再受别的约束影响
            //   （滚动条占位、对话框自适应宽度），两者就会互相追着改；高度又刚好卡在
            //   MaxHeight 阈值上时，布局会反复重排到 XAML 放弃并抛 LayoutCycleException
            //   （0x802B0014）。这里把尺寸一次算死，不受任何外部约束影响。
            var dialogRoot = root ?? App.MainWindow?.Content?.XamlRoot;
            double previewMaxH = SharePreview.AvailableHeight(dialogRoot, 420, 300);
            var preview = SharePreview.Create(card, ShareCard.Width, ShareCard.Height, 300, previewMaxH);

            var againBtn = new Button
            {
                Content = L.T("ShareActions.Content.1a2e6d92", "换一张"),
                Padding = new Thickness(16, 5, 16, 5),
            };
            var copyBtn = new Button
            {
                Content = L.T("ShareActions.Content.046cd006", "复制图片"),
                Padding = new Thickness(16, 5, 16, 5),
            };
            var saveBtn = new Button
            {
                Content = L.T("ShareActions.Content.cba80828", "保存图片"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Padding = new Thickness(16, 5, 16, 5),
            };

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            buttons.Children.Add(saveBtn);
            buttons.Children.Add(copyBtn);
            buttons.Children.Add(againBtn);

            var hint = new TextBlock
            {
                Text = L.T("ShareActions.Text.e9de42cb", "正在生成图片…"),
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush", new SolidColorBrush(Colors.Gray)),
            };

            var styleTag = new TextBlock
            {
                Text = ShareCard.VariantName(variant),
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                Foreground = ThemeBrush("TextFillColorTertiaryBrush", new SolidColorBrush(Colors.Gray)),
            };

            var content = new StackPanel { Spacing = 10 };
            // 预览尺寸已经是确定的像素值（见 SharePreview），本来就放得下，
            // 不再套 ScrollViewer：嵌套滚动条 + 自适应高宽的元素是布局循环的经典组合，
            // 能省就省。窗口特别矮时上面的 AvailableHeight 已经把预览压小了。
            content.Children.Add(preview);
            content.Children.Add(styleTag);
            content.Children.Add(buttons);
            content.Children.Add(hint);

            var dialog = new AppDialogContent
            {
                RequestedTheme = ThemeHelper.DialogTheme(),
                Title = L.T("ShareActions.Title.15a30cb5", "分享图"),
                Content = content,
                CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
                XamlRoot = dialogRoot,
            };

            byte[]? png = null;
            bool rendering = false;

            // 截图要等卡片真的进树、排好版（Loaded 就是这一刻）。
            // 生成完立刻复制：用户点「分享图」的动作本身就是「要发给别人」。
            async Task ShootAsync(bool quiet)
            {
                if (rendering) return;
                rendering = true;
                try
                {
                    if (!quiet) hint.Text = "正在生成图片…";
                    // ★ 另建一份卡片来截图：预览里那张被 Viewbox 缩到 300 宽，
                    //   直接拍它只能得到 300px 的光栅再放大，图必然是糊的（见 CardCapture）。
                    png = await CardCapture.RenderAsync(
                        ShareCard.Build(code, expiresAt, deviceName, image, logo, variant),
                        ShareCard.Width, ShareCard.Height);
                    bool copied = await CopyImageAsync(png);
                    hint.Text = copied
                        ? "已生成并复制到剪贴板，可直接粘贴。"
                        : "图片已生成，可点「保存图片」。";
                    onStatus?.Invoke(copied ? "分享图已复制到剪贴板。" : "分享图已生成，可手动保存。");
                }
                catch (Exception ex)
                {
                    App.Log("分享图渲染失败: " + ex.Message);
                    hint.Text = "图片生成失败，请点「换一张」重试。";
                    onStatus?.Invoke("生成分享图失败，请稍后重试。");
                }
                finally { rendering = false; }
            }

            preview.Loaded += async (_, _) =>
            {
                if (png != null || rendering) return;
                // 弹窗的进场动画（0→1 淡入 + 1.05→1）还没跑完时截图，
                // 画面可能是半透明的。等它结束再拍。
                await Task.Delay(260);
                await ShootAsync(quiet: false);
            };

            againBtn.Click += async (_, _) =>
            {
                if (rendering) return;
                againBtn.IsEnabled = false;
                try
                {
                    variant = (variant + 1) % ShareCard.VariantCount;
                    var next = ShareCard.Build(code, expiresAt, deviceName, image, logo, variant);
                    card = next;
                    png = null;
                    preview.Child = next;
                    styleTag.Text = ShareCard.VariantName(variant);
                    hint.Text = "正在生成图片…";

                    // 换了子元素要等它重新排版，否则截到的是空图
                    await Task.Delay(180);
                    await ShootAsync(quiet: false);
                }
                catch (Exception ex)
                {
                    App.Log("分享图换一张失败: " + ex.Message);
                    hint.Text = "换一张失败，请稍后重试。";
                }
                finally { againBtn.IsEnabled = true; }
            };

            copyBtn.Click += async (_, _) =>
            {
                try
                {
                    if (png == null) { await ShootAsync(quiet: true); return; }
                    bool ok = await CopyImageAsync(png);
                    hint.Text = ok ? "已复制到剪贴板，可直接粘贴。" : "复制失败，请改用保存图片。";
                }
                catch (Exception ex)
                {
                    App.Log("复制分享图失败: " + ex.Message);
                    hint.Text = "复制失败，请改用保存图片。";
                }
            };

            saveBtn.Click += async (_, _) =>
            {
                try
                {
                    if (png == null) await ShootAsync(quiet: true);
                    if (png != null && await SavePngAsync(png, "iMag-验机报告-" + code))
                    {
                        hint.Text = "分享图已保存。";
                        dialog.Hide();
                    }
                }
                catch (Exception ex)
                {
                    App.Log("分享图保存失败: " + ex.Message);
                    hint.Text = "保存失败，请稍后重试。";
                }
            };

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("生成分享图失败: " + ex.Message);
            onStatus?.Invoke("生成分享图失败，请稍后重试。");
        }
    }

    // 分享图版式游标：跨弹窗累加，每次打开都换一套
    private static int _variantCursor;

    /// <summary>系统另存为对话框写 PNG，返回是否真的写了一个文件（取消返回 false）。</summary>
    public static async Task<bool> SavePngAsync(byte[] png, string suggestedName)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });

        if (App.MainWindow != null)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }

        var file = await picker.PickSaveFileAsync();
        if (file == null) return false;

        using var stream = await file.OpenStreamForWriteAsync();
        stream.SetLength(0);
        await stream.WriteAsync(png, 0, png.Length);
        await stream.FlushAsync();
        return true;
    }

    /// <summary>
    /// 取设备渲染图。
    ///
    /// 顺序：
    ///   ① 有 ProductType 就直接取（最准）；
    ///   ② 没有 ProductType（早期上传的云验机报告只有机型名）→ 用市场名反查 ProductType，
    ///      这样「iPad Pro 11 英寸 (第 4 代)」拿到的是它自己的图，而不是统一一张 iPad 10；
    ///   ③ 该机型在 CDN 上没有图（appledb 未收录老机型）→ 退到同系列的代表机型；
    ///   ④ 都没有 → 返回 null，卡片画中性机身轮廓。
    /// </summary>
    public static async Task<BitmapImage?> LoadDeviceImageAsync(string? productType, string? deviceName)
    {
        string? url = DeviceImageMap.UrlFor(productType);

        if (string.IsNullOrEmpty(url))
        {
            string? resolved = DeviceModelMap.ResolveProductType(deviceName);
            if (string.IsNullOrEmpty(resolved) || string.Equals(resolved, productType, StringComparison.OrdinalIgnoreCase))
                resolved = DeviceModelMap.ResolveProductType(productType);

            if (!string.IsNullOrEmpty(resolved))
                url = DeviceImageMap.UrlFor(resolved);
        }

        if (!string.IsNullOrEmpty(url))
        {
            var own = await ShareCard.LoadRemoteAsync(url!);
            if (own != null) return own;
        }

        string? family = FamilyImageUrl(deviceName, productType);
        if (!string.IsNullOrEmpty(family) && !string.Equals(family, url, StringComparison.OrdinalIgnoreCase))
            return await ShareCard.LoadRemoteAsync(family!);

        return null;
    }

    /// <summary>
    /// 同系列代表机型（只在「这台机型的图取不到」时才用）。
    /// 按名字里的系列与代数挑，尽量贴近用户手上的那台。
    /// </summary>
    private static string? FamilyImageUrl(string? deviceName, string? productType)
    {
        // 封禁态同样不发起图片请求，和 DeviceImageMap 的口径保持一致
        if (!OnlineGate.Allowed) return null;

        string hint = ((deviceName ?? "") + " " + (productType ?? "")).ToLowerInvariant();
        int gen = Generation(hint);

        string Id(string productTypeId) =>
            DeviceImageMap.UrlFor(productTypeId) ?? "";

        if (hint.Contains("ipod"))
        {
            return Id(gen >= 7 ? "iPod9,1" : gen >= 6 ? "iPod7,1" : gen >= 5 ? "iPod5,1" : "iPod4,1");
        }

        if (hint.Contains("ipad"))
        {
            // iPad mini
            if (hint.Contains("mini"))
            {
                if (hint.Contains("a20")) return Id("iPad19,1");
                if (hint.Contains("a17")) return Id("iPad16,1");
                return Id(gen switch
                {
                    >= 6 => "iPad14,1",
                    5 => "iPad11,1",
                    4 => "iPad5,1",
                    3 => "iPad4,7",
                    2 => "iPad4,4",
                    _ => "iPad2,5",
                });
            }

            // iPad Air
            if (hint.Contains("air"))
            {
                if (hint.Contains("m3")) return hint.Contains("13") ? Id("iPad15,5") : Id("iPad15,3");
                if (hint.Contains("m2")) return hint.Contains("13") ? Id("iPad14,10") : Id("iPad14,8");
                return Id(gen switch
                {
                    >= 5 => "iPad13,16",
                    4 => "iPad13,1",
                    3 => "iPad11,3",
                    2 => "iPad5,3",
                    _ => "iPad4,1",
                });
            }

            // iPad Pro：按屏幕尺寸分，12.9 / 13 与 11 是两条完全不同的模具
            if (hint.Contains("pro"))
            {
                bool big = hint.Contains("12.9") || hint.Contains("13");
                if (hint.Contains("m5")) return big ? Id("iPad17,3") : Id("iPad17,1");
                if (hint.Contains("m4")) return big ? Id("iPad16,5") : Id("iPad16,3");
                if (big)
                {
                    return Id(gen switch
                    {
                        >= 6 => "iPad14,5",
                        5 => "iPad13,8",
                        4 => "iPad8,11",
                        3 => "iPad8,5",
                        2 => "iPad7,1",
                        _ => "iPad6,7",
                    });
                }
                return Id(gen switch
                {
                    >= 4 => "iPad14,3",
                    3 => "iPad13,4",
                    2 => "iPad8,9",
                    _ => "iPad8,1",
                });
            }

            // 数字系列
            if (hint.Contains("a16")) return Id("iPad15,7");
            return Id(gen switch
            {
                >= 10 => "iPad13,18",
                9 => "iPad12,1",
                8 => "iPad11,6",
                7 => "iPad7,11",
                6 => "iPad7,5",
                5 => "iPad6,11",
                4 => "iPad3,4",
                _ => "iPad3,1",
            });
        }

        if (hint.Contains("iphone") || hint.Contains("ios"))
        {
            // 初代 – 4s 在 appledb 上没有渲染图（实测 404）。
            // 这里必须返回 null（让卡片画中性轮廓），不能塞一张 14 Pro —— 那是错误的机型。
            if (hint.Contains("iphone1,") || hint.Contains("iphone2,") ||
                hint.Contains("iphone3,") || hint.Contains("iphone4,") ||
                hint.Contains("iphone (初代)") || hint.Contains("iphone 3g") ||
                hint.Contains("iphone 3gs") || hint.Contains("iphone 4"))
                return null;

            // iPhone 5 与 5s 外观相同，借用 5s 的图
            if (hint.Contains("iphone5,1") || hint.Contains("iphone5,2") || hint.Contains("iphone 5"))
                return Id("iPhone6,1");

            return Id("iPhone15,3");   // iPhone 14 Pro 深紫
        }
        return null;
    }

    /// <summary>从「第 N 代」里抠出代数；没有就返回 0。</summary>
    private static int Generation(string hint)
    {
        int at = hint.IndexOf("第", StringComparison.Ordinal);
        if (at >= 0)
        {
            int i = at + 1;
            while (i < hint.Length && hint[i] == ' ') i++;
            int start = i;
            while (i < hint.Length && char.IsDigit(hint[i])) i++;
            if (i > start && int.TryParse(hint.AsSpan(start, i - start), out int g)) return g;
        }
        return 0;
    }

    private static Brush ThemeBrush(string key, Brush fallback)
    {
        try { return (Brush)Application.Current.Resources[key]; }
        catch { return fallback; }
    }
}
