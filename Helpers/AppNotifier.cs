using iMag.Services;
using System;
using System.Collections.Generic;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace iMag.Helpers;

/// <summary>
/// 系统通知（Windows App SDK 的 AppNotification，无需第三方包）。
/// 用途：检测到新设备连接时弹一条 toast；点击通知把主窗口叫回前台。
///
/// 可靠性处理：
/// - <c>Register()</c> 允许重试（首次失败后可在下次推送前再注册一次），
///   并把失败原因记到 <see cref="LastError"/>，设置页可以直接看到。
/// - 推送失败不再静默：同样记录到 <see cref="LastError"/>。
/// - <see cref="PermissionText"/> 能区分「系统通知被关掉 / 被组策略禁用」这类
///   不是代码问题的场景（否则只会看到"没有通知"却查不出原因）。
/// </summary>
public static class AppNotifier
{
    private static bool _hooked;
    private static bool _registered;

    /// <summary>点击通知时要执行的动作（由 MainWindow 设置为「显示主窗口」）。</summary>
    public static Action? Clicked { get; set; }

    /// <summary>最近一次注册 / 推送的错误信息；成功时为 null。</summary>
    public static string? LastError { get; private set; }

    /// <summary>是否已成功注册通知通道。</summary>
    public static bool IsReady => _registered;

    // 系统 toast 的「点击后要做什么」：通知里带一个编号参数，点击回调里按编号取出来执行。
    // 进程重启后字典是空的（例如在操作中心里点几天前的通知），此时退回默认的 Clicked。
    private static readonly Dictionary<string, Action> PendingActions = new();
    private static int _actionSeq;

    // 托盘气泡没有自定义参数，只能整条记住「这一条被点时做什么」。
    private static Action? _balloonAction;

    // 还有几条气泡「没被收走」。系统的关闭通知会晚于「下一条已弹出」到达，
    // 用计数判断是不是最后一条消失了 —— 只有全部消失后才复位动作。
    private static int _balloonPending;

    // 「气泡消失后的默认点击动作」：现在恒为 null（=回到主窗口），
    // 保留这个开关是为了以后需要「某条气泡消失后仍保持特殊行为」时不用再改一遍分发逻辑。
    // 气泡在操作中心里会一直留着，用户点的可能是几分钟前那条 —— 气泡消失后把动作复位成
    // 默认值，行为才和通知文案一致。
    private static Action? _balloonDefault;

    /// <summary>
    /// 设置「没有专属动作的气泡，被点时做什么」。
    /// 传 null（默认）= 回到主窗口；传动作则该动作在气泡消失后仍作为默认行为保留。
    /// </summary>
    public static void SetBalloonDefault(Action? action) => _balloonDefault = action;

    /// <summary>在 App 启动时调用。已成功注册则直接返回；失败过则允许重试。</summary>
    public static void Init()
    {
        if (_registered) return;

        if (!_hooked)
        {
            try
            {
                AppNotificationManager.Default.NotificationInvoked += (_, args) =>
                {
                    try { RunNotificationAction(args); }
                    catch (Exception ex) { App.Log("通知点击处理失败（忽略）: " + ex.Message); }
                };
                // 气泡点击单独走：它自带「点我就执行什么」，不能和「点图标打开主页面」混在一起
                TrayIcon.BalloonClicked += OnBalloonClicked;
                TrayIcon.BalloonClosed += OnBalloonClosed;
                _hooked = true;
            }
            catch (Exception ex)
            {
                App.Log("通知回调挂接失败（忽略）: " + ex.Message);
                LastError = "回调挂接失败: " + ex.Message;
            }
        }

        try
        {
            AppNotificationManager.Default.Register();
            _registered = true;
            LastError = null;
            App.Log("系统通知已注册");
        }
        catch (Exception ex)
        {
            _registered = false;
            LastError = "注册失败: " + ex.Message;
            App.Log("系统通知注册失败（下次推送前会重试）: " + ex.Message);
        }
        finally
        {
            // 排障用：通知不弹时先看这几行。打包应用必须有包身份 + 清单里的
            // toastNotificationActivation 声明；提权进程在部分系统上会被直接丢弃。
            try
            {
                var pkg = Windows.ApplicationModel.Package.Current;
                App.Log("通知：包身份 " + pkg.Id.FamilyName + " / " + pkg.Id.Name);
            }
            catch { App.Log("通知：没有包身份（未打包运行）"); }

            try
            {
                if (Environment.IsPrivilegedProcess)
                    App.Log("通知：当前进程以管理员权限运行，系统 toast 会被丢弃，将改用托盘气泡");
            }
            catch { }

            try
            {
                App.Log("通知：系统开关 = " + AppNotificationManager.Default.Setting);
            }
            catch (Exception ex) { App.Log("通知：查询系统开关失败（忽略）: " + ex.Message); }
        }
    }

