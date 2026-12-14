using System;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using iMag.Helpers;
using iMag.Services;
using Windows.System;

namespace iMag.Pages;

/// <summary>首次启动里登录 / 注册流程的结果。</summary>
public enum OnboardingAuthResult
{
    /// <summary>用户选择「先跳过」，之后在应用内仍可登录。</summary>
    Skipped,
    /// <summary>登录或注册成功，并且已经在「大功告成」页点过「开始使用」。</summary>
    Done
}

/// <summary>
/// 首次启动专用的登录 / 注册界面（注册、登录、完成三态）。
///
/// 与 App 内的账户页不同：这里没有边栏、没有账户主页、没有设置入口，
/// 只保留「登录」和「注册」两个功能，避免新用户第一次就掉进完整的账户体系里。
/// 新用户先用注册，老用户从底部「去登录」切过去。
/// 宿主是 MainWindow 的 StartupOverlay（不透明、盖住含标题栏的整个窗口）。
/// </summary>
public sealed partial class OnboardingAuth : UserControl
{
    // 状态文字颜色自己构造：ThemeResource 的键在 Application.Resources 里取不到
    // （会抛 KeyNotFound），和 AppInfo / InstallAppPanel 的做法保持一致。
    private static readonly SolidColorBrush ErrorBrush = new(ColorHelper.FromArgb(255, 209, 52, 56));
    private static readonly SolidColorBrush SuccessBrush = new(ColorHelper.FromArgb(255, 16, 124, 16));
    private static readonly SolidColorBrush NeutralBrush = new(ColorHelper.FromArgb(255, 120, 120, 120));

    // 对钩两条线段的终点（与 XAML 里的静态值一致）
    private const double Leg1StartX = 28, Leg1StartY = 50, Leg1EndX = 42, Leg1EndY = 64;
    private const double Leg2StartX = 42, Leg2StartY = 64, Leg2EndX = 70, Leg2EndY = 34;

    private TaskCompletionSource<OnboardingAuthResult>? _tcs;

    public OnboardingAuth()
    {
        this.InitializeComponent();
    }

    // ---- 对外接口 ----

    /// <summary>
    /// 开始这次登录 / 注册。返回时遮罩可以收起：
    /// <see cref="OnboardingAuthResult.Skipped"/> 表示跳过，<see cref="OnboardingAuthResult.Done"/> 表示
    /// 已经登录成功并且用户点过了「开始使用」。
    /// </summary>
    public Task<OnboardingAuthResult> RunAsync()
    {
        Reset();
        _tcs = new TaskCompletionSource<OnboardingAuthResult>();

        // 光标直接落在用户 ID 框里，用户走完引导就能开始敲
        try { RegUserBox.Focus(FocusState.Programmatic); } catch { }

        return _tcs.Task;
    }

    /// <summary>把界面恢复到初始的注册态（宿主隐藏遮罩时调用，避免下次进来还停在完成页）。</summary>
    public void Reset()
    {
        LoginUserBox.Text = "";
        LoginPassBox.Password = "";
        RegUserBox.Text = "";
        RegNameBox.Text = "";
        RegEmailBox.Text = "";
        RegPassBox.Password = "";
        RegConfirmBox.Password = "";
        SetStatus(LoginStatus, null, false);
        SetStatus(RegisterStatus, null, false);
        LoginBtn.IsEnabled = true;
        RegisterBtn.IsEnabled = true;
        SkipBtn.Visibility = Visibility.Visible;
        EndCheck();
        ShowPanel(PanelRegister);
    }

    // ---- 面板切换 ----

