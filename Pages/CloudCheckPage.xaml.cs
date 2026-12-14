using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 云验机工具，进入后只有两个入口：「上传云验机」与「查看验机」。
///
/// 上传：设备主页信息卡上的字段 + 验机报告 + 最多 8 张图片，生成 6 位查看码，
/// 上传成功后整个页面切换成一页专属的提取码视图。
/// 查看：输入 6 位码，渲染那台设备的完整信息、报告与图片。
///
/// 只上传稳定字段：电压 / 电流 / 功率 / 剩余电量这类读数随充放电实时变化，传上去第二天就对不上。
/// 上传的是完整值（序列号 / IMEI 不打码）；图片保持原始尺寸，只限制单张 2 MB。
/// 登录状态下上传的记录会挂到账号下，账号主页「云验机」里可改可见期或删除。
/// </summary>
public sealed partial class CloudCheckPage : Page, IMultiTaskHosted
{
    private const int MaxImages = 8;
    private const long MaxImageBytes = 2 * 1024 * 1024;      // 单张 2 MB

    // 超过 2 MB 时按原分辨率重编码 JPEG，质量从高到低试，取第一个落进 2 MB 的
    private static readonly double[] JpegQualities = { 0.92, 0.86, 0.80, 0.72, 0.64, 0.55, 0.45 };

    private readonly List<StoredImage> _images = new();
    private IDeviceService _service = new LibiMobileDeviceService();
    private string? _udid;
    private DeviceDetails? _details;
    private List<InfoField> _fields = new();
    private bool _atHome = true;

    private string _shareCode = "";
    private long _shareExpiresAt;
    /// <summary>分享图用的机型标识：本机上传时用当前设备，查看别人报告时用报告里的产品类型。</summary>
    private string _shareProductType = "";
    private string _shareDeviceName = "";

    /// <summary>
    /// imag:// 链接带进来的查看码。由主窗口在导航前写入，OnNavigatedTo 消费一次即清空
    /// —— 否则用户从这一页返回再进来，会又被自动查一次。
    /// </summary>
    public static string? PendingCode;

    public bool IsMultiTaskHosted { get; set; }

    /// <summary>本机准备上传的一张图：原始（或重编码后）字节 + MIME + 缩略图。</summary>
    private sealed class StoredImage
    {
        public byte[] Bytes { get; init; } = Array.Empty<byte>();
        public string Mime { get; init; } = "image/jpeg";
        public BitmapImage? Thumb { get; init; }
    }

    public CloudCheckPage()
    {
        this.InitializeComponent();
        TtlCombo.SelectedIndex = 1;   // 默认 7 天
        Helpers.OfflineOverlay.Attach(this);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string ?? App.SelectedDeviceUdid;

        // 分享链接进来：直接打报告，不经过首页
        var pending = PendingCode;
        PendingCode = null;
        if (pending is { Length: 6 })
        {
            ShowView(pending);
            _ = LoadDeviceAsync();
            return;
        }

        ShowHome();
        _ = LoadDeviceAsync();
    }

    // ---------------------------------------------------------------- 视图

    private void ShowHome()
    {
        _atHome = true;
        HomePane.Visibility = Visibility.Visible;
        UploadPane.Visibility = Visibility.Collapsed;
        ViewPane.Visibility = Visibility.Collapsed;
        CodePane.Visibility = Visibility.Collapsed;
    }

    private void ShowUpload()
    {
        _atHome = false;
        HomePane.Visibility = Visibility.Collapsed;
        UploadPane.Visibility = Visibility.Visible;
        ViewPane.Visibility = Visibility.Collapsed;
        CodePane.Visibility = Visibility.Collapsed;
        ApplyLoginState();
    }

    /// <summary>
    /// 上传要登录，查看不用。没登录时把说明条打出来、按钮改成「登录后上传」，
    /// 而不是等用户填完 TTL、选完图、点了上传才被服务器打回。
    /// </summary>
    private void ApplyLoginState()
    {
        bool signedIn = HasCredential();
        LoginTip.IsOpen = !signedIn;
        UploadBtn.Content = signedIn ? "上传并生成查看码" : "登录后上传";
    }

