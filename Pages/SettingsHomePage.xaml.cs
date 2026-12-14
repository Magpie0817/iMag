using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

public sealed partial class SettingsHomePage : Page
{
    // 新增的 x:Name：沙箱里 XamlCompiler 不参与编译，只能 FindName 取
    private TextBlock? _languageTitle;
    private TextBlock? _languageHint;
    private WrapPanel? _languageFlagsPanel;

    public SettingsHomePage()
    {
        this.InitializeComponent();

        // 头像加载成功就隐藏占位图标；失败回退占位（与账户主页同一套逻辑）。
        AccountAvatarImage.ImageOpened += (_, _) => AccountAvatarFallback.Visibility = Visibility.Collapsed;
        AccountAvatarImage.ImageFailed += (_, _) =>
        {
            AccountAvatarFallback.Visibility = Visibility.Visible;
            AccountAvatarImage.Visibility = Visibility.Collapsed;
        };

        _languageTitle = FindName("LanguageTitle") as TextBlock;
        _languageHint = FindName("LanguageHint") as TextBlock;
        _languageFlagsPanel = FindName("LanguageFlagsPanel") as WrapPanel;

        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;

        LoadLanguageFlags();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 从子页返回 / 从别的页面切回时，一律把悬停高亮清掉，
        // 否则上一次点击留下的 PointerOver 态会一直挂在卡片上（「一直是阴影」）。
        SetAccountHover(false);

        // 账户（登录 / 退出）入口常显：开发者模式的准入规则是「登录 + 后台授权」，
        // 隐藏登录入口会让新用户无法登录、已登录用户无法退出，属于死锁。
        BtnAccount.Visibility = Visibility.Visible;
        AccountSeparator.Visibility = Visibility.Visible;

        // 「开发人员选项」入口可见性（在「关于」页版本号连点 7 次解锁）。
        // 除了解锁标记，还要过一遍准入：标记是持久化的，退出登录后可能还没被清掉。
        DevSection.Visibility = AppSettings.Instance.DeveloperOptionsUnlocked && DeveloperAccess.Allowed
            ? Visibility.Visible : Visibility.Collapsed;

        UpdateAccountCard();

        // 标签页面打开时：平滑淡入 + 轻微上滑。Composition 动画，重复进入/返回均可被打断。
        AnimationHelper.FadeSlideIn(this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);

        // 头像要联网拉最新档案，放到入场动画之后再 await，避免页面被快速切走时还在动画。
        await RefreshAvatarAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => SetAccountHover(false);

    /// <summary>只改高亮层的可见性，不改卡片 Background，避免任何常驻灰底。</summary>
    private void SetAccountHover(bool on)
    {
        try
        {
            if (AccountHoverLayer != null)
                AccountHoverLayer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }

    private void AccountCard_PointerEntered(object sender, PointerRoutedEventArgs e) => SetAccountHover(true);

    private void AccountCard_PointerExited(object sender, PointerRoutedEventArgs e) => SetAccountHover(false);

    private void AccountCard_PointerCanceled(object sender, PointerRoutedEventArgs e) => SetAccountHover(false);

    private void AccountCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => SetAccountHover(false);

    // 触摸：抬手即清掉高亮（触屏没有真正的 hover，别让灰底留到下一次进入页面）。
    // 鼠标抬手时指针仍停在卡片上，必须保持 hover，否则会出现「点一下高亮就消失」。
    private void AccountCard_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // 用字符串比较避免对 PointerDeviceType 枚举所在命名空间的依赖（不同 SDK 版本位置不同）
        if (string.Equals(e.Pointer.PointerDeviceType.ToString(), "Touch", StringComparison.OrdinalIgnoreCase))
            SetAccountHover(false);
    }

    /// <summary>顶部账户卡片：已登录显示用户名，未登录显示「iMarth账户」。</summary>
    private void UpdateAccountCard()
    {
        try
        {
            bool signedIn = AccountService.Instance.IsSignedIn;
            AccountNameText.Text = signedIn
                ? AccountService.Instance.DisplayName
                : "iMarth账户";

            AccountIdText.Text = signedIn
                ? "@" + (AccountService.Instance.CurrentUser?.Id ?? "")
                : "未登录";

            AccountHintText.Text = OnlineGate.Banned
                ? "已封禁，点击查看"
                : signedIn ? "点击查看我的主页" : "点击登录";
        }
        catch { }
    }

    /// <summary>
    /// 设置页头像：登录快照里的 AvatarUrl 可能不是最新（上传头像后不会回写快照），
    /// 所以优先拉一次服务器档案取最新头像地址；失败再用快照兜底。
    /// </summary>
    private async System.Threading.Tasks.Task RefreshAvatarAsync()
    {
        var acc = AccountService.Instance;
        if (!acc.IsSignedIn) { SetAvatar(null); return; }

        string? url = acc.CurrentUser?.AvatarUrl;
        try
        {
            var profile = await acc.GetProfileAsync();
            if (profile != null) url = profile.AvatarUrl;
        }
        catch { /* 网络失败不影响设置页，退回快照 */ }

        SetAvatar(url);
    }

    private void SetAvatar(string? url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                AccountAvatarImage.Source = null;
                AccountAvatarImage.Visibility = Visibility.Collapsed;
                AccountAvatarFallback.Visibility = Visibility.Visible;
                return;
            }

            AccountAvatarImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url!));
            AccountAvatarImage.Visibility = Visibility.Visible;
            AccountAvatarFallback.Visibility = Visibility.Collapsed;
        }
        catch
        {
            AccountAvatarFallback.Visibility = Visibility.Visible;
            AccountAvatarImage.Visibility = Visibility.Collapsed;
        }
    }

    private void AccountCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // 点击后马上复位：导航离开时 PointerExited 不一定会送达（弹窗/页面切换会吞掉），
        // 不清就会在返回设置时看到一张「一直高亮」的卡片。
        SetAccountHover(false);
        try
        {
            if (App.MainWindow is MainWindow mw) mw.OpenAccountFromSettings();
        }
        catch (Exception ex) { App.Log("从设置打开账户页失败（忽略）: " + ex.Message); }
    }

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        var target = btn.Tag?.ToString() switch
        {
            "Personal" => typeof(SettingsPersonalPage),
            "Visual" => typeof(SettingsVisualPage),      // 兼容旧入口
            "Update" => typeof(SettingsUpdatePage),
            "Privacy" => typeof(SettingsPrivacyPage),
            "Tray" => typeof(SettingsTrayPage),
            "Firmware" => typeof(SettingsFirmwarePage),
            "Device" => typeof(SettingsDevicePage),
            "Plugins" => typeof(SettingsPluginsPage),
            "Dev" => typeof(SettingsDevPage),
            "About" => typeof(SettingsAboutPage),
            "Feedback" => typeof(FeedbackPage),
            _ => null
        };

        if (target != null)
        {
            try { this.Frame?.Navigate(target); }
            catch (Exception ex) { App.Log("设置子页导航失败（忽略）: " + ex.Message); }
        }
    }

    // ------------------------------------------------------------------ 界面语言（国旗排）

    /// <summary>
    /// 设置页最下方的国旗排：只列「已适配」的语言，点哪面旗就切到哪种语言并立即生效。
    /// 按钮做小（只放旗帜），每排最多 8 面，放不下自动换行；当前生效语言高亮边框。
    /// </summary>
    private void LoadLanguageFlags()
    {
        try
        {
            if (_languageTitle != null)
                _languageTitle.Text = L.T("Settings.Language.Title", "界面语言", "Language");

            if (_languageHint != null)
            {
                _languageHint.Text = L.UsingFallback
                    ? L.T("Settings.Language.Missing",
                        "当前语言文件缺失或读不到，界面已回落为简体中文。",
                        "The selected language file is missing, so the app fell back to Simplified Chinese.")
                    : L.T("Settings.Language.Hint",
                        "点击旗帜切换界面语言，立即生效；其它已打开的页面重新进入后全部生效。",
                        "Tap a flag to switch the interface language. It applies right away; reopen other pages to refresh them.");
            }

            var panel = _languageFlagsPanel;
            if (panel == null) return;
            panel.Children.Clear();

            foreach (var lang in L.Available)
            {
                bool active = string.Equals(lang.Code, L.Current, StringComparison.OrdinalIgnoreCase);
                panel.Children.Add(BuildFlag(lang, active));
            }
        }
        catch { }
    }

    /// <summary>一面旗：32x21 的旗帜图，加载失败或没有图时显示语言代码字母；悬停看语言名。</summary>
    private Button BuildFlag(LangOption lang, bool active)
    {
        string flagCode = LangCatalog.FlagOf(lang.Code);
        string badge = LangCatalog.FlagBadge(lang.Code);

        var flagGrid = new Grid { Width = 32, Height = 21 };
        var codeText = new TextBlock
        {
            Text = lang.Code.ToUpperInvariant(),
            FontSize = 9,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        flagGrid.Children.Add(codeText);

        if (flagCode.Length > 0)
        {
            try
            {
                var img = new Image
                {
                    Width = 32,
                    Height = 21,
                    Stretch = Stretch.UniformToFill,
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/Flags/" + flagCode + ".png")),
                };
                img.ImageFailed += (s, e) => img.Visibility = Visibility.Collapsed;
                img.Loaded += (s, e) =>
                {
                    if (img.Visibility == Visibility.Visible && img.ActualWidth > 1)
                        codeText.Visibility = Visibility.Collapsed;
                };
                flagGrid.Children.Add(img);
            }
            catch { }
        }

        // 角标（如 TW）：右下角一小块
        if (badge.Length > 0)
        {
            flagGrid.Children.Add(new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = 0.72 },
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(2, 0, 2, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 1, 1),
                Child = new TextBlock
                {
                    Text = badge,
                    FontSize = 7,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                },
            });
        }

        var brush = (Brush)Application.Current.Resources["AppAccentBrush"];
        var btn = new Button
        {
            Content = flagGrid,
            Tag = lang.Code,
            Width = 44,
            Height = 36,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 2, 2, 2),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = active
                ? brush
                : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(active ? 2 : 1),
            CornerRadius = new CornerRadius(5),
        };
        ToolTipService.SetToolTip(btn, lang.Name);
        btn.Click += Flag_Click;
        return btn;
    }

    private void Flag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string code) return;
        if (string.Equals(code, AppSettings.Instance.Language, StringComparison.OrdinalIgnoreCase)) return;

        AppSettings.Instance.Language = code;
        L.Reload(code);

        // 主窗口（侧边栏、标题页签、设备选择器）立即换语言；
        // 其它已打开的页面在重新进入时生效。
        if (App.MainWindow is MainWindow mw) mw.ApplyLanguageNow();

        // 语言调查：用户主动切换是最有价值的信号，立即上报一次
        _ = TelemetryService.ReportLanguageAsync();

        LoadLanguageFlags();   // 本页重建旗帜高亮与标题
    }
}
