using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 「设备已连接但还不能通信」的信任/解锁视图（未解锁 / 等待点信任 / 被拒绝）。
/// 现在内嵌在设备信息页的 TrustHost 中（保留左侧边栏），不再作为整窗 GateFrame 页面显示。
///
/// 三种状态在界面上只表现成同一套骨架的不同文案，避免用户在一堆排查步骤里找不到重点：
///   · 标题说清结论（请解锁设备 / 等待点信任 / 被拒绝）
///   · 正文给一句为什么会这样
///   · 分步操作按当前状态生成，做完基本就能过
///
/// 自动复查由 MainWindow 的轮询驱动（未信任时 3 秒一轮），用户不需要点按钮。
/// </summary>
public sealed partial class DeviceTrustPage : Page
{
    private MainWindow? _owner;
    private TrustResult? _trust;
    private DeviceTrustState? _shownState;
    private string? _shownDevice;


    /// <summary>Frame 缓存 / 重新挂载时导航参数可能已经丢失，兜底取主窗口。</summary>
    private MainWindow? OwnerWindow => _owner ?? (App.MainWindow as MainWindow);
    public DeviceTrustPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        if (e.Parameter is MainWindow mw) _owner = mw;
        base.OnNavigatedTo(e);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _owner = null;
        base.OnNavigatedFrom(e);
    }

    /// <summary>
    /// 主窗口每次探测完都会调用（状态没变也调）：只有内容和上一次不一样时才重建控件，
    /// 避免每 3 秒重排一次导致页面闪烁。
    /// </summary>
    public void Update(TrustResult? trust, string? deviceLabel)
    {
        _trust = trust;

        if (trust == null)
        {
            // 结果尚未出来：显示和“正在连接设备”一致的加载态，不要露出信任操作按钮。
            PendingHost.Visibility = Visibility.Visible;
            PendingRing.IsActive = true;
            TrustContentScroll.Visibility = Visibility.Collapsed;
            return;
        }

        PendingHost.Visibility = Visibility.Collapsed;
        PendingRing.IsActive = false;
        TrustContentScroll.Visibility = Visibility.Visible;

        var state = trust.State;
        ThemeIcon(state);

        TitleText.Text = trust.Title;
        HintText.Text = trust.Hint;

        if (!string.IsNullOrWhiteSpace(deviceLabel))
        {
            if (!string.Equals(_shownDevice, deviceLabel, StringComparison.Ordinal))
            {
                _shownDevice = deviceLabel;
                DeviceText.Text = "已检测到 " + deviceLabel + "，但还不能读取设备信息。";
            }
        }

        if (_shownState != state)
        {
            _shownState = state;
            BuildSteps(trust.Steps);
        }

        // 额外提醒：配对记录存不下来 / 电脑被设备拒绝过
        var warn = "";
        if (!trust.PairRecordWritable)
            warn = "配对记录无法保存，请以管理员身份运行一次 iMag。";
        WarnText.Text = warn;
        WarnText.Visibility = string.IsNullOrEmpty(warn) ? Visibility.Collapsed : Visibility.Visible;

        // 解锁状态下不显示「重新检测」以外的按钮，避免用户在锁屏时反复点
        RetryButton.Content = state == DeviceTrustState.DeviceLocked ? "我已解锁，重新检测" : "重新检测";

        AutoHintText.Text = state switch
        {
            DeviceTrustState.DeviceLocked => "解锁后自动继续。",
            DeviceTrustState.WaitingForUser => "点\"信任\"后自动继续。",
            DeviceTrustState.HostRejected => "处理完成后点\"重新检测\"。",
            _ => "自动检测设备状态。",
        };

    }

    /// <summary>按状态换图标：锁 = 待解锁，勾 = 信任，警告 = 被拒绝。</summary>
    private void ThemeIcon(DeviceTrustState state)
    {
        // Segoe MDL2：E72E=Lock，E8FB=Accept，E7BA=Warning，E9CE=Unknown
        StateIcon.Glyph = state switch
        {
            DeviceTrustState.DeviceLocked => "\uE72E",
            DeviceTrustState.HostRejected => "\uE7BA",
            DeviceTrustState.WaitingForUser => "\uE8FB",
            _ => "\uE9CE",
        };
    }

    private void BuildSteps(System.Collections.Generic.IReadOnlyList<string>? steps)
    {
        StepList.Children.Clear();
        if (steps == null) return;

        for (int i = 0; i < steps.Count; i++)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var num = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = (Brush)Application.Current.Resources["AppAccentBrush"],
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = (i + 1).ToString(),
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(num, 0);
            row.Children.Add(num);

            var text = new TextBlock
            {
                Text = steps[i],
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            text.Foreground = (Brush)Application.Current.Resources["AppTextBrush"];
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            StepList.Children.Add(row);
        }
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (OwnerWindow is { } owner) _ = owner.RetryDetection();
    }

    /// <summary>「查看解决方法」：把当前状态的分步操作再展开成一段可复制的文字。</summary>
    private async void Help_Click(object sender, RoutedEventArgs e)
    {
        var state = _trust?.State ?? DeviceTrustState.WaitingForUser;
        var steps = _trust?.Steps;

        var sb = new System.Text.StringBuilder();
        if (steps is null || steps.Count == 0)
            sb.Append("请解锁设备后重新插拔数据线再试。");
        else
            for (int i = 0; i < steps.Count; i++)
                sb.AppendLine((i + 1) + ". " + steps[i]);

        var body = sb.ToString().TrimEnd();

        if (state == DeviceTrustState.DeviceLocked)
            body += "\n\n说明：设备开机后还没解锁时，iOS 会限制配对和部分服务；"
                  + "先解锁一次设备屏幕即可，之后即使再次锁屏，再连接电脑也会正常显示设备信息。";

        if (_trust is { PairRecordWritable: false })
            body += "\n\n另：本机配对记录文件没有写权限（多见于之前用管理员权限运行过其它工具）。"
                  + "以管理员身份运行一次 iMag 再重新配对即可修复。";

        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = _trust?.Title ?? "如何连接设备",
                Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch { }
    }

    /// <summary>「先用精简模式」：不通信也能看到 iOS 版本 / ECID / UDID / 序列号。</summary>
    private async void Limited_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("DeviceTrust.Title.ab8489d2", "进入精简模式"),
                Content = "精简模式只显示 iOS 版本、ECID、UDID、序列号，不读取照片、应用等需要信任才能访问的内容。\n\n"
                        + "随时可以在设备信息页点\"重新检测\"回到正常模式。",
                PrimaryButtonText = L.T("DeviceTrust.Title.ab8489d2", "进入精简模式"),
                CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
                XamlRoot = this.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch { return; }

        if (OwnerWindow is { } owner) owner.MarkTrustMissing();
    }
}