    /// <summary>
    /// 有没有可用的登录凭证。
    /// 不能只看 IsSignedIn：冷启动直接进这个页面时，账号档案还没拉回来，
    /// 但本地令牌是有效的 —— 那样会把已经登录的人挡在门外。
    /// </summary>
    private static bool HasCredential()
    {
        if (AccountService.Instance.IsSignedIn) return true;
        try
        {
            return !string.IsNullOrEmpty(AccountService.Instance.GetAccessToken(AccountProvider.Passport));
        }
        catch { return false; }
    }

    private void GoLogin_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.OpenAccount();
    }

    private void ShowView(string? code = null)
    {
        _atHome = false;
        HomePane.Visibility = Visibility.Collapsed;
        UploadPane.Visibility = Visibility.Collapsed;
        ViewPane.Visibility = Visibility.Visible;
        CodePane.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrEmpty(code)) CodeInput.Text = code;

        if (!string.IsNullOrEmpty(code) && code.Length == 6) _ = QueryAsync(code);
    }

    private void ShowCode(string code, long expiresAt, int imageCount, int selected, int rejected, string rejectWhy)
    {
        _atHome = false;
        HomePane.Visibility = Visibility.Collapsed;
        UploadPane.Visibility = Visibility.Collapsed;
        ViewPane.Visibility = Visibility.Collapsed;
        CodePane.Visibility = Visibility.Visible;

        CodeText.Text = code;
        _shareCode = code;
        _shareExpiresAt = expiresAt;
        // 分享图中间要放这台设备的渲染图：用本机刚读到的机型，读不到时按机型名兜底
        _shareProductType = _details?.ProductType ?? _shareProductType;
        _shareDeviceName = _details?.MarketingName ?? _details?.DeviceName ?? _shareDeviceName;
        ExpireText.Text = expiresAt > 0
            ? "有效期至 " + DateTimeOffset.FromUnixTimeSeconds(expiresAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "";
        CodeHint.Text = imageCount > 0
            ? L.F("CloudCheck.F.b1654c45", "已上传 {0} 张图片。", "", imageCount)
            : "未附加图片。";

        // 本机选了 N 张、服务端只收下 M 张：当面说清楚，别让对方看到报告时才发现少图
        int missed = Math.Max(rejected, selected - imageCount);
        if (missed > 0)
        {
            string why = rejectWhy.Length > 0 ? "（" + rejectWhy + "）" : "";
            CodeHint.Text = L.F("CloudCheck.F.384f8834", "{0} 张图片已保存，{1} 张未保存{2}；可调整后重新上传。", "", imageCount, missed, why);
        }
        StatusText.Text = "";
    }

    private void UploadEntry_Click(object sender, RoutedEventArgs e)
    {
        ShowUpload();
        if (!string.IsNullOrEmpty(_udid) && _details == null) _ = LoadDeviceAsync();
    }

    private void ViewEntry_Click(object sender, RoutedEventArgs e) => ShowView();

    private void ViewThisCode_Click(object sender, RoutedEventArgs e)
    {
        string code = (CodeText.Text ?? "").Trim().ToUpperInvariant();
        if (code.Length != 6) return;
        ShowView(code);
    }

    // ---------------------------------------------------------------- 设备

    private async Task LoadDeviceAsync()
    {
        if (string.IsNullOrEmpty(_udid))
        {
            SubTitle.Text = "未连接设备";
            ReportHint.Text = "请先连接一台 iOS 设备。";
            return;
        }

        SubTitle.Text = "正在读取设备…";
        try
        {
            var d = await Task.Run(() => _service.GetDeviceDetails(_udid!));
            if (d == null)
            {
                SubTitle.Text = "读取设备失败";
                ReportHint.Text = "读取设备信息失败，请确认已信任此电脑。";
                return;
            }

            _details = d;
            SubTitle.Text = d.DeviceName ?? d.MarketingName ?? "";
            FillDeviceInfo(d);

            int count = VerificationPage.BuildItems(d, null, maskSensitive: false).Count;
            ReportHint.Text = L.F("CloudCheck.F.88e63b9f", "将上传设备信息 {0} 项与验机数据 {1} 项（均为完整值，不打码）。", "", _fields.Count, count);
            UploadBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            App.Log("云验机：读取设备失败: " + ex.Message);
            SubTitle.Text = "读取设备失败";
            ReportHint.Text = "读取设备信息失败，请稍后重试。";
        }
    }

    /// <summary>两列铺满：字段总数的一半放左列，其余放右列，与设备主页信息卡同一份顺序。</summary>
    private void FillDeviceInfo(DeviceDetails d)
    {
        _fields = DeviceFieldList.BuildHome(d);

        // 越狱检测在「设备」页跑，工具页只读缓存。没有结论时写「未检测」，
        // 不能把主页的中间态「检测中…」传上去 —— 那是个永远不会变化的假值。
        foreach (var f in _fields)
            if (f.Label == "越狱状态" && f.Value == "检测中…") f.Value = "未检测";

        // 主页上的基带信息是异步比对出来的，这里只带版本号（有基带的机型才有）
        if (!string.IsNullOrWhiteSpace(d.BasebandVersion))
            _fields.Add(new InfoField("基带信息", d.BasebandVersion!));

        DeviceInfoGrid.Children.Clear();
        DeviceInfoGrid.ColumnDefinitions.Clear();
        DeviceInfoGrid.RowDefinitions.Clear();
        if (_fields.Count == 0) { DeviceFieldCount.Text = ""; return; }

        DeviceInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        DeviceInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int half = (_fields.Count + 1) / 2;
        int rows = Math.Max(half, _fields.Count - half);
        for (int i = 0; i < rows; i++)
            DeviceInfoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < _fields.Count; i++)
        {
            int col = i < half ? 0 : 1;
            int row = i < half ? i : i - half;
            var cell = BuildInfoCell(_fields[i].Label, _fields[i].Value);
            Grid.SetColumn(cell, col);
            Grid.SetRow(cell, row);
            DeviceInfoGrid.Children.Add(cell);
        }

        DeviceFieldCount.Text = L.F("CloudCheck.F.75a68a39", "{0} 项", "", _fields.Count);
    }

    private static Grid BuildInfoCell(string label, string? value)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var l = new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var v = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        Grid.SetColumn(v, 1);
        grid.Children.Add(l);
        grid.Children.Add(v);
        return grid;
    }

    // ---------------------------------------------------------------- 图片

    private async void AddImage_Click(object sender, RoutedEventArgs e)
    {
        if (_images.Count >= MaxImages) return;

        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".heic");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var files = await picker.PickMultipleFilesAsync();
            if (files == null) return;

            int tooLarge = 0, undecodable = 0, readFailed = 0, overLimit = 0;
            foreach (var file in files)
            {
                if (_images.Count >= MaxImages) { overLimit++; continue; }

                var (image, reject) = await PrepareImageAsync(file);
                if (image == null)
                {
                    switch (reject)
                    {
                        case ImageReject.TooLarge: tooLarge++; break;
                        case ImageReject.Undecodable: undecodable++; break;
                        default: readFailed++; break;
                    }
                    continue;
                }

                _images.Add(image);
                AddImageThumb(image);
            }
            UpdateImageCount();

            // 被挡下的要当面说清楚：少一张却不提示，用户会以为已经传上去了
            var notes = new List<string>();
            if (tooLarge > 0) notes.Add(L.F("CloudCheck.F.b63d54f1", "{0} 张超过 2 MB", "", tooLarge));
            if (undecodable > 0) notes.Add(L.F("CloudCheck.F.a5e77f27", "{0} 张无法解码", "", undecodable));
            if (readFailed > 0) notes.Add(L.F("CloudCheck.F.ba663c97", "{0} 张读取失败", "", readFailed));
            if (overLimit > 0) notes.Add(L.F("CloudCheck.F.0b5eb851", "超出 8 张上限的 {0} 张", "", overLimit));
            StatusText.Text = notes.Count == 0 ? "" : string.Join("，", notes) + "，未添加。";
        }
        catch (Exception ex)
        {
            App.Log("云验机：添加图片失败: " + ex.Message);
            StatusText.Text = "添加图片失败，请换一张试试。";
        }
    }

    private void AddImageThumb(StoredImage image)
    {
        var host = new Grid { Width = 96, Height = 96 };

        // 缩略图解码失败时不要留一个空框（看起来像图片丢了）：退成图片占位图标，
        // 上传本身照常进行（服务端只要原始字节）。
        FrameworkElement content = image.Thumb != null
            ? new Image { Source = image.Thumb, Stretch = Stretch.UniformToFill }
            : new FontIcon
            {
                Glyph = "\uE91B",
                FontSize = 22,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            Child = content
        };
        host.Children.Add(border);

        var remove = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
            Width = 22, Height = 22,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 4, 0),
            CornerRadius = new CornerRadius(11)
        };
        var captured = image;
        remove.Click += (_, _) =>
        {
            _images.Remove(captured);
            ImageStrip.Children.Remove(host);
            UpdateImageCount();
        };
        host.Children.Add(remove);
        ImageStrip.Children.Add(host);
    }

    private void ClearImage_Click(object sender, RoutedEventArgs e)
    {
        _images.Clear();
        ImageStrip.Children.Clear();
        UpdateImageCount();
    }

    private void UpdateImageCount() => ImageCount.Text = $"{_images.Count} / {MaxImages}";

    /// <summary>一张图没被收下的原因，用来在上传页如实告知，而不是默默少一张。</summary>
    private enum ImageReject { TooLarge, Undecodable, ReadFailed }

    /// <summary>
    /// 准备一张待上传的图片：**不做裁剪、不缩小尺寸**。
    /// 原图 ≤2 MB 且格式服务端可直收（JPEG/PNG/WebP）时按原始字节上传；
    /// 超过 2 MB（或 HEIC 等）则按原分辨率重编码 JPEG，只降质量。
    /// </summary>
    private static async Task<(StoredImage? Image, ImageReject? Reject)> PrepareImageAsync(StorageFile file)
    {
        try
        {
            string ext = (file.FileType ?? "").ToLowerInvariant();
            var props = await file.GetBasicPropertiesAsync();
            bool passThrough = ext is ".jpg" or ".jpeg" or ".png" or ".webp"
                               && props.Size > 0 && props.Size <= MaxImageBytes;

            byte[]? bytes = null;
            string mime = "image/jpeg";

            if (passThrough)
            {
                using var stream = await file.OpenStreamForReadAsync();
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                bytes = ms.ToArray();
                mime = ext switch
                {
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    _ => "image/jpeg"
                };
            }

            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxImageBytes)
            {
                bytes = await ReencodeJpegAsync(file);
                mime = "image/jpeg";
                if (bytes == null) return (null, ImageReject.Undecodable);
                if (bytes.Length > MaxImageBytes) return (null, ImageReject.TooLarge);
            }

            return (new StoredImage { Bytes = bytes, Mime = mime, Thumb = await MakeThumbAsync(bytes) }, null);
        }
        catch (Exception ex)
        {
            App.Log($"云验机：读取 {file.Name} 失败: {ex.Message}");
            return (null, ImageReject.ReadFailed);
        }
    }

    /// <summary>按原始分辨率重新编码 JPEG，质量从高到低试；返回最小的一次结果（可能仍超限）。</summary>
    private static async Task<byte[]?> ReencodeJpegAsync(StorageFile file)
    {
        try
        {
            using var input = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(input);

            // 竖拍照片带 EXIF 旋转，按 RespectExifOrientation 解码后尺寸是 Oriented*，
            // 用 PixelWidth 会把宽高弄反（编码出来的图会错乱）。
            uint w = decoder.OrientedPixelWidth, h = decoder.OrientedPixelHeight;
            if (w == 0 || h == 0) { w = decoder.PixelWidth; h = decoder.PixelHeight; }
            if (w == 0 || h == 0) return null;

            var pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            byte[] data = pixels.DetachPixelData();

            byte[]? smallest = null;
            foreach (double quality in JpegQualities)
            {
                using var output = new InMemoryRandomAccessStream();
                var options = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(quality, PropertyType.Single) }
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, options);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, w, h, 96, 96, data);
                await encoder.FlushAsync();

                output.Seek(0);
                using var net = output.AsStreamForRead();
                using var ms = new MemoryStream();
                await net.CopyToAsync(ms);
                var bytes = ms.ToArray();
                if (bytes.Length == 0) continue;
                if (bytes.Length <= MaxImageBytes) return bytes;
                if (smallest == null || bytes.Length < smallest.Length) smallest = bytes;
            }
            return smallest;
        }
        catch (Exception ex)
        {
            App.Log($"云验机：重编码 {file.Name} 失败: {ex.Message}");
            return null;
        }
    }

    private static Task<BitmapImage?> MakeThumbAsync(byte[] bytes) => DecodeBitmapAsync(bytes, 200);

    // ---------------------------------------------------------------- 时长

    private void Ttl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomTtlRow == null) return;
        CustomTtlRow.Visibility = TtlCombo.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
    }

    private int SelectedTtlSeconds()
    {
        int days = TtlCombo.SelectedIndex switch
        {
            0 => 1,
            1 => 7,
            2 => 14,
            3 => 30,
            _ => 0
        };
        if (days > 0) return days * 86400;

        double n = TtlNumber.Value;
        if (double.IsNaN(n) || n <= 0) n = 6;
        int seconds = TtlUnit.SelectedIndex == 1 ? (int)n * 86400 : (int)n * 3600;
        return Math.Clamp(seconds, 3600, 180 * 86400);
    }

    // ---------------------------------------------------------------- 上传

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        // 服务端 2026-11 起要求上传必须登录（查看不限制），这里先拦一道，
        // 不让用户选完图、传上去才看到 401
        if (!HasCredential())
        {
            ApplyLoginState();
            StatusText.Text = "上传需要登录账号。查看别人的报告不需要登录。";
            return;
        }

        if (_details == null) return;

        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            StatusText.Text = "尚未配置服务器地址，无法上传。";
            return;
        }

        UploadBtn.IsEnabled = false;
        UploadRing.IsActive = true;
        StatusText.Text = "正在上传…";
        try
        {
            var d = _details;
            var items = VerificationPage.BuildItems(d, null, maskSensitive: false)
                .Select(it => new
                {
                    label = it.Label,
                    read = it.ReadValue,
                    factory = it.FactoryValue,
                    result = it.Result
                })
                .ToList();

            // 设备主页信息卡上的字段（不含电压/电流/功率/剩余电量这类随充放电变化的读数）
            var fields = (_fields.Count > 0 ? _fields : DeviceFieldList.BuildHome(d))
                .Select(f => new { label = f.Label, value = f.Value })
                .ToList();

            var device = new
            {
                model = d.MarketingName ?? d.ProductType,
                productType = d.ProductType,
                color = d.DeviceColor,
                capacity = CapacityText.Format(d.TotalBytes),
                ios = d.ProductVersion,
                serial = d.SerialNumber,
                imei = d.Imei,
                region = d.Region,
                generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                detail = fields
            };

            var images = _images
                .Select(i => "data:" + i.Mime + ";base64," + Convert.ToBase64String(i.Bytes))
                .ToList();

            var payload = new
            {
                device,
                items,
                images,
                ttlSeconds = SelectedTtlSeconds(),
                token = AccountService.Instance.GetAccessToken(AccountProvider.Passport) ?? ""
            };

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

            ClientInfo.Apply(client);
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync(baseUrl + "/api/cloudcheck", content);
            var text = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
            {
                App.Log($"云验机上传失败：HTTP {(int)resp.StatusCode} {text}");
                StatusText.Text = "上传失败，请稍后重试。";
                return;
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            string code = root.TryGetProperty("code", out var c) ? (c.GetString() ?? "") : "";
            long expires = root.TryGetProperty("expiresAt", out var x) ? x.GetInt64() : 0;
            int uploaded = root.TryGetProperty("imageCount", out var n) ? n.GetInt32() : _images.Count;

            // 服务端挡下的图片如实带回来：单张超限 / 格式不收 / 超出张数
            int rejected = 0;
            string rejectWhy = "";
            if (root.TryGetProperty("imagesRejected", out var rej) && rej.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rej.EnumerateArray())
                {
                    rejected++;
                    if (rejectWhy.Length > 0) continue;
                    string reason = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("reason", out var rs)
                        ? (rs.GetString() ?? "")
                        : "";
                    rejectWhy = reason switch
                    {
                        "too_large" => "单张需小于 2 MB",
                        "total_too_large" => "图片合计过大",
                        "too_many" => "最多 8 张",
                        "unsupported" or "invalid" => "仅支持 JPG / PNG / WebP",
                        _ => "格式或大小不符合要求",
                    };
                }
            }

            if (code.Length != 6)
            {
                StatusText.Text = "上传失败，请稍后重试。";
                return;
            }

            CodeInput.Text = code;
            ShowCode(code, expires, uploaded, _images.Count, rejected, rejectWhy);
        }
        catch (Exception ex)
        {
            App.Log("云验机上传异常: " + ex.Message);
            StatusText.Text = "上传失败，请稍后重试。";
        }
        finally
        {
            UploadRing.IsActive = false;
            UploadBtn.IsEnabled = true;
        }
    }

    private void CopyCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(CodeText.Text ?? "");
            Clipboard.SetContent(dp);
            CodeHint.Text = "查看码已复制。";
        }
        catch { }
    }

    // ---------------------------------------------------------------- 分享链接 / 分享图

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        string code = (CodeText.Text ?? "").Trim().ToUpperInvariant();
        if (code.Length != 6) code = _shareCode;
        if (code.Length != 6) return;

        if (ShareActions.CopyLink(code))
            CodeHint.Text = "分享链接已复制：" + ShareActions.LinkFor(code);
        else
            CodeHint.Text = "复制失败，请手动复制查看码。";
    }

    private async void ShareImage_Click(object sender, RoutedEventArgs e)
    {
        string code = (CodeText.Text ?? "").Trim().ToUpperInvariant();
        if (code.Length != 6) code = _shareCode;
        if (code.Length != 6) return;

        await ShareActions.ShowAsync(this.XamlRoot, code, _shareExpiresAt,
            _shareProductType, _shareDeviceName,
            text => CodeHint.Text = text);
    }

    // ---------------------------------------------------------------- 查看

    private void Query_Click(object sender, RoutedEventArgs e) => _ = QueryAsync(CodeInput.Text);

    private async Task QueryAsync(string? rawCode)
    {
        var code = (rawCode ?? "").Trim().ToUpperInvariant();
        if (code.Length != 6)
        {
            QueryStatus.Text = "请输入 6 位查看码。";
            return;
        }

        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl))
        {
            QueryStatus.Text = "尚未配置服务器地址，无法查询。";
            return;
        }

        CodeInput.Text = code;
        QueryBtn.IsEnabled = false;
        QueryRing.IsActive = true;
        QueryStatus.Text = "正在查询…";
        ResultPanel.Children.Clear();
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            ClientInfo.Apply(client);
            // img=url：只要图片地址，报告本体不再驮着十几 MB base64
            using var resp = await client.GetAsync(
                $"{baseUrl}/api/cloudcheck?code={Uri.EscapeDataString(code)}&img=url");
            var text = await resp.Content.ReadAsStringAsync();

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                QueryStatus.Text = "查看码不存在或已过期。";
                return;
            }
            if (!resp.IsSuccessStatusCode)
            {
                App.Log($"云验机查询失败：HTTP {(int)resp.StatusCode} {text}");
                QueryStatus.Text = "查询失败，请稍后重试。";
                return;
            }

            QueryStatus.Text = "";
            await RenderResultAsync(text);
        }
        catch (Exception ex)
        {
            App.Log("云验机查询异常: " + ex.Message);
            QueryStatus.Text = "查询失败，请稍后重试。";
        }
        finally
        {
            QueryRing.IsActive = false;
            QueryBtn.IsEnabled = true;
        }
    }

    private async Task RenderResultAsync(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        int remaining = root.TryGetProperty("remainingSeconds", out var r) ? r.GetInt32() : 0;
        if (root.TryGetProperty("expiresAt", out var exAt) && exAt.TryGetInt64(out long exTs) && exTs > 0)
            _shareExpiresAt = exTs;
        if (remaining > 0)
        {
            var span = TimeSpan.FromSeconds(remaining);
            QueryStatus.Text = span.TotalDays >= 1
                ? L.F("CloudCheck.F.43d0edf3", "剩余 {0} 天 {1} 小时", "", (int)span.TotalDays, span.Hours)
                : L.F("CloudCheck.F.86d486f7", "剩余 {0} 小时 {1} 分钟", "", (int)span.TotalHours, span.Minutes);
        }

        // 设备信息：新记录带 detail（与设备主页同一份字段），旧记录退回基础字段
        if (root.TryGetProperty("device", out var dev) && dev.ValueKind == JsonValueKind.Object)
        {
            // 看别人的报告时本机没有设备对象：把报告里的机型记下来，分享图才有对应的渲染图
            string pType = dev.TryGetProperty("productType", out var pt) ? (pt.GetString() ?? "") : "";
            string model = dev.TryGetProperty("model", out var md) ? (md.GetString() ?? "") : "";
            if (pType.Length > 0) _shareProductType = pType;
            if (model.Length > 0) _shareDeviceName = model;

            if (dev.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Array
                && detail.GetArrayLength() > 0)
            {
                ResultPanel.Children.Add(Section("设备信息", BuildDetailPanel(detail)));
            }
            else
            {
                var panel = new StackPanel { Spacing = 4 };
                foreach (var p in dev.EnumerateObject())
                {
                    if (p.Name == "detail") continue;
                    string label = p.Name switch
                    {
                        "model" => "机型",
                        "productType" => "产品类型",
                        "color" => "颜色",
                        "capacity" => "容量",
                        "ios" => "系统版本",
                        "serial" => "整机序列号",
                        "imei" => "蜂窝地址",
                        "wifi" => "Wi-Fi 地址",
                        "bluetooth" => "蓝牙地址",
                        "region" => "销售地区",
                        "batteryHealth" => "电池健康",
                        "cycleCount" => "循环次数",
                        "generatedAt" => "生成时间",
                        _ => p.Name
                    };
                    string value = p.Value.ValueKind == JsonValueKind.Null ? "—" : p.Value.ToString();
                    if (p.Name == "cycleCount" && value != "—") value += " 次";
                    if (p.Name == "batteryHealth" && value != "—") value += "%";
                    AddResultRow(panel, label, value);
                }
                ResultPanel.Children.Add(Section("设备信息", panel));
            }
        }

        // 报告
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            var list = new StackPanel { Spacing = 0 };
            foreach (var it in items.EnumerateArray())
            {
                string label = it.TryGetProperty("label", out var l) ? (l.GetString() ?? "") : "";
                string read = it.TryGetProperty("read", out var v) ? (v.GetString() ?? "") : "";
                string result = it.TryGetProperty("result", out var rs) ? (rs.GetString() ?? "") : "";

                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 6, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });

                row.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var readText = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(read) ? "—" : read,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(readText, 1);
                row.Children.Add(readText);
                var resultText = new TextBlock
                {
                    Text = result,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = result == "异常"
                        ? new SolidColorBrush(ColorHelper.FromArgb(255, 196, 43, 28))
                        : result == "一致" || result == "正常"
                            ? new SolidColorBrush(ColorHelper.FromArgb(255, 16, 124, 16))
                            : new SolidColorBrush(Colors.Gray)
                };
                Grid.SetColumn(resultText, 2);
                row.Children.Add(resultText);
                list.Children.Add(row);
            }
            ResultPanel.Children.Add(Section("验机报告", list));
        }

        // 图片
        if (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
        {
            int declared = root.TryGetProperty("imageCount", out var ic) && ic.TryGetInt32(out var icv)
                ? icv
                : images.GetArrayLength();

            var wrap = new WrapPanel();
            int loaded = 0;
            // 8 张图共用一条连接，别每张都新开一个 HttpClient
            using var imgClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            ClientInfo.Apply(imgClient);

            foreach (var img in images.EnumerateArray())
            {
                var src = img.ValueKind == JsonValueKind.String ? img.GetString() : null;
                var bytes = await LoadImageBytesAsync(src, imgClient);
                if (bytes == null) continue;

                var bitmap = await DecodeBitmapAsync(bytes, 400);
                if (bitmap == null) continue;

                var border = new Border
                {
                    Width = 150,
                    Height = 150,
                    Margin = new Thickness(0, 0, 8, 8),
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                    CornerRadius = new CornerRadius(8),
                    // 原图不做裁剪，预览也保持整张可见
                    Child = new Image { Source = bitmap, Stretch = Stretch.Uniform },
                };

                // 150 像素看不清验机照片上的字，点一下看整张
                var raw = bytes;
                border.Tapped += async (_, _) => await ShowImageAsync(raw);
                wrap.Children.Add(border);
                loaded++;
            }

            if (loaded > 0)
            {
                ResultPanel.Children.Add(Section(L.F("CloudCheck.F.ba6d25e4", "图片（{0}）", "", loaded), wrap));
            }
            else if (declared > 0)
            {
                // 报告记着有图、但一张都没取到：给一句中性提示，别让版面看起来像没传
                ResultPanel.Children.Add(Section("图片", new TextBlock
                {
                    Text = L.T("CloudCheck.Text.e4c4e0b9", "图片未能加载，请稍后重试。"),
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                }));
            }
        }
    }

    /// <summary>
    /// 取一张图的原始字节。新记录给的是服务端地址（按需加载，报告本体不再驮着 20 MB base64），
    /// 老记录仍然是内嵌的 data URL，两种都要能看。
    /// </summary>
    private async Task<byte[]?> LoadImageBytesAsync(string? src, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(src)) return null;

        try
        {
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = src.IndexOf(',');
                if (comma < 0) return null;
                var bin = Convert.FromBase64String(src.Substring(comma + 1));
                return bin.Length > 0 ? bin : null;
            }

            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            if (baseUrl.Length == 0) return null;
            string url = src.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? src
                : baseUrl + "/" + src.TrimStart('/');

            var bytes = await client.GetByteArrayAsync(url);
            return bytes.Length > 0 ? bytes : null;
        }
        catch (Exception ex)
        {
            App.Log("云验机：读取图片失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 字节 → 位图。两个坑都在这里：
    ///
    /// ① **SetSourceAsync 必须 await**：写成 `_ = bitmap.SetSourceAsync(stream)` 时，
    ///    紧接着作用域结束就把流关掉，解码还没读完就失败，图片永远是空白。
    /// ② **不能用 `AsStreamForWrite()` 往 InMemoryRandomAccessStream 里写**：那个适配流
    ///    在 Dispose 时会把底层 WinRT 流一起关掉，于是后面 `Seek`/`SetSourceAsync`
    ///    撞上 ObjectDisposedException（日志里就是「Cannot access a disposed object」），
    ///    缩略图全空。改用 DataWriter + DetachStream：写完后不会连坐关掉底层流。
    /// </summary>
    private static async Task<BitmapImage?> DecodeBitmapAsync(byte[] bytes, int decodeWidth)
    {
        string stage = "创建缓冲";
        InMemoryRandomAccessStream? stream = null;
        try
        {
            stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream);
            try
            {
                stage = "写入字节";
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
            }
            finally
            {
                // DetachStream 之后 DataWriter.Dispose 不会关掉 stream
                try { writer.DetachStream(); } catch { }
                writer.Dispose();
            }

            stage = "设置图片源";
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception ex)
        {
            // 带上阶段：不然只看到「解码失败」不知道是写缓冲还是解码器
            App.Log($"云验机：图片解码失败 [{stage}]: {ex.GetType().Name} {ex.Message}");
            return null;
        }
        finally
        {
            try { stream?.Dispose(); } catch { }
        }
    }

    /// <summary>点缩略图看整张，可放大缩小。</summary>
    private async Task ShowImageAsync(byte[] bytes)
    {
        try
        {
            var bitmap = await DecodeBitmapAsync(bytes, 1600);
            if (bitmap == null) return;

            var viewer = new ScrollViewer
            {
                MaxWidth = 720,
                MaxHeight = 520,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                ZoomMode = ZoomMode.Enabled,
                Content = new Image { Source = bitmap, Stretch = Stretch.Uniform },
            };

            var dialog = new AppDialogContent
            {
                Title = L.T("CloudCheck.Title.002cf641", "图片"),
                Content = viewer,
                CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("云验机：预览图片失败: " + ex.Message);
        }
    }

    /// <summary>detail 数组渲染成两列，与上传页一致。</summary>
    private static Grid BuildDetailPanel(JsonElement detail)
    {
        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 2 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int count = detail.GetArrayLength();
        int half = (count + 1) / 2;
        int rows = Math.Max(half, count - half);
        for (int i = 0; i < rows; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        int index = 0;
        foreach (var it in detail.EnumerateArray())
        {
            string label = it.TryGetProperty("label", out var l) ? (l.GetString() ?? "") : "";
            string value = it.TryGetProperty("value", out var v) ? (v.GetString() ?? "") : "";
            int col = index < half ? 0 : 1;
            int row = index < half ? index : index - half;
            var cell = BuildInfoCell(label, value);
            Grid.SetColumn(cell, col);
            Grid.SetRow(cell, row);
            grid.Children.Add(cell);
            index++;
        }
        return grid;
    }

    private static void AddResultRow(StackPanel panel, string label, string value)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var l = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray)
        };
        var v = new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(l, 0);
        Grid.SetColumn(v, 1);
        row.Children.Add(l);
        row.Children.Add(v);
        panel.Children.Add(row);
    }

    private static Border Section(string title, UIElement content)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        stack.Children.Add(content);
        return new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16),
            Child = stack
        };
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e) => ResultPanel.Children.Clear();

    // ---------------------------------------------------------------- 其它

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        // 子视图先回首页；已经在首页才退出工具
        if (!_atHome)
        {
            ShowHome();
            return;
        }

        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (Frame?.CanGoBack == true) Frame.GoBack();
        else Frame?.Navigate(typeof(ToolboxPage));
    }
}
