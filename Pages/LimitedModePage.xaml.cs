using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 精简模式统一页面：恢复模式 / DFU / pwnedDFU / 设备未信任 共用。
/// 显示四项信息：设备型号 / iOS 版本 / ECID / 标识（未信任时是 UDID，恢复模式下是序列号），
/// 外加模式说明与对应的操作按钮。
/// </summary>
public sealed partial class LimitedModePage : Page
{
    private LimitedDeviceInfo? _info;

    public LimitedModePage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _info = e.Parameter as LimitedDeviceInfo;
        if (_info == null) return;

        var badge = _info.Kind switch
        {
            LimitedModeKind.Recovery => "恢复模式",
            LimitedModeKind.Dfu => "DFU 模式",
            LimitedModeKind.PwnedDfu => "pwnedDFU 模式",
            _ => "精简模式"
        };
        ModeBadge.Text = badge;
        ModeTitle.Text = string.IsNullOrWhiteSpace(_info.ModeText) ? badge : _info.ModeText;
        ModeHint.Text = _info.ModeHint;

        // 最近引导过 ramdisk 的话，在这一页补一行状态（设备在 ramdisk 里就是恢复模式，页面就是这一页）
        if (RamdiskBoot.LastBootAt is { } bootedAt && DateTimeOffset.Now - bootedAt < TimeSpan.FromHours(2))
        {
            ModeHint.Text = (ModeHint.Text ?? string.Empty).TrimEnd()
                + $"\n\n已进入 Ramdisk（{bootedAt:HH:mm}）。可以从工具箱的「SSH ramdisk」里点「重开 SSH」拿到终端，点「重启设备」回到正常系统。";
        }

        ModelText.Text = Dash(_info.Model);
        IosText.Text = Dash(_info.IosVersion);
        EcidText.Text = Dash(_info.Ecid);
        // 恢复 / DFU 模式没有 UDID，第四行改成序列号；未信任时仍是 UDID
        IdentLabel.Text = string.IsNullOrWhiteSpace(_info.IdLabel) ? "UDID" : _info.IdLabel;
        UdidText.Text = Dash(_info.Udid);

        // 按模式显示可用操作
        ExitRecoveryButton.Visibility = _info.CanExitRecovery ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = _info.CanRetryTrust ? Visibility.Visible : Visibility.Collapsed;
        if (_info.NeedsManualExit)
        {
            ManualHint.Text = "该模式无法由软件直接退出，请按设备对应的按键组合手动重启后再重新连接。";
            ManualHint.Visibility = Visibility.Visible;
        }
        else
        {
            ManualHint.Visibility = Visibility.Collapsed;
        }
    }

    private static string Dash(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : s!;

    /// <summary>异步识别出机型后由 MainWindow 调用刷新显示。</summary>
    public void UpdateModel(string? model)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(model)) return;
            ModelText.Text = model;
        }
        catch { }
    }

    /// <summary>异步补到 iOS 版本后由 MainWindow 调用刷新显示。</summary>
    public void UpdateIosVersion(string? version)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(version)) return;
            IosText.Text = version;
        }
        catch { }
    }

    // ---- 恢复模式：退出 ----

    private async void ExitRecovery_Click(object sender, RoutedEventArgs e)
    {
        ExitRecoveryButton.IsEnabled = false;
        StatusText.Text = "正在发送退出指令…";
        StatusText.Visibility = Visibility.Visible;

        var (ok, output) = await Task.Run(() => RecoveryModeService.ExitRecovery());
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = ok ? "已发送退出指令" : "退出失败",
                Content = ok
                    ? "设备将重启到正常系统，请稍候。"
                    : "请确认设备仍处于恢复模式并重新连接。\n" + output,
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch { }

        StatusText.Visibility = Visibility.Collapsed;
        ExitRecoveryButton.IsEnabled = true;
    }

    // ---- 未信任：重新检测 ----

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not MainWindow mw) return;

        RetryButton.IsEnabled = false;
        StatusText.Text = "正在重新检测…";
        StatusText.Visibility = Visibility.Visible;
        try
        {
            await mw.RetryDetection();
        }
        catch (Exception ex) { App.Log("重新检测信任状态失败（忽略）: " + ex.Message); }
        finally
        {
            RetryButton.IsEnabled = true;
            StatusText.Text = mw.IsLimitedMode
                ? "仍未检测到信任状态。请先解锁设备，在\"信任此电脑\"弹窗中点\"信任\"，再点上方按钮。"
                : string.Empty;
            StatusText.Visibility = string.IsNullOrEmpty(StatusText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
    }
}
