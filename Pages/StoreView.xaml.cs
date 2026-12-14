using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using iMag.Helpers;
using iMag.Services;
using iMag.Services.Store;

namespace iMag.Pages;

/// <summary>
/// 应用市场：App Store 的目录查询与本机安装状态对照。
///
/// 这里只做「找」和「送到门口」：应用二进制由设备上的 App Store 用用户自己的
/// Apple ID 下载，我们既不碰账号，也不碰 DRM。PC 端的价值是搜索、榜单、
/// 兼容性判断（设备 iOS 版本 / 是否已安装 / 体积）和一张扫码即达的二维码。
/// </summary>
public sealed partial class StoreView : UserControl
{
    private readonly StoreService _store = new();
    private readonly ObservableCollection<StoreApp> _featured = new();
    private readonly ObservableCollection<StoreApp> _chart = new();
    private readonly ObservableCollection<StoreDeal> _deals = new();

    private readonly Dictionary<string, string> _installed = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private bool _loaded;
    private bool _freeChart = true;

    public StoreView()
    {
        this.InitializeComponent();
        FeaturedList.ItemsSource = _featured;
        ChartList.ItemsSource = _chart;
        var deals = Find<ItemsControl>("DealsList");
        if (deals != null) deals.ItemsSource = _deals;
        UpdateChartTabs();
        UpdateAccountButton();
    }

