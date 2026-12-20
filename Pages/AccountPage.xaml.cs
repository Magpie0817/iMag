using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 账户主页（简洁版）：头像 / 用户名 / 用户 ID / 等级经验，
/// 经验来源与排行榜放进弹窗，下方是「我的设备」横向画廊（连接满 3 次的设备）。
/// </summary>
public sealed partial class AccountPage : Page
{
    private static readonly Dictionary<string, string> EventNames = new()
    {
        ["device_connect"] = "连接设备",
        ["flash"] = "完成刷机",
        ["inspection_view"] = "查看验机报告",
        ["baseband_view"] = "查看基带信息"
    };

    private AccountProfile? _profile;
    private int _loadGen;   // 刷新代际：慢请求不得覆盖后来的新数据

    public AccountPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
        ApplyCollapseStates();

        // 头像加载成功就隐藏占位图标；加载失败则保留占位
        AvatarImage.ImageOpened += (_, _) => AvatarFallback.Visibility = Visibility.Collapsed;
        AvatarImage.ImageFailed += (_, _) =>
        {
            AvatarFallback.Visibility = Visibility.Visible;
            AvatarImage.Visibility = Visibility.Collapsed;
        };

        this.Loaded += (_, _) =>
        {
            Helpers.AnimationHelper.FadeSlideIn(this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
            // 连接设备 / 加经验会广播 Changed：账户页开着时也要立刻刷新，
            // 否则「断开重连已记一次」但页面上的连接次数和经验还停在旧值。
            AccountService.Instance.Changed -= OnAccountDataChanged;
            AccountService.Instance.Changed += OnAccountDataChanged;
            _ = LoadAsync();
        };
        this.Unloaded += (_, _) =>
        {
            try { AccountService.Instance.Changed -= OnAccountDataChanged; } catch { }
        };
    }