    /// <summary>瞬时切换（初始化 / 复位用，不带动画）。</summary>
    private void ShowPanel(FrameworkElement panel)
    {
        PanelRegister.Visibility = ReferenceEquals(panel, PanelRegister) ? Visibility.Visible : Visibility.Collapsed;
        PanelLogin.Visibility = ReferenceEquals(panel, PanelLogin) ? Visibility.Visible : Visibility.Collapsed;
        PanelDone.Visibility = ReferenceEquals(panel, PanelDone) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 带过渡的面板切换：旧面板立刻收起，新面板淡入并轻微上滑。
    /// 不做交叉淡出 —— 三个面板挤在同一个 StackPanel 里，同时可见会让高度跳一下。
    /// </summary>
    private void SwitchTo(FrameworkElement panel)
    {
        ShowPanel(panel);
        AnimationHelper.FadeSlideIn(panel, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 14);
    }

    private void SetStatus(TextBlock target, string? text, bool error)
    {
        bool show = !string.IsNullOrWhiteSpace(text);
        target.Text = text ?? "";
        target.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        target.Foreground = error ? ErrorBrush : NeutralBrush;
    }

    private void SetStatusSuccess(TextBlock target, string? text)
    {
        bool show = !string.IsNullOrWhiteSpace(text);
        target.Text = text ?? "";
        target.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        target.Foreground = SuccessBrush;
    }

    // ---- 表单切换 ----

    private void ShowRegister_Click(object sender, RoutedEventArgs e)
    {
        SetStatus(RegisterStatus, null, false);
        SwitchTo(PanelRegister);
        try { RegUserBox.Focus(FocusState.Programmatic); } catch { }
    }

    private void ShowLogin_Click(object sender, RoutedEventArgs e)
    {
        SetStatus(LoginStatus, null, false);
        SwitchTo(PanelLogin);
        try { LoginUserBox.Focus(FocusState.Programmatic); } catch { }
    }

    // ---- 回车提交 ----

    private void LoginBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        _ = DoLoginAsync();
    }

