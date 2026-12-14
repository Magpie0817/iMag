using iMag.Services;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using iMag.Services.Store;

namespace iMag.Helpers;

/// <summary>
/// App Store 账号登录弹窗。
///
/// 整个流程在本机完成：SRP-6a 算出零知识证明，密码不上传、不落盘；
/// 拿到的是 Apple 的会话令牌（GS Token），用它代表用户向 App Store 请求授权。
/// 换来的 ipa 仍是加密包，装到这台账号授权的设备上由设备自己解密 —— 不需要重签名。
/// </summary>
public static class AppStoreSignIn
{
    private static readonly AppStoreAuthService Auth = new();

    public static AppStoreAuthService Service => Auth;

    /// <summary>已登录直接返回 true；否则弹窗，登录成功返回 true。</summary>
    public static async Task<bool> EnsureAsync()
    {
        if (Auth.HasSession) return true;

        // Apple 已停止向第三方客户端签发 store 凭证（见 AppStoreAuthService.ServiceSupported）。
        // 这条必须排在本机组件检查之前：本机组件齐不齐都没用了，再让用户去「重装 iMag」
        // 只是白折腾一趟。
        if (!AppStoreAuthService.ServiceSupported)
        {
            await new AppDialogContent
            {
                Title = L.T("AppStoreSignIn.Title.796637dd", "无法登录 App Store"),
                Content = new TextBlock
                {
                    Text = AppStoreAuthService.UnsupportedMessage,
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
            }.ShowAsync();
            return false;
        }

        if (!Auth.IsAvailable)
        {
            await new AppDialogContent
            {
                Title = L.T("AppStoreSignIn.Title.796637dd", "无法登录 App Store"),
                Content = new TextBlock
                {
                    Text = L.T("AppStoreSignIn.Text.9d9dcf83", "本机缺少 Apple 登录组件（AppleADI），无法完成登录。请重新安装 iMag 后重试。"),
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
            }.ShowAsync();
            return false;
        }

        var appleIdBox = new TextBox
        {
            PlaceholderText = L.T("AppStoreSignIn.PlaceholderText.f57856bf", "Apple ID（邮箱）"),
            Text = Auth.Session.AppleId,
        };
        var passwordBox = new PasswordBox { PlaceholderText = L.T("AppStoreSignIn.PlaceholderText.002f6e53", "密码") };
        var codeBox = new TextBox { PlaceholderText = L.T("AppStoreSignIn.PlaceholderText.08a2efb1", "6 位验证码"), MaxLength = 6, Visibility = Visibility.Collapsed };
        var hint = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = L.T("AppStoreSignIn.Text.2ce4fe10", "密码只在本机参与计算，不会发送到 iMag 服务器。"),
        };

        var panel = new StackPanel { Spacing = 10, Width = 320 };
        panel.Children.Add(appleIdBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(codeBox);
        panel.Children.Add(hint);

        var dialog = new AppDialogContent
        {
            Title = L.T("AppStoreSignIn.Title.1b68fab8", "登录 App Store"),
            Content = panel,
            PrimaryButtonText = L.T("AppStoreSignIn.PrimaryButtonText.003d0046", "登录"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
        };

        bool ok = false;
        bool needCode = false;
        string password = "";

        dialog.PrimaryButtonClick += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;

                if (!needCode)
                {
                    password = passwordBox.Password;
                    if (appleIdBox.Text.Trim().Length == 0 || password.Length == 0)
                    {
                        hint.Text = "请输入 Apple ID 和密码。";
                        e.Cancel = true;
                        return;
                    }
                    hint.Text = "正在登录…";
                }
                else
                {
                    if (codeBox.Text.Trim().Length < 4)
                    {
                        hint.Text = "请输入完整的验证码。";
                        e.Cancel = true;
                        return;
                    }
                    hint.Text = "正在验证…";
                }

                var result = needCode
                    ? await Auth.SubmitTwoFactorAsync(codeBox.Text.Trim(), CancellationToken.None)
                    : await Auth.SignInAsync(appleIdBox.Text.Trim(), password, CancellationToken.None);

                if (result.Status == AppStoreLoginStatus.Success)
                {
                    ok = true;
                    password = "";
                    return;
                }

                if (result.Status == AppStoreLoginStatus.NeedTwoFactor)
                {
                    needCode = true;
                    passwordBox.Visibility = Visibility.Collapsed;
                    appleIdBox.IsReadOnly = true;
                    codeBox.Visibility = Visibility.Visible;
                    codeBox.Focus(FocusState.Programmatic);
                    dialog.PrimaryButtonText = "验证";
                    hint.Text = result.Message + (result.TwoFactorHint.Length > 0 ? "\n" + result.TwoFactorHint : "");
                    e.Cancel = true;
                    return;
                }

                hint.Text = result.Message;
                // 密码错了就清空，别让用户对着一段星号反复点
                passwordBox.Password = "";
                password = "";
                e.Cancel = true;
            }
            catch (Exception ex)
            {
                App.Log("App Store 登录弹窗异常: " + ex.Message);
                hint.Text = "登录没有完成，请稍后重试。";
                e.Cancel = true;
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        return ok;
    }
}