    /// <summary>
    /// 退出程序前调用。
    /// 这里故意不 Unregister()：注销会摘掉通知激活的 COM 注册，用户点历史通知就唤不起
    /// 应用了；而下次启动的 Register() 本身是幂等的，不必靠退出时清理。
    /// </summary>
    public static void Shutdown()
    {
        _registered = false;
    }

    /// <summary>
    /// 推送一条两行通知：标题 + 内容。返回是否成功。
    ///
    /// <paramref name="onClick"/> 为空时，点击通知回到主窗口；传了动作就执行它
    /// （例如私信通知点了直接打开会话）。
    ///
    /// 通道选择：
    /// - **提权进程优先托盘气泡**。打包应用在管理员权限下跑时，通知平台会直接丢弃
    ///   toast —— Register() 不报错、Show() 也不报错，但屏幕上什么都没有。托盘气泡
    ///   由 explorer 绘制，提权下照样能弹。
    /// - 普通权限走系统通知（点通知能唤起主窗口）。
    /// - 两条路都失败才返回 false，并写 <see cref="LastError"/>。
    /// </summary>
    public static bool Show(string title, string body, Action? onClick = null)
    {
        bool elevated = false;
        try { elevated = Environment.IsPrivilegedProcess; } catch { }

        // 提权进程只走托盘气泡：系统 toast 在这种进程里会被通知平台静默丢弃，
        // 而 Show() 既不抛异常也不报错，看上去「发送成功」—— 绝不能把它当成功。
        if (elevated)
        {
            if (ShowBalloon(title, body, onClick)) return true;

            LastError = "通知未能发送：托盘气泡不可用（管理员权限下系统通知会被 Windows 丢弃）";
            App.Log("通知发送失败：" + LastError);
            return false;
        }

        if (TryShowToast(title, body, onClick)) return true;
        if (ShowBalloon(title, body, onClick)) return true;

        if (string.IsNullOrWhiteSpace(LastError))
            LastError = "通知未能发送（系统通知与托盘气泡都不可用）";
        App.Log("通知发送失败：" + LastError);
        return false;
    }

