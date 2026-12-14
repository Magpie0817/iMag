using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设置 → 托盘：关闭行为、静音模式、托盘图标明暗，以及快捷的「打开主界面 / 退出程序」。
/// 所有改动立即写入 AppSettings（LocalSettings 持久化），并由 MainWindow 同步到托盘图标。
/// </summary>
public sealed partial class SettingsTrayPage : Page
{
    private bool _loading;   // 初始化控件时抑制 Toggled / SelectionChanged 回写

    public SettingsTrayPage()
    {
        this.InitializeComponent();
        _loading = true;
        try
        {
            var s = AppSettings.Instance;
            TglCloseToTray.IsOn = s.CloseToTray;
            TglMuted.IsOn = s.TrayMuted;
            TglNotify.IsOn = s.DeviceNotifyEnabled;
            CmbIconTheme.SelectedIndex = s.TrayIconTheme switch
            {
                "Light" => 1,
                "Dark" => 2,
                _ => 0
            };
        }
        finally { _loading = false; }

        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        RefreshStatus();
    }

    /// <summary>显示托盘 / 通知的可用状态，便于用户自助排查。</summary>
    private void RefreshStatus()
    {
        var s = AppSettings.Instance;
        var parts = new List<string>();
        parts.Add(TrayIcon.IsActive ? "托盘图标已就绪。" : "托盘图标当前不可用（可能被系统或安全软件拦截），关闭行为会退回直接退出。");

        // 明确告诉用户当前实际走的是哪条通道：提权进程的系统通知会被 Windows 丢弃，
        // 程序改发托盘气泡 —— 两者看起来都是右下角弹窗，但排查时要能区分。
        bool elevated = false;
        try { elevated = Environment.IsPrivilegedProcess; } catch { }
        parts.Add(elevated
            ? "通知通道：托盘气泡（当前以管理员权限运行，系统通知会被 Windows 丢弃）。"
            : "通知通道：系统通知（" + AppNotifier.PermissionText() + "）。");

        if (!s.DeviceNotifyEnabled) parts.Add("\"启用设备连接通知\"当前是关闭的，新设备连接时不会弹通知。");
        if (s.TrayMuted) parts.Add("已开启静音，新设备连接时不会弹通知。");

        if (!AppNotifier.IsReady && !elevated) parts.Add("通知通道未注册成功。");
        if (!string.IsNullOrWhiteSpace(AppNotifier.LastError)) parts.Add("最近一次错误：" + AppNotifier.LastError);
        StatusText.Text = string.Join("\n", parts);
    }

    private void TestNotify_Click(object sender, RoutedEventArgs e)
    {
        bool ok = AppNotifier.SendTest();
        RefreshStatus();
        if (!ok)
        {
            StatusText.Text += "\n测试通知发送失败，请核对上面的权限状态。";
        }
    }

    private void Tgl_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleSwitch tgl) return;
        var s = AppSettings.Instance;
        if (ReferenceEquals(tgl, TglCloseToTray)) s.CloseToTray = tgl.IsOn;
        else if (ReferenceEquals(tgl, TglMuted)) s.TrayMuted = tgl.IsOn;
        else if (ReferenceEquals(tgl, TglNotify)) s.DeviceNotifyEnabled = tgl.IsOn;
    }

    private void CmbIconTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        AppSettings.Instance.TrayIconTheme = CmbIconTheme.SelectedIndex switch
        {
            1 => "Light",
            2 => "Dark",
            _ => "Auto"
        };
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.ShowFromTray();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.ExitFromSettings();
        else Application.Current.Exit();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
