using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 首次启动流程的前两步（同一次运行里按顺序走）：
/// ① 隐私政策 / 用户协议同意 —— 不同意就退出，且在此之前不枚举设备、不联网；
/// ② 新手引导 —— 六张卡片讲清「连设备 → 看信息 → 管应用 → 数据管理（照片）→ 工具箱 → Passport」。
///
/// 第三步（登录 / 注册）不在这里：它是独立的 <see cref="OnboardingAuth"/>，
/// 只有登录、注册两个功能、没有边栏，登录成功后还有一页「大功告成」。
///
/// 宿主是 MainWindow 里盖住整窗的 StartupOverlay，所以这里不需要 ContentDialog
/// （也避免与「同一时间只能开一个 ContentDialog」的限制打架）。
/// </summary>
public sealed partial class FirstRunFlow : UserControl
{
    private static readonly (string Glyph, string Title, string Body, string Tip)[] Slides =
    {
        ("\uE8EA", "把iOS设备连到电脑",
            "用数据线把设备连到电脑后，手机上会弹出\"要信任此电脑吗？\"，点\"信任\"并输入锁屏密码。iMag 会自动读取这台设备。",
            "想要无线连接？先用数据线连接一次，当设备和电脑处于同一网络下时，依然能读取设备信息。"),

        ("\uE946", "看清这台设备的真实情况",
            "设备信息页显示设备的基础信息；验机报告会把关键信息与历史记录比对，用来判断零件是否被换过。",
            "注意：Beta阶段，我们目前无法收集足够多的验机数据，因此，验机报告仅供参考。"),

        ("\uE71D", "管理应用：卸载、安装应用",
            "应用管理列出设备上已安装的应用，可以查看占用空间或卸载。点左上角\"安装应用\"，选择 ipa 后点\"安装\"。",
            "显示安装进度。"),

        ("\uE91B", "数据管理：不下载也能看照片",
            "数据管理可直接浏览设备上的照片与视频，支持预览、导入导出与拖放。",
            "原图始终保留在设备上，仅在导出时拷贝。"),

        ("\uE921", "工具箱：常用的都在这",
            "常用工具都收在工具箱里，可置顶。",
            "打开过的工具会留在多任务里。"),

        ("\uE77B", "用 iMarth Passport 同步记录",
            "登录后可以把验机记录同步到账号、加好友查看对方的设备、管理各项功能的使用情况。",
            "可随时通过右上角账户入口登录。")
    };

    private readonly List<Ellipse> _dots = new();
    private TaskCompletionSource<bool>? _consent;
    private TaskCompletionSource<bool>? _guide;
    private int _guideIndex;

    public FirstRunFlow()
    {
        this.InitializeComponent();
        BuildDots();
        RenderSlide();
        Show(null);
    }

    // ---- 对外接口 ----

    /// <summary>第 1 步：等用户同意。true = 同意，false = 不同意（调用方应退出应用）。</summary>
    public Task<bool> RunConsentAsync()
    {
        AgreeCheck.IsChecked = false;
        AgreeBtn.IsEnabled = false;
        Show(StepConsent);
        _consent = new TaskCompletionSource<bool>();
        return _consent.Task;
    }

    /// <summary>第 2 步：新手引导（走完或跳过都会返回）。</summary>
    public Task RunGuideAsync()
    {
        _guideIndex = 0;
        RenderSlide();
        Show(StepGuide);
        _guide = new TaskCompletionSource<bool>();
        return _guide.Task;
    }

    /// <summary>收起所有步骤（宿主隐藏遮罩时调用）。</summary>
    public void Reset() => Show(null);

    // ---- 步骤切换 ----

    private void Show(FrameworkElement? step)
    {
        StepConsent.Visibility = ReferenceEquals(step, StepConsent) ? Visibility.Visible : Visibility.Collapsed;
        StepGuide.Visibility = ReferenceEquals(step, StepGuide) ? Visibility.Visible : Visibility.Collapsed;

        // 两步都占同一块位置，直接切会突跳一下，让新出现的那步淡入 + 轻滑进来
        if (step != null)
            AnimationHelper.FadeSlideIn(step, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    // ---- 第 1 步 ----

    private void AgreeCheck_Changed(object sender, RoutedEventArgs e)
    {
        AgreeBtn.IsEnabled = AgreeCheck.IsChecked == true;
    }

    private void Agree_Click(object sender, RoutedEventArgs e)
    {
        if (AgreeCheck.IsChecked != true) return;
        var tcs = _consent;
        _consent = null;
        tcs?.TrySetResult(true);
    }

    private void Decline_Click(object sender, RoutedEventArgs e)
    {
        var tcs = _consent;
        _consent = null;
        tcs?.TrySetResult(false);
    }

    private async void Agreement_Click(object sender, RoutedEventArgs e)
    {
        try { await UserAgreement.ShowAsync(this.XamlRoot); }
        catch (Exception ex) { App.Log("显示用户协议失败（忽略）: " + ex.Message); }
    }

    private async void Privacy_Click(object sender, RoutedEventArgs e)
    {
        try { await PrivacyPolicy.ShowAsync(this.XamlRoot); }
        catch (Exception ex) { App.Log("显示隐私政策失败（忽略）: " + ex.Message); }
    }

    // ---- 第 2 步 ----

    private void BuildDots()
    {
        DotsPanel.Children.Clear();
        _dots.Clear();
        var brush = new SolidColorBrush(Colors.Gray);
        for (int i = 0; i < Slides.Length; i++)
        {
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(3, 0, 3, 0),
                Fill = brush
            };
            _dots.Add(dot);
            DotsPanel.Children.Add(dot);
        }
    }

    /// <param name="direction">
    /// 0 = 首次渲染，不做动画；1 = 下一步（内容从下方滑入）；-1 = 上一步（内容从上方滑入）。
    /// </param>
    private void RenderSlide(int direction = 0)
    {
        _guideIndex = Math.Clamp(_guideIndex, 0, Slides.Length - 1);
        var s = Slides[_guideIndex];

        GuideIcon.Glyph = s.Glyph;
        GuideTitle.Text = s.Title;
        GuideBody.Text = s.Body;
        GuideTip.Text = s.Tip;
        GuideTip.Visibility = string.IsNullOrWhiteSpace(s.Tip) ? Visibility.Collapsed : Visibility.Visible;

        GuidePrevBtn.IsEnabled = _guideIndex > 0;
        GuideNextBtn.Content = _guideIndex >= Slides.Length - 1 ? "开始使用" : "下一步";

        for (int i = 0; i < _dots.Count; i++)
        {
            _dots[i].Opacity = i == _guideIndex ? 1.0 : 0.28;
            _dots[i].Width = i == _guideIndex ? 16 : 6;   // 当前页拉成短横，其余是小圆点
        }

        if (direction != 0)
            AnimationHelper.FadeSlideIn(GuideContent, AppSettings.Instance.ReduceEffects,
                offsetX: 0, offsetY: direction > 0 ? 18 : -18);
    }

    private void GuidePrev_Click(object sender, RoutedEventArgs e)
    {
        if (_guideIndex <= 0) return;
        _guideIndex--;
        RenderSlide(-1);
    }

    private void GuideNext_Click(object sender, RoutedEventArgs e)
    {
        if (_guideIndex < Slides.Length - 1)
        {
            _guideIndex++;
            RenderSlide(1);
            return;
        }
        FinishGuide();
    }

    private void GuideSkip_Click(object sender, RoutedEventArgs e) => FinishGuide();

    private void FinishGuide()
    {
        var tcs = _guide;
        _guide = null;
        tcs?.TrySetResult(true);
    }
}