    /// <summary>走 Windows 通知平台（AppNotification）。</summary>
    private static bool TryShowToast(string title, string body, Action? onClick = null)
    {
        // 上次注册失败（或还没注册）时，这里补一次注册再推
        if (!_registered) Init();
        if (!_registered)
        {
            LastError ??= "通知通道未注册成功";
            return false;
        }

        // 系统层面关掉通知时，Show() 不抛异常、但通知会被静默丢弃。
        // 提前拦一次，让设置页能显示「到底被谁关了」。
        // Unsupported 不拦：未打包 / 老系统上拿不到准确状态，交给 Show 自己试。
        try
        {
            var setting = AppNotificationManager.Default.Setting;
            if (setting != AppNotificationSetting.Enabled && setting != AppNotificationSetting.Unsupported)
            {
                LastError = PermissionText();
                App.Log("推送通知被系统拦下：" + LastError);
                return false;
            }
        }
        catch { /* 旧系统没有 Setting 属性时照常尝试 */ }

        try
        {
            var builder = new AppNotificationBuilder()
                .AddText(title)
                .AddText(body);

            var key = RegisterAction(onClick);
            if (key != null) builder.AddArgument("act", key);

            AppNotificationManager.Default.Show(builder.BuildNotification());
            LastError = null;
            App.Log("通知已推送（系统通知）：" + title + " / " + body);
            return true;
        }
        catch (Exception ex)
        {
            LastError = "推送失败: " + ex.Message;
            App.Log("推送通知失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>走托盘气泡（提权环境下的可靠通道）。</summary>
    private static bool ShowBalloon(string title, string body, Action? onClick = null)
    {
        if (!TrayIcon.IsActive)
        {
            App.Log("托盘气泡不可用：托盘图标未就绪");
            return false;
        }

        // 气泡没有自定义参数，只能记「这一条被点时做什么」；下一条会覆盖上一条。
        //
        // 没给动作时统一退回「点击 = 回到主窗口」：这样「iMag 仍在后台运行」这类纯提示
        // 点下去就是叫回窗口，不会执行上一条通知遗留的动作。
        _balloonAction = onClick ?? Clicked;
        _balloonPending = 1;   // 屏幕上永远只有一条气泡，计数不累加

        if (!TrayIcon.ShowBalloon(title, body))
        {
            _balloonAction = null;
            LastError = "托盘气泡发送失败";
            return false;
        }
        LastError = null;
        App.Log("通知已推送（托盘气泡）：" + title + " / " + body);
        return true;
    }

    /// <summary>把点击动作登记成一个短编号，写进通知参数里。</summary>
    private static string? RegisterAction(Action? onClick)
    {
        if (onClick == null) return null;
        var key = (++_actionSeq).ToString();
        lock (PendingActions)
        {
            // 只留最近 32 条，避免长期运行后字典无限增长
            if (PendingActions.Count > 32) PendingActions.Clear();
            PendingActions[key] = onClick;
        }
        return key;
    }

    /// <summary>系统通知被点击：优先执行这条通知自带的动作，没有就回到主窗口。</summary>
    private static void RunNotificationAction(AppNotificationActivatedEventArgs args)
    {
        Action? action = null;
        try
        {
            if (args.Arguments != null && args.Arguments.TryGetValue("act", out var key)
                && !string.IsNullOrEmpty(key))
            {
                lock (PendingActions)
                {
                    if (PendingActions.TryGetValue(key, out var a))
                    {
                        PendingActions.Remove(key);
                        action = a;
                    }
                }
            }
        }
        catch { /* 拿不到参数就当普通点击 */ }

        (action ?? Clicked)?.Invoke();
    }

    /// <summary>
    /// 气泡消失（自动超时 / 被下一条替换）。全部消失后把点击动作复位成默认动作，
    /// 避免操作中心里那条旧气泡被点时，执行的是后来某条通知留下的动作。
    /// </summary>
    private static void OnBalloonClosed()
    {
        try
        {
            if (_balloonPending > 0) _balloonPending--;
            if (_balloonPending == 0) _balloonAction = _balloonDefault;
        }
        catch { }
    }

    /// <summary>托盘气泡被点击。</summary>
    private static void OnBalloonClicked()
    {
        var action = _balloonAction;
        _balloonAction = null;
        App.Log("气泡点击：执行 " + (action == null ? "默认动作（回主窗口）" : "该气泡专属动作"));
        try { (action ?? Clicked)?.Invoke(); }
        catch (Exception ex) { App.Log("气泡点击处理失败（忽略）: " + ex.Message); }
    }

    /// <summary>发一条测试通知（设置页「发送测试通知」用）。</summary>
    public static bool SendTest()
        => Show(L.T("AppNotifier.M:Show.7c0f35f7", "iMag 通知测试"), "如果你看到这条通知，说明通知工作正常。");

    /// <summary>
    /// 读取系统通知权限状态。通知没弹出来时，先看这里能排除「系统层面被关掉」。
    /// 打包应用下 <c>AppNotificationManager.Setting</c> 是权威值；旧 API 在未打包 / 提权
    /// 场景下经常直接抛异常，只作兜底。
    /// </summary>
    public static string PermissionText()
    {
        try
        {
            return AppNotificationManager.Default.Setting switch
            {
                AppNotificationSetting.Enabled => "系统通知已开启",
                AppNotificationSetting.DisabledForApplication => "已被单独关闭（设置 → 系统 → 通知 → iMag）",
                AppNotificationSetting.DisabledForUser => "当前用户已关闭所有通知",
                AppNotificationSetting.DisabledByGroupPolicy => "被组策略禁用",
                AppNotificationSetting.DisabledByManifest => "被应用清单禁用",
                _ => "系统不支持通知"
            };
        }
        catch (Exception ex)
        {
            try
            {
                var notifier = Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier();
                return notifier.Setting switch
                {
                    Windows.UI.Notifications.NotificationSetting.Enabled => "系统通知已开启",
                    Windows.UI.Notifications.NotificationSetting.DisabledForApplication => "已被单独关闭（设置 → 系统 → 通知 → iMag）",
                    Windows.UI.Notifications.NotificationSetting.DisabledForUser => "当前用户已关闭所有通知",
                    Windows.UI.Notifications.NotificationSetting.DisabledByGroupPolicy => "被组策略禁用",
                    Windows.UI.Notifications.NotificationSetting.DisabledByManifest => "被应用清单禁用",
                    _ => "未知状态"
                };
            }
            catch { return "无法查询通知权限: " + ex.Message; }
        }
    }
}