    private void RegisterBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        _ = DoRegisterAsync();
    }

    // ---- 登录 ----

    private async void Login_Click(object sender, RoutedEventArgs e) => await DoLoginAsync();

    private async Task DoLoginAsync()
    {
        if (!LoginBtn.IsEnabled) return;   // 正在登录中，忽略连点 / 连按回车

        var name = (LoginUserBox.Text ?? "").Trim();
        var pass = LoginPassBox.Password ?? "";
        if (name.Length == 0 || pass.Length == 0)
        {
            SetStatus(LoginStatus, "请填写账号与密码", true);
            return;
        }

        LoginBtn.IsEnabled = false;
        SetStatus(LoginStatus, "正在登录…", false);
        try
        {
            var (ok, msg) = await AccountService.Instance.SignInPassportAsync(name, pass);
            if (ok)
            {
                ShowDone();
                return;
            }
            SetStatus(LoginStatus, OnlineGate.Banned ? OnlineGate.BlockedMessage : msg, true);
        }
        catch (Exception ex)
        {
            App.Log("引导内登录失败（忽略）: " + ex.Message);
            SetStatus(LoginStatus, "登录失败：" + ex.Message, true);
        }
        finally { LoginBtn.IsEnabled = true; }
    }

    // ---- 注册 ----

    private async void Register_Click(object sender, RoutedEventArgs e) => await DoRegisterAsync();

    private async Task DoRegisterAsync()
    {
        if (!RegisterBtn.IsEnabled) return;

        var userId = (RegUserBox.Text ?? "").Trim();
        var displayName = (RegNameBox.Text ?? "").Trim();
        var email = (RegEmailBox.Text ?? "").Trim();
        var pass = RegPassBox.Password ?? "";
        var confirm = RegConfirmBox.Password ?? "";

        if (userId.Length == 0 || displayName.Length == 0 || pass.Length == 0)
        {
            SetStatus(RegisterStatus, "请填写用户 ID、用户名与密码", true);
            return;
        }
        if (displayName.Length > 32)
        {
            SetStatus(RegisterStatus, "用户名最多 32 个字符", true);
            return;
        }
        // 与服务端 valid_username() 同一套规则，避免提交后才被拒
        if (!System.Text.RegularExpressions.Regex.IsMatch(userId, @"^[A-Za-z0-9_.\-]{3,32}$"))
        {
            SetStatus(RegisterStatus, "用户 ID 需 3–32 位，仅字母/数字/_ . -", true);
            return;
        }
        if (pass.Length < 8)
        {
            SetStatus(RegisterStatus, "密码至少 8 位", true);
            return;
        }
        if (pass != confirm)
        {
            SetStatus(RegisterStatus, "两次输入的密码不一致", true);
            return;
        }

        RegisterBtn.IsEnabled = false;
        SetStatus(RegisterStatus, "正在提交…", false);
        try
        {
            var (ok, msg) = await AccountService.Instance.RegisterPassportAsync(
                userId, displayName, pass, email);

            if (!ok)
            {
                SetStatus(RegisterStatus, msg, true);
                return;
            }

            // 注册成功：直接用刚填的密码登录一次，能登上就直接进完成页，
            // 省掉「注册 → 回登录页再敲一遍」这一步。
            SetStatusSuccess(RegisterStatus, "注册成功，正在登录…");
            var (signInOk, signInMsg) = await AccountService.Instance.SignInPassportAsync(userId, pass);
            if (signInOk)
            {
                ShowDone();
                return;
            }

            // 自动登录失败（比如服务端要求先审核）：把用户 ID 带回登录页
            App.Log("注册后自动登录失败（忽略）: " + signInMsg);
            SwitchTo(PanelLogin);
            LoginUserBox.Text = userId;
            SetStatusSuccess(LoginStatus, "注册成功，请用刚才的密码登录");
        }
        catch (Exception ex)
        {
            App.Log("引导内注册失败（忽略）: " + ex.Message);
            SetStatus(RegisterStatus, "注册失败：" + ex.Message, true);
        }
        finally { RegisterBtn.IsEnabled = true; }
    }

    // ---- 完成页 ----

    private void ShowDone()
    {
        var acc = AccountService.Instance;
        DoneText.Text = acc.IsSignedIn && !string.IsNullOrWhiteSpace(acc.DisplayName)
            ? L.F("OnboardingAuth.F.a25c2351", "你已经用 {0} 登录。接下来连接你的 iPhone 或 iPad，就可以开始使用了。", "", acc.DisplayName)
            : "账号已就绪。接下来连接你的 iPhone 或 iPad，就可以开始使用了。";

        SkipBtn.Visibility = Visibility.Collapsed;
        SwitchTo(PanelDone);

        // 面板刚变可见时布局还没跑完，等一帧再画对钩
        DispatcherQueue.TryEnqueue(() => PlayCheckAnimation());

        try { DoneBtn.Focus(FocusState.Programmatic); } catch { }
    }

    /// <summary>把两条线段推回起点（下一次播放前调用，避免残留上一次的半截对钩）。</summary>
    private void RewindCheck()
    {
        CheckLeg1.X2 = Leg1StartX; CheckLeg1.Y2 = Leg1StartY;
        CheckLeg2.X2 = Leg2StartX; CheckLeg2.Y2 = Leg2StartY;
        CheckLeg1.Opacity = 1; CheckLeg2.Opacity = 1;
    }

    /// <summary>把两条线段放到终点位置（完整对钩）。复位与动画兜底都用它。</summary>
    private void EndCheck()
    {
        CheckLeg1.X2 = Leg1EndX; CheckLeg1.Y2 = Leg1EndY;
        CheckLeg2.X2 = Leg2EndX; CheckLeg2.Y2 = Leg2EndY;
        CheckLeg1.Opacity = 1; CheckLeg2.Opacity = 1;
    }

    /// <summary>
    /// 对钩「画」出来：两条 Line 的 X2/Y2 从起点推到终点，短边先落笔，长边延迟 140ms 跟上。
    /// 形状属性走不了合成器动画，只能开 EnableDependentAnimation 在 UI 线程跑 ——
    /// 这一页是一次性动画，代价可以接受；失败时直接把线摆到终点，至少能看到完整的对钩。
    /// </summary>
    private void PlayCheckAnimation()
    {
        bool reduce = AppSettings.Instance.ReduceEffects;

        if (reduce) { EndCheck(); return; }

        try
        {
            RewindCheck();

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            DoubleAnimation K(double from, double to, int ms, int delay = 0) => new()
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease,
                EnableDependentAnimation = true
            };

            void Add(DoubleAnimation a, DependencyObject target, string prop)
            {
                Storyboard.SetTarget(a, target);
                Storyboard.SetTargetProperty(a, prop);
                sb.Children.Add(a);
            }

            Add(K(Leg1StartX, Leg1EndX, 170), CheckLeg1, "X2");
            Add(K(Leg1StartY, Leg1EndY, 170), CheckLeg1, "Y2");
            Add(K(Leg2StartX, Leg2EndX, 280, 140), CheckLeg2, "X2");
            Add(K(Leg2StartY, Leg2EndY, 280, 140), CheckLeg2, "Y2");

            sb.Begin();
        }
        catch (Exception ex)
        {
            App.Log("对钩动画失败（直接显示完整对钩）: " + ex.Message);
            EndCheck();
        }
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Finish();

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        var tcs = _tcs;
        _tcs = null;
        tcs?.TrySetResult(OnboardingAuthResult.Skipped);
    }

    private void Finish()
    {
        var tcs = _tcs;
        _tcs = null;
        tcs?.TrySetResult(OnboardingAuthResult.Done);
    }

    // ---- 条款 ----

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
