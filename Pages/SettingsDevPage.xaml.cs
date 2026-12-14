using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 开发人员选项：对每一项现阶段无法获取的信息（电池电压 / 充电功率 / NAND / 各部件串号）
/// 提供单独的显示开关。开关状态持久化到 AppSettings（LocalSettings），默认全部隐藏。
/// </summary>
public sealed partial class SettingsDevPage : Page
{
    // 新加的 x:Name 一律走 FindName：本机的 XAML 中间文件可能还是旧的，
    // 直接引用字段会编不过（新增 x:Name 后都要走这条路）。
    private ToggleSwitch? _tglBbverGuard;
    private TextBlock? _bbverGateHint;

    public SettingsDevPage()
    {
        this.InitializeComponent();

        _tglBbverGuard = FindName("TglBbverGuard") as ToggleSwitch;
        _bbverGateHint = FindName("BbverGateHint") as TextBlock;

        // 用已保存的开关状态初始化各 ToggleSwitch（默认均为 false = 隐藏）
        var dev = AppSettings.Instance;
        TglBatteryVoltage.IsOn    = dev.ShowBatteryVoltage;
        TglChargingPower.IsOn     = dev.ShowChargingPower;
        TglNandInfo.IsOn          = dev.ShowNandInfo;
        TglMotherboardSerial.IsOn = dev.ShowMotherboardSerial;
        TglRearCameraSerial.IsOn  = dev.ShowRearCameraSerial;
        TglFrontCameraSerial.IsOn = dev.ShowFrontCameraSerial;
        TglDisplaySerial.IsOn     = dev.ShowDisplaySerial;
        TglTouchIdSerial.IsOn     = dev.ShowTouchIdSerial;

        // 开发人员模式（显示未完成功能）
        TglDeveloperMode.IsOn = dev.DeveloperMode;

        // 远程服务
        TglAutoSync.IsOn    = dev.AutoSyncDeviceConfig;
        TglAutoCheck.IsOn   = dev.AutoCheckUpdate;
        TglAutoUpload.IsOn  = dev.AutoUploadInspection;
        TbApiBaseUrl.Text   = dev.ApiBaseUrl;
        TglAllowHttpSign.IsOn = dev.AllowInsecureSign;

        // 设备保护（只有开发人员能关；准入结论在 OnLoaded 里再校一次）
        if (_tglBbverGuard != null) _tglBbverGuard.IsOn = dev.BbverGuard;

        this.Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        await ApplyDeveloperGateAsync();
    }

    /// <summary>
    /// 开发者模式的准入（规则见 Helpers/DeveloperAccess）：
    /// 只有「已登录 + 令牌没被服务器拒绝 + 后台授权」才可能为开。其余情况一律关掉，
    /// 并且开关本身不可操作 —— 未登录或普通账号没有任何手动打开的口子。
    /// </summary>
    private async System.Threading.Tasks.Task ApplyDeveloperGateAsync()
    {
        var acc = AccountService.Instance;
        bool signedIn = acc.IsSignedIn;
        bool can = DeveloperAccess.Allowed;

        // 已登录、本地缓存说没权限时联网核一次：管理员可能刚在后台把权限打开。
        // 只在令牌确认有效时才问，离线或令牌已失效时问了也是白问。
        if (signedIn && !can && acc.TokenState == TokenState.Valid)
        {
            var profile = await acc.GetProfileAsync();
            if (profile != null && profile.CanDeveloper) acc.ApplyDeveloperPermission(true);
            can = DeveloperAccess.Allowed;
        }

        // 按结论同步一次开发者模式本身（不能开的时候这里会把它关掉）
        DeveloperAccess.Enforce();

        // 开关只作指示，任何情况下都不允许用户手动改
        TglDeveloperMode.IsEnabled = false;
        TglDeveloperMode.IsOn = AppSettings.Instance.DeveloperMode;
        DevGateHint.Visibility = Visibility.Visible;
        DevGateHint.Text = can
            ? "已自动开启全部功能。"
            : DeveloperAccess.DenyReason;

        // 插件拦截是保护项：不是开发者就只能开着，开关也拨不动
        if (_tglBbverGuard != null)
        {
            _tglBbverGuard.IsEnabled = can;
            if (!can && !AppSettings.Instance.BbverGuard) AppSettings.Instance.BbverGuard = true;
            _tglBbverGuard.IsOn = AppSettings.Instance.BbverGuard;
        }
        if (_bbverGateHint != null)
        {
            _bbverGateHint.Visibility = can ? Visibility.Collapsed : Visibility.Visible;
            _bbverGateHint.Text = "当前账号不可关闭。";
        }
    }

