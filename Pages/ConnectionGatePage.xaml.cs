using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;
using iMag.Services.Drivers;

namespace iMag.Pages;

public sealed partial class ConnectionGatePage : Page
{
    private MainWindow? _owner;
    private bool _played;
    private bool _navigated;   // OnNavigatedTo 已执行
    private bool _imageReady;  // 随机机型图已下载完成（或回退图标）
    private bool _embedded;    // 嵌在设备信息页里作为“无设备”空状态
    private Storyboard? _introSb; // 记录正在播放的入场故事板，切换减弱动效时先停掉它，
                                  // 避免仍持有 MainLayer.Opacity 等关键帧导致引导界面被“归零”消失。
    private FrameworkElement? _gateOffline;   // 设备图位置的离线占位（按需创建）

    private MainWindow? OwnerWindow => _owner ?? (App.MainWindow as MainWindow);

    public ConnectionGatePage()
    {
        App.Log("CGPage.ctor 开始");
        this.InitializeComponent();
        App.Log("CGPage.InitializeComponent 完成");
        UpdateThemeIcon();
        App.Log("CGPage.UpdateThemeIcon 完成");
        NetworkState.Changed -= OnNetworkChanged;
        NetworkState.Changed += OnNetworkChanged;
        LoadRandomDeviceAsync();
        App.Log("CGPage.LoadRandomDeviceAsync 已发起");
        TryApplyCableImage();
        App.CableImageReady -= OnCableImageReady;
        App.CableImageReady += OnCableImageReady;

        // 让主内容层在窗口够高时垂直居中：把内层容器的最小高度同步成滚动区高度。
        // （ScrollViewer 会按内容尺寸排列，VerticalAlignment=Center 在里面是不生效的，
        //   结果就是内容永远贴着顶部，拔掉设备回到本页时会看到"整体上移 + 底部空白"。）
        // 用 Loaded 统一触发：SizeChanged 在控件未加载时可能不触发（初始高度 0），
        // Loaded 里主动算一次最可靠。
        this.Loaded += (_, _) => ForceRelayout();
        this.Loaded += GatePage_Loaded;
        GateScroll.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Height <= 0) return;
            // ★ 绝不能在 SizeChanged（此时布局管理器正在测量/排列这棵树）里写 MinHeight：
            //   那等于在布局过程中把子树再标脏一次，反复几轮就会被判定为
            //   布局循环（LayoutCycleException 0x802B0014），整窗停在半成品状态。
            //   排到下一次低优先级回调里做，并只在数值真的变了才写。
            var dq = this.DispatcherQueue;
            try
            {
                dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                              () => { try { SyncCenterHost(); } catch { } });
            }
            catch { }
        };

        App.Log("CGPage.ctor 完成");
    }

    /// <summary>把 CenterHost 的最小高度对齐到滚动区可视高度，让内容垂直居中。</summary>
    private void SyncCenterHost()
    {
        try
        {
            double h = GateScroll.ViewportHeight;
            if (h <= 0) h = GateScroll.ActualHeight;
            if (h <= 0) h = this.ActualHeight;      // Page 被 Frame 拉伸后等于内容行高度
            // 只在真的变了才写：同一个值反复赋值虽然多半不会触发重排，
            // 但一旦碰上「布局过程中写入」的时序，就会变成布局循环的燃料。
            if (h > 0 && Math.Abs(CenterHost.MinHeight - h) > 0.5) CenterHost.MinHeight = h;
        }
        catch { }
    }

    /// <summary>
    /// 由 MainWindow 在「有设备 → 无设备 / 未信任」切回本页时主动调用。
    ///
    /// 只靠 Loaded + SizeChanged 不够：GateFrame 刚从 Collapsed 变 Visible 时，
    /// ScrollViewer 的 ViewportHeight 可能仍是 0，而交叉淡入动画期间控件尺寸不再变化，
    /// SizeChanged 就不会再触发 → CenterHost.MinHeight 停在 0 或上一次的旧值，
    /// 内容贴顶，也就是用户反复反馈的「整体抬升 + 底部空白」。
    /// 这里连着三帧重算，覆盖「可见性切换 → 交叉淡入 → 根布局强制高度」三个时序。
    /// 队列回调里的异常不会被 XAML 事件栈接住，所以每一层都自己兜住。
    /// </summary>
    public void ForceRelayout()
    {
        try
        {
            SyncCenterHost();
            var dq = this.DispatcherQueue;
            dq.TryEnqueue(() =>
            {
                try
                {
                    SyncCenterHost();
                    dq.TryEnqueue(() => { try { SyncCenterHost(); } catch { } });
                }
                catch { }
            });

            // CrossFade 淡出 260ms 后才把 NavView 收起，那一拍还会再改一次布局；
            // 补一次最终校正，覆盖「动画结束 → 主界面 Collapsed」这个最晚的时序。
            // 页面可能已被卸载，SyncCenterHost 内部自己吞异常，不会崩进程。
            _ = System.Threading.Tasks.Task.Delay(320).ContinueWith(_ =>
            {
                try { dq.TryEnqueue(() => { try { SyncCenterHost(); } catch { } }); }
                catch { }
            }, System.Threading.Tasks.TaskScheduler.Default);
        }
        catch { }
    }

    private void OnCableImageReady() => TryApplyCableImage();

    /// <summary>若应用启动时已成功下载数据线图片，则用图片替换矢量绘制；否则保持矢量（始终可见）。</summary>
    private void TryApplyCableImage()
    {
        var path = App.CableImagePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            CableImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path, UriKind.Absolute));
            CableImage.Visibility = Visibility.Visible;
            CableDrawn.Visibility = Visibility.Collapsed;
        }
        catch { /* 加载失败则保持矢量回退 */ }
    }

    /// <summary>
    /// 随机挑一台已收录机型（iPhone / iPad），用 appledb.dev 真机渲染图
    /// 替换手绘插画（引导层与主层共用同一张图）；加载失败回退到图标 / 绘制线缆。
    /// 图片异步下载完成（或失败）后才触发入场动画，避免动画播完图还没下来。
    /// </summary>
    private void LoadRandomDeviceAsync()
    {
        // 随机真机图是在线取的：没网时不值得等一次必然失败的请求，
        // 直接把图位换成「需要Internet连接」
        if (!NetworkState.Online)
        {
            ShowGateOffline();
            OnDeviceImageReady();
            return;
        }

        if (DeviceImageMap.RandomDevice() is { } pick)
        {
            // 机型名（仅机型，不带“随机机型预览 ·”之类前缀）：仅主层真机图下方显示，
            // 且要等插入动画播放完、引导层交叉淡出后才淡入（见 PlayIntro 中 GateModelName 的 t2 关键帧）。
            var name = DeviceModelMap.Resolve(pick.ProductType).Name;
            GateModelName.Text = name;

            try
            {
                // 走统一的加载器：带磁盘缓存与 15 秒超时重试。
                // 直接用 BitmapImage.UriSource 没有超时控制，CDN 一慢就永远不出图，
                // 而且每次进页面都重新下（历史问题：分享图那边 8 秒超时直接退回图标）。
                _ = LoadDeviceImageAsync(pick.Url);
                return;
            }
            catch { }
        }
        // 无命中 / 取图失败：回退图标，并直接标记就绪
        GateDeviceImage.Visibility = Visibility.Collapsed;
        GateDeviceFallback.Visibility = Visibility.Visible;
        IntroPhoneImage.Visibility = Visibility.Collapsed;
        IntroPhoneFallback.Visibility = Visibility.Visible;
        OnDeviceImageReady();
    }

    /// <summary>
    /// 取回随机机型图并挂上；失败就换成占位图标，绝不让动画一直等下去。
    /// 图片下载会被缓存，第二次进页面是即时的。
    /// </summary>
    private async Task LoadDeviceImageAsync(string url)
    {
        try
        {
            var bmp = await DeviceImageLoader.GetAsync(url);
            if (bmp != null)
            {
                GateDeviceImage.Source = bmp;
                IntroPhoneImage.Source = bmp;
                OnDeviceImageReady();   // 图已在位再触发入场动画
                return;
            }
        }
        catch (Exception ex)
        {
            App.Log("引导页设备图加载失败（回退图标）: " + ex.Message);
        }

        GateDeviceImage.Visibility = Visibility.Collapsed;
        GateDeviceFallback.Visibility = Visibility.Visible;
        IntroPhoneImage.Visibility = Visibility.Collapsed;
        IntroPhoneFallback.Visibility = Visibility.Visible;
        OnDeviceImageReady();
    }

    /// <summary>图位换成「wifi 加斜杠 + 需要Internet连接」，机型名一并收起。</summary>
    private void ShowGateOffline()
    {
        GateDeviceImage.Visibility = Visibility.Collapsed;
        GateDeviceFallback.Visibility = Visibility.Collapsed;
        GateModelName.Text = "";
        // 入场动画那一层没法塞占位块（会被裁切），保留字形回退，动画照常播
        IntroPhoneImage.Visibility = Visibility.Collapsed;
        IntroPhoneFallback.Visibility = Visibility.Visible;

        if (_gateOffline == null && GateDeviceImage.Parent is Grid host)
        {
            _gateOffline = OfflineNotice.Create(48);
            host.Children.Add(_gateOffline);
        }
        if (_gateOffline != null) _gateOffline.Visibility = Visibility.Visible;
    }

    /// <summary>图片就绪后，在满足“页面已进入”的条件下开始播放 / 静态显示引导。</summary>
    private void OnDeviceImageReady()
    {
        _imageReady = true;
        if (_embedded && GateDeviceImage.Source != null)
        {
            GateDeviceImage.Visibility = Visibility.Visible;
            GateDeviceFallback.Visibility = Visibility.Collapsed;
        }
        MaybeStartIntro();
    }

    /// <summary>网络恢复时补一次设备图（离线占位只在没网时出现）。</summary>
    private void OnNetworkChanged()
    {
        if (!NetworkState.Online || _gateOffline?.Visibility != Visibility.Visible) return;
        _gateOffline.Visibility = Visibility.Collapsed;
        LoadRandomDeviceAsync();
    }

    /// <summary>同时满足“已进入页面”与“图片已就绪”才触发一次入场（两种就绪顺序都兼容）。</summary>
    private void MaybeStartIntro()
    {
        if (_played || !_navigated || !_imageReady) return;
        _played = true;
        if (AppSettings.Instance.ReduceEffects) ShowContent();
        else PlayIntro();
    }

    private void GateDeviceImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        GateDeviceImage.Visibility = Visibility.Collapsed;
        if (!NetworkState.Online) { ShowGateOffline(); return; }
        GateDeviceFallback.Visibility = Visibility.Visible;
    }

    private void IntroPhoneImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        IntroPhoneImage.Visibility = Visibility.Collapsed;
        IntroPhoneFallback.Visibility = Visibility.Visible;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.Log("CGPage.OnNavigatedTo 进入");
        if (e.Parameter is MainWindow mw)
        {
            _owner = mw;
            _embedded = false;
        }
        else
        {
            _owner = App.MainWindow as MainWindow;
            _embedded = true;
        }
        base.OnNavigatedTo(e);

        GreetingText.Text = GreetingHeader.Text = BuildGreeting();
        _navigated = true;

        // 运行时切换“减弱动效”：立即保证引导界面可见（不再出现“关闭减弱后引导消失”）。
        AppSettings.Instance.PropertyChanged -= OnAppSettingsChanged;
        AppSettings.Instance.PropertyChanged += OnAppSettingsChanged;

        if (_embedded)
        {
            // 嵌在设备信息页时不播插入动画：拔线后要立刻看到重新检测/驱动修复。
            _played = true;
            if (GateDeviceImage.Source == null)
            {
                GateDeviceImage.Visibility = Visibility.Collapsed;
                if (_gateOffline?.Visibility != Visibility.Visible)
                    GateDeviceFallback.Visibility = Visibility.Visible;
            }
            ShowContent();
            App.Log("CGPage 嵌入式显示（跳过入场动画）");
            return;
        }

        // 入场动画需等“页面已进入”且“随机机型图已就绪”两个条件都满足才播放一次。
        // 图片可能还在异步下载，故这里不直接播，交由 MaybeStartIntro 在两者齐备时触发。
        MaybeStartIntro();
        App.Log("CGPage.MaybeStartIntro 完成");
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _introSb?.Stop();
        _introSb = null;
        App.CableImageReady -= OnCableImageReady;
        AppSettings.Instance.PropertyChanged -= OnAppSettingsChanged;
        base.OnNavigatedFrom(e);
    }

    private void OnAppSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.ReduceEffects))
            ShowContent(); // 无论切到哪边，都确保引导界面可见（减弱=直接显示，正常=保持可见）
    }

    /// <summary>
    /// 直接显示完整引导界面（顶部问候 + 两列手机/步骤），不播放动画。
    /// 供“减弱动效”模式与运行时切换“减弱动效”使用，保证引导界面始终可见。
    /// 关键：先停掉正在播放的入场故事板，否则它仍“持有” MainLayer.Opacity / GreetingHeader.Opacity
    /// 等关键帧，会在动画时钟推进时把刚设好的“可见”值重新覆盖回 0，导致引导界面消失。
    /// </summary>
        private void ShowContent()
        {
            App.Log("CGPage.ShowContent 开始");
            _introSb?.Stop();
            _introSb = null;
            IntroLayer.Visibility = Visibility.Collapsed;
        MainLayer.Opacity = 1;
        MainLayer.IsHitTestVisible = true;
        GreetingHeader.Opacity = 1;
        GateModelName.Opacity = 1;
    }

    /// <summary>按当前时间返回问候语（早上/中午/下午/晚上好，连接设备以继续），走语言资源。</summary>
    private static string BuildGreeting()
    {
        int h = System.DateTime.Now.Hour;
        string g = (h >= 5 && h < 11) ? L.T("Gate.Greeting.Morning", "早上好", "Good morning")
                 : (h < 13) ? L.T("Gate.Greeting.Noon", "中午好", "Hello")
                 : (h < 18) ? L.T("Gate.Greeting.Afternoon", "下午好", "Good afternoon")
                 : L.T("Gate.Greeting.Evening", "晚上好", "Good evening");
        return L.F("Gate.Greeting.Connect", "{0}，连接设备以继续",
                   "{0}. Connect a device to continue", g);
    }

    /// <summary>
    /// 完整欢迎动画：问候淡入 → 手机放大淡入 → 数据线插入 → 连接成功勾 →
    /// 引导层在**原位**平滑淡出、引导区在**原位**平滑淡入（不再飞向左上角）。
    /// </summary>
        private void PlayIntro()
        {
            App.Log("CGPage.PlayIntro 开始");
            // 复位到“仅引导层可见”的初始态，确保每次重播都从干净状态开始
        IntroLayer.Visibility = Visibility.Visible;
        IntroLayer.Opacity = 1;
        IntroLayerOffset.TranslateX = 0;
        IntroLayerOffset.TranslateY = 0;
        IntroLayerOffset.ScaleX = 1;
        IntroLayerOffset.ScaleY = 1;
        MainLayer.Opacity = 0;
        MainLayer.IsHitTestVisible = false;
        GreetingHeader.Opacity = 0;
        GreetingText.Opacity = 0;
        GreetingSub.Opacity = 0;
        IntroPhone.Opacity = 0;
        IntroPhoneScale.ScaleX = 0.85;
        IntroPhoneScale.ScaleY = 0.85;
        GateModelName.Opacity = 0;
        CableOffset.Y = 170;
        ConnectedBadge.Opacity = 0;

        var sb = new Storyboard();

        // 问候语淡入
        sb.Children.Add(Fade(GreetingText, 0, 1, 0, 450));
        sb.Children.Add(Fade(GreetingSub, 0, 1, 150, 450));

        // 手机淡入 + 轻微放大（机型名不在动画中显示，待插入动画结束后再在主层淡入，见 t2）
        sb.Children.Add(Fade(IntroPhone, 0, 1, 200, 500));
        sb.Children.Add(ScaleTarget(IntroPhoneScale, "ScaleX", 0.85, 1, 200, 600, EasingMode.EaseOut));
        sb.Children.Add(ScaleTarget(IntroPhoneScale, "ScaleY", 0.85, 1, 200, 600, EasingMode.EaseOut));

        // 数据线从下方插入（带轻微回弹）
        var cable = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(950),
            BeginTime = TimeSpan.FromMilliseconds(520)
        };
        cable.KeyFrames.Add(KF(0.0, 170));
        cable.KeyFrames.Add(KF(0.72, -14));
        cable.KeyFrames.Add(KF(1.0, 0));
        Storyboard.SetTarget(cable, CableOffset);
        Storyboard.SetTargetProperty(cable, "Y");
        sb.Children.Add(cable);

        // 连接成功：勾（真机图片没有屏幕高亮层，移除原 IntroScreen 动画）
        double t = 520 + 950 + 220;
        sb.Children.Add(Fade(ConnectedBadge, 0, 1, t, 320));

        // 平滑交叉淡入（引导层原位淡出、引导区原位淡入；不再飞向左上角）
        double t2 = t + 400;
        sb.Children.Add(Fade(IntroLayer, 1, 0, t2, 450));
        sb.Children.Add(Fade(MainLayer, 0, 1, t2, 450));
        sb.Children.Add(Fade(GreetingHeader, 0, 1, t2, 450));
        // 机型名：等插入动画结束、引导层交叉淡出之后，再在主层真机图下方淡入（#64）
        sb.Children.Add(Fade(GateModelName, 0, 1, t2, 450));
        MainLayer.IsHitTestVisible = true;

        sb.Completed += (_, _) =>
        {
            _introSb = null;
            IntroLayer.Visibility = Visibility.Collapsed;
            IntroLayer.Opacity = 1; // 复位，便于下次播放
        };
        _introSb = sb;
        sb.Begin();
    }

    private static DoubleAnimation Fade(UIElement el, double from, double to, double beginMs, double durMs)
    {
        var a = new DoubleAnimation
        {
            From = from, To = to,
            Duration = TimeSpan.FromMilliseconds(durMs),
            BeginTime = TimeSpan.FromMilliseconds(beginMs)
        };
        Storyboard.SetTarget(a, el);
        Storyboard.SetTargetProperty(a, "Opacity");
        return a;
    }

    private static DoubleAnimation ScaleTarget(ScaleTransform s, string prop, double from, double to,
        double beginMs, double durMs, EasingMode mode)
    {
        var a = new DoubleAnimation
        {
            From = from, To = to,
            Duration = TimeSpan.FromMilliseconds(durMs),
            BeginTime = TimeSpan.FromMilliseconds(beginMs),
            EasingFunction = new CubicEase { EasingMode = mode }
        };
        Storyboard.SetTarget(a, s);
        Storyboard.SetTargetProperty(a, prop);
        return a;
    }

    private static EasingDoubleKeyFrame KF(double frac, double value)
        => new()
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frac * 950)),
            Value = value,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (OwnerWindow is { } owner) _ = owner.RetryDetection();
    }

    // ===== Apple 驱动检测 / 修复 =====

    /// <summary>每次启动只主动提示一次，避免用户关掉后又反复弹。</summary>
    private static bool _driverPrompted;

    /// <summary>
    /// 进入「等待设备」页后自动检测一次 Apple 驱动。
    ///
    /// 只有「必需项」有问题才弹窗：Apple 应用程序支持（32/64 位）缺了不影响连设备，
    /// 只有 iTunes / 苹果自家 App 需要它 —— 为它弹窗会变成狼来了。
    /// 手动点「驱动修复」时才会把四项都列出来。
    /// </summary>
    private async void GatePage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_driverPrompted) return;
        _driverPrompted = true;

        try
        {
            await Task.Delay(1500);          // 等入场动画播完，别在动画里糊一个对话框上去
            if (!IsLoaded) return;           // 期间设备插上了、页面已切走

            var report = await Task.Run(AppleDriverDetector.Detect);
            if (!report.HasRequiredProblem) return;

            await DriverRepairDialog.ShowAsync(this.XamlRoot, report, BuildDriverReason(report),
                async () => { if (OwnerWindow is { } owner) await owner.RetryDetection(); });
        }
        catch (Exception ex)
        {
            App.Log("自动检查 Apple 驱动失败（忽略）: " + ex.Message);
        }
    }

    private void DriverRepair_Click(object sender, RoutedEventArgs e) => _ = ShowDriverRepairAsync();

    private async Task ShowDriverRepairAsync()
    {
        try
        {
            var report = await Task.Run(AppleDriverDetector.Detect);
            await DriverRepairDialog.ShowAsync(this.XamlRoot, report, BuildDriverReason(report),
                async () => { if (OwnerWindow is { } owner) await owner.RetryDetection(); });
        }
        catch (Exception ex)
        {
            App.Log("打开驱动修复失败: " + ex.Message);
        }
    }

    private static string BuildDriverReason(AppleDriverReport report)
    {
        if (!report.HasAnyProblem)
            return "Apple 组件已全部就绪。";

        if (report.AppleUsbPresent)
            return "设备已连接，但 Apple 组件不完整。";

        return "缺少连接 iPhone 所需的 Apple 组件。";
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Instance.Theme = AppSettings.Instance.Theme == AppTheme.Dark
            ? AppTheme.Light
            : AppTheme.Dark;
        UpdateThemeIcon();
    }

    private void UpdateThemeIcon()
    {
        // WinUI 3 的 Symbol 枚举没有 Moon/Sunny，改用 FontIcon + Segoe MDL2 字形：
        // E708=月亮（去深色），E706=太阳（回浅色）
        ThemeIcon.Glyph = AppSettings.Instance.Theme == AppTheme.Dark
            ? "\uE706"
            : "\uE708";
    }
}
