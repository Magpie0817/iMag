using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iMag.Services;

/// <summary>
/// 隐私政策正文。默认用本地内置文本（离线可读），
/// 一旦 <see cref="PolicyService"/> 从服务器同步到更新的版本，就改为渲染线上正文。
/// 改了内置文本记得同步 Server/privacy.html 与 GitHub 上的 policy/privacy.json。
/// </summary>
public static class PrivacyPolicy
{
    public const string LastUpdated = "2026-11-08";

    /// <summary>网页版地址（部署到服务器 / GitHub Pages 后，用作商店的隐私政策 URL）。</summary>
    public const string WebUrl = "http://154.12.39.49:8090/privacy.html";

    /// <summary>构造可滚动阅读的隐私政策正文。</summary>
    public static ScrollViewer BuildContent()
    {
        // 服务器同步到比内置版本新的正文时直接用线上版本（离线或没同步过才用下面的内置正文）
        var remote = PolicyService.Privacy;
        if (remote != null && !string.IsNullOrWhiteSpace(remote.Version)
            && string.CompareOrdinal(remote.Version, LastUpdated) >= 0)
            return PolicyService.BuildScroll(remote);

        var panel = new StackPanel { Spacing = 8, MaxWidth = 640 };

        void H(string t) => panel.Children.Add(new TextBlock
        {
            Text = t,
            FontWeight = FontWeights.SemiBold,
            FontSize = 16,
            Margin = new Thickness(0, 14, 0, 2)
        });
        void P(string t) => panel.Children.Add(new TextBlock
        {
            Text = t,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14
        });
        void Li(string t) => panel.Children.Add(new TextBlock
        {
            Text = "• " + t,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Margin = new Thickness(16, 0, 0, 0)
        });

        panel.Children.Add(new TextBlock { Text = L.T("PrivacyPolicy.Text.5a291382", "iMag 隐私政策"), FontSize = 24, FontWeight = FontWeights.Bold });
        P("最后更新：" + LastUpdated);
        P("iMag（以下简称“本应用”）是一款运行于 Windows 的 iOS 设备信息与管理工具，基于开源项目 libimobiledevice 读取设备信息。我们重视你的隐私，本政策说明本应用会处理哪些数据、为何处理，以及你可以如何控制。");

        H("1. 我们处理的信息");
        Li("设备信息（本地读取）：设备名称、机型、系统版本、序列号、ECID / UDID、IMEI、Wi-Fi 与蓝牙 MAC 地址、存储容量、电池健康与循环次数、基带版本、主板与摄像头 / 屏幕 / Touch ID 等零件串号、已安装应用列表等。这些信息由本应用通过 USB 或 Wi-Fi 从你的 iOS 设备读取，用于在界面中展示和管理，默认只保存在你的本机。");
        Li("照片、视频、通讯录与书签（本地读取，不上传）：当你使用\"数据管理\"时，本应用会通过 USB 读取设备中的照片 / 视频列表与缩略图，或从本机的 iTunes / Finder 备份中解析通讯录与 Safari 书签。这些内容仅在你的电脑上展示与导出，不会上传到我们的服务器；缩略图与视频缓存只保存在本机（%LOCALAPPDATA%\\iMag），不会同步给他人。");
        Li("越狱状态检测（本地）：为在设备信息中标注设备是否越狱，本应用会读取设备上已安装应用的 Bundle ID 与常见越狱路径。检测结果只在本机展示，不上传我们的服务器。");
        Li("验机快照（可选上传，默认开启）：开启时，本应用会把设备的身份快照上传到我们配置的服务器，用于设备真伪核验与历史比对。上传字段包括设备名称、ECID、UDID、序列号、IMEI、机型标识与硬件型号、系统版本、基带版本、Wi-Fi / 蓝牙 MAC 地址、容量、颜色、主板与零件串号、电池序列号等。你可以在\"设置 → 隐私\"中随时关闭。");
        Li("账号信息（注册 / 登录时）：用户 ID、用户名（昵称）、邮箱、密码。密码在服务端仅以不可逆哈希形式保存，我们不保存明文密码。登录后服务端会记录会话令牌、登录时间与来源 IP，用于保持登录状态与安全审计。");
        Li("头像与社交内容（主动上传时）：你设置的头像图片、好友关系，以及你发送的私信内容会保存在服务器上，用于在好友之间展示与通信。对方打开你发送的私信后，服务器会记录该消息的已读状态与时间，用于向你显示\"已读 / 未读\"。");
        Li("崩溃与诊断日志（上传）：当本应用发生异常时，会上传应用版本、部署方式、系统版本、异常类型、错误信息与堆栈等诊断数据，用于定位和修复问题。日志不包含你的账户密码，也不包含设备中的照片、通讯录、短信等内容。");
        Li("应用图标（联网获取）：应用列表的图标优先向 Apple 的 iTunes Lookup 接口查询，请求中只包含应用的 Bundle ID（如 com.example.app），不包含你的账号或设备标识。该请求直接发往 Apple，不经过我们的服务器；无网络或查询失败时会自动改用从设备本地读取的图标。");
        Li("更新检查：本应用会向服务器发送当前应用版本号与部署方式（MSIX 包或未打包），以判断是否有新版本。");
        Li("政策文本同步：本应用会定期向我们的服务器获取最新的《隐私政策》与《用户协议》正文，用于在你同意前展示当前有效版本。请求中不包含账号与设备信息。");
        P("我们不会收集你的姓名、手机号、身份证号、精确位置、短信或支付信息，也不会把设备中的照片、视频、通讯录、书签上传到服务器（\"数据管理\"只在本机读取和展示这些内容）。");

        H("2. 处理目的");
        Li("在你的设备上展示设备信息、管理已安装应用（含安装你选择的 .ipa 安装包）；");
        Li("在你的电脑上浏览、导入、导出设备中的照片与视频，读取通讯录与浏览器书签；");
        Li("在设备信息中标注越狱状态，帮助你判断设备是否被改动；");
        Li("提供验机（设备真伪 / 历史比对）功能；");
        Li("提供账号登录、验机记录同步、好友与私信（含已读状态）功能；");
        Li("诊断崩溃、改进稳定性；");
        Li("检查并提示版本更新，同步最新的政策文本。");

        H("3. 数据存储与安全");
        P("设备信息默认保存在你的本机；仅在开启相应开关或你主动使用账号功能时，相关数据才会传输至我们的服务器。设备与服务器之间使用常规加密传输（HTTPS）。我们采取合理的技术与管理措施保护数据安全，并限制仅授权人员访问。请注意，任何网络传输都无法保证绝对安全。");

        H("4. 数据共享");
        P("我们不会出售你的数据，也不会将其用于广告投放。除以下情形外，我们不会向第三方共享：");
        Li("Apple 的 iTunes Lookup 接口：仅用于按 Bundle ID 获取应用图标，请求中不含账号与设备标识；");
        Li("获得你的明确同意；");
        Li("依据法律法规或有权机关的要求。");

        H("5. 数据保留与删除");
        P("验机快照按设备 ECID 存储在服务器，用于后续比对；账号信息与好友关系保留至你注销账号为止。你可以随时联系我们要求删除相关记录或注销账号，我们会在核实身份后的合理期限内处理；删除后不可恢复。");

        H("6. 你的权利");
        Li("在\"设置 → 隐私\"中关闭\"自动上传验机数据\"或\"自动检查更新\"；");
        Li("在标题栏账户入口退出登录，停止一切与账号相关的同步；");
        Li("要求查询、更正或删除你的设备记录与账号数据；");
        Li("随时停止使用本应用。");

        H("7. 未成年人");
        P("本应用面向具备设备管理能力的用户，不面向儿童设计。若你未满 14 周岁，请在监护人陪同与同意下使用，并且不要注册账号或上传任何设备信息。");

        H("8. 第三方组件");
        P("本应用使用开源组件 libimobiledevice、libplist、libusbmuxd（通过 imobiledevice-net 的托管封装调用，原生库由 iMag 自行编译）在本地与 iOS 设备通信。这些组件全部在本机运行，不构成对第三方的数据共享。");

        H("9. 政策更新");
        P("我们可能适时更新本政策。更新后会在应用内展示新版本并更新顶部的\"最后更新\"日期。对于重大变更，应用会在更新后的首次启动时展示新版本，并要求你在继续使用前重新阅读并确认；在你确认之前，应用会暂停设备读取与联网服务。你可以随时在\"设置 → 隐私\"中重新查看当前版本。");

        H("10. 联系我们");
        P("如对本政策有任何疑问，或需要行使上述权利，请通过以下方式联系我们：");
        P("邮箱：magpie0817@msn.com");
        P("我们会在收到请求后尽快回复。");

        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 460
        };
    }

    /// <summary>首次启动弹窗里的简要说明（含关键数据项）。</summary>
    public static StackPanel BuildConsentSummary()
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 520 };
        void P(string t) => panel.Children.Add(new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap, FontSize = 14 });

        P("iMag 是一款 iOS 设备信息与管理工具。");
        P("为提供验机比对、账号同步、更新检查与崩溃诊断，应用可能上传设备标识（ECID / UDID / 序列号）、型号、存储容量、系统版本、Wi-Fi 与蓝牙 MAC 地址、零件串号及崩溃日志；你在应用内设置的头像、好友关系与私信会保存在服务器上。");
        P("使用\"数据管理\"时，照片、视频、通讯录与书签只在你主动操作时于本机读取和展示，不会上传；越狱检测结果同样只在本机展示。");
        P("应用图标会按 Bundle ID 向 Apple 的 iTunes Lookup 接口查询，该请求不包含账号与设备标识。我们不会出售你的数据。");
        P("你可以随时在\"设置 → 隐私\"中关闭相关开关，或退出登录停止账号同步。");
        P("点击\"同意并继续\"即表示你已阅读并同意《用户协议》与《隐私政策》。");
        return panel;
    }

    /// <summary>以对话框展示完整隐私政策（自带 ContentDialog 单开护栏）。</summary>
    public static async Task ShowAsync(XamlRoot xamlRoot)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("PrivacyPolicy.Text.5a291382", "iMag 隐私政策"),
                Content = BuildContent(),
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = xamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("显示隐私政策失败（忽略）: " + ex.Message);
        }
    }
}
