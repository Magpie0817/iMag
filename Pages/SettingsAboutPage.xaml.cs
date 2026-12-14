using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

public sealed partial class SettingsAboutPage : Page
{
    public SettingsAboutPage()
    {
        this.InitializeComponent();

        try { VersionText.Text = L.F("SettingsAbout.F.b3ee5d04", "版本 {0}", "", BuildVersion.Version); }
        catch { VersionText.Text = "版本 未知"; }

        try { BuildText.Text = L.F("SettingsAbout.F.1c4e73b3", "编译日期 20{0}", "", BuildVersion.Date); }
        catch { BuildText.Text = "编译日期 未知"; }

        try { TimeText.Text = L.F("SettingsAbout.F.5af1d091", "编译时间 {0}", "", BuildVersion.BuildTime); }
        catch { TimeText.Text = "编译时间 未知"; }

        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        // 只有商店安装的包才有商店页面可跳；未打包的调试版隐藏这个按钮
        StoreButton.Visibility = AppEnvironment.IsPackaged ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Store_Click(object sender, RoutedEventArgs e)
    {
        StoreButton.IsEnabled = false;
        try { await AppEnvironment.OpenStorePageAsync(); }
        finally { StoreButton.IsEnabled = true; }
    }

    // ---- 推荐 iMag：用本机使用记录生成分享图 ----

    private int _recommendSeed;

    private async void Recommend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        btn.IsEnabled = false;
        try
        {
            var stats = await BuildStatsAsync();
            if (stats == null)
            {
                var tip = new AppDialogContent
                {
                    RequestedTheme = ThemeHelper.DialogTheme(),
                    Title = L.T("SettingsAbout.Title.334b98ca", "推荐 iMag"),
                    Content = L.T("SettingsAbout.Content.713b703d", "推荐图使用账号里的连接记录，登录后即可生成。"),
                    CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                    XamlRoot = this.XamlRoot,
                };
                await tip.ShowAsync();
                return;
            }

            var logo = await ShareCard.LoadLogoAsync();

            // 每次点进来换一个组合：配色 4 种 × 版式 3 种
            _recommendSeed++;

            var card = RecommendCard.Build(stats, logo, _recommendSeed);

            // 截图要等卡片真的挂进界面（见 CardCapture 的注释），
            // 所以这里先只建卡片，等弹窗的预览排好版再拍
            byte[]? png = null;

            // ★ 截图用的是一份**新建**的卡片：预览那张被 Viewbox 缩到 300 宽，
            //   拍它只会得到 300px 的光栅再放大（这就是「推荐图分辨率过低」）。
            System.Threading.Tasks.Task<byte[]> ShootAsync()
                => CardCapture.RenderAsync(RecommendCard.Build(stats, logo, _recommendSeed),
                                           RecommendCard.Width, RecommendCard.Height);

            // ★ 预览尺寸必须是死值：Viewbox 的高度由宽度决定，宽度若再受滚动条 / 对话框
            //   自适应宽度影响，两者会互相追着改，最终 XAML 抛 LayoutCycleException（0x802B0014）。
            //   详见 Helpers/SharePreview.cs 的注释。
            double previewMaxH = SharePreview.AvailableHeight(this.XamlRoot, 400, 320);
            var preview = SharePreview.Create(card, RecommendCard.Width, RecommendCard.Height, 300, previewMaxH);

            var hint = new TextBlock
            {
                Text = L.T("ShareActions.Text.e9de42cb", "正在生成图片…"),
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            };

            var again = new Button { Content = L.T("ShareActions.Content.1a2e6d92", "换一张"), Padding = new Thickness(18, 5, 18, 5) };
            var copy = new Button { Content = L.T("ShareActions.Content.046cd006", "复制图片"), Padding = new Thickness(18, 5, 18, 5) };
            var save = new Button
            {
                Content = L.T("ShareActions.Content.cba80828", "保存图片"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Padding = new Thickness(18, 5, 18, 5),
            };

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            buttons.Children.Add(save);
            buttons.Children.Add(copy);
            buttons.Children.Add(again);

            var content = new StackPanel { Spacing = 12 };
            // 预览尺寸已经是确定值（见 SharePreview），不需要再套 ScrollViewer ——
            // 嵌套滚动条 + 高度随宽度变的元素是布局循环的经典组合。
            content.Children.Add(preview);
            content.Children.Add(buttons);
            content.Children.Add(hint);

            var dialog = new AppDialogContent
            {
                RequestedTheme = ThemeHelper.DialogTheme(),
                Title = L.T("SettingsAbout.Title.334b98ca", "推荐 iMag"),
                Content = content,
                CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
                XamlRoot = this.XamlRoot,
            };

            // 预览进树（Loaded）之后再截图 —— 游离元素调 RenderTargetBitmap 必抛
            // E_INVALIDARG，这就是之前「推荐图生成失败」的直接原因
            preview.Loaded += async (_, _) =>
            {
                if (png != null) return;
                try
                {
                    // 等弹窗进场动画结束：动画期间截图可能拍到半透明的画面
                    await System.Threading.Tasks.Task.Delay(260);

                    png = await ShootAsync();
                    bool copied = await ShareActions.CopyImageAsync(png);
                    hint.Text = copied ? "已复制到剪贴板，可直接粘贴发送。" : "可保存后再发送。";
                }
                catch (Exception ex)
                {
                    App.Log("推荐图渲染失败: " + ex.Message);
                    hint.Text = "图片生成失败，请稍后重试。";
                }
            };

            copy.Click += async (_, _) =>
            {
                try
                {
                    png ??= await ShootAsync();
                    bool ok = await ShareActions.CopyImageAsync(png);
                    hint.Text = ok ? "已复制到剪贴板。" : "复制失败，请改用保存图片。";
                }
                catch (Exception ex)
                {
                    App.Log("推荐图复制失败: " + ex.Message);
                    hint.Text = "复制失败，请改用保存图片。";
                }
            };

            save.Click += async (_, _) =>
            {
                try
                {
                    png ??= await ShootAsync();
                    if (await ShareActions.SavePngAsync(png, "iMag-推荐"))
                    {
                        hint.Text = "已保存。";
                        dialog.Hide();
                    }
                }
                catch (Exception ex)
                {
                    App.Log("推荐图保存失败: " + ex.Message);
                    hint.Text = "保存失败，请稍后重试。";
                }
            };

            again.Click += async (_, _) =>
            {
                again.IsEnabled = false;
                try
                {
                    _recommendSeed++;
                    var next = RecommendCard.Build(stats, logo, _recommendSeed);
                    preview.Child = next;        // 先换上：让用户立刻看到新的一张
                    preview.UpdateLayout();
                    var nextPng = await ShootAsync();
                    png = nextPng;
                    bool ok = await ShareActions.CopyImageAsync(nextPng);
                    hint.Text = ok ? "已换一张，并复制到剪贴板。" : "已换一张。";
                }
                catch (Exception ex) { App.Log("推荐图换一张失败: " + ex.Message); }
                finally { again.IsEnabled = true; }
            };

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("生成推荐图失败: " + ex.Message);
        }
        finally { btn.IsEnabled = true; }
    }

    /// <summary>推荐图上的数字全部来自账号档案；未登录时没有可用的真实数字，就不生成。</summary>
    private static async System.Threading.Tasks.Task<RecommendStats?> BuildStatsAsync()
    {
        if (!AccountService.Instance.IsSignedIn) return null;

        var profile = await AccountService.Instance.GetProfileAsync();
        if (profile == null) return null;

        return new RecommendStats
        {
            Connects = profile.Connects,
            Devices = profile.Devices,
            Level = profile.Level,
            Exp = profile.Exp,
            Rank = profile.Rank,
            JoinedDays = profile.JoinedDays,
            Nickname = profile.DisplayName,
        };
    }

    // ---- 版本号连点 7 次解锁「开发人员选项」----
    private int _versionTapCount;
    private DateTime _lastVersionTap;

    private async void VersionText_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // 只有「已登录 + 令牌没被服务器拒绝 + 后台给这个账号开了权限」才响应。
        // 未登录、普通账号、登录态失效：连计数都不走，点了完全没反应（不弹提示、不闪）。
        if (!DeveloperAccess.Allowed) return;

        var s = AppSettings.Instance;

        var now = DateTime.UtcNow;
        if ((now - _lastVersionTap).TotalSeconds > 3) _versionTapCount = 0; // 间隔过长则重新计数
        _lastVersionTap = now;
        _versionTapCount++;

        if (_versionTapCount < 7) return;
        _versionTapCount = 0;

        bool firstUnlock = !s.DeveloperOptionsUnlocked;

        // 7 连点 = 直接打开开发者模式（不再是「只解锁入口还要再进设置点一次」）
        s.DeveloperOptionsUnlocked = true;
        s.DeveloperMode = true;

        Helpers.DeveloperAccess.Enforce();
        bool opened = s.DeveloperMode;

        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = opened ? "开发者模式已打开" : "尚未获得开发者权限",
                Content = opened
                    ? "全部功能已解锁。\n退出登录后自动关闭。"
                    : "当前账号没有开发者权限。",
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { App.Log("显示开发者模式提示失败（忽略）: " + ex.Message); }
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        try
        {
            if (tag == "agreement") { await UserAgreement.ShowAsync(this.XamlRoot); return; }
            if (tag == "privacy") { await PrivacyPolicy.ShowAsync(this.XamlRoot); return; }
            if (tag == "changelog") { await ShowChangelogAsync(); return; }
            if (Uri.TryCreate(tag, UriKind.Absolute, out var uri))
                await Windows.System.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex) { App.Log("关于页链接打开失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 更新日志：从服务器取【当前这个版本】的日志（不是最新的），没有就显示「暂无」。
    /// 以前是直接跳官网，看不到"我这个版本改了什么"。
    /// </summary>
    private async System.Threading.Tasks.Task ShowChangelogAsync()
    {
        var body = new TextBlock
        {
            Text = L.T("SettingsAbout.Text.1e6a5870", "正在从服务器获取…"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = "更新日志，" + BuildVersion.Version,
            Content = new ScrollViewer { Content = body, MaxHeight = 420, MinWidth = 420 },
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot
        };

        // 先把弹窗挂出来（网络慢时不至于界面没反应），再异步填内容
        var showTask = ShowSafeAsync(dialog);

        try
        {
            var (ok, text) = await RemoteConfig.GetChangelogAsync(BuildVersion.Version);
            // 封禁态下 GetChangelogAsync 直接返回 (false, "")；这里必须说清是账号被停用，
            // 否则又变成一句「无法连接服务器 / 请检查网络」，和封禁提示对不上。
            body.Text = OnlineGate.Banned
                ? OnlineGate.BlockedMessage
                : !ok
                    ? "无法获取更新日志，请检查网络。"
                    : (string.IsNullOrWhiteSpace(text) ? "暂无" : text);
        }
        catch (Exception ex)
        {
            body.Text = "获取失败：" + ex.Message;
        }

        await showTask;
    }

    private async System.Threading.Tasks.Task ShowSafeAsync(ContentDialog dialog)
    {
        try { await dialog.ShowAsync(); } catch { }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true)
            this.Frame.GoBack();
    }
}
