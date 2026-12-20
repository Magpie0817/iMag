using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设置 → 隐私：面向所有用户的数据上传开关（验机上传 / 自动检查更新），
/// 并提供完整隐私政策的离线阅读入口。
/// </summary>
public sealed partial class SettingsPrivacyPage : Page
{
    private bool _suppressPublicToggle;

    public SettingsPrivacyPage()
    {
        this.InitializeComponent();

        var s = AppSettings.Instance;
        TglAutoUpload.IsOn = s.AutoUploadInspection;
        TglAutoCheck.IsOn = s.AutoCheckUpdate;
        TglHideOnScreenshot.IsOn = s.HideOnScreenshot;
        TglAllowUnsigned.IsOn = s.AllowUnsignedPlugins;

        // 商店版更新由商店统一管理，此开关不再适用
        if (AppEnvironment.IsPackaged)
        {
            TglAutoCheck.IsOn = true;
            TglAutoCheck.IsEnabled = false;
            TglAutoCheck.Header = "启动时自动检查更新（由 Microsoft Store 管理）";
        }

        // 未登录时无法设置对外展示
        bool signedIn = AccountService.Instance.IsSignedIn;
        TglDevicePublic.IsEnabled = signedIn;
        if (!signedIn)
        {
            _suppressPublicToggle = true;
            try { TglDevicePublic.IsOn = false; }
            finally { _suppressPublicToggle = false; }
            PublicHint.Text = "登录 iMarth Passport 后可设置是否对外展示你的设备。";
        }

        this.Loaded += OnLoaded;
        if (signedIn) _ = LoadPrivacyAsync();
    }

    /// <summary>读一次服务器上的当前设置（避免和本地状态不一致）。</summary>
    private async System.Threading.Tasks.Task LoadPrivacyAsync()
    {
        try
        {
            var profile = await AccountService.Instance.GetProfileAsync();
            if (profile == null) return;

            _suppressPublicToggle = true;
            try { TglDevicePublic.IsOn = profile.DevicePublic; }
            finally { _suppressPublicToggle = false; }
        }
        catch { }
    }

    private async void TglDevicePublic_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressPublicToggle) return;

        bool want = TglDevicePublic.IsOn;

        var (ok, msg) = await AccountService.Instance.SetDevicePublicAsync(want);
        if (!ok)
        {
            // 失败就回滚开关，避免显示的状态和服务器不一致
            _suppressPublicToggle = true;
            try { TglDevicePublic.IsOn = !want; }
            finally { _suppressPublicToggle = false; }
            PublicHint.Text = "设置失败：" + msg;
            return;
        }

        PublicHint.Text = want
            ? "已开启：别人能在你的主页看到你的设备卡片（只显示机型、系统版本与连接次数）。"
            : "已关闭：别人在你的主页看不到任何设备。";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);

    private void TglHideOnScreenshot_Toggled(object sender, RoutedEventArgs e)
        => AppSettings.Instance.HideOnScreenshot = TglHideOnScreenshot.IsOn;

    private void TglAllowUnsigned_Toggled(object sender, RoutedEventArgs e)
    {
        AppSettings.Instance.AllowUnsignedPlugins = TglAllowUnsigned.IsOn;
        // 未签名插件的工具箱入口随开关即时生效（关闭时隐藏，开启时恢复）
        try { ToolRegistry.RefreshPluginTools(); } catch { }
    }

    private void Tgl_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch tgl) return;
        var s = AppSettings.Instance;
        switch (tgl.Name)
        {
            case "TglAutoUpload": s.AutoUploadInspection = tgl.IsOn; break;
            case "TglAutoCheck": s.AutoCheckUpdate = tgl.IsOn; break;
        }
    }

    private async void BtnPolicy_Click(object sender, RoutedEventArgs e)
        => await PrivacyPolicy.ShowAsync(this.XamlRoot);

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
