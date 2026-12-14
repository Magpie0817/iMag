using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设置 → 设备连接：连上设备后自动做什么。
///
/// 目前两项：
///   ① 连接时检查激活锁（走服务器代查，按次计费，所以要能关）；
///   ② 连接时上传验机数据（与历史记录比对，发现换件）。
/// 两项都默认开启，关掉后设备页仍可手动触发。
///
/// 越狱设备的 bbver 插件拦截不在这里：它影响基带判定（财产安全），
/// 普通账号没有关闭入口，开关只出现在开发人员选项里。
/// </summary>
public sealed partial class SettingsDevicePage : Page
{
    private bool _loading;

    public SettingsDevicePage()
    {
        this.InitializeComponent();

        _loading = true;
        try
        {
            var s = AppSettings.Instance;
            TglFmi.IsOn = s.CheckFmiOnConnect;
            TglAutoUpload.IsOn = s.AutoUploadInspection;
        }
        finally { _loading = false; }

        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var s = AppSettings.Instance;
        var lines = new System.Collections.Generic.List<string>();

        lines.Add(s.DeveloperMode
            ? "激活锁结果会显示在设备信息页。"
            : "开发人员选项未开启，激活锁一行不会出现在设备信息页。");

        if (!FmiService.Configured) lines.Add("激活锁查询服务尚未就绪，检查会被跳过。");
        if (!AccountService.Instance.IsSignedIn) lines.Add("未登录，激活锁查询与验机数据上传都不会执行。");
        if (!s.PrivacyAccepted) lines.Add("尚未同意隐私政策，联网功能不可用。");

        StatusText.Text = string.Join("\n", lines);
    }

    private void Tgl_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleSwitch tgl) return;

        var s = AppSettings.Instance;
        if (ReferenceEquals(tgl, TglFmi)) s.CheckFmiOnConnect = tgl.IsOn;
        else if (ReferenceEquals(tgl, TglAutoUpload)) s.AutoUploadInspection = tgl.IsOn;

        RefreshStatus();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
