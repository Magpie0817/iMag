using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 别人的主页（只读）：头像 / 昵称 / 头衔 / 用户 ID / 加入天数 / 等级经验 / 设备卡片。
/// 卡片不可点开详情、也没有删除按钮；对方在隐私里关掉对外展示时看不到任何设备。
/// </summary>
public sealed partial class UserProfilePage : Page
{
    private string _userName = "";
    private IReadOnlyList<MyDevice> _devices = Array.Empty<MyDevice>();
    private int _deviceCols;

    /// <summary>
    /// 是否已是好友。只有好友才拿得到完整设备字段（序列号 / UDID / ECID），
    /// 所以也只有好友的设备卡片才可点开详情；非好友的卡片一律不响应点击。
    /// 好友详情里的序列号仍然只显示后四位。
    /// </summary>
    private bool _isFriend;

    public UserProfilePage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);

        AvatarImage.ImageOpened += (_, _) => AvatarFallback.Visibility = Visibility.Collapsed;
        AvatarImage.ImageFailed += (_, _) =>
        {
            AvatarFallback.Visibility = Visibility.Visible;
            AvatarImage.Visibility = Visibility.Collapsed;
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _userName = e.Parameter as string ?? "";
        Helpers.AnimationHelper.FadeSlideIn(this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        _ = LoadAsync();
    }

    private async System.Threading.Tasks.Task LoadAsync()
    {
        // 允许调用方直接传一个 AccountProfile
        if (string.IsNullOrWhiteSpace(_userName))
        {
            StatusText.Text = "缺少用户信息";
            return;
        }

        StatusText.Text = "正在加载…";

        var profile = await AccountService.Instance.GetPublicProfileAsync(_userName);
        if (profile == null)
        {
            StatusText.Text = L.F("UserProfile.F.da7c4837", "没有找到 {0} 这个用户，或网络不可用。", "", _userName);
            NoDeviceText.Visibility = Visibility.Collapsed;
            return;
        }

        NameText.Text = profile.DisplayName;
        IdText.Text = "@" + profile.UserName;
        JoinedText.Text = profile.JoinedText;
        var bio = (profile.Bio ?? "").Replace("\r\n", "\n").TrimEnd();
        BioText.Text = string.IsNullOrWhiteSpace(bio) ? "TA 还没有填写个人简介" : bio;

        SetAvatar(profile.AvatarUrl);
        BuildFriendArea(profile);

        // 好友关系决定设备卡片能不能点（非好友只有卡片级字段，点开也没有完整信息）
        _isFriend = profile.FriendStatus == "friends";

        ApplyTitle(TitleBadge, TitleText, profile.Title, profile.TitleColor);

        int level = Math.Max(1, profile.Level);
        LevelText.Text = "等级 " + level;
        ExpText.Text = profile.Exp + " EXP";
        int inLevel = profile.Exp % 100;
        LevelBar.Value = inLevel;
        LevelHint.Text = L.F("UserProfile.F.6dc533f8", "全站第 {0} 名，连接过 {1} 台设备", "", profile.Rank, profile.Devices);

        BuildDeviceGallery(profile);

        StatusText.Text = profile.DevicePublic ? "" : "该用户已关闭对外展示，看不到 TA 的设备。";
        if (!profile.DevicePublic) NoDeviceText.Visibility = Visibility.Collapsed;
    }

    private void BuildDeviceGallery(AccountProfile profile)
    {
        _devices = profile.MyDevices;
        _deviceCols = 0;   // 设备列表变了，强制按新数量重排一次

        // 好友时服务器直接返回完整设备（无论对方是否公开）；非好友仅返回公开且连接满 3 次的设备。
        // 非好友的卡片不可点（只有卡片级字段，点开也没有完整信息），加为好友后才会变成可点。
        if (profile.MyDevices.Count == 0)
        {
            DeviceGrid.Children.Clear();
            DeviceGrid.ColumnDefinitions.Clear();
            DeviceGrid.RowDefinitions.Clear();
            NoDeviceText.Visibility = Visibility.Visible;
            NoDeviceText.Text = profile.DevicePublic
                ? "TA 还没有连接满 3 次的公开设备。"
                : "该用户已关闭对外展示。";
            DeviceGrid.Visibility = Visibility.Collapsed;
            DeviceHintText.Visibility = Visibility.Collapsed;
            return;
        }

        NoDeviceText.Visibility = Visibility.Collapsed;
        DeviceGrid.Visibility = Visibility.Visible;

        // 非好友：明确告诉用户「为什么点不开」，而不是点开一个字段全空白的详情
        DeviceHintText.Text = "加为好友后可点击设备卡片查看设备详情（序列号仅显示后四位）。";
        DeviceHintText.Visibility = _isFriend ? Visibility.Collapsed : Visibility.Visible;

        LayoutDeviceGrid();
    }

    private void DeviceGrid_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutDeviceGrid();

    /// <summary>
    /// 与他人主页的「我的设备」保持同一套布局：按实际宽度算列数、列宽用 * 等分铺满整行，
    /// 卡片随窗口宽度自动变宽/变窄，不会出现「右边空出一块、最后一张被挤到下一行」。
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

        // 列数没变时交给星号列自适应即可，避免重建整块网格（会重载图片）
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
            var card = BuildCard(_devices[i], _isFriend);
            Grid.SetColumn(card, i % cols);
            Grid.SetRow(card, i / cols);
            DeviceGrid.Children.Add(card);
        }
    }

    /// <summary>
    /// 只读卡片：设备图 + 机型 + iOS + 序列号 + 连接次数（没有删除、不可删）。
    /// <paramref name="clickable"/> 为 false 时（非好友）卡片不参与命中测试，点它不会有任何反应。
    /// </summary>
    private FrameworkElement BuildCard(MyDevice d, bool clickable)
    {
        var imageHost = new Grid { Height = 108, HorizontalAlignment = HorizontalAlignment.Stretch };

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

        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 2) };
        stack.Children.Add(imageHost);
        stack.Children.Add(new TextBlock
        {
            Text = d.ModelName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center
        });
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
                Text = string.IsNullOrWhiteSpace(d.Capacity) ? "—" : d.Capacity!.Replace(" ", ""),
                FontSize = 11,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush", Colors.Gray),
                TextAlignment = TextAlignment.Center
            }
        };
        ToolTipService.SetToolTip(capacity, "存储容量");
        stack.Children.Add(capacity);

        stack.Children.Add(new TextBlock
        {
            Text = "iOS " + (d.IosVersion ?? "未知"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            // 32 位设备（iPhone 5s 及更早）的序列号能被直接反查保修与激活信息，
            // 一律不在卡片上展示，哪怕是好友。其余机型只显示掩码后的 SN。
            Text = DeviceModelMap.Is32BitDevice(d.ProductType)
                ? "SN 不展示"
                : clickable ? "SN " + d.SerialMasked : "SN 已隐藏",
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = "已连接 " + d.ConnectCount + " 次",
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            Opacity = 0.8,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        var card = new Border
        {
            // 宽度交给外层 Grid 的星号列决定（等分铺满整行）
            Padding = new Thickness(10, 10, 10, 10),
            CornerRadius = new CornerRadius(10),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush", ColorHelper.FromArgb(255, 32, 32, 32)),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush", ColorHelper.FromArgb(255, 70, 70, 70)),
            BorderThickness = new Thickness(1),
            Child = stack
        };
        if (clickable)
        {
            ToolTipService.SetToolTip(card, "点击查看设备详情");
            card.Tapped += async (_, _) => await ShowDeviceDetailAsync(d);
        }
        else
        {
            // 非好友：整张卡片不参与命中测试 —— 点不出详情、也不会误导用户以为能点
            card.IsHitTestVisible = false;
        }

        // 外层再包一层 Grid，让卡片竖直方向撑满同一行的高度（同行等高更好看）
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0) };
        host.Children.Add(card);
        return host;
    }

    private static Brush ThemeBrush(string key, Windows.UI.Color fallback)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b) return b;
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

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

    // ---- 头像 / 好友关系操作 ----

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

    /// <summary>根据双方好友关系渲染操作区 + 好友专属的「最后活跃时间」。</summary>
    private void BuildFriendArea(AccountProfile profile)
    {
        FriendAction.Children.Clear();
        LastActiveText.Visibility = Visibility.Collapsed;

        var status = profile.FriendStatus;

        if (status == "friends")
        {
            ShowLastActive(profile.LastActive, profile.LastActiveTs);

            var del = new Button { Content = L.T("Friends.Content.28b4eda6", "删除好友"), Padding = new Thickness(12, 6, 12, 6) };
            del.Click += async (_, _) => await RemoveFriendAsync(profile.UserName);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(del);
            FriendAction.Children.Add(row);
            return;
        }

        if (status == "pending_out")
        {
            FriendAction.Children.Add(new TextBlock
            {
                Text = L.T("UserProfile.Text.f54371e9", "已发送好友申请，等待对方通过。"),
                FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        if (status == "pending_in")
        {
            FriendAction.Children.Add(new TextBlock
            {
                Text = L.T("UserProfile.Text.eabbae41", "对方向你发来了好友申请："),
                FontSize = 12
            });
            var accept = new Button { Content = L.T("Friends.Content.00335146", "接受"), Padding = new Thickness(12, 6, 12, 6) };
            accept.Click += async (_, _) => await RespondToAsync(profile.UserName, "accept");
            var reject = new Button { Content = L.T("Friends.Content.00331053", "拒绝"), Padding = new Thickness(12, 6, 12, 6) };
            reject.Click += async (_, _) => await RespondToAsync(profile.UserName, "reject");
            var block = new Button { Content = L.T("Friends.Content.002fc1aa", "屏蔽"), Padding = new Thickness(12, 6, 12, 6) };
            block.Click += async (_, _) => await RespondToAsync(profile.UserName, "block");
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(accept); row.Children.Add(reject); row.Children.Add(block);
            FriendAction.Children.Add(row);
            return;
        }

        if (status == "blocked")
        {
            FriendAction.Children.Add(new TextBlock
            {
                Text = L.T("UserProfile.Text.e2ec1aa9", "你已屏蔽该用户，对方无法再向你发送好友申请。"),
                FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap
            });
            var unblock = new Button { Content = L.T("Friends.Content.a183fa9f", "解除屏蔽"), Padding = new Thickness(12, 6, 12, 6) };
            unblock.Click += async (_, _) => await UnblockAsync(profile.UserName);
            FriendAction.Children.Add(unblock);
            return;
        }

        if (status == "blocked_by")
        {
            FriendAction.Children.Add(new TextBlock
            {
                Text = L.T("UserProfile.Text.4c0c0325", "你已被对方屏蔽，无法添加好友。"),
                FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        // none：对方允许才显示「加好友」
        if (!profile.AllowFriendRequests)
        {
            FriendAction.Children.Add(new TextBlock
            {
                Text = L.T("UserProfile.Text.d2e13ea4", "对方已关闭好友申请。"),
                FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap
            });
            return;
        }
        var add = new Button { Content = L.T("UserProfile.Content.26f633ac", "加为好友"), Padding = new Thickness(12, 6, 12, 6) };
        add.Click += async (_, _) => await AddFriendAsync(profile.UserName);
        FriendAction.Children.Add(add);
    }

    /// <summary>
    /// 显示「最后活跃」。文案与好友列表走同一个 <see cref="Helpers.Presence"/>，
    /// 时间优先用服务端时间戳 —— 两边读的都是 users.last_active，不会再出现两个值。
    /// </summary>
    private void ShowLastActive(string? raw, long timestamp)
    {
        if (!Helpers.Presence.TryParse(raw, timestamp, out _))
        {
            LastActiveText.Visibility = Visibility.Collapsed;
            return;
        }
        LastActiveText.Text = Helpers.Presence.Dotted(raw, timestamp);
        LastActiveText.Visibility = Visibility.Visible;
    }

    private async System.Threading.Tasks.Task AddFriendAsync(string userName)
    {
        StatusText.Text = "正在发送好友申请…";
        var (ok, msg) = await AccountService.Instance.SendFriendRequestAsync(userName, "");
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    /// <summary>处理收到的申请：先按用户名定位到 requestId，再 respond。</summary>
    private async System.Threading.Tasks.Task RespondToAsync(string userName, string action)
    {
        StatusText.Text = "正在处理…";
        var requests = await AccountService.Instance.GetFriendRequestsAsync();
        var req = requests.FirstOrDefault(r => string.Equals(r.UserName, userName, StringComparison.OrdinalIgnoreCase));
        if (req == null)
        {
            StatusText.Text = "没有找到对应的好友申请（可能已处理）。";
            await LoadAsync();
            return;
        }
        var (ok, msg) = await AccountService.Instance.RespondFriendRequestAsync(req.Id, action);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    private async System.Threading.Tasks.Task RemoveFriendAsync(string userName)
    {
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Friends.Content.28b4eda6", "删除好友"),
            Content = L.F("Friends.F.c8cee3c4", "确定删除与 {0} 的好友关系吗？", "", userName),
            PrimaryButtonText = L.T("Account.Content.002a9cc4", "删除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(confirm) != ContentDialogResult.Primary) return;

        StatusText.Text = "正在删除…";
        var (ok, msg) = await AccountService.Instance.DeleteFriendAsync(userName);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    private async System.Threading.Tasks.Task UnblockAsync(string userName)
    {
        StatusText.Text = "正在解除屏蔽…";
        var (ok, msg) = await AccountService.Instance.UnblockUserAsync(userName);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    /// <summary>
    /// 点设备卡片弹出的详情。仅好友可打开（非好友的卡片本身不可点，这里再兜一层，
    /// 避免将来别处误调时弹出「序列号 / UDID / ECID 全是 —」的空详情）。
    /// </summary>
    private async System.Threading.Tasks.Task ShowDeviceDetailAsync(MyDevice d)
    {
        if (!_isFriend) return;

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
        // 32 位机型的序列号可反查保修 / 激活状态，好友详情里也不给；
        // 其余机型即使好友可见，也只展示序列号后四位。
        AddRow("序列号", DeviceModelMap.Is32BitDevice(d.ProductType) ? "该机型不展示" : d.SerialMasked);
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

    // ---- 弹窗辅助（本页首次用到 ContentDialog） ----

    private async System.Threading.Tasks.Task SafeShowAsync(ContentDialog dialog)
    {
        try { await dialog.ShowAsync(); } catch { }
    }

    private async System.Threading.Tasks.Task<ContentDialogResult> SafeShowResultAsync(ContentDialog dialog)
    {
        try { return await dialog.ShowAsync(); }
        catch { return ContentDialogResult.None; }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true)
        {
            try { this.Frame.GoBack(); return; } catch { }
        }
        if (App.MainWindow is MainWindow mw) mw.CloseAccount();
    }
}
