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
    public const string LastUpdated = "2026-12-21";

    /// <summary>网页版地址（部署到服务器 / GitHub Pages 后，用作商店的隐私政策 URL）。</summary>
    public const string WebUrl = "https://magpie0817.github.io/imag-privacy/";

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
        P("iMag（以下简称“本应用”）是一款运行于 Windows 的 iOS 设备信息与管理工具。本政策说明本应用会处理哪些数据、为何处理、如何共享，以及你可以如何控制。本应用的部分功能依赖我们配置的服务器与第三方服务，具体见下文。");
        H("1. 我们处理的信息");
        Li("设备信息（本地读取）：设备名称、机型、系统版本、序列号、ECID / UDID、IMEI、Wi-Fi 与蓝牙 MAC 地址、存储容量、电池健康与循环次数、基带版本、主板与摄像头 / 屏幕 / Touch ID 等零件串号、已安装应用列表等。这些信息由本应用通过 USB 或 Wi-Fi 从你的 iOS 设备读取，用于在界面中展示和管理，默认只保存在你的本机。");
        Li("照片、视频、通讯录与书签（本地读取，不上传）：当你使用「数据管理」时，本应用会通过 USB 读取设备中的照片 / 视频列表与缩略图，或从本机的 iTunes / Finder 备份中解析通讯录与 Safari 书签。除你主动使用「云验机」上传的图片外，这些内容仅在你的电脑上展示与导出，不会上传到我们的服务器；缩略图与视频缓存只保存在本机（%LOCALAPPDATA%\\iMag）。");
        Li("越狱状态检测（本地）：为在设备信息中标注设备是否越狱，本应用会读取设备上已安装应用的 Bundle ID 与常见越狱路径。检测结果只在本机展示，不上传我们的服务器。");
        Li("iBoot 对照数据（服务器）：正常模式连接已信任设备时，本应用会把机型标识、iOS 版本、构建号与 iBoot 版本上报到我们配置的服务器，用于维护 iBoot→iOS 对照表（不含序列号、ECID、UDID）；恢复 / DFU 模式只把本次本地读到的 iBoot 与机型标识发送给服务器查询对应 iOS 版本范围。上述请求仅在已同意本政策且联网功能可用时发送。");
        Li("验机快照（可选上传，默认开启）：开启时，本应用会把设备的身份快照上传到我们配置的服务器，用于设备真伪核验与历史比对。上传字段包括设备名称、ECID、UDID、序列号、IMEI、机型标识与硬件型号、系统版本、基带版本、Wi-Fi / 蓝牙 MAC 地址、容量、颜色、主板与零件串号、电池序列号等。你可以在「设置 → 隐私」中随时关闭。");
        Li("激活锁查询（FMI，主动发起）：当你在「专业验机」中查询激活锁时，本应用会把序列号或 IMEI / MEID 等标识提交到我们配置的服务器，由服务器转发给第三方查询服务并返回结果；结果按标识缓存 48 小时，并保留最近查询记录（登录账号时与账号关联）。不发起查询就不会发送。");
        Li("云验机（主动上传）：当你使用「云验机」时，本应用会把设备信息、验机项目与结果、最多 8 张图片（单张不超过 2 MB）以及有效期（1 小时至 180 天）上传到我们配置的服务器，并生成 6 位查看码；任何知道查看码的人都可以查看这些内容。服务器会记录来源 IP 与可选的账号标识，记录到期后自动删除。");
        Li("账号信息（注册 / 登录时）：用户 ID、用户名（昵称）、邮箱、密码，以及你选择第三方账号登录时由该平台授权提供的基础资料（如昵称、邮箱、头像）。密码在服务端仅以不可逆哈希形式保存，我们不保存明文密码。登录后服务端会记录会话令牌、登录时间与来源 IP，用于保持登录状态与安全审计。");
        Li("头像与社交内容（主动上传时）：你设置的头像图片、好友关系，以及你发送的私信内容会保存在服务器上，用于在好友之间展示与通信。对方打开你发送的私信后，服务器会记录该消息的已读状态与时间，用于向你显示「已读 / 未读」。");
        Li("开发者与插件平台：注册成为开发者、上传或更新插件时，你提交的账号信息、插件清单、名称、简介、说明文档、更新日志、zip 包与文件哈希会保存在服务器上；审核上架后，插件的名称、简介、说明、版本记录、作者与下载量会公开展示。浏览、下载插件市场或检查更新时，请求会带上应用版本与匿名安装标识；举报插件时需登录账号并提交插件 ID、版本、举报理由与补充说明。");
        Li("插件运行（本机）：插件的 HTML 页面在独立的 WebView2 中加载，插件自带的 exe / dll / 脚本由宿主按清单以子进程方式在本机运行。宿主会按插件声明把当前设备的只读快照（如机型、iOS 版本、UDID、序列号等）和插件数据目录提供给插件；插件自身也可能联网。插件如何处理数据取决于插件作者，请在安装前查看插件权限声明与说明。");
        Li("Apple ID 签名（主动使用）：当你使用 Apple ID 免费签名时，你输入的 Apple ID、密码、双重验证验证码，以及设备 UDID、设备名称、Bundle ID 与应用名称会发送到我们配置的签名服务及其上游签名服务，用于登录 Apple 开发者服务、申请证书并生成 .p12 与描述文件。我们的接口不会把密码写入日志；建议使用专用 Apple ID。生成的证书与描述文件保存在本机。");
        Li("SHSH 获取（主动使用）：当你使用「获取 SHSH」时，本应用会把 ECID、机型、iOS 版本 / 构建号发送给 Cydia（cydia.saurik.com）与爱思（i4tool2.i4.cn）等第三方接口以查询、下载与补全 SHSH；结果保存在你选择的本地目录。");
        Li("崩溃与诊断日志（上传）：当本应用发生异常时，会上传应用版本、部署方式、系统版本、异常类型、错误信息与堆栈等诊断数据，用于定位和修复问题。日志不包含你的账户密码，也不包含设备中的照片、通讯录、短信等内容。");
        Li("更新检查、政策同步与匿名标识：本应用会向服务器发送当前应用版本号、部署方式（MSIX 包或未打包）与安装级随机的匿名标识（X-Client-Anon，卸载重装即更换，不含硬件信息），以检查更新、获取公告 / 设备配置并同步最新的《隐私政策》与《用户协议》；发往我们服务器的接口请求均可能携带这些标识。");
        Li("第三方资料查询：应用图标会按 Bundle ID 向 Apple 的 iTunes Lookup 接口查询；固件与设备资料会按机型标识查询 api.ipsw.me、betahub.cn、m1sta.xyz、appledb.dev 等公开接口；驱动修复会从 Apple 软件更新服务器下载组件。这些请求直接发往相应第三方，不包含你的账号，但第三方可能看到你的 IP 等常规网络信息。");
        P("我们不会要求你提供姓名、手机号、身份证号、精确位置、短信或支付信息；除上述明确列出的上传场景（验机快照、云验机图片、头像、私信、插件包、签名凭据等）外，不会把设备中的照片、视频、通讯录、书签上传到服务器。");
        H("2. 处理目的");
        Li("在你的设备上展示设备信息、管理已安装应用（含安装你选择的 .ipa 安装包）与 IPA 签名；");
        Li("在你的电脑上浏览、导入、导出设备中的照片与视频，读取通讯录与浏览器书签；");
        Li("在设备信息中标注越狱状态，提供恢复 / DFU、固件、SHSH、原生系统检测等设备维护功能；");
        Li("提供验机、云验机与激活锁查询等设备核验功能；");
        Li("提供 iBoot 对照、账号登录、验机记录同步、好友与私信（含已读状态）功能；");
        Li("提供插件市场、插件运行与开发者门户功能；");
        Li("诊断崩溃、改进稳定性；");
        Li("检查并提示版本更新，同步公告、设备配置与最新的政策文本。");
        H("3. 数据存储与安全");
        P("设备信息默认保存在你的本机；仅在开启相应开关或你主动使用相关功能时，数据才会传输至我们的服务器或你选择使用的第三方服务。传输方式取决于你配置的服务器地址：服务器地址为 https:// 时使用 HTTPS 加密传输，为 http:// 时为明文传输（Apple ID 登录等敏感操作仅在 HTTPS 或本机回环调试下允许）。我们的服务器数据与日志仅限授权人员访问，密码以不可逆哈希保存；任何网络传输都无法保证绝对安全，请妥善保管账号、Apple ID 与设备数据。");
        H("4. 数据共享与第三方服务");
        P("我们不会出售你的数据，也不会将其用于广告投放。除以下情形外，我们不会向第三方共享你的数据：");
        Li("Apple 服务（iTunes Lookup、软件更新 CDN 等）：按 Bundle ID 获取应用图标、下载驱动组件；");
        Li("固件与设备资料站点（api.ipsw.me、betahub.cn、m1sta.xyz、appledb.dev）：按机型标识查询固件与图片；");
        Li("Cydia（cydia.saurik.com）与爱思（i4tool2.i4.cn）：使用「获取 SHSH」时按 ECID、机型与版本查询 / 下载 SHSH；");
        Li("激活锁查询服务商：由我们的服务器转发设备序列号 / IMEI 等标识以返回激活锁状态；");
        Li("Apple ID 签名服务（含上游签名服务）：仅在你主动使用 Apple ID 签名时接收账号凭据与设备 / 应用标识；");
        Li("你选择的第三方登录平台（如 Microsoft、GitHub）：用于完成授权并返回基础资料；");
        Li("插件作者与其插件：插件的运行、联网与数据处理由插件作者负责；");
        Li("获得你的明确同意，或依据法律法规、有权机关的要求。");
        P("上述第三方服务适用其各自的隐私政策，我们建议你在使用前了解其规则。");
        H("5. 数据保留与删除");
        P("验机快照按设备 ECID 存储在服务器，用于后续比对；激活锁查询结果缓存 48 小时；云验机记录在有效期届满后自动删除（有效期 1 小时至 180 天）；账号信息、好友关系与私信保留至你注销账号或删除相应内容为止；已上架的插件资料保留至插件被下架或作者删除；服务器访问日志按运维需要保留有限时间。你可以随时联系我们要求查询、更正、删除相关记录或注销账号，我们会在核实身份后的合理期限内处理；删除后不可恢复。");
        H("6. 你的权利");
        Li("在「设置 → 隐私」中关闭「自动上传验机数据」「自动检查更新」或「允许安装未签名插件」等开关；");
        Li("在标题栏账户入口退出登录，停止一切与账号相关的同步；");
        Li("要求查询、更正或删除你的设备记录、云验机记录、插件举报与账号数据；");
        Li("随时停止使用本应用。");
        H("7. 未成年人");
        P("本应用面向具备设备管理能力的用户，不面向儿童设计。若你未满 14 周岁，请在监护人陪同与同意下使用，并且不要注册账号、使用云验机或上传任何设备信息与图片。");
        H("8. 第三方组件与插件");
        P("本应用使用开源组件 libimobiledevice、libplist、libusbmuxd、libimobiledevice-glue（通过 imobiledevice-net 的托管封装调用，原生库由 iMag 自行编译）与 OpenSSL 等，在本地与 iOS 设备通信；这些组件在本机运行，不构成对第三方的数据共享。第三方插件由社区开发者提供，我们会对上架插件进行审核与签名，并在发现违规时下架、撤回或禁用，但无法保证插件的行为完全符合你的预期；插件的数据处理由插件作者负责。");
        H("9. 政策更新");
        P("我们可能适时更新本政策。更新后会在应用内展示新版本并更新顶部的「最后更新」日期。对于重大变更，应用会在更新后的首次启动时展示新版本，并要求你在继续使用前重新阅读并确认；在你确认之前，应用会暂停设备读取与联网服务。你可以随时在「设置 → 隐私」中重新查看当前版本，也可以访问 GitHub 上的公开副本（https://magpie0817.github.io/imag-privacy/）。");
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
        P("为提供验机核对、iBoot 对照、账号同步、更新检查与崩溃诊断，应用可能上传设备标识（ECID / UDID / 序列号 / IMEI）、型号、容量、系统版本、iBoot 版本、Wi-Fi 与蓝牙 MAC 地址、零件串号及崩溃日志；你主动使用的云验机会上传验机项与图片，Apple ID 签名会把账号凭据发送到签名服务，头像、好友关系、私信与插件包会保存在服务器上。");
        P("使用“数据管理”时，照片、视频、通讯录与书签默认只在本机读取和展示；激活锁查询会通过服务器转发设备标识，获取 SHSH 会向 Cydia / i4tools 发送 ECID 与机型；越狱检测结果只在本机展示。");
        P("应用图标会按 Bundle ID 向 Apple 的 iTunes Lookup 接口查询。我们不会出售你的数据，也不会将其用于广告。");
        P("你可以随时在“设置 → 隐私”中关闭相关开关，或退出登录停止账号同步。");
        P("点击“同意并继续”即表示你已阅读并同意《用户协议》与《隐私政策》。");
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