    /// <summary>第一次切到「应用市场」时才发请求，不拖慢应用管理页的打开。</summary>
    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _ = LoadChartAsync(_freeChart);
        _ = LoadDealsAsync();
    }

    // ---------------------------------------------------------------- 今日降价

    private async Task LoadDealsAsync()
    {
        try
        {
            var list = await _store.DealsAsync(CancellationToken.None);
            _deals.Clear();
            foreach (var d in list) _deals.Add(d);

            var section = Find<FrameworkElement>("DealsSection");
            // 没有历史数据（服务端第一天）时整段隐藏，别留一个空标题
            bool has = _deals.Count > 0;
            if (section != null)
                section.Visibility = has ? Visibility.Visible : Visibility.Collapsed;

            var hint = Find<TextBlock>("DealsHint");
            if (has && hint != null)
            {
                int free = list.Count(x => x.IsFree);
                hint.Text = free > 0
                    ? L.F("StoreView.F.27995f27", "{0} 款限免，共 {1} 款降价", "", free, list.Count)
                    : L.F("StoreView.F.21dca5bd", "共 {0} 款降价", "", list.Count);
            }
        }
        catch (Exception ex)
        {
            App.Log("读取今日降价失败: " + ex.Message);
            var section = Find<FrameworkElement>("DealsSection");
            if (section != null) section.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 按名字取 XAML 里的元素。新增的 x:Name 在本机沙箱构建里拿不到生成字段
    /// （g.i.cs 不重生成），走 FindName 可以两种构建都通过。
    /// </summary>
    private T? Find<T>(string name) where T : class => FindName(name) as T;

    private async void Deal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement el || el.DataContext is not StoreDeal deal) return;
        try { await ShowQrAsync(deal.Name, deal.StoreUrl); }
        catch (Exception ex) { App.Log("打开降价详情失败: " + ex.Message); }
    }

    /// <summary>把设备上已安装的应用版本喂进来，用于标「已安装 / 更新」。</summary>
    public void SetInstalled(IEnumerable<AppInfo> apps)
    {
        _installed.Clear();
        foreach (var a in apps)
            if (!string.IsNullOrEmpty(a.BundleId))
                _installed[a.BundleId!] = a.Version ?? "";

        ApplyInstalled(_featured);
        ApplyInstalled(_chart);
    }

    private void ApplyInstalled(IEnumerable<StoreApp> apps)
    {
        foreach (var app in apps)
        {
            if (string.IsNullOrEmpty(app.BundleId)) continue;
            app.InstalledVersion = _installed.TryGetValue(app.BundleId, out var v) ? v : "";
        }
    }

    // ---------------------------------------------------------------- 榜单

    private async Task LoadChartAsync(bool free)
    {
        RefreshBtn.Visibility = Visibility.Collapsed;
        ChartTabs.Visibility = Visibility.Visible;
        FeaturedSection.Visibility = Visibility.Visible;

        var cts = ResetCts();
        Busy.IsActive = true;
        SetStatus(L.T("StoreView.M:SetStatus.4a1e0301", "正在读取榜单…"));
        try
        {
            var list = await _store.ChartAsync(free, cts.Token);
            if (cts.IsCancellationRequested) return;

            var ordered = list.ToList();
            ApplyInstalled(ordered);

            _featured.Clear();
            foreach (var app in ordered.Take(8)) _featured.Add(app);

            _chart.Clear();
            foreach (var app in ordered.Skip(8)) _chart.Add(app);

            ChartTitle.Text = free ? "免费榜" : "付费榜";
            FeaturedHint.Text = "来自 App Store 中国区";
            SetStatus(ordered.Count == 0 ? "暂时取不到榜单，请稍后重试。" : "");
        }
        catch (OperationCanceledException) { }
        catch (StoreException ex) { SetStatus(ex.Message); }
        catch (Exception ex)
        {
            App.Log("读取商店榜单失败: " + ex.Message);
            SetStatus(L.T("StoreView.M:SetStatus.1169aa4e", "读取榜单失败，请稍后重试。"));
        }
        finally
        {
            Busy.IsActive = false;
        }
    }

    private async Task SearchAsync(string term)
    {
        term = (term ?? "").Trim();
        if (term.Length == 0)
        {
            await LoadChartAsync(_freeChart);
            return;
        }

        FeaturedSection.Visibility = Visibility.Collapsed;
        ChartTabs.Visibility = Visibility.Collapsed;
        RefreshBtn.Visibility = Visibility.Visible;
        ChartTitle.Text = "搜索结果";

        var cts = ResetCts();
        Busy.IsActive = true;
        SetStatus(L.T("StoreView.M:SetStatus.cd342b13", "正在搜索…"));
        try
        {
            var list = await _store.SearchAsync(term, cts.Token);
            if (cts.IsCancellationRequested) return;

            var ordered = list.ToList();
            ApplyInstalled(ordered);

            _featured.Clear();
            _chart.Clear();
            foreach (var app in ordered) _chart.Add(app);

            SetStatus(ordered.Count == 0
                ? L.F("StoreView.F.2e4636ba", "没有找到 \"{0}\"，换个关键词试试。", "", term)
                : L.F("StoreView.F.1a337940", "共 {0} 个结果", "", ordered.Count));
        }
        catch (OperationCanceledException) { }
        catch (StoreException ex) { SetStatus(ex.Message); }
        catch (Exception ex)
        {
            App.Log("商店搜索失败: " + ex.Message);
            SetStatus(L.T("StoreView.M:SetStatus.0d1d73f8", "搜索失败，请稍后重试。"));
        }
        finally
        {
            Busy.IsActive = false;
        }
    }

    private CancellationTokenSource ResetCts()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        return _cts;
    }

    private void UpdateChartTabs()
    {
        try
        {
            FreeTab.Style = _freeChart ? (Style)Application.Current.Resources["AccentButtonStyle"] : null;
            PaidTab.Style = _freeChart ? null : (Style)Application.Current.Resources["AccentButtonStyle"];
        }
        catch { }
    }

    private void FreeTab_Click(object sender, RoutedEventArgs e)
    {
        _freeChart = true;
        UpdateChartTabs();
        _ = LoadChartAsync(true);
    }

    private void PaidTab_Click(object sender, RoutedEventArgs e)
    {
        _freeChart = false;
        UpdateChartTabs();
        _ = LoadChartAsync(false);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        _ = LoadChartAsync(_freeChart);
    }

    private void Search_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        => _ = SearchAsync(args.QueryText);

    // ---------------------------------------------------------------- 详情

    private async void App_Click(object sender, RoutedEventArgs e)
    {
        // ItemsControl 会把每一项设成容器的 DataContext，比在模板里绑 Tag 更稳
        if (sender is not FrameworkElement el || el.DataContext is not StoreApp app) return;
        try { await ShowDetailAsync(app); }
        catch (Exception ex) { App.Log("打开商店详情失败: " + ex.Message); }
    }

    private async Task ShowDetailAsync(StoreApp app)
    {
        var panel = new StackPanel { Spacing = 14 };

        // 头：图标 + 开发者 / 评分 / 体积
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBox = new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(14),
            Background = Res("CardBackgroundFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        };
        if (app.Icon != null) iconBox.Child = new Image { Source = app.Icon, Stretch = Stretch.UniformToFill };
        header.Children.Add(iconBox);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = app.Subtitle,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });
        info.Children.Add(new TextBlock
        {
            Text = app.MetaLine,
            FontSize = 12,
            Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });
        if (app.ActionHint.Length > 0)
        {
            info.Children.Add(new TextBlock
            {
                Text = app.ActionHint,
                FontSize = 12,
                Foreground = Res("AccentTextFillColorPrimaryBrush", new SolidColorBrush(Microsoft.UI.Colors.SteelBlue)),
            });
        }
        Grid.SetColumn(info, 1);
        header.Children.Add(info);
        panel.Children.Add(header);

        // 截图
        if (app.Screenshots.Count > 0)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            foreach (var url in app.Screenshots.Take(6))
            {
                BitmapImage bmp;
                try
                {
                    bmp = new BitmapImage(new Uri(url, UriKind.Absolute)) { DecodePixelWidth = 380 };
                }
                catch { continue; }

                strip.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Background = Res("CardBackgroundFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
                    Child = new Image { Source = bmp, Width = 178, Height = 310, Stretch = Stretch.Uniform },
                });
            }

            if (strip.Children.Count > 0)
            {
                panel.Children.Add(new ScrollViewer
                {
                    Content = strip,
                    Height = 320,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollMode = ScrollMode.Enabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollMode = ScrollMode.Disabled,
                });
            }
        }

        // 简介
        if (app.Description.Length > 0)
        {
            panel.Children.Add(new ScrollViewer
            {
                MaxHeight = 190,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = app.Description,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19,
                },
            });
        }

        // 参数
        panel.Children.Add(InfoRow("类别", app.Category));
        panel.Children.Add(InfoRow("版本", app.Version));
        panel.Children.Add(InfoRow("大小", app.SizeText));
        if (app.MinimumOs.Length > 0) panel.Children.Add(InfoRow("兼容", "需要 iOS " + app.MinimumOs + " 或更高"));
        if (app.BundleId.Length > 0) panel.Children.Add(InfoRow("标识", app.BundleId));

        var dialog = new AppDialogContent
        {
            Title = app.Name,
            Content = new ScrollViewer { Content = panel, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = L.T("StoreView.PrimaryButtonText.3e194328", "在设备上获取"),
            // 取包走 ipatool（支持指定历史版本）：Apple 关掉了第三方客户端的登录接口，
            // 自己实现购买链路已经不可行，但 ipatool 带着签名组件，能正常登录与取包。
            SecondaryButtonText = L.T("StoreView.SecondaryButtonText.40fb5fcf", "下载安装包"),
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            DefaultButton = ContentDialogButton.Primary,
        };

        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Primary) await ShowQrAsync(app);
        else if (choice == ContentDialogResult.Secondary) await DownloadIpaAsync(app);
    }

    // ---------------------------------------------------------------- 账号

    private void Account_Click(object sender, RoutedEventArgs e) => _ = AccountAsync();

    private async Task AccountAsync()
    {
        if (!IpaTool.IsAvailable)
        {
            SetStatus(L.T("StoreView.Download.M:SetStatus.2c30610d", "缺少下载组件，请重新安装应用后再试。"));
            return;
        }

        bool signedIn = false;
        try { signedIn = await IpaTool.HasSessionAsync(CancellationToken.None); } catch { }

        if (!signedIn)
        {
            if (await EnsureIpaToolLoginAsync()) UpdateAccountButton();
            return;
        }

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("StoreView.Text.38142fc7", "已登录 App Store 账号。"),
            FontSize = 14,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "下载安装包时会用这个账号向 App Store 取包，凭据只保存在本机。"
                 + "下载的包是加密包，只能在已授权该账号的设备上运行。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });

        var dialog = new AppDialogContent
        {
            Title = L.T("StoreView.Title.a23c141f", "App Store 账号"),
            Content = panel,
            PrimaryButtonText = L.T("StoreView.PrimaryButtonText.615b8010", "退出登录"),
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            try { await IpaTool.LogoutAsync(CancellationToken.None); } catch { }
            UpdateAccountButton();
            SetStatus(L.T("StoreView.M:SetStatus.aaabfddb", "已退出 App Store 账号。"));
        }
    }

    private void UpdateAccountButton()
    {
        try
        {
            if (!IpaTool.IsAvailable)
            {
                AccountBtn.Content = "登录 App Store";
                AccountBtn.IsEnabled = false;
                ToolTipService.SetToolTip(AccountBtn, "缺少下载组件，请重新安装应用。");
                return;
            }

            AccountBtn.IsEnabled = true;
            ToolTipService.SetToolTip(AccountBtn, "用自己的 Apple ID 登录，可下载最新或任意历史版本");
            _ = RefreshAccountLabelAsync();
        }
        catch { }
    }

    /// <summary>
    /// 登录态要问一次本地的 ipatool（不联网，几十毫秒），所以不能塞在构造里同步取。
    /// 读回来再改文案，避免打开页面时卡一下。
    /// </summary>
    private async Task RefreshAccountLabelAsync()
    {
        bool signedIn = false;
        try { signedIn = await IpaTool.HasSessionAsync(CancellationToken.None); } catch { }

        DispatcherQueue.TryEnqueue(() =>
        {
            try { AccountBtn.Content = signedIn ? "已登录" : "登录 App Store"; } catch { }
        });
    }

    // ---------------------------------------------------------------- 直接安装

    /// <summary>
    /// 用用户自己的 Apple ID 从 App Store 取包并装到设备上。
    ///
    /// 不重签名：下载的是 FairPlay 加密包，安装时把购买响应里的 SINF 一起交给 installd，
    /// 设备用同一账号的授权解密。所以它只在「这台设备已授权该账号」时才能跑，
    /// 也正因如此，这条链路拿不到可以脱离账号散播的包。
    /// </summary>
    private async Task InstallDirectAsync(StoreApp app)
    {
        string udid = App.SelectedDeviceUdid ?? "";
        if (udid.Length == 0)
        {
            SetStatus(L.T("StoreView.M:SetStatus.5fa15176", "请先连接设备，再使用直接安装。"));
            return;
        }

        if (!AppStoreSignIn.Service.HasSession && !await AppStoreSignIn.EnsureAsync())
            return;

        string tmp = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "imag-store-" + app.TrackId + ".ipa");

        try
        {
            SetStatus(L.T("StoreView.M:SetStatus.e92f62ea", "正在向 App Store 请求授权…"));
            var service = new AppStorePurchaseService();
            var progress = new Progress<string>(SetStatus);

            var pkg = await service.PurchaseAsync(
                AppStoreSignIn.Service.Session, app.TrackId, app.BundleId, progress, CancellationToken.None);

            SetStatus(L.T("StoreView.M:SetStatus.676ca6dd", "正在保存安装包…"));
            await System.IO.File.WriteAllBytesAsync(tmp, pkg.Bytes);

            var ipa = IpaAnalyzer.Analyze(tmp);
            if (!ipa.IsValid)
            {
                App.Log("商店包解析失败: " + ipa.Error);
                SetStatus(L.T("StoreView.M:SetStatus.2c9e4c31", "下载的安装包无法解析，请改用扫码在设备上获取。"));
                return;
            }

            // 包内的 SC_Info 是给设备用的；安装命令要的是购买响应里这一份
            if (pkg.Sinf.Length > 0) ipa.Sinf = pkg.Sinf;
            if (pkg.Metadata.Length > 0) ipa.ITunesMetadata = pkg.Metadata;

            SetStatus(L.T("JailbreakPlugin.M:SetInstallStatus.cafb5951", "正在安装…"));
            await Task.Run(() => IpaInstaller.Install(udid, ipa, (percent, stage) =>
            {
                if (percent % 5 != 0) return;
                DispatcherQueue.TryEnqueue(() => SetStatus(L.F("Apps.F.6e0f8e00", "正在安装 {0}%", "", percent)));
            }));

            SetStatus(L.F("StoreView.Download.F.d677600a", "「{0}」已安装到设备。", "", app.Name));
        }
        catch (AppStoreException ex)
        {
            SetStatus(ex.Message);
        }
        catch (Exception ex)
        {
            App.Log("商店直接安装失败: " + ex.Message);
            SetStatus(L.T("StoreView.M:SetStatus.76f63ef6", "安装失败，请稍后重试。"));
        }
        finally
        {
            try { System.IO.File.Delete(tmp); } catch { }
        }
    }

    private static Grid InfoRow(string label, string? value)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = Res("TextFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });

        var v = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
        return grid;
    }

    // ---------------------------------------------------------------- 二维码

    /// <summary>设备上获取：给一张扫码即达的二维码，不替用户碰账号。</summary>
    private Task ShowQrAsync(StoreApp app) => ShowQrAsync(app.Name, app.StoreUrl);

    private async Task ShowQrAsync(string appName, string url)
    {
        if (string.IsNullOrEmpty(url)) return;

        var stack = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };

        if (!string.IsNullOrWhiteSpace(appName))
        {
            stack.Children.Add(new TextBlock
            {
                Text = appName,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 300,
            });
        }

        stack.Children.Add(new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = QrVisual.Create(url, 236),
        });

        stack.Children.Add(new TextBlock
        {
            Text = L.T("StoreView.Text.c77fbd01", "用 iPhone 相机扫码，在设备上用你自己的 Apple ID 获取。"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 300,
            Foreground = Res("TextFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });

        stack.Children.Add(new TextBlock
        {
            Text = url,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 300,
            IsTextSelectionEnabled = true,
            Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });

        var dialog = new AppDialogContent
        {
            Title = L.T("StoreView.PrimaryButtonText.3e194328", "在设备上获取"),
            Content = stack,
            PrimaryButtonText = L.T("Account.Content.048c7b64", "复制链接"),
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            try
            {
                var dp = new DataPackage();
                dp.SetText(url);
                Clipboard.SetContent(dp);
                SetStatus(L.T("StoreView.M:SetStatus.d4d3a2ee", "链接已复制。"));
            }
            catch { }
        }
    }

    /// <summary>
    /// 状态行：空字符串时整行收起。
    /// 一直显示 `Text=""` 的 TextBlock 也会占住一行高度（再加 RowSpacing），
    /// 页面底部就会多出一条没有任何内容的空白带，看起来像一道黑边。
    /// </summary>
    private void SetStatus(string text)
    {
        // 下载进度是从子进程的输出回调里来的（线程池线程），直接写 UI 会抛跨线程异常；
        // 统一在这里转一次，调用方不必各自判断。
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => SetStatus(text));
            return;
        }

        StatusText.Text = text ?? "";
        StatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Brush Res(string key, Brush fallback)
    {
        try { return (Brush)Application.Current.Resources[key]; }
        catch { return fallback; }
    }
}