    // 单一 Toggled 处理：按 ToggleSwitch 的 Name 映射回对应开关
    private void Tgl_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch tgl) return;
        bool on = tgl.IsOn;
        var dev = AppSettings.Instance;
        switch (tgl.Name)
        {
            case "TglBatteryVoltage":    dev.ShowBatteryVoltage = on; break;
            case "TglChargingPower":     dev.ShowChargingPower = on; break;
            case "TglNandInfo":          dev.ShowNandInfo = on; break;
            case "TglMotherboardSerial":  dev.ShowMotherboardSerial = on; break;
            case "TglRearCameraSerial":   dev.ShowRearCameraSerial = on; break;
            case "TglFrontCameraSerial":  dev.ShowFrontCameraSerial = on; break;
            case "TglDisplaySerial":      dev.ShowDisplaySerial = on; break;
            case "TglTouchIdSerial":      dev.ShowTouchIdSerial = on; break;
            case "TglAutoSync":            dev.AutoSyncDeviceConfig = on; break;
            case "TglAutoCheck":           dev.AutoCheckUpdate = on; break;
            case "TglAutoUpload":          dev.AutoUploadInspection = on; break;
            case "TglAllowHttpSign":       dev.AllowInsecureSign = on; break;
            case "TglBbverGuard":
                // 保护项：只有开发者能关。非开发者一律按开启处理（界面上开关本来就是禁用的）
                if (!DeveloperAccess.Allowed) { tgl.IsOn = true; dev.BbverGuard = true; break; }
                dev.BbverGuard = on;
                break;
            case "TglDeveloperMode":
                // 开发者模式不允许手动拨：只能由「登录 + 后台授权」自动开启。
                // 把开关拨回真实状态（IsEnabled=false 时用户本就碰不到，这里兜误触发）。
                tgl.IsOn = dev.DeveloperMode;
                break;
        }
    }

    /// <summary>重新播放新手引导 + Passport 引导（清掉两个完成标记后由主窗口接管）。</summary>
    private void BtnReplayGuide_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindow is MainWindow mw)
            {
                mw.ReplayStartupGuide();
            }
            else
            {
                var s = AppSettings.Instance;
                s.StartupGuideDone = false;
                s.PassportPromptDone = false;
            }
        }
        catch (Exception ex)
        {
            App.Log("重新播放新手引导失败（忽略）: " + ex.Message);
        }
    }

    private void TbApiBaseUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb)
            AppSettings.Instance.ApiBaseUrl = tb.Text.Trim();
    }

    /// <summary>恢复默认视图：关闭开发人员模式 + 隐藏「开发人员选项」入口，
    /// 让设置页回到普通用户 / 商店审核员看到的样子。</summary>
    private void BtnRelockDev_Click(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Instance;
        // 本次运行内不要再被「登录后自动识别」重新打开，否则这个按钮等于没点
        DeveloperAccess.SuppressAuto = true;
        s.DeveloperMode = false;
        s.DeveloperOptionsUnlocked = false;
        if (Frame.CanGoBack) Frame.GoBack();   // 返回设置列表，其 OnLoaded 会按新状态隐藏入口
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }

    /// <summary>打开「原始诊断输出」页：实时展示设备信息 / 基带 / 验机的原始过程，可复制。</summary>
    private void BtnRawOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Frame.Navigate(typeof(DevRawOutputPage));
        }
        catch (Exception ex)
        {
            App.Log("打开原始诊断输出失败（忽略）: " + ex.Message);
        }
    }
}
