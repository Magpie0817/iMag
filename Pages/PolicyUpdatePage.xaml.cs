using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 政策更新确认页（宿主：MainWindow.StartupOverlay）。
///
/// 与首次安装的同意页保持同一套交互：勾选后才可继续，不同意直接退出应用。
/// 版本号由 <see cref="PolicyConsent.ResolveAsync"/> 决定；如果这个版本不是内置的
/// 2026-11-08 版（说明是服务器后来下发的），就不展示固定的改动摘要，只提示去完整条款查看。
/// </summary>
public sealed partial class PolicyUpdatePage : UserControl
{
    private TaskCompletionSource<bool>? _result;

    public PolicyUpdatePage()
    {
        this.InitializeComponent();
    }

    /// <summary>显示本页并等待用户选择。true = 同意，false = 不同意（调用方应退出应用）。</summary>
    public Task<bool> RunAsync(string version)
    {
        VersionText.Text = "更新版本：" + version + " | 请确认后继续使用";

        bool known = string.Equals(version, PolicyConsent.BuiltInVersion, StringComparison.Ordinal);
        ChangeList.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
        GenericHint.Visibility = known ? Visibility.Collapsed : Visibility.Visible;

        AgreeCheck.IsChecked = false;
        AgreeBtn.IsEnabled = false;
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);

        _result = new TaskCompletionSource<bool>();
        return _result.Task;
    }

    private void AgreeCheck_Changed(object sender, RoutedEventArgs e)
        => AgreeBtn.IsEnabled = AgreeCheck.IsChecked == true;

    private void Agree_Click(object sender, RoutedEventArgs e)
    {
        if (AgreeCheck.IsChecked != true) return;
        var tcs = _result;
        _result = null;
        tcs?.TrySetResult(true);
    }

    private void Decline_Click(object sender, RoutedEventArgs e)
    {
        var tcs = _result;
        _result = null;
        tcs?.TrySetResult(false);
    }

    private async void Agreement_Click(object sender, RoutedEventArgs e)
    {
        try { await UserAgreement.ShowAsync(this.XamlRoot); }
        catch (Exception ex) { App.Log("显示用户协议失败（忽略）: " + ex.Message); }
    }

    private async void Privacy_Click(object sender, RoutedEventArgs e)
    {
        try { await PrivacyPolicy.ShowAsync(this.XamlRoot); }
        catch (Exception ex) { App.Log("显示隐私政策失败（忽略）: " + ex.Message); }
    }
}
