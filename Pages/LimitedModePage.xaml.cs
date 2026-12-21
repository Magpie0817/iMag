using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 精简模式统一页面：恢复模式 / DFU / pwnedDFU / 设备未信任 共用。
/// 恢复与未信任显示设备型号 / iOS 版本 / ECID / 标识；DFU 显示设备型号 / 产品类型 / ECID，
/// 并给出对应机型的退出按键步骤与“去刷机”入口。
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
            LimitedModeKind.PwnedDfu => "Pwned DFU模式",
            _ => "精简模式"
        };
        bool isDfu = _info.Kind is LimitedModeKind.Dfu or LimitedModeKind.PwnedDfu;
        bool isRecovery = _info.Kind == LimitedModeKind.Recovery;
        ModeBadge.Text = badge;
        // 恢复 / DFU 页标题已经是模式名，不再保留重复的徽章。
        bool showBadge = !(isDfu || isRecovery);
        ModeBadgeBorder.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
        ModeBadge.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
        ModeTitle.Text = isDfu
            ? (_info.Kind == LimitedModeKind.PwnedDfu
                ? L.T("LimitedMode.PwnedDfuTitle", "Pwned DFU模式", "Pwned DFU mode")
                : L.T("LimitedMode.DfuTitle", "DFU模式", "DFU Mode"))
            : (string.IsNullOrWhiteSpace(_info.ModeText) ? badge : _info.ModeText);
        ModeHint.Text = isDfu ? DfuExitGuide.Build(_info.ProductType) : _info.ModeHint;

        // 最近引导过 ramdisk 的话，在这一页补一行状态（设备在 ramdisk 里就是恢复模式，页面就是这一页）
        if (RamdiskBoot.LastBootAt is { } bootedAt && DateTimeOffset.Now - bootedAt < TimeSpan.FromHours(2))
        {
            ModeHint.Text = (ModeHint.Text ?? string.Empty).TrimEnd()
                + $"\n\n已进入 Ramdisk（{bootedAt:HH:mm}）。可以从工具箱的「SSH ramdisk」里点「重开 SSH」拿到终端，点「重启设备」回到正常系统。";
        }

        ModelText.Text = Dash(_info.Model);
        ProductTypeText.Text = Dash(_info.ProductType);
        IosText.Text = Dash(_info.IosVersion);
        IBootText.Text = Dash(_info.IBootVersion);
        EcidText.Text = FormatEcid(_info.Ecid);
        // 恢复 / DFU 模式没有 UDID，第四行改成序列号；未信任时仍是 UDID
        IdentLabel.Text = string.IsNullOrWhiteSpace(_info.IdLabel) ? "UDID" : _info.IdLabel;
        UdidText.Text = Dash(_info.Udid);

        // 各模式显示不同的信息组合与顺序：
        // 恢复：设备型号 / 产品类型 / iOS 版本 / 序列号 / ECID / iBoot 版本；
        // DFU：设备型号 / 产品类型 / ECID；pwned DFU 再加一行 Pwned（与型号同风格，方法名小写）；
        // 未信任：设备型号 / iOS 版本 / ECID / UDID。
        if (isDfu)
        {
            if (_info.Kind == LimitedModeKind.PwnedDfu)
            {
                PwnedValueText.Text = string.IsNullOrWhiteSpace(_info.Pwned)
                    ? "—"
                    : _info.Pwned.Trim().ToLowerInvariant();
                ShowInfoRows(ModelRow, ProductTypeRow, EcidRow, PwnedRow);
            }
            else
            {
                ShowInfoRows(ModelRow, ProductTypeRow, EcidRow);
            }
        }
        else if (isRecovery)
            ShowInfoRows(ModelRow, ProductTypeRow, IosRow, IdentRow, EcidRow, IBootRow);
        else
            ShowInfoRows(ModelRow, IosRow, EcidRow, IdentRow);

        // 按模式显示可用操作
        RetryButton.Visibility = _info.CanRetryTrust ? Visibility.Visible : Visibility.Collapsed;
        DfuButtonsPanel.Visibility = isDfu ? Visibility.Visible : Visibility.Collapsed;
        RecoveryButtonsPanel.Visibility = isRecovery ? Visibility.Visible : Visibility.Collapsed;
        if (isDfu)
        {
            ExitDfuButton.Content = L.T("LimitedMode.ExitDfuButton", "退出DFU模式", "Exit DFU mode");
            FlashButton.Content = L.T("LimitedMode.FlashButton", "去刷机", "Flash");
            ManualHint.Visibility = Visibility.Collapsed;
        }
        else if (isRecovery)
        {
            RecoveryFlashButton.Content = L.T("LimitedMode.FlashButton", "去刷机", "Flash");
            ManualHint.Visibility = Visibility.Collapsed;
        }
        else if (_info.NeedsManualExit)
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

    private void ShowInfoRows(params FrameworkElement[] rows)
    {
        InfoRows.Children.Clear();
        foreach (FrameworkElement row in rows)
        {
            row.Visibility = Visibility.Visible;
            InfoRows.Children.Add(row);
        }
    }

    private static string FormatEcid(string? ecid)
    {
        if (string.IsNullOrWhiteSpace(ecid) || ecid == "—") return "—";
        string s = ecid.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong value))
            return "0x" + value.ToString("X", CultureInfo.InvariantCulture);
        return "0x" + s.ToUpperInvariant();
    }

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

    /// <summary>服务器补到产品类型后由 MainWindow 调用刷新显示。</summary>
    public void UpdateProductType(string? productType)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(productType)) ProductTypeText.Text = productType;
        }
        catch { }
    }

    /// <summary>本机读到 iBoot 版本后由 MainWindow 调用刷新显示。</summary>
    public void UpdateIBootVersion(string? version)
    {
        try
        {
            IBootText.Text = string.IsNullOrWhiteSpace(version) ? "—" : version;
        }
        catch { }
    }

    /// <summary>异步补到或清空 iOS 版本后由 MainWindow 调用刷新显示。</summary>
    public void UpdateIosVersion(string? version)
    {
        try
        {
            IosText.Text = string.IsNullOrWhiteSpace(version) ? "—" : version;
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

    // ---- DFU / pwnedDFU：显示退出按键步骤 ----

    private async void ExitDfu_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string guide = DfuExitGuide.Build(_info?.ProductType);
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("LimitedMode.ExitDfuTitle", "退出DFU模式", "Exit DFU mode"),
                Content = guide,
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch { }
    }

    // ---- DFU / pwnedDFU：去刷机 ----

    private void Flash_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindow is MainWindow mw) mw.OpenFlashPage();
        }
        catch (Exception ex)
        {
            App.Log("打开刷机页失败（忽略）: " + ex.Message);
        }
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