    private void OnAccountDataChanged()
    {
        try
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                if (this.IsLoaded && this.XamlRoot != null) _ = LoadAsync();
            });
        }
        catch { }
    }

    private async System.Threading.Tasks.Task LoadAsync()
    {
        int gen = ++_loadGen;
        var acc = AccountService.Instance;
        NameText.Text = acc.DisplayName;
        IdText.Text = "@" + (acc.CurrentUser?.Id ?? "—");
        JoinedText.Text = "";
        SetAvatar(acc.CurrentUser?.AvatarUrl);

        if (!acc.IsSignedIn)
        {
            StatusText.Text = "尚未登录，无法显示账户信息。";
            return;
        }

        StatusText.Text = "正在加载…";

        var profile = await acc.GetProfileAsync();
        if (gen != _loadGen) return;   // 已有更新的刷新，丢弃这次的旧结果
        if (profile == null)
        {
            StatusText.Text = OnlineGate.Banned
                ? OnlineGate.BlockedMessage
                : "加载失败，请检查网络。";
            return;
        }
        _profile = profile;

        NameText.Text = profile.DisplayName;
        IdText.Text = "@" + profile.UserName;
        SetAvatar(profile.AvatarUrl);
        ApplyTitle(TitleBadge, TitleText, profile.Title, profile.TitleColor);
        // 末尾多余换行会让页面下方凭空多出一条空行（多行简介尤其明显）
        var bio = (profile.Bio ?? "").Replace("\r\n", "\n").TrimEnd();
        BioText.Text = string.IsNullOrWhiteSpace(bio) ? "还没有个人简介" : bio;

        int level = Math.Max(1, profile.Level);
        LevelText.Text = "等级 " + level;
        ExpText.Text = profile.Exp + " EXP";

        int inLevel = profile.Exp % 100;
        LevelBar.Value = inLevel;
        LevelHint.Text = L.F("Account.F.32526325", "距离等级 {0} 还差 {1} 点经验，全站第 {2} 名", "", level + 1, 100 - inLevel, profile.Rank);
        JoinedText.Text = profile.JoinedText;

        BuildDeviceGallery(profile.MyDevices);
        _ = LoadCloudChecksAsync();
        StatusText.Text = "";
    }

    // ---- 头衔 / 简介 ----

    /// <summary>头衔颜色：金 / 蓝 / 银 / 红 / 绿（与后台一致）。</summary>
    private static (Windows.UI.Color Fg, Windows.UI.Color Bg) TitleColors(string? key) => key switch
    {
        "blue" => (ColorHelper.FromArgb(255, 120, 190, 255), ColorHelper.FromArgb(32, 76, 194, 255)),
        "silver" => (ColorHelper.FromArgb(255, 200, 206, 216), ColorHelper.FromArgb(32, 200, 206, 216)),
        "red" => (ColorHelper.FromArgb(255, 255, 140, 140), ColorHelper.FromArgb(32, 255, 107, 107)),
        "green" => (ColorHelper.FromArgb(255, 110, 220, 160), ColorHelper.FromArgb(32, 67, 209, 122)),
        _ => (ColorHelper.FromArgb(255, 245, 197, 24), ColorHelper.FromArgb(32, 245, 197, 24))
    };

    private static void ApplyTitle(Border badge, TextBlock text, string? title, string? color)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                badge.Visibility = Visibility.Collapsed;
                return;
            }
            var (fg, bg) = TitleColors(color);
            text.Text = title;
            text.Foreground = new SolidColorBrush(fg);
            badge.BorderBrush = new SolidColorBrush(fg);
            badge.Background = new SolidColorBrush(bg);
            badge.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private async void EditBio_Click(object sender, RoutedEventArgs e)
    {
        // 始终以服务器最新档案预填：编辑保存后再次打开，对话框里必须显示刚保存的新简介，
        // 而不是页面首次加载时缓存的旧值（_profile 可能因刷新竞态停留在旧值）。
        var latest = await AccountService.Instance.GetProfileAsync();
        if (latest != null) _profile = latest;

        var box = new TextBox
        {
            // 服务端统一存 \n，老数据可能还是 \r\n：两者都规整成 \n 再放进编辑框，
            // 否则 TextBox 会把 \r\n 当成两次换行，多出空行。
            Text = (_profile?.Bio ?? "").Replace("\r\n", "\n").Replace('\r', '\n'),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 120,
            MinWidth = 360,
            MaxLength = 200,
            PlaceholderText = "个人简介（最多 200 字）"
        };
        // WinUI 的 TextBox 没有 VerticalScrollBarVisibility 属性，内容超出高度时靠附加属性开滚动条
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(box);
        content.Children.Add(new TextBlock
        {
            Text = L.T("Account.Text.948f2b42", "换行直接按 Enter；最多 200 字。"),
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap
        });

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.e70af506", "编辑个人简介"),
            Content = content,
            PrimaryButtonText = L.T("Account.PrimaryButtonText.0029396f", "保存"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            // 多行输入框不设默认按钮：Enter 只用于换行，避免第一次换行就把对话框提交掉，
            // 让人误以为「第二行开始的内容没保存」。
            DefaultButton = ContentDialogButton.None,
            XamlRoot = this.XamlRoot
        };

        if (await SafeShowResultAsync(dialog) != ContentDialogResult.Primary) return;

        var (ok, msg) = await AccountService.Instance.UpdateProfileAsync(box.Text);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    /// <summary>
    /// 自助修改「用户名」(昵称)。用户 ID（主页 @ 后面那串）不在此提供修改入口，
    /// 服务端 update_profile 也只接受 displayName，永远不会改 users.username。
    /// </summary>
    private async void EditName_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            Text = _profile?.DisplayName ?? AccountService.Instance.DisplayName,
            MaxLength = 32,
            PlaceholderText = "别人看到的名字，最多 32 字"
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Account.Text.868e8212", "用户名可随时修改。\n用户 ID 注册后不可更改。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8
        });
        panel.Children.Add(box);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.bc24196b", "修改用户名"),
            Content = panel,
            PrimaryButtonText = L.T("Account.PrimaryButtonText.0029396f", "保存"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        if (await SafeShowResultAsync(dialog) != ContentDialogResult.Primary) return;

        var (ok, msg) = await AccountService.Instance.UpdateDisplayNameAsync(box.Text);
        StatusText.Text = msg;
        if (ok) await LoadAsync();   // 同时刷新标题栏账户名（AccountService.Changed 已触发）
    }

    // ---- 我的设备 ----

    private IReadOnlyList<MyDevice> _devices = Array.Empty<MyDevice>();
    private int _deviceCols;

    private void BuildDeviceGallery(IReadOnlyList<MyDevice> devices)
    {
        _devices = devices;
        _deviceCols = 0;   // 设备列表变了，强制按新数量重排一次
        DevicesCount.Text = devices.Count > 0 ? L.F("Account.F.75a645b0", "{0} 台", "", devices.Count) : "";

        if (devices.Count == 0)
        {
            DeviceGrid.Children.Clear();
            DeviceGrid.ColumnDefinitions.Clear();
            DeviceGrid.RowDefinitions.Clear();
            NoDeviceText.Visibility = Visibility.Visible;
            return;
        }

        NoDeviceText.Visibility = Visibility.Collapsed;
        LayoutDeviceGrid();
    }

    private void DeviceGrid_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutDeviceGrid();

    /// <summary>
    /// 按「我的设备」网格的实际宽度算列数，列宽用 * 等分铺满整行：
    /// 卡片随窗口宽度自动变宽/变窄，不会出现「右边空出一块、最后一张被挤到下一行」。
    /// 宽度足够时最多 7 列；不够时逐步降到 1 列。
    /// </summary>
    private void LayoutDeviceGrid()
    {
        if (_devices.Count == 0) return;

        double avail = DeviceGrid.ActualWidth;
        if (avail <= 1) return;   // 还没完成布局，等 SizeChanged 再来

        const double gap = 8;
        const double minCard = 150;                        // 卡片保证可读的最小宽度
        int maxCols = Math.Min(7, _devices.Count);          // 没那么多设备就不留空列
        int cols = (int)Math.Floor((avail + gap) / (minCard + gap));
        cols = Math.Clamp(cols, 1, Math.Max(1, maxCols));

        // 列数没变时交给星号列自适应即可，避免重建整块网格（会重载图片、丢掉按钮状态）
        if (cols == _deviceCols && DeviceGrid.Children.Count == _devices.Count) return;
        _deviceCols = cols;

        DeviceGrid.Children.Clear();
        DeviceGrid.ColumnDefinitions.Clear();
        DeviceGrid.RowDefinitions.Clear();

        for (int c = 0; c < cols; c++)
            DeviceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int rows = (_devices.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
            DeviceGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < _devices.Count; i++)
        {
            var card = BuildDeviceCard(_devices[i]);
            Grid.SetColumn(card, i % cols);
            Grid.SetRow(card, i / cols);
            DeviceGrid.Children.Add(card);
        }
    }

    private FrameworkElement BuildDeviceCard(MyDevice d)
    {
        // 上方设备图（在线取图，失败回退通用图标）
        var imageHost = new Grid
        {
            Height = 108,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var fallback = new FontIcon
        {
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Glyph = "\uE8EA",
            FontSize = 38,
            Foreground = new SolidColorBrush(Colors.Gray),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        imageHost.Children.Add(fallback);
        try
        {
            var url = DeviceImageMap.UrlFor(d.ProductType);
            if (!string.IsNullOrWhiteSpace(url))
            {
                var img = new Image { Stretch = Stretch.Uniform, Height = 104 };
                img.ImageFailed += (_, _) => { img.Visibility = Visibility.Collapsed; };
                img.ImageOpened += (_, _) => { fallback.Visibility = Visibility.Collapsed; };
                img.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url!));
                imageHost.Children.Add(img);
            }
        }
        catch { }

        var name = new TextBlock
        {
            Text = d.ModelName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        // 机型下面：小托盘显示容量，其余仍是 iOS 版本 / 序列号 / 连接次数
        var capacity = new Border
        {
            Background = ThemeBrush("CardBackgroundFillColorSecondaryBrush", ColorHelper.FromArgb(255, 48, 48, 48)),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush", ColorHelper.FromArgb(255, 80, 80, 80)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 1, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                // 容量文案按 16GB / 128GB / 1TB 的紧凑格式显示
                Text = string.IsNullOrWhiteSpace(d.Capacity) ? "—" : d.Capacity!.Replace(" ", ""),
                FontSize = 11,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush", Colors.Gray),
                TextAlignment = TextAlignment.Center
            }
        };
        ToolTipService.SetToolTip(capacity, "存储容量");

        var ios = new TextBlock
        {
            Text = "iOS " + (d.IosVersion ?? "未知"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var sn = new TextBlock
        {
            Text = "SN " + d.SerialMasked,
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var cnt = new TextBlock
        {
            Text = "已连接 " + d.ConnectCount + " 次",
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            Opacity = 0.8,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 2) };
        stack.Children.Add(imageHost);
        stack.Children.Add(name);
        stack.Children.Add(capacity);
        stack.Children.Add(ios);
        stack.Children.Add(sn);
        stack.Children.Add(cnt);

        var card = new Border
        {
            Padding = new Thickness(10, 10, 10, 10),
            CornerRadius = new CornerRadius(10),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush", ColorHelper.FromArgb(255, 32, 32, 32)),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush", ColorHelper.FromArgb(255, 70, 70, 70)),
            BorderThickness = new Thickness(1),
            Child = stack
        };
        ToolTipService.SetToolTip(card, "点击查看设备详情");

        // 右上角删除按钮
        var del = new Button
        {
            Content = "\uE711",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 10,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };
        ToolTipService.SetToolTip(del, "从我的设备中移除");
        del.Click += async (_, _) => await DeleteDeviceAsync(d);

        // 宽度交给外层 Grid 的星号列决定（等分铺满整行），这里只保证竖直方向撑满同一行的高度。
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0) };
        host.Children.Add(card);
        host.Children.Add(del);
        del.Tapped += (_, e) => e.Handled = true;
        card.Tapped += async (_, _) => await ShowDeviceDetailAsync(d);

        // 右键菜单：单独把这一台设为「不对外展示」/ 恢复
        var menu = new MenuFlyout();
        var toggle = new MenuFlyoutItem
        {
            Text = d.Hidden ? "恢复对外展示" : "不对外展示",
            Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE7B3" }
        };
        toggle.Click += async (_, _) => await ToggleDeviceHiddenAsync(d);
        menu.Items.Add(toggle);
        host.ContextFlyout = menu;

        // 已隐藏的设备加一个角标：自己能看到，但要清楚别人看不到
        if (d.Hidden)
        {
            host.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(ColorHelper.FromArgb(190, 40, 40, 40)),
                BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5, 1, 5, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = L.T("Account.Text.30d4e28a", "仅自己可见"),
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Colors.White)
                }
            });
        }

        return host;
    }

    /// <summary>切换某一台设备的对外展示状态。</summary>
    private async System.Threading.Tasks.Task ToggleDeviceHiddenAsync(MyDevice d)
    {
        var (ok, msg) = await AccountService.Instance.SetDeviceHiddenAsync(d.Udid, !d.Hidden);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    private async System.Threading.Tasks.Task DeleteDeviceAsync(MyDevice d)
    {
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.7ff9aabe", "移除设备"),
            Content = L.F("Account.F.b2550c95", "确定把 {0} 从我的设备里移除吗？\n\n只删除账号下的记录，不影响设备本身。", "", d.ModelName),
            PrimaryButtonText = L.T("Account.PrimaryButtonText.003f01d5", "移除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(confirm) != ContentDialogResult.Primary) return;

        var (ok, msg) = await AccountService.Instance.DeleteDeviceAsync(d.Udid);
        if (!ok) { StatusText.Text = msg; return; }

        await LoadAsync();
    }

    private async System.Threading.Tasks.Task ShowDeviceDetailAsync(MyDevice d)
    {
        var panel = new StackPanel { Spacing = 8 };

        void AddRow(string label, string? value)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var l = new TextBlock { Text = label, Foreground = new SolidColorBrush(Colors.Gray), FontSize = 12 };
            var v = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(l, 0);
            Grid.SetColumn(v, 1);
            row.Children.Add(l);
            row.Children.Add(v);
            panel.Children.Add(row);
        }

        AddRow("机型", d.ModelName);
        AddRow("存储容量", d.Capacity);
        AddRow("产品类型", d.ProductType);
        AddRow("iOS 版本", d.IosVersion);
        AddRow("序列号", d.Serial);
        AddRow("ECID", d.Ecid);
        AddRow("UDID", d.Udid);
        AddRow("连接次数", d.ConnectCount + " 次");
        AddRow("首次连接", d.FirstSeen);
        AddRow("最近连接", d.LastSeen);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.d130afc0", "设备详情"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot
        };
        await SafeShowResultAsync(dialog);
    }

    private async System.Threading.Tasks.Task<ContentDialogResult> SafeShowResultAsync(ContentDialog dialog)
    {
        try { return await dialog.ShowAsync(); }
        catch { return ContentDialogResult.None; }
    }

    /// <summary>取主题画刷；取不到就退回一个中性色（避免 KeyNotFoundException 崩页面）。</summary>
    private static Brush ThemeBrush(string key, Windows.UI.Color fallback)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b) return b;
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

    // ---- 折叠 ----

    private void ApplyCollapseStates()
    {
        var s = AppSettings.Instance;
        SetDevicesExpanded(!s.MyDevicesCollapsed);
        SetCloudExpanded(!s.CloudCheckCollapsed);
    }

    private void SetDevicesExpanded(bool expanded)
    {
        DevicesBody.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        DevicesChevron.Glyph = expanded ? "\uE70D" : "\uE70E";   // ChevronDown : ChevronRight
    }

    private void SetCloudExpanded(bool expanded)
    {
        CloudBody.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        CloudChevron.Glyph = expanded ? "\uE70D" : "\uE70E";
    }

    private void ToggleDevices_Click(object sender, RoutedEventArgs e)
    {
        bool expand = DevicesBody.Visibility != Visibility.Visible;
        SetDevicesExpanded(expand);
        AppSettings.Instance.MyDevicesCollapsed = !expand;
    }

    private void ToggleCloud_Click(object sender, RoutedEventArgs e)
    {
        bool expand = CloudBody.Visibility != Visibility.Visible;
        SetCloudExpanded(expand);
        AppSettings.Instance.CloudCheckCollapsed = !expand;
    }

    // ---- 云验机 ----

    private int _cloudGen;
    private IReadOnlyList<CloudCheckRecord> _cloudChecks = Array.Empty<CloudCheckRecord>();

    private async System.Threading.Tasks.Task LoadCloudChecksAsync()
    {
        int gen = ++_cloudGen;
        var acc = AccountService.Instance;
        if (!acc.IsSignedIn)
        {
            _cloudChecks = Array.Empty<CloudCheckRecord>();
            CloudList.Children.Clear();
            CloudCount.Text = "";
            NoCloudText.Text = "登录后可在这里管理云验机记录。";
            NoCloudText.Visibility = Visibility.Visible;
            return;
        }

        if (CloudList.Children.Count == 0) NoCloudText.Text = "正在加载…";
        var list = await acc.GetCloudChecksAsync();
        if (gen != _cloudGen) return;

        _cloudChecks = list;
        CloudCount.Text = list.Count > 0 ? L.F("Account.F.75a65921", "{0} 条", "", list.Count) : "";
        CloudList.Children.Clear();

        if (list.Count == 0)
        {
            NoCloudText.Text = "还没有上传过云验机记录。";
            NoCloudText.Visibility = Visibility.Visible;
            return;
        }

        NoCloudText.Visibility = Visibility.Collapsed;
        foreach (var r in list) CloudList.Children.Add(BuildCloudCard(r));
    }

    private async void RefreshCloud_Click(object sender, RoutedEventArgs e) => await LoadCloudChecksAsync();

    private void OpenCloudTool_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var tool = ToolRegistry.All.FirstOrDefault(t => t.Id == "cloud-check");
            if (tool == null) return;
            MultiTaskManager.OpenTool(tool, App.SelectedDeviceUdid);
            if (App.MainWindow is MainWindow mw) mw.ShowMultiTask();
        }
        catch (Exception ex) { App.Log("打开云验机失败（忽略）: " + ex.Message); }
    }

    private FrameworkElement BuildCloudCard(CloudCheckRecord r)
    {
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var code = new TextBlock
        {
            Text = r.Code,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 60,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(code, 0);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(r.Summary) ? "未记录机型" : r.Summary,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        info.Children.Add(new TextBlock
        {
            Text = L.F("Account.F.4441c827", "上传 {0}，{1}，{2}", "", r.CreatedText, r.ImageText, r.RemainingText),
            FontSize = 11,
            Foreground = ThemeBrush("TextFillColorSecondaryBrush", Colors.Gray)
        });
        Grid.SetColumn(info, 1);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        var copy = new Button { Content = L.T("Account.Content.177c1218", "复制码"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        copy.Click += (_, _) =>
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(r.Code);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                StatusText.Text = "查看码已复制。";
            }
            catch { }
        };

        // 分享链接与分享图：和云验机工具页同一套动作，账号主页这边不用再回工具页
        var link = new Button { Content = L.T("Account.Content.048c7b64", "复制链接"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        link.Click += (_, _) =>
            StatusText.Text = Helpers.ShareActions.CopyLink(r.Code)
                ? "分享链接已复制：" + Helpers.ShareActions.LinkFor(r.Code)
                : "复制失败，请改用复制码。";

        var pic = new Button { Content = L.T("ShareActions.Title.15a30cb5", "分享图"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        pic.Click += async (_, _) => await Helpers.ShareActions.ShowAsync(
            this.XamlRoot, r.Code, r.ExpiresAt,
            string.IsNullOrEmpty(r.ProductType) ? null : r.ProductType,
            string.IsNullOrWhiteSpace(r.Model) ? r.Summary : r.Model,
            text => StatusText.Text = text);

        var ttl = new Button { Content = L.T("Account.Content.a682d3cc", "改可见期"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        ttl.Click += async (_, _) => await EditCloudTtlAsync(r);

        var del = new Button { Content = L.T("Account.Content.002a9cc4", "删除"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        del.Click += async (_, _) => await DeleteCloudRecordAsync(r);

        actions.Children.Add(copy);
        actions.Children.Add(link);
        actions.Children.Add(pic);
        actions.Children.Add(ttl);
        actions.Children.Add(del);
        Grid.SetColumn(actions, 2);

        grid.Children.Add(code);
        grid.Children.Add(info);
        grid.Children.Add(actions);

        return new Border
        {
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush", Colors.Transparent),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush", Colors.Gray),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Child = grid
        };
    }

    private async System.Threading.Tasks.Task EditCloudTtlAsync(CloudCheckRecord r)
    {
        var options = new (string Label, int Seconds)[]
        {
            ("1 天", 86400), ("7 天", 604800), ("14 天", 1209600), ("30 天", 2592000), ("自定义", 0)
        };

        var combo = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var o in options) combo.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Seconds });
        combo.SelectedIndex = 1;

        var number = new NumberBox
        {
            Value = 6,
            Minimum = 1,
            Maximum = 180,
            Width = 120,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        var unit = new ComboBox { MinWidth = 100 };
        unit.Items.Add("小时");
        unit.Items.Add("天");
        unit.SelectedIndex = 0;

        var custom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        custom.Children.Add(number);
        custom.Children.Add(unit);

        combo.SelectionChanged += (_, _) =>
            custom.Visibility = combo.SelectedIndex == options.Length - 1 ? Visibility.Visible : Visibility.Collapsed;

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = L.F("Account.F.7d89fdb2", "查看码 {0}　{1}", "", r.Code, r.RemainingText),
            FontSize = 12,
            Foreground = ThemeBrush("TextFillColorSecondaryBrush", Colors.Gray)
        });
        body.Children.Add(combo);
        body.Children.Add(custom);
        body.Children.Add(new TextBlock
        {
            Text = L.T("Account.Text.411ea5f0", "新的到期时间从现在开始计算，最短 1 小时，最长 180 天。"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextFillColorSecondaryBrush", Colors.Gray)
        });

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.d838df00", "更改可见期"),
            Content = body,
            PrimaryButtonText = L.T("Account.PrimaryButtonText.0029396f", "保存"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(dialog) != ContentDialogResult.Primary) return;

        int seconds;
        if (combo.SelectedIndex == options.Length - 1)
        {
            double n = number.Value;
            if (double.IsNaN(n) || n <= 0) n = 6;
            seconds = unit.SelectedIndex == 1 ? (int)n * 86400 : (int)n * 3600;
        }
        else
        {
            seconds = combo.SelectedItem is ComboBoxItem { Tag: int s } ? s : 604800;
        }
        seconds = Math.Clamp(seconds, 3600, 180 * 86400);

        var (ok, msg) = await AccountService.Instance.UpdateCloudCheckTtlAsync(r.Code, seconds);
        StatusText.Text = msg;
        if (ok) await LoadCloudChecksAsync();
    }

    private async System.Threading.Tasks.Task DeleteCloudRecordAsync(CloudCheckRecord r)
    {
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.7fb42220", "删除云验机记录"),
            Content = L.F("Account.F.71729ec2", "确定删除查看码 {0} 吗？\n\n删除后这个码立即失效，对方无法再查看。", "", r.Code),
            PrimaryButtonText = L.T("Account.Content.002a9cc4", "删除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(confirm) != ContentDialogResult.Primary) return;

        var (ok, msg) = await AccountService.Instance.DeleteCloudCheckAsync(r.Code);
        StatusText.Text = msg;
        if (ok) await LoadCloudChecksAsync();
    }

    // ---- 搜索其他用户 ----

    /// <summary>搜索用户 → 点结果进入 TA 的主页（只能看设备卡片，没有详情和删除）。</summary>
    private async void SearchUsers_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox
        {
            PlaceholderText = L.T("Account.PlaceholderText.c92e6043", "输入用户 ID 或昵称"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var searchBtn = new Button { Content = L.T("Account.Content.0033b776", "搜索"), Padding = new Thickness(16, 6, 16, 6) };

        var hint = new TextBlock
        {
            Text = L.T("Account.Text.7b708ba2", "输入对方的用户 ID（@ 后的部分）或昵称"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextWrapping = TextWrapping.Wrap
        };

        var results = new StackPanel { Spacing = 2 };

        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        Grid.SetColumn(searchBtn, 1);
        searchRow.Children.Add(input);
        searchRow.Children.Add(searchBtn);

        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        panel.Children.Add(searchRow);
        panel.Children.Add(hint);
        panel.Children.Add(new ScrollViewer { Content = results, MaxHeight = 320 });

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.8b11aad5", "搜索用户"),
            Content = panel,
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot
        };

        string? picked = null;

        async System.Threading.Tasks.Task DoSearchAsync()
        {
            var q = (input.Text ?? "").Trim();
            if (q.Length == 0) { hint.Text = "请先输入用户 ID 或昵称"; return; }

            hint.Text = "正在搜索…";
            results.Children.Clear();

            var items = await AccountService.Instance.SearchUsersAsync(q);
            results.Children.Clear();

            if (items.Count == 0)
            {
                hint.Text = L.F("Account.F.3a9dcf0b", "没有找到与 {0} 匹配的用户", "", q);
                return;
            }

            hint.Text = L.F("Account.F.e6a61c78", "找到 {0} 个用户，点击可查看主页", "", items.Count);
            foreach (var it in items)
            {
                results.Children.Add(BuildSearchRow(it, () =>
                {
                    picked = it.UserName;
                    try { dialog.Hide(); } catch { }
                }));
            }
        }

        searchBtn.Click += async (_, _) => await DoSearchAsync();
        input.KeyDown += async (_, ev) =>
        {
            if (ev.Key == Windows.System.VirtualKey.Enter) await DoSearchAsync();
        };

        await SafeShowResultAsync(dialog);

        if (!string.IsNullOrEmpty(picked))
        {
            try { this.Frame?.Navigate(typeof(UserProfilePage), picked); }
            catch (Exception ex) { App.Log("打开用户主页失败: " + ex.Message); }
        }
    }

    private FrameworkElement BuildSearchRow(UserSearchEntry it, Action onPick)
    {
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        nameLine.Children.Add(new TextBlock
        {
            Text = it.DisplayName,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(it.Title)) nameLine.Children.Add(MakeTitleBadge(it.Title, it.TitleColor));

        var textCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(nameLine);
        textCol.Children.Add(new TextBlock
        {
            Text = it.SubText,
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray)
        });
        if (!string.IsNullOrWhiteSpace(it.Bio))
        {
            textCol.Children.Add(new TextBlock
            {
                Text = it.Bio,
                FontSize = 12,
                Foreground = new SolidColorBrush(Colors.Gray),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
        }

        var chevron = new FontIcon
        {
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Glyph = "\uE76C",
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(textCol, 0);
        Grid.SetColumn(chevron, 1);
        row.Children.Add(textCol);
        row.Children.Add(chevron);

        var btn = new Button
        {
            Content = row,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 8, 10, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        btn.Click += (_, _) => onPick();
        return btn;
    }

    /// <summary>搜索 / 列表里用的头衔小徽章。</summary>
    private static Border MakeTitleBadge(string title, string? color)
    {
        var (fg, bg) = TitleColors(color);
        return new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 0, 5, 0),
            BorderBrush = new SolidColorBrush(fg),
            Background = new SolidColorBrush(bg),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = title, FontSize = 10, Foreground = new SolidColorBrush(fg) }
        };
    }

    // ---- 弹窗：经验来源 / 排行榜 ----

    private async void ShowBreakdown_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 8 };

        if (_profile == null || _profile.Breakdown.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Account.Text.1f15b80c", "还没有获得经验。连接设备、刷机、查看验机报告都能增加经验。"),
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.F("Account.F.2c8db0e7", "总经验 {0}，全站第 {1} 名，连接设备 {2} 台", "", _profile.Exp, _profile.Rank, _profile.Devices),
                FontSize = 12,
                Foreground = new SolidColorBrush(Colors.Gray)
            });

            foreach (var kv in _profile.Breakdown.OrderByDescending(k => k.Value.Total))
            {
                var name = EventNames.TryGetValue(kv.Key, out var n) ? n : kv.Key;
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new TextBlock { Text = name };
                var right = new TextBlock
                {
                    Text = L.F("Account.F.ae082bff", "{0} 次　+{1}", "", kv.Value.Times, kv.Value.Total),
                    Foreground = new SolidColorBrush(Colors.Gray)
                };
                Grid.SetColumn(left, 0);
                Grid.SetColumn(right, 1);
                row.Children.Add(left);
                row.Children.Add(right);
                panel.Children.Add(row);
            }

            panel.Children.Add(new TextBlock
            {
                Text = L.T("Account.Text.4ed4bf3b", "规则：连接设备 +10（每天 20 次）、刷机 +50（5 次）、验机报告 +5、基带信息 +3。满 100 经验升 1 级。"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Colors.Gray),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }

        await ShowDialogAsync(L.T("Account.M:ShowDialogAsync.269c7480", "经验来源"), panel);
    }

    private async void ShowLeaderboard_Click(object sender, RoutedEventArgs e)
    {
        string? picked = null;      // 点击榜单里的用户名 → 关掉弹窗后跳到对方主页
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Account.Text.c8a97e48", "正在加载…"),
            Foreground = new SolidColorBrush(Colors.Gray)
        });

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.c11cd6e5", "经验排行榜"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot
        };

        var showTask = SafeShowAsync(dialog);

        var items = await AccountService.Instance.GetLeaderboardAsync(50);
        panel.Children.Clear();

        if (items.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Account.Text.2fa3cc16", "暂无排行数据"),
                Foreground = new SolidColorBrush(Colors.Gray)
            });
        }
        else
        {
            var myName = _profile?.UserName;
            foreach (var it in items)
            {
                bool isMe = !string.IsNullOrEmpty(myName) && it.UserName == myName;

                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(4, 5, 4, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var rank = new TextBlock
                {
                    Text = "#" + it.Rank,
                    Foreground = new SolidColorBrush(it.Rank <= 3 ? Colors.Goldenrod : Colors.Gray),
                    FontWeight = it.Rank <= 3 ? FontWeights.SemiBold : FontWeights.Normal
                };
                var nameWrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

                // 用户名做成可点击的文字按钮（HyperlinkButton 在本项目里易触发原生崩溃，
                // 这里用无边框 Button，和「搜索用户」结果行保持同一套交互）。
                var userName = it.UserName;
                var nameBtn = new Button
                {
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Margin = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new TextBlock
                    {
                        Text = it.DisplayName + (isMe ? "（我）" : ""),
                        FontWeight = isMe ? FontWeights.SemiBold : FontWeights.Normal,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                ToolTipService.SetToolTip(nameBtn, "查看 @" + userName + " 的主页");
                nameBtn.Click += (_, _) =>
                {
                    if (string.IsNullOrWhiteSpace(userName)) return;
                    picked = userName;
                    try { dialog.Hide(); } catch { }
                };
                nameWrap.Children.Add(nameBtn);

                if (!string.IsNullOrWhiteSpace(it.Title))
                {
                    var (fg, bg) = TitleColors(it.TitleColor);
                    var badge = new Border
                    {
                        CornerRadius = new CornerRadius(5),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(5, 0, 5, 0),
                        BorderBrush = new SolidColorBrush(fg),
                        Background = new SolidColorBrush(bg),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = it.Title,
                            FontSize = 10,
                            Foreground = new SolidColorBrush(fg)
                        }
                    };
                    nameWrap.Children.Add(badge);
                }
                var exp = new TextBlock
                {
                    Text = $"Lv.{it.Level}　{it.Exp}",
                    Foreground = new SolidColorBrush(Colors.Gray),
                    FontSize = 12
                };

                Grid.SetColumn(rank, 0);
                Grid.SetColumn(nameWrap, 1);
                Grid.SetColumn(exp, 2);
                row.Children.Add(rank);
                row.Children.Add(nameWrap);
                row.Children.Add(exp);

                if (isMe) row.Background = new SolidColorBrush(ColorHelper.FromArgb(28, 0, 120, 215));
                panel.Children.Add(row);
            }
        }

        await showTask;

        // 弹窗关闭后再导航，避免在 ContentDialog 还开着时换页导致 XamlRoot 悬空。
        if (!string.IsNullOrEmpty(picked))
        {
            try { this.Frame?.Navigate(typeof(UserProfilePage), picked); }
            catch (Exception ex) { App.Log("从排行榜打开用户主页失败: " + ex.Message); }
        }
    }

    private async System.Threading.Tasks.Task SafeShowAsync(ContentDialog dialog)
    {
        try { await dialog.ShowAsync(); } catch { }
    }

    // ---- 头像 / 好友入口 ----

    private void SetAvatar(string? url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                AvatarFallback.Visibility = Visibility.Visible;
                AvatarImage.Visibility = Visibility.Collapsed;
                AvatarImage.Source = null;
                return;
            }
            AvatarImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url!));
            AvatarImage.Visibility = Visibility.Visible;
        }
        catch
        {
            AvatarFallback.Visibility = Visibility.Visible;
            AvatarImage.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenFriends_Click(object sender, RoutedEventArgs e)
    {
        try { this.Frame?.Navigate(typeof(FriendsPage)); }
        catch (Exception ex) { App.Log("打开好友页失败: " + ex.Message); }
    }

    private async void UploadAvatar_Click(object sender, RoutedEventArgs e)
    {
        var acc = AccountService.Instance;
        if (!acc.IsSignedIn) { StatusText.Text = "请先登录后再上传头像。"; return; }
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".gif");
            picker.FileTypeFilter.Add(".webp");
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary;

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            StatusText.Text = "正在读取图片…";
            byte[] bytes;
            using (var raStream = await file.OpenReadAsync())
            {
                using var dr = new Windows.Storage.Streams.DataReader(raStream.GetInputStreamAt(0));
                await dr.LoadAsync((uint)raStream.Size);
                bytes = new byte[raStream.Size];
                dr.ReadBytes(bytes);
            }

            string ext = (file.FileType ?? ".jpg").TrimStart('.').ToLowerInvariant();
            if (ext == "jpeg") ext = "jpg";   // 服务端按文件头识别类型，ext 仅作提示

            StatusText.Text = "正在上传头像…";
            var (ok, msg, url) = await acc.UploadAvatarAsync(bytes, ext);
            StatusText.Text = msg;
            if (ok && !string.IsNullOrWhiteSpace(url)) SetAvatar(url);   // 即时预览
        }
        catch (Exception ex)
        {
            App.Log("上传头像失败: " + ex.Message);
            StatusText.Text = "上传头像失败，请稍后重试。";
        }
    }

    private async void DeleteAvatar_Click(object sender, RoutedEventArgs e)
    {
        var acc = AccountService.Instance;
        if (!acc.IsSignedIn) { StatusText.Text = "请先登录。"; return; }
        StatusText.Text = "正在删除头像…";
        var (ok, msg) = await acc.DeleteAvatarAsync();
        StatusText.Text = msg;
        if (ok) SetAvatar(null);   // 恢复默认占位
    }

    private System.Threading.Tasks.Task ShowDialogAsync(string title, object content)    {
        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = title,
            Content = content,
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot
        };
        return SafeShowAsync(dialog);
    }

    // ---- 底部操作 ----

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        AccountService.Instance.SignOut();
        try { this.Frame?.Navigate(typeof(LoginPage)); } catch { }
    }

    /// <summary>
    /// 更改密码：用原密码（或申诉拿到的临时密码）校验，再设新密码。
    /// 改密后所有会话失效，所以成功后强制退出并跳回登录页，用新密码重新登录。
    /// </summary>
    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        var oldBox = new PasswordBox { PlaceholderText = L.T("Account.PlaceholderText.4c77d976", "当前密码（申诉拿到的临时密码填这里）"), Width = 300 };
        var newBox = new PasswordBox { PlaceholderText = L.T("Account.PlaceholderText.fa219ef1", "新密码（至少 8 位）"), Width = 300 };
        var confirmBox = new PasswordBox { PlaceholderText = L.T("Account.PlaceholderText.0163f485", "再次输入新密码"), Width = 300 };
        var tip = new TextBlock { Text = "", FontSize = 12, Foreground = new SolidColorBrush(Colors.Red), TextWrapping = TextWrapping.Wrap };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(oldBox);
        panel.Children.Add(newBox);
        panel.Children.Add(confirmBox);
        panel.Children.Add(tip);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Account.Title.e64ea210", "更改密码"),
            Content = panel,
            PrimaryButtonText = L.T("Account.PrimaryButtonText.47d82161", "确认修改"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        if (await SafeShowResultAsync(dialog) != ContentDialogResult.Primary) return;

        var oldP = oldBox.Password;
        var newP = newBox.Password;
        var confirmP = confirmBox.Password;
        if (string.IsNullOrEmpty(oldP) || string.IsNullOrEmpty(newP))
        {
            StatusText.Text = "请填写当前密码与新密码。";
            return;
        }
        if (newP.Length < 8)
        {
            StatusText.Text = "新密码至少 8 位。";
            return;
        }
        if (newP != confirmP)
        {
            StatusText.Text = "两次输入的新密码不一致。";
            return;
        }

        StatusText.Text = "正在修改密码…";
        var (ok, msg) = await AccountService.Instance.ChangePasswordAsync(oldP, newP);
        StatusText.Text = msg;
        if (!ok) return;

        // 改密后所有会话失效，必须重新登录
        await System.Threading.Tasks.Task.Delay(700);
        AccountService.Instance.SignOut();
        try { this.Frame?.Navigate(typeof(LoginPage)); } catch { }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.CloseAccount();
        else if (Frame.CanGoBack) Frame.GoBack();
    }
}
