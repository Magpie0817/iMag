using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 账号被远端封禁后的落地页。只保留三个出口：向管理员申诉、重新检查状态、退出登录。
/// 在线功能由 Services/OnlineGate 统一拦截，本页不发起任何其它网络请求。
/// </summary>
public sealed partial class BannedPage : Page
{
    public BannedPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
        this.Loaded += (_, _) =>
        {
            iMag.Helpers.AnimationHelper.FadeSlideIn(
                this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
            Refresh();
        };
    }

    private void Refresh()
    {
        try
        {
            var acc = AccountService.Instance;
            NameText.Text = acc.IsSignedIn ? acc.DisplayName : "账号已停用";
            IdText.Text = acc.CurrentUser?.Id is { Length: > 0 } id ? "@" + id : "—";
            ReasonText.Text = OnlineGate.BlockedMessage;
        }
        catch { }
    }

    /// <summary>申诉：唯一保留的在线入口，服务端写入 account_appeals 供后台处理。</summary>
    private async void Appeal_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 120,
            PlaceholderText = L.T("Banned.PlaceholderText.c8bf2308", "请说明申诉理由（最多 200 字）"),
            MaxLength = 200
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Banned.Text.96782738", "申诉会提交给管理员。每个账号只保留一条待处理申诉。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8
        });
        panel.Children.Add(box);

        var dialog = new AppDialogContent
        {
            RequestedTheme = iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Banned.Title.df8de430", "向管理员申诉"),
            Content = panel,
            PrimaryButtonText = L.T("Banned.PrimaryButtonText.74b63396", "提交申诉"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            XamlRoot = this.XamlRoot
        };

        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch { return; }   // ContentDialog 单开护栏

        if (result != ContentDialogResult.Primary) return;
        var reason = (box.Text ?? "").Trim();
        if (reason.Length == 0) { StatusText.Text = "请填写申诉说明"; return; }

        AppealButton.IsEnabled = false;
        StatusText.Text = "正在提交申诉…";
        try
        {
            var (ok, msg) = await AccountService.Instance.SubmitAppealAsync(reason);
            StatusText.Text = msg;
            _ = ok;
        }
        catch (Exception ex) { App.Log("提交申诉失败: " + ex.Message); StatusText.Text = "提交失败，请稍后重试。"; }
        finally { AppealButton.IsEnabled = true; }
    }

    /// <summary>重新向服务器确认账号状态；解封后 MainWindow 会自动把本页换成账户主页。</summary>
    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        RecheckButton.IsEnabled = false;
        StatusText.Text = "正在检查账号状态…";
        try
        {
            await AccountService.Instance.RevalidateAsync();
            StatusText.Text = OnlineGate.Banned
                ? OnlineGate.BlockedMessage + "（仍处于封禁状态）"
                : "账号状态已恢复正常";
        }
        catch (Exception ex) { App.Log("复查账号状态失败: " + ex.Message); StatusText.Text = "检查失败，请稍后重试。"; }
        finally { RecheckButton.IsEnabled = true; }
    }

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // SignOut() 内部会清掉封禁态，MainWindow 的 OnlineGate.Changed(false)
            // 随即把本页换成登录页。这里排到 UI 队列尾部再做一次兜底检查：
            // 既不会和 MainWindow 的导航重复创建新页面，也不会在它异常时卡在封禁页。
            AccountService.Instance.SignOut();
            this.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (this.Frame is { } f && f.Content is not LoginPage)
                        f.Navigate(typeof(LoginPage));
                }
                catch { }
            });
        }
        catch (Exception ex) { App.Log("封禁页退出登录失败（忽略）: " + ex.Message); }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.CloseAccount();
    }
}
