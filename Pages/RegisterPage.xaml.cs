using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;
using System;
using System.Threading.Tasks;

namespace iMag.Pages;

/// <summary>
/// 注册页。用户名（昵称，用户可随时自助修改）与用户 ID（登录名 / 主页 @ 显示，注册后锁定，
/// 只能由管理员在服务端修改）是**两个独立字段**，分别对应 users.display_name 与 users.username。
/// 返回时回到登录页（仍处在账户上下文中，边栏账户标签保留）。
/// </summary>
public sealed partial class RegisterPage : Page
{
    public RegisterPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);

        // 登录流程所有页面统一用同一套入场过渡（与设置页一致）。
        this.Loaded += (_, _) => iMag.Helpers.AnimationHelper.FadeSlideIn(
            this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    /// <summary>
    /// 从登录页跳过来时带上用户已经输入的账号：含 @ 视为邮箱填进邮箱框，
    /// 其余填进「用户 ID」。这样用户不用重敲一遍。
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            if (e.Parameter is not string s || string.IsNullOrWhiteSpace(s)) return;
            s = s.Trim();
            if (s.Contains('@')) EmailBox.Text = s;
            else UserBox.Text = s;
        }
        catch { }
    }

    /// <summary>返回登录页（账户上下文不退出，边栏账户标签保留）。</summary>
    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // 优先后退：登录页是 Required 缓存的，后退能保住用户已经输入的账号
            if (this.Frame is { CanGoBack: true } f) f.GoBack();
            else this.Frame?.Navigate(typeof(LoginPage));
        }
        catch (Exception ex)
        {
            App.Log("返回登录页失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>任一输入框里按回车等同于点「注册」。</summary>
    private void Input_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        RegisterButton_Click(sender, e);
    }

    private async void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        var displayName = (NameBox.Text ?? "").Trim();
        var userId = (UserBox.Text ?? "").Trim();
        var email = (EmailBox.Text ?? "").Trim();
        var pass = PassBox.Password ?? "";
        var confirm = ConfirmBox.Password ?? "";

        if (displayName.Length == 0 || userId.Length == 0 || pass.Length == 0)
        {
            StatusText.Text = "请填写用户名、用户 ID 与密码";
            return;
        }
        if (displayName.Length > 32)
        {
            StatusText.Text = "用户名最多 32 个字符";
            return;
        }
        // 与服务端 valid_username() 保持同一套规则，避免提交后才被拒
        if (!System.Text.RegularExpressions.Regex.IsMatch(userId, @"^[A-Za-z0-9_.\-]{3,32}$"))
        {
            StatusText.Text = "用户 ID 需 3–32 位，仅字母/数字/_ . -";
            return;
        }
        if (pass.Length < 8)
        {
            StatusText.Text = "密码至少 8 位";
            return;
        }
        if (pass != confirm)
        {
            StatusText.Text = "两次输入的密码不一致";
            return;
        }

        RegisterButton.IsEnabled = false;
        StatusText.Text = "正在提交…";
        try
        {
            var (ok, msg) = await AccountService.Instance.RegisterPassportAsync(
                userId, displayName, pass, email);
            StatusText.Text = msg;
            if (ok)
            {
                // 注册成功后回登录页，并把这个用户 ID 带回去填好
                this.Frame?.Navigate(typeof(LoginPage), userId);
            }
        }
        finally { RegisterButton.IsEnabled = true; }
    }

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
