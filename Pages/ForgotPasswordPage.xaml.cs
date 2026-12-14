using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 找回密码：输入用户名 → 拿到该账号下两台设备的 iOS 版本 → 填写这两台设备的序列号 → 设置新密码。
/// 只给 iOS 版本不给序列号，避免泄露；序列号在设备「设置 → 通用 → 关于本机」里可查。
/// </summary>
public sealed partial class ForgotPasswordPage : Page
{
    private List<ForgotDevice> _devices = new();

    public ForgotPasswordPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
        this.Loaded += (_, _) => Helpers.AnimationHelper.FadeSlideIn(
            this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    /// <summary>从登录页跳过来时带上用户已经输入的账号，省得重敲。</summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            if (e.Parameter is string s && !string.IsNullOrWhiteSpace(s))
                NameBox.Text = s.Trim();
        }
        catch { }
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0)
        {
            StatusText.Text = "请输入用户名";
            return;
        }

        NextBtn.IsEnabled = false;
        StatusText.Text = "正在查找该账号的设备记录…";
        try
        {
            var (ok, msg, devices) = await AccountService.Instance.ForgotChallengeAsync(name);
            _devices = devices;

            if (!ok || devices.Count < 2)
            {
                StatusText.Text = msg.Length > 0 ? msg
                    : "该账号下已记录的设备不足 2 台，无法通过此方式找回。可以在下方留下联系方式，由管理员人工重置。";
                ContactPanel.Visibility = Visibility.Visible;
                ContactBox.Text = "";
                MessageBox.Text = "";
                return;
            }

            ContactPanel.Visibility = Visibility.Collapsed;

            Dev1Label.Text = "设备 1（系统版本 " + devices[0].IosVersion + "）";
            Dev2Label.Text = "设备 2（系统版本 " + devices[1].IosVersion + "）";
            Serial1Box.Text = "";
            Serial2Box.Text = "";

            Step1.Visibility = Visibility.Collapsed;
            Step2.Visibility = Visibility.Visible;
            StatusText.Text = "";
        }
        finally { NextBtn.IsEnabled = true; }
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim();
        var s1 = (Serial1Box.Text ?? "").Trim();
        var s2 = (Serial2Box.Text ?? "").Trim();
        var pwd = NewPassBox.Password ?? "";
        var confirm = ConfirmPassBox.Password ?? "";

        if (s1.Length == 0 || s2.Length == 0)
        {
            StatusText.Text = "请填写两台设备的序列号";
            return;
        }
        if (pwd.Length < 8)
        {
            StatusText.Text = "新密码至少 8 位";
            return;
        }
        if (pwd != confirm)
        {
            StatusText.Text = "两次输入的新密码不一致";
            return;
        }
        if (_devices.Count < 2)
        {
            StatusText.Text = "验证信息已失效，请重新开始。";
            return;
        }

        ResetBtn.IsEnabled = false;
        StatusText.Text = "正在验证…";
        try
        {
            var answers = new List<(int Index, string Serial)>
            {
                (_devices[0].Index, s1),
                (_devices[1].Index, s2)
            };

            var (ok, msg) = await AccountService.Instance.ForgotResetAsync(name, answers, pwd);
            StatusText.Text = msg;

            if (ok)
            {
                var dialog = new AppDialogContent
                {
                    RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                    Title = L.T("ForgotPassword.Title.20d18218", "密码已重置"),
                    Content = L.T("ForgotPassword.Content.93711faa", "请用新密码登录。"),
                    CloseButtonText = L.T("ForgotPassword.CloseButtonText.1629e2d9", "去登录"),
                    XamlRoot = this.XamlRoot
                };
                try { await dialog.ShowAsync(); } catch { }
                this.Frame?.Navigate(typeof(LoginPage), name);
            }
        }
        finally { ResetBtn.IsEnabled = true; }
    }

    private async void SubmitRequest_Click(object sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim();
        var contact = (ContactBox.Text ?? "").Trim();
        var message = (MessageBox.Text ?? "").Trim();

        if (name.Length == 0) { StatusText.Text = "请回到第一步填写用户名"; return; }
        if (contact.Length == 0) { StatusText.Text = "请填写联系方式"; return; }

        SubmitRequestBtn.IsEnabled = false;
        StatusText.Text = "正在提交…";
        try
        {
            var (ok, msg) = await AccountService.Instance.RequestResetAsync(name, contact, message);
            StatusText.Text = msg;
            if (ok)
            {
                ContactPanel.Visibility = Visibility.Collapsed;
                var dialog = new AppDialogContent
                {
                    RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                    Title = L.T("ForgotPassword.Title.1d976646", "申请已提交"),
                    Content = L.T("ForgotPassword.Content.a8f2509e", "我们会通过你留下的联系方式与你联系。"),
                    CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                    XamlRoot = this.XamlRoot
                };
                try { await dialog.ShowAsync(); } catch { }
            }
        }
        finally { SubmitRequestBtn.IsEnabled = true; }
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        Step2.Visibility = Visibility.Collapsed;
        Step1.Visibility = Visibility.Visible;
        StatusText.Text = "";
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        // 优先后退：登录页是 Required 缓存的，后退能保住用户已经输入的账号
        try
        {
            if (this.Frame is { CanGoBack: true } f) f.GoBack();
            else this.Frame?.Navigate(typeof(LoginPage));
        }
        catch { if (Frame.CanGoBack) Frame.GoBack(); }
    }
}
