using System;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设置 → 固件下载：是否叠加 BetaHub 的 beta 固件、以及固件保存目录。
/// 所有改动立即写入 AppSettings，刷机页与「固件下载」页下次取路径时生效。
/// </summary>
public sealed partial class SettingsFirmwarePage : Page
{
    private bool _loading;

    public SettingsFirmwarePage()
    {
        this.InitializeComponent();

        _loading = true;
        try
        {
            var s = AppSettings.Instance;
            TglBetaHub.IsOn = s.FirmwareIncludeBetaHub;
            TxtDir.Text = (s.FirmwareDir ?? "").Trim();
        }
        finally { _loading = false; }

        UpdateDirHint();
        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);

    private void UpdateDirHint()
    {
        var custom = (AppSettings.Instance.FirmwareDir ?? "").Trim();
        DefaultDirHint.Text = string.IsNullOrWhiteSpace(custom)
            ? "当前使用默认目录：" + FirmwarePaths.DefaultDownloadDir
              + "（有 D 盘用 D 盘，没有则用 C 盘）"
            : "当前使用自定义目录：" + custom;
    }

    private void TglBetaHub_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettings.Instance.FirmwareIncludeBetaHub = TglBetaHub.IsOn;
        StatusText.Text = TglBetaHub.IsOn
            ? "已启用：beta 固件会合并 BetaHub 的结果。"
            : "已关闭：只使用 ipsw.me 的固件列表。";
    }

    private void TxtDir_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettings.Instance.FirmwareDir = (TxtDir.Text ?? "").Trim();
        UpdateDirHint();
        StatusText.Text = "已保存固件目录。";
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add("*");
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;

            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            TxtDir.Text = folder.Path;
            AppSettings.Instance.FirmwareDir = folder.Path;
            UpdateDirHint();
            StatusText.Text = "已设为：" + folder.Path;
        }
        catch (Exception ex) { StatusText.Text = "选择目录失败：" + ex.Message; }
    }

    private void ResetDir_Click(object sender, RoutedEventArgs e)
    {
        TxtDir.Text = "";
        AppSettings.Instance.FirmwareDir = "";
        UpdateDirHint();
        StatusText.Text = "已恢复默认目录。";
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = FirmwarePaths.DownloadDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + dir + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { StatusText.Text = "打开目录失败：" + ex.Message; }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
