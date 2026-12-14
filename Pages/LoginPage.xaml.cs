using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;
using System;
using System.Threading.Tasks;

namespace iMag.Pages;

/// <summary>
/// 登录页（功能预留，暂不实现真实登录/注册）。
/// 提供「邮箱 / 用户名 / 用户 ID」+ 密码输入框、登录/注册按钮、GitHub / 微软第三方登录（禁用占位）、
/// 以及「登录即代表您同意用户协议和隐私政策」行内可点击链接。
/// </summary>
public sealed partial class LoginPage : Page
{
    public LoginPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);

        // GitHub Device Flow 需要把一次性代码展示给用户
        AccountService.Instance.DeviceCodePrompt = (code, uri) =>
        {
            this.DispatcherQueue.TryEnqueue(async () =>
            {
                await ShowNotReadyAsync(
                    $"请在浏览器中输入下面的代码完成 GitHub 授权：\n\n{code}\n\n地址：{uri}");
            });
        };

        RefreshAccountState();

        // 与设置 / 账户主页统一：淡入 + 轻微上滑，重复进入可被打断，减弱动效时直接落最终态。
        this.Loaded += (_, _) => iMag.Helpers.AnimationHelper.FadeSlideIn(
            this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    /// <summary>
    /// 从注册页 / 找回密码页 / 引导流程返回时，把用户名带回来（页面是 Required 缓存的，
    /// 返回时通常还是同一个实例，文本本来就在；这里兜住「重新导航」的情况）。
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            if (e.Parameter is string s && !string.IsNullOrWhiteSpace(s))
                UserBox.Text = s.Trim();
        }
        catch { }
    }

    /// <summary>刷新页面上的登录状态文案。</summary>
    private void RefreshAccountState()
    {
        try
        {
            var acc = AccountService.Instance;
            StatusText.Text = OnlineGate.Banned ? OnlineGate.BlockedMessage
                : acc.IsSignedIn
                    ? L.F("Login.F.edd9a38c", "已登录：{0}（{1}）", "", acc.DisplayName, acc.Subtitle)
                    : "未登录";
        }
        catch { }
    }

    /// <summary>返回并关闭账户页：回到设备信息页，并移除边栏账户标签。</summary>
    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw)
            mw.CloseAccount();
    }

    /// <summary>前往注册页（注册为独立页面），把已经输入的用户名 / 邮箱带过去。</summary>
    private void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // 本页由主窗口的 ContentFrame 导航而来，this.Frame 即 ContentFrame
            this.Frame?.Navigate(typeof(RegisterPage), (UserBox.Text ?? "").Trim());
        }
        catch (Exception ex)
        {
            App.Log("跳转到注册页失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>忘记密码：走「两台设备序列号」验证流程（同样带上已输入的用户名）。</summary>
    private void ForgotButton_Click(object sender, RoutedEventArgs e)
    {
        try { this.Frame?.Navigate(typeof(ForgotPasswordPage), (UserBox.Text ?? "").Trim()); }
        catch (Exception ex) { App.Log("跳转找回密码页失败（忽略）: " + ex.Message); }
    }

    /// <summary>账号 / 密码框里按回车等同于点「登录」。</summary>
    private void Input_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        LoginButton_Click(sender, e);
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var name = (UserBox.Text ?? "").Trim();
        var pass = PassBox.Password ?? "";
        if (name.Length == 0 || pass.Length == 0)
        {
            StatusText.Text = "请填写账号与密码";
            return;
        }

        LoginButton.IsEnabled = false;
        StatusText.Text = "正在登录…";
        try
        {
            var (ok, msg) = await AccountService.Instance.SignInPassportAsync(name, pass);
            StatusText.Text = msg;
            // 403 account_disabled 会置全局封禁态：立刻换成「已封禁」页，
            // 不能只留一行「无法连接服务器」的错误文字。
            if (!ok && OnlineGate.Banned)
            {
                // MainWindow 的 OnlineGate.Changed 通常已经把当前页换成 BannedPage；
                // 这里只在没切过去时兜底，避免重复导航产生两个封禁页实例。
                try
                {
                    if (this.Frame is { } f && f.Content is not BannedPage)
                        f.Navigate(typeof(BannedPage));
                }
                catch { }
                return;
            }
            if (ok) await OnSignedInAsync();
        }
        finally { LoginButton.IsEnabled = true; }
    }

    private async void GitHubButton_Click(object sender, RoutedEventArgs e)
    {
        await SignInWithProviderAsync(AccountProvider.GitHub);
    }

    private async void MsAccountButton_Click(object sender, RoutedEventArgs e)
    {
        await SignInWithProviderAsync(AccountProvider.Microsoft);
    }

    /// <summary>统一的第三方登录入口：失败原因直接显示在页面底部。</summary>
    private async Task SignInWithProviderAsync(AccountProvider provider)
    {
        GitHubButton.IsEnabled = false;
        MsAccountButton.IsEnabled = false;
        StatusText.Text = "正在打开浏览器授权…";
        try
        {
            string? error = null;
            var user = await AccountService.Instance.SignInAsync(provider, e => error = e);
            if (user != null) await OnSignedInAsync();
            else StatusText.Text = error ?? "已取消登录";
        }
        finally
        {
            GitHubButton.IsEnabled = true;
            MsAccountButton.IsEnabled = true;
        }
    }

    private Task OnSignedInAsync()
    {
        RefreshAccountState();
        StatusText.Text = "登录成功：" + AccountService.Instance.DisplayName;

        // 直接进账户主页（不再弹「仅保存登录状态」的提示）
        try { this.Frame?.Navigate(typeof(AccountPage)); } catch { }
        return Task.CompletedTask;
    }

    private async void AgreementLink_Click(object sender, RoutedEventArgs e)
    {
        await UserAgreement.ShowAsync(this.XamlRoot);
    }

    private async void PrivacyLink_Click(object sender, RoutedEventArgs e)
    {
        // 登录页的隐私政策链接：展示内置的完整隐私政策（离线可读）
        await PrivacyPolicy.ShowAsync(this.XamlRoot);
    }

    /// <summary>统一弹出“功能尚未开放”提示；单开护栏避免与已有对话框冲突导致崩溃。</summary>
    private async System.Threading.Tasks.Task ShowNotReadyAsync(string msg)
    {
        try
        {
            var d = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("Login.Title.bbf29975", "敬请期待"),
                Content = msg,
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = this.XamlRoot
            };
            await d.ShowAsync();
        }
        catch
        {
            // ContentDialog 单开护栏：已有对话框打开时忽略
        }
    }
}
