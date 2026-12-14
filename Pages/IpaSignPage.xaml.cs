using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using iMag.Services;
using iMag.Services.Signing;

namespace iMag.Pages;

/// <summary>列表里的一行：一个待签名的 IPA。</summary>
public sealed class IpaSignRow : INotifyPropertyChanged
{
    public string FilePath { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string BundleId { get; init; } = "";
    public string Version { get; init; } = "";

    public ImageSource? Icon { get; set; }
    public Visibility IconVisibility => Icon != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackVisibility => Icon != null ? Visibility.Collapsed : Visibility.Visible;

    private string _statusText = "等待签名";
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; Raise(nameof(StatusText)); }
    }

    private Brush _statusBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    public Brush StatusBrush
    {
        get => _statusBrush;
        set { _statusBrush = value; Raise(nameof(StatusBrush)); }
    }

    public void SetStatus(string text, Brush brush)
    {
        StatusText = text;
        StatusBrush = brush;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// IPA 签名工具。
///
/// 两件事：
///   ① 用 .p12 + .mobileprovision（企业证书 / 自购证书 / Apple ID 免费证书）重签本地 IPA；
///   ② 签名结果自动进「下载」页，右侧一键安装到当前设备。
///
/// 签名内核在 <see cref="IpaSigner"/>（纯托管：Mach-O 重写 + CodeDirectory + CMS），
/// 这里只负责交互与状态展示。所有失败原因都已经翻译成中文，
/// 因为 iOS 的安装错误码（ApplicationVerificationFailed 之类）对用户毫无意义。
/// </summary>
public sealed partial class IpaSignPage : Page, Helpers.IIpaDropTarget, IMultiTaskHosted
{
    private readonly ObservableCollection<IpaSignRow> _rows = new();
    private SigningCert? _selectedCert;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private string? _appleTicket;

    // Apple ID 服务能力探测结果（页面带缓存，一分钟内不重复问服务器）
    private static AppleIdServiceStatus? _lastStatus;
    private static DateTime _lastProbeUtc = DateTime.MinValue;

    // 状态条右侧那个按钮当前该做什么：切到证书 Tab，还是临时打开 http 调试开关
    private bool _barActionEnablesHttp;

    private static readonly SolidColorBrush Gray = new(Microsoft.UI.Colors.Gray);
    private static readonly SolidColorBrush Green = new(Microsoft.UI.Colors.SeaGreen);
    private static readonly SolidColorBrush Red = new(Microsoft.UI.Colors.IndianRed);
    private static readonly SolidColorBrush Blue = new(Microsoft.UI.Colors.DodgerBlue);

    public IpaSignPage()
    {
        this.InitializeComponent();

        IpaList.ItemsSource = _rows;

        SigningCertStore.EnsureLoaded();
        CertList.ItemsSource = SigningCertStore.Certs;

        this.Loaded += OnPageLoaded;
        this.Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // 页面带缓存：每次进入重新订阅（先退订，避免重复）
        _rows.CollectionChanged -= OnRowsChanged;
        _rows.CollectionChanged += OnRowsChanged;
        SigningCertStore.Certs.CollectionChanged -= OnCertsChanged;
        SigningCertStore.Certs.CollectionChanged += OnCertsChanged;

        Helpers.PageLayout.FitToWindow(this);
        Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);

        UpdateEmptyState();
        UpdateCertEmpty();
        UpdateOutputHint();

        if (CertList.SelectedItem == null && SigningCertStore.Certs.Count > 0)
            CertList.SelectedIndex = 0;

        // 接管拖放：这一页拖 IPA 是「加进待签名列表」，不能让它走到「应用管理」的安装浮层。
        // 管理员运行时 XAML 拖放整个失效，只能靠 WM_DROPFILES 桥接，所以两条路都要挂。
        Helpers.WindowDragDropBridge.SetPageHandler(this, HandleBridgeDrop);

        _ = CheckRevocationsAsync();
        _ = ProbeAppleIdAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        SigningCertStore.Certs.CollectionChanged -= OnCertsChanged;
        _rows.CollectionChanged -= OnRowsChanged;
        Helpers.WindowDragDropBridge.SetPageHandler(this, null);
        try { _cts?.Cancel(); } catch { }
    }

    // ---- 拖放接管（Helpers/IIpaDropTarget）----

    public string DropCaption => "添加到签名列表";

    public async Task AcceptIpaDropAsync(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return;

        var ipas = paths.Where(p => p.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ipas.Count == 0)
        {
            ShowBanner(InfoBarSeverity.Warning, "这里只接收 .ipa 文件");
            return;
        }
        await AddPathsAsync(ipas);
    }

    /// <summary>
    /// WM_DROPFILES 桥接的回调（提权运行时唯一的拖放来源）。
    /// 返回 true = 已消费，别再走「装 IPA」那条路。混进来的非 .ipa 直接忽略。
    /// </summary>
    private bool HandleBridgeDrop(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return false;
        if (!paths.Any(p => p.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))) return false;
        _ = AcceptIpaDropAsync(paths);
        return true;
    }

    /// <summary>是否由多任务页承载（由 MultiTaskManager 在挂进宿主时置位）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        // 被多任务页承载时，「返回」＝关掉这个工具实例。
        // 直接 Frame.GoBack() 是不行的：工具页的 Frame 里只有它自己这一层，
        // CanGoBack 永远是 false，按钮就成了死键。
        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (this.Frame?.CanGoBack == true)
        {
            this.Frame.GoBack();
            return;
        }
        MultiTaskManager.ShowToolbox();
    }

    // ---- 列表状态 ----

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    private void UpdateEmptyState()
    {
        try
        {
            bool empty = _rows.Count == 0;
            EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            IpaList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }
        catch { }
    }

    private void OnCertsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateCertEmpty();

    private void UpdateCertEmpty()
    {
        try
        {
            CertEmpty.Visibility = SigningCertStore.Certs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }

    private void UpdateOutputHint()
    {
        try { OutputHint.Text = "输出目录：" + AppSettings.Instance.EffectiveSignedIpaFolder; }
        catch { }
    }

    private void ShowBanner(InfoBarSeverity severity, string message, string? title = null)
    {
        try
        {
            Banner.Severity = severity;
            Banner.Title = title ?? "";
            Banner.Message = message;
            Banner.IsOpen = true;
        }
        catch { }
    }

    // ---- 添加 IPA ----

    private async void AddIpa_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            InitPicker(picker);
            picker.FileTypeFilter.Add(".ipa");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;
            await AddPathsAsync(files.Select(f => f.Path));
        }
        catch (Exception ex)
        {
            App.Log("选择 IPA 失败: " + ex);
            ShowBanner(InfoBarSeverity.Error, "打开文件选择器失败：" + ex.Message);
        }
    }

    private static void InitPicker(object picker)
    {
        var win = App.MainWindow;
        if (win != null)
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(win));
    }

    private async Task AddPathsAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!path.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)) continue;
            if (_rows.Any(r => string.Equals(r.FilePath, path, StringComparison.OrdinalIgnoreCase))) continue;

            var pkg = await Task.Run(() => IpaAnalyzer.Analyze(path));

            var row = new IpaSignRow
            {
                FilePath = path,
                DisplayName = string.IsNullOrWhiteSpace(pkg.Name) ? Path.GetFileNameWithoutExtension(path) : pkg.Name!,
                Subtitle = pkg.Subtitle,
                BundleId = pkg.BundleId ?? "",
                Version = pkg.Version ?? ""
            };

            if (!pkg.IsValid)
                row.SetStatus(pkg.Error ?? "解析失败", Red);
            else if (pkg.Is32BitOnly)
                row.SetStatus("只包含 32 位，iOS 11+ 无法安装", Red);
            else
                row.SetStatus(pkg.IsSigned ? "已签名（将重新签名）" : "未签名", Gray);

            await ApplyIconAsync(row, pkg.Icon);
            _rows.Add(row);
        }
        UpdateEmptyState();
    }

    private static async Task ApplyIconAsync(IpaSignRow row, byte[]? icon)
    {
        if (icon is not { Length: > 0 }) return;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var writer = stream.AsStream();
            await writer.WriteAsync(icon, 0, icon.Length);
            await writer.FlushAsync();
            stream.Seek(0);

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            row.Icon = bmp;
        }
        catch (Exception ex)
        {
            App.Log("签名页 IPA 图标解码失败: " + ex.Message);
        }
    }

    private void RemoveIpa_Click(object sender, RoutedEventArgs e)
    {
        var selected = IpaList.SelectedItems?.Cast<IpaSignRow>().ToList();
        if (selected == null || selected.Count == 0)
        {
            ShowBanner(InfoBarSeverity.Informational, "请先在列表里选中要移除的 IPA");
            return;
        }
        foreach (var row in selected) _rows.Remove(row);
        UpdateEmptyState();
    }

    // ---- 拖放 ----

    private void Drop_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;
        try
        {
            if (e.DragUIOverride != null)
            {
                e.DragUIOverride.Caption = "添加到签名列表";
                e.DragUIOverride.IsCaptionVisible = true;
            }
        }
        catch { }
    }

    private async void Drop_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.DataView == null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>().Select(f => f.Path)
                .Where(p => p.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)).ToList();
            if (paths.Count == 0)
            {
                ShowBanner(InfoBarSeverity.Warning, "只支持 .ipa 文件");
                return;
            }
            await AddPathsAsync(paths);
        }
        catch (Exception ex)
        {
            App.Log("拖入 IPA 失败: " + ex.Message);
        }
    }

    // ---- 输出目录 ----

    private async void PickOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            InitPicker(picker);
            picker.FileTypeFilter.Add("*");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            AppSettings.Instance.SignedIpaFolder = folder.Path;
            UpdateOutputHint();
            ShowBanner(InfoBarSeverity.Success, "签名后的 IPA 会保存到：" + folder.Path);
        }
        catch (Exception ex)
        {
            App.Log("选择签名输出目录失败: " + ex.Message);
            ShowBanner(InfoBarSeverity.Error, "选择目录失败：" + ex.Message);
        }
    }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AppSettings.Instance.EffectiveSignedIpaFolder;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + dir + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            App.Log("打开签名输出目录失败: " + ex.Message);
        }
    }

    // ---- 证书 ----

    private void TabCert_Click(object sender, RoutedEventArgs e) => SelectTab(true);

    private void TabAppleId_Click(object sender, RoutedEventArgs e) => SelectTab(false);

    private void SelectTab(bool certTab)
    {
        CertPanel.Visibility = certTab ? Visibility.Visible : Visibility.Collapsed;
        AppleIdPanel.Visibility = certTab ? Visibility.Collapsed : Visibility.Visible;
        ImportBtn.Visibility = certTab ? Visibility.Visible : Visibility.Collapsed;

        Brush accent;
        try { accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]; }
        catch { accent = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue); }

        TabCertUnderline.Background = certTab ? accent : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        TabAppleIdUnderline.Background = certTab ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : accent;
    }

    private void CertList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedCert = CertList.SelectedItem as SigningCert;
        if (_selectedCert != null)
        {
            ProgressText.Text = _selectedCert.DeviceHint(App.SelectedDeviceUdid);
            if (!_selectedCert.CertUsable)
                ShowBanner(InfoBarSeverity.Warning, _selectedCert.StatusText + "：" + _selectedCert.Title);
        }
    }

    private async void RemoveCert_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SigningCert cert) return;

        var dialog = new AppDialogContent
        {
            Title = L.T("IpaSign.Title.7ff9a1a6", "移除证书"),
            Content = L.F("IpaSign.F.9f3ae67e", "确定从列表里移除 {0} 吗？本地保存的 p12 与描述文件也会一起删除。", "", cert.Title),
            PrimaryButtonText = L.T("Account.PrimaryButtonText.003f01d5", "移除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SigningCertStore.Remove(cert);
        if (ReferenceEquals(_selectedCert, cert)) _selectedCert = null;
        UpdateCertEmpty();
    }

    private async Task CheckRevocationsAsync()
    {
        foreach (var cert in SigningCertStore.Certs.ToList())
        {
            if (cert.Revocation is RevocationState.Valid or RevocationState.Revoked) continue;
            await SigningCertStore.CheckRevocationAsync(cert, TimeSpan.FromSeconds(8));
        }
    }

    private async void ImportCert_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var p12 = await PickSingleFileAsync(".p12");
            if (p12 == null) return;

            var provision = await PickSingleFileAsync(".mobileprovision");
            if (provision == null)
            {
                ShowBanner(InfoBarSeverity.Warning,
                    "还需要同时导入 .mobileprovision 描述文件，只有 p12 无法签名，iOS 会拒绝安装。");
                return;
            }

            ImportBtn.IsEnabled = false;
            ShowBanner(InfoBarSeverity.Informational, "正在尝试常见密码…");

            SigningCert? cert = null;
            string password = "";

            foreach (var candidate in SigningCertStore.CommonPasswords)
            {
                var c = await Task.Run(() =>
                    SigningCertStore.ReadCertificate(p12, candidate, provision, CertKind.Purchased));
                if (c != null) { cert = c; password = candidate; break; }
            }

            while (cert == null)
            {
                var box = new PasswordBox { PlaceholderText = L.T("IpaSign.PlaceholderText.6cebdf8a", "p12 密码"), PasswordRevealMode = PasswordRevealMode.Peek };
                var dialog = new AppDialogContent
                {
                    Title = L.T("IpaSign.Title.ffaf18d5", "证书需要密码"),
                    Content = new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = L.T("IpaSign.Text.72226cee", "已尝试 1、123456 等常见密码，都不对。请输入导出 p12 时设置的密码："),
                                TextWrapping = TextWrapping.Wrap,
                                FontSize = 12
                            },
                            box
                        }
                    },
                    PrimaryButtonText = L.T("DataManager.PrimaryButtonText.003dfbe4", "确定"),
                    CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot
                };

                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

                var typed = box.Password;
                var c = await Task.Run(() =>
                    SigningCertStore.ReadCertificate(p12, typed, provision, CertKind.Purchased));
                if (c == null)
                {
                    ShowBanner(InfoBarSeverity.Error, "密码不正确，请重新输入");
                    continue;
                }
                cert = c;
                password = typed;
            }

            var added = SigningCertStore.Add(p12, provision, password, cert.Kind,
                cert.LeafCertificate, cert.Chain);

            CertList.SelectedItem = added;
            UpdateCertEmpty();
            ShowBanner(InfoBarSeverity.Success,
                $"已导入 {added.Title}（{added.KindText}，{added.ExpiryText}）" + "\n" + added.DeviceHint(App.SelectedDeviceUdid));

            _ = SigningCertStore.CheckRevocationAsync(added, TimeSpan.FromSeconds(8));
        }
        catch (Exception ex)
        {
            App.Log("导入签名证书失败: " + ex);
            ShowBanner(InfoBarSeverity.Error, "导入证书失败：" + ex.Message);
        }
        finally
        {
            ImportBtn.IsEnabled = true;
        }
    }

    private async Task<string?> PickSingleFileAsync(string extension)
    {
        var picker = new FileOpenPicker();
        InitPicker(picker);
        picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    // ---- Apple ID ----

    /// <summary>
    /// 进页面就问一次服务端：Apple ID 签名能不能用。
    /// 结论直接写在面板上方，用户不用先点按钮、再对着「未开通」猜原因。
    /// </summary>
    private async Task ProbeAppleIdAsync()
    {
        try
        {
            // Apple 已停止为模拟设备颁发证书：没有可申请的东西，就别再问服务端、也别再摆表单
            if (AppleIdSignService.Unavailable)
            {
                ApplyAppleIdUnavailable();
                return;
            }

            // 页面带缓存，来回切工具会重复触发 Loaded —— 一分钟内的结论直接复用。
            if (_lastStatus != null && (DateTime.UtcNow - _lastProbeUtc).TotalSeconds < 60)
            {
                ApplyAppleIdStatus(_lastStatus);
                return;
            }

            var status = await AppleIdSignService.ProbeAsync(CancellationToken.None);
            _lastStatus = status;
            _lastProbeUtc = DateTime.UtcNow;
            ApplyAppleIdStatus(status);
        }
        catch (Exception ex)
        {
            App.Log("探测 Apple ID 服务状态失败: " + ex.Message);
        }
    }

    /// <summary>Apple ID 自签不可用：只留禁止符号与原因，下面的表单整组收起。</summary>
    private void ApplyAppleIdUnavailable()
    {
        try
        {
            AppleIdUnavailable.Visibility = Visibility.Visible;
            AppleIdForm.Visibility = Visibility.Collapsed;
            AppleIdStatusBar.IsOpen = false;
        }
        catch (Exception ex) { App.Log("显示 Apple ID 不可用提示失败（忽略）: " + ex.Message); }
    }

    private void ApplyAppleIdStatus(AppleIdServiceStatus status)
    {
        // 1) 地址是 http 且没开调试开关 —— 这比「服务端没接上游」更靠前，
        //    否则用户配好了上游、点了按钮还是只看到一句「未开通」，白查半天。
        if (AppleIdSignService.NeedsHttps)
        {
            _barActionEnablesHttp = true;
            AppleIdBarAction.Content = "临时打开（仅调试）";
            AppleIdTransportHint.Visibility = Visibility.Visible;

            AppleIdStatusBar.Severity = InfoBarSeverity.Warning;
            AppleIdStatusBar.Title = "当前地址使用 HTTP，密码不会发送";
            AppleIdStatusBar.Message = "可临时允许发送（仅用于调试），或改用 HTTPS。";
            AppleIdStatusBar.IsOpen = true;
            return;
        }

        _barActionEnablesHttp = false;
        AppleIdBarAction.Content = "改用证书签名";
        AppleIdTransportHint.Visibility = Visibility.Collapsed;

        if (status.Configured)
        {
            AppleIdStatusBar.IsOpen = false;
            return;
        }

        AppleIdStatusBar.Severity = InfoBarSeverity.Warning;
        AppleIdStatusBar.Title = status.EndpointMissing
            ? "当前服务器不支持 Apple ID 签名"
            : string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl)
                ? "未配置服务器地址"
                : "Apple ID 签名不可用";
        AppleIdStatusBar.Message = status.Message;
        AppleIdStatusBar.IsOpen = true;
    }

    /// <summary>Apple ID 面板上那条状态提示右侧的按钮：两种模式二选一。</summary>
    private void AppleIdBarAction_Click(object sender, RoutedEventArgs e)
    {
        if (_barActionEnablesHttp)
        {
            AppSettings.Instance.AllowInsecureSign = true;
            _lastStatus = null;                 // 让下一次探测重新判断
            _lastProbeUtc = DateTime.MinValue;

            // 先把「http 明文」这条收掉，等重新探测给出真实结论（服务端接没接上游）
            _barActionEnablesHttp = false;
            AppleIdBarAction.Content = "改用证书签名";
            AppleIdTransportHint.Visibility = Visibility.Collapsed;
            AppleIdStatusBar.IsOpen = false;

            _ = ProbeAppleIdAsync();
            ShowBanner(InfoBarSeverity.Success,
                "已允许通过 HTTP 发送 Apple ID 密码（仅调试）。");
            return;
        }

        TabCert_Click(sender, e);
    }

    private async void AppleId_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        if (AppleIdSignService.Unavailable)
        {
            ShowBanner(InfoBarSeverity.Error, AppleIdSignService.UnavailableReason);
            ApplyAppleIdUnavailable();
            return;
        }

        var appleId = AppleIdBox.Text?.Trim() ?? "";
        var password = AppleIdPassword.Password ?? "";

        if (string.IsNullOrEmpty(appleId) || string.IsNullOrEmpty(password))
        {
            ShowBanner(InfoBarSeverity.Warning, "请填写 Apple ID 与密码");
            return;
        }
        if (!AppleIdSignService.Available)
        {
            ShowBanner(InfoBarSeverity.Error,
                "未配置服务器地址，请改用证书签名。");
            return;
        }
        if (string.IsNullOrEmpty(App.SelectedDeviceUdid))
        {
            ShowBanner(InfoBarSeverity.Warning, "请先连接设备。免费证书必须绑定这台设备的 UDID。");
            return;
        }
        if (_rows.Count == 0 || string.IsNullOrWhiteSpace(_rows[0].BundleId))
        {
            ShowBanner(InfoBarSeverity.Warning, "请先添加一个 IPA。申请证书需要用它确定 Bundle ID。");
            return;
        }

        AppleIdBtn.IsEnabled = false;
        try
        {
            ProgressText.Text = "正在登录 Apple ID…";
            var state = await AppleIdSignService.StartAsync(appleId, password, CancellationToken.None);

            if (!state.Ok)
            {
                ShowBanner(InfoBarSeverity.Error, state.Message);
                return;
            }

            _appleTicket = state.Ticket;
            if (state.Need2Fa)
            {
                TwoFactorRow.Visibility = Visibility.Visible;
                ShowBanner(InfoBarSeverity.Informational, "该 Apple ID 开启了两步验证，请输入验证码后点\"提交验证码\"");
                return;
            }

            await IssueAppleIdCertAsync();
        }
        catch (Exception ex)
        {
            App.Log("Apple ID 登录失败: " + ex);
            ShowBanner(InfoBarSeverity.Error, "登录失败：" + ex.Message);
        }
        finally
        {
            AppleIdBtn.IsEnabled = true;
            ProgressText.Text = "";
        }
    }

    private async void TwoFactor_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_appleTicket)) return;

        var code = TwoFactorBox.Text?.Trim() ?? "";
        if (code.Length < 4)
        {
            ShowBanner(InfoBarSeverity.Warning, "请输入收到的验证码");
            return;
        }

        try
        {
            var state = await AppleIdSignService.VerifyAsync(_appleTicket, code, CancellationToken.None);
            if (!state.Ok)
            {
                ShowBanner(InfoBarSeverity.Error, state.Message);
                return;
            }
            _appleTicket = state.Ticket;
            TwoFactorRow.Visibility = Visibility.Collapsed;
            await IssueAppleIdCertAsync();
        }
        catch (Exception ex)
        {
            App.Log("提交 Apple ID 验证码失败: " + ex);
            ShowBanner(InfoBarSeverity.Error, "验证失败：" + ex.Message);
        }
    }

    private async Task IssueAppleIdCertAsync()
    {
        if (string.IsNullOrEmpty(_appleTicket)) return;

        var udid = App.SelectedDeviceUdid ?? "";
        var row = _rows.FirstOrDefault();
        if (row == null) return;

        ProgressText.Text = "正在申请证书（注册设备 / 创建证书 / 生成描述文件）…";
        var (ok, message, cert) = await AppleIdSignService.IssueAsync(
            _appleTicket, udid, "iMag-" + udid[..Math.Min(6, udid.Length)],
            row.BundleId, row.DisplayName, CancellationToken.None);

        ProgressText.Text = "";
        if (!ok || cert == null)
        {
            ShowBanner(InfoBarSeverity.Error, message);
            return;
        }

        CertList.SelectedItem = cert;
        SelectTab(true);          // 申请完自动切回证书列表，证书已经在里面
        UpdateCertEmpty();
        ShowBanner(InfoBarSeverity.Success, message + "。已自动选中，可以直接开始签名。");
    }

    // ---- 开始签名 ----

    private async void Sign_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        if (_rows.Count == 0)
        {
            ShowBanner(InfoBarSeverity.Warning, "请先添加要签名的 IPA");
            return;
        }
        if (_selectedCert == null)
        {
            ShowBanner(InfoBarSeverity.Warning, "请先在下方选择一张证书（或导入新的）");
            return;
        }
        if (!_selectedCert.CertUsable)
        {
            ShowBanner(InfoBarSeverity.Error, _selectedCert.StatusText + "，无法签名：" + _selectedCert.Title);
            return;
        }

        var udid = App.SelectedDeviceUdid;
        var cert = _selectedCert;
        var outputDir = AppSettings.Instance.EffectiveSignedIpaFolder;

        _busy = true;
        _cts = new CancellationTokenSource();
        SignBtn.IsEnabled = false;
        SignProgress.Visibility = Visibility.Visible;
        SignProgress.Value = 0;

        int okCount = 0, failCount = 0;
        string? lastError = null;

        try
        {
            foreach (var row in _rows.ToList())
            {
                if (_cts.IsCancellationRequested) break;

                row.SetStatus("正在签名…", Blue);
                ProgressText.Text = row.DisplayName + "：准备中…";

                // 描述文件不允许原 Bundle ID 时，自动换成「通配前缀 + 原包名最后一段」
                string? overrideId = null;
                if (!string.IsNullOrEmpty(cert.AppIdPattern) && !string.IsNullOrWhiteSpace(row.BundleId)
                    && !MobileProvision.PatternMatches(cert.AppIdPattern, row.BundleId))
                {
                    overrideId = MobileProvision.SuggestBundleId(cert.AppIdPattern!, row.BundleId, cert.TeamId);
                }

                var dispatcher = this.DispatcherQueue;
                var progress = new IpaSigner.ProgressHandler((phase, percent) =>
                    dispatcher.TryEnqueue(() =>
                    {
                        ProgressText.Text = row.DisplayName + "：" + phase;
                        SignProgress.Value = percent;
                    }));

                var outcome = await Task.Run(() => IpaSigner.Sign(
                    row.FilePath, cert, outputDir, overrideId, removePlugins: true,
                    deviceUdid: udid, progress, _cts.Token));

                if (outcome.Ok && outcome.OutputPath != null)
                {
                    okCount++;
                    row.SetStatus(overrideId == null ? "签名完成" : "签名完成（Bundle ID 已改为 " + overrideId + "）", Green);

                    if (SyncToDownload.IsChecked == true)
                    {
                        var signedPkg = await Task.Run(() => IpaAnalyzer.Analyze(outcome.OutputPath));
                        DownloadManager.AddSigned(new SignedIpaItem
                        {
                            FilePath = outcome.OutputPath,
                            FileName = Path.GetFileName(outcome.OutputPath),
                            AppName = string.IsNullOrWhiteSpace(signedPkg.Name) ? row.DisplayName : signedPkg.Name!,
                            BundleId = signedPkg.BundleId ?? row.BundleId,
                            Version = signedPkg.Version ?? row.Version,
                            Size = new FileInfo(outcome.OutputPath).Length,
                            CertName = cert.Title
                        });
                    }
                }
                else
                {
                    failCount++;
                    lastError = outcome.Message;
                    row.SetStatus(outcome.Message, Red);
                    DiagTracer.Trace("签名", $"{row.DisplayName} 失败：{outcome.Message}");
                }
            }

            SignBtn.IsEnabled = true;
            if (failCount == 0 && okCount > 0)
            {
                ShowBanner(InfoBarSeverity.Success,
                    $"已完成 {okCount} 个（{cert.Title}）。" +
                    (SyncToDownload.IsChecked == true ? "已同步到下载页，右侧可直接安装。" : ""));
            }
            else if (okCount > 0)
            {
                ShowBanner(InfoBarSeverity.Warning, L.F("IpaSign.F.db6d9c9b", "成功 {0} 个，失败 {1} 个。最后一条错误：{2}", "", okCount, failCount, lastError));
            }
            else
            {
                ShowBanner(InfoBarSeverity.Error, "签名失败：" + (lastError ?? "未知错误"));
            }
        }
        catch (Exception ex)
        {
            App.Log("IPA 签名流程异常: " + ex);
            ShowBanner(InfoBarSeverity.Error, "签名失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            _cts?.Dispose();
            _cts = null;
            SignBtn.IsEnabled = true;
            SignProgress.Visibility = Visibility.Collapsed;
            ProgressText.Text = "";
        }
    }

    // ---- 帮助 ----

    private async void HowTo_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Text =
                "1. 点\"添加 IPA 文件\"，或直接把 .ipa 拖进来。\n\n" +
                "2. 在下方导入证书：需要同时提供 .p12（含私钥）和 .mobileprovision。\n" +
                "  ，企业证书一般不需要改 Bundle ID；\n" +
                "  ，Apple ID 免费证书只有 7 天，且描述文件必须包含当前设备的 UDID；\n" +
                "  ，描述文件只允许某个 App ID 前缀时，工具会自动把 Bundle ID 改到该前缀下。\n\n" +
                "3. 选好证书点\"开始签名\"。签名会重写包内所有可执行文件的代码签名、\n" +
                "   重建资源清单、替换描述文件，并自动移除通知/小组件插件（它们需要单独的描述文件）。\n\n" +
                "4. 完成后 IPA 会自动出现在下载页，右侧点\"安装\"即可装到当前设备。\n\n" +
                "常见失败原因：\n" +
                "  ，Apple ID 密码错误 / 自签证书已达上限（2 个）→ 到 developer.apple.com 撤销旧证书；\n" +
                "  ，设备未包含在描述文件里 → 用这台设备重新申请证书；\n" +
                "  ，包是 App Store 加密包（FairPlay）→ 需要先解密，无法直接重签。"
        };

        var dialog = new AppDialogContent
        {
            Title = L.T("IpaSign.Title.e62aee2e", "如何使用 IPA 签名？"),
            Content = text,
            CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
            XamlRoot = this.XamlRoot
        };
        await dialog.ShowAsync();
    }
}
