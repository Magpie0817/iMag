using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iMag.Services;

/// <summary>
/// 用户协议正文（本地内置、离线可读），供登录页与关于页复用。
/// </summary>
public static class UserAgreement
{
    public const string LastUpdated = "2026-12-21";

    /// <summary>构造可滚动阅读的用户协议正文。</summary>
    public static ScrollViewer BuildContent()
    {
        // 与隐私政策同一套机制：服务器同步到更新的版本就用线上正文
        var remote = PolicyService.Terms;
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

        panel.Children.Add(new TextBlock { Text = L.T("UserAgreement.Text.da058238", "iMag 用户协议"), FontSize = 24, FontWeight = FontWeights.Bold });
        P("最后更新：" + LastUpdated);
        P("欢迎使用 iMag。请在使用本应用前仔细阅读本协议；你开始使用本应用，即表示你已阅读并同意本协议的全部内容。");
        H("1. 服务说明");
        P("iMag 是一款运行于 Windows 的 iOS 设备信息与管理工具，提供设备信息查看、电池与基带信息读取、应用管理与 IPA 签名（含使用证书或 Apple ID 免费证书）、数据管理（照片 / 视频 / 通讯录 / 书签的本地读取与导入导出）、设备维护与恢复工具（恢复 / DFU 模式、PwnDFU、SSH ramdisk、固件与 SHSH 管理、越狱状态检测、越狱插件管理、基带与读屏锁维护、原生系统检测等）、验机 / 云验机 / 激活锁查询、实时日志与屏幕、工具插件市场及开发者门户等功能。本应用按现状提供，具体功能以实际版本为准。");
        P("本应用的部分功能（验机记录同步、云验机、激活锁查询历史、好友、私信、插件举报、开发者门户等）需要注册并登录 iMag / iMarth Passport 账号后才能使用；其余功能可以匿名离线使用。部分功能依赖我们配置的服务器或第三方服务，服务器不可用、网络受限或第三方接口变更时相关功能可能无法使用。");
        H("2. 账号与登录");
        Li("注册时你提供用户 ID、用户名、邮箱（可选）与密码；你也可以选择 Microsoft、GitHub 等第三方账号登录。用户 ID 注册后不可自行更改，用户名可以随时修改。");
        Li("你应妥善保管账号、密码与 Apple ID 凭据，并对该账号下发生的行为负责。发现账号被盗用请立即联系我们。");
        Li("账号仅限你本人使用，不得出借、转让或出售。");
        Li("如果你违反本协议或相关法律法规，我们有权视情节对账号采取警告、限制功能、暂停或终止服务的措施。");
        Li("你可以随时退出登录，或联系我们注销账号；注销后与该账号关联的验机记录、云验机记录、好友关系等将被删除且不可恢复。");
        H("3. 使用许可与开源许可");
        P("我们授予你一项非独占、不可转让的许可，用于在你自己拥有或有权管理的设备上使用本应用。你不得将本应用用于未经授权的设备或他人设备。");
        P("iMag 客户端源代码以 GPL-3.0 许可证开源，你依该许可证享有的使用、复制、修改与分发权利不受本协议限制；第三方组件、插件与工具适用其各自的许可证。本协议仅约束你对本应用及我们运营的服务的使用。");
        H("4. 用户义务");
        Li("遵守你所在地区的法律法规以及 Apple 的相关协议；");
        Li("仅在你拥有或已获得明确授权的设备上使用本应用；");
        Li("妥善保管设备与数据，自行承担操作风险；");
        Li("对你通过本应用安装的 .ipa 安装包、导入的证书、Apple ID 与插件来源合法性负责；");
        Li("不得利用本应用或 iMarth Passport 从事任何危害网络安全、侵害他人合法权益的活动；");
        Li("使用恢复 / DFU / 越狱 / 基带 / SHSH / 激活相关等设备维护工具前，确认你有权操作该设备并已备份数据。");
        H("5. 禁止行为");
        Li("不得使用本应用对未经授权的设备进行访问、破解、绕过激活锁或其他规避安全机制的行为；");
        Li("不得使用本应用安装、传播盗版应用或侵犯他人知识产权的内容；");
        Li("不得将本应用用于侵犯他人隐私、知识产权或其他合法权益；");
        Li("不得绕过、破坏或滥用插件审核、签名、举报、撤回机制，或上传恶意插件、捆绑无关程序、窃取用户数据；");
        Li("不得删除或篡改本应用中的版权声明、开源许可声明与安全提示。");
        H("6. 网络安全与法律责任");
        P("iMag 客户端、iMarth Passport 账号服务，以及我们运营的服务器、接口与数据（以下合称「本服务」）均受法律保护。你不得对本服务实施或尝试实施任何黑客行为或网络攻击，包括但不限于：");
        Li("未经授权访问、探测、扫描或测试我们的服务器、接口、账号系统与数据库；");
        Li("绕过、破解或规避登录、身份验证、权限校验、频次限制等安全机制；");
        Li("注入、篡改、伪造请求或响应，冒用他人身份、令牌、设备标识或会话；");
        Li("对服务发起拒绝服务攻击、压力测试，或以其他方式干扰服务的正常运行；");
        Li("制作、传播用于攻击本服务或绕过其安全机制的工具、脚本与教程；");
        Li("批量爬取、导出、转卖服务中的数据，或未经允许公开披露尚未修复的漏洞细节。");
        P("黑客行为可能构成非法侵入计算机信息系统、破坏计算机信息系统等违法犯罪，会受到法律制裁。上述行为一经发现，我们有权立即中止或终止服务、永久封禁相关账号、删除相关数据，并保留追究民事责任、向公安机关报案或依法提起刑事诉讼的权利。因你的行为给我们或第三方造成损失的，你应依法承担赔偿责任。");
        P("如果你是安全研究者，希望以合规方式报告漏洞，请先通过本协议末尾的邮箱联系我们，不要直接对线上服务进行探测或测试。");
        H("7. 应用安装、签名与设备操作风险");
        P("「安装应用」会把你自己选择的 .ipa 文件写入设备并交给 iOS 安装服务处理；「IPA 签名」会使用你提供的证书或 Apple ID 免费证书对应用重签名。我们不对安装包内容、签名有效性、兼容性作任何保证，安装失败、闪退、应用被吊销、证书被 Apple 限制或设备数据丢失的风险由你自行承担。请只安装与签名你有权使用的应用，并妥善保管 Apple ID 与证书。");
        P("恢复模式、DFU / PwnDFU、SSH ramdisk、刷机、降级、SHSH、越狱插件、基带与读屏锁维护等操作涉及设备底层，可能导致数据丢失、设备无法开机、失去保修或触犯当地法律。这类操作不可撤销，请务必确认你拥有设备并已备份；因使用上述功能产生的后果由你自行承担。");
        H("8. 第三方插件与插件平台");
        P("插件市场中的插件由社区开发者（第三方）制作与提供。我们会进行审核、平台签名并在发现违规时下架、撤回或禁用，但不对插件的功能、安全性、合法性或持续可用性作保证。");
        Li("插件可以包含 HTML / CSS / JavaScript 页面以及自带的 exe、dll 或脚本；插件动作由宿主以子进程方式在本机运行，插件页面通过宿主提供的受限接口获取当前设备的只读信息。请只安装你信任的插件，并在安装前阅读权限声明、作者与说明。");
        Li("插件作者对其插件的内容、联网行为与数据处理负责，不得制作恶意插件、窃取或滥用用户数据、篡改或注入主程序、绕过平台审核或签名机制。违反者我们有权下架插件、封禁开发者账号并保留追究责任的权利。");
        Li("你可以通过插件页或详情页举报插件；我们核实后会视情况下架、禁用或撤回相关版本。");
        H("9. 设备与数据");
        P("设备信息默认仅保存在你的本机；验机快照、iBoot 对照、云验机、激活锁查询、SHSH 获取、Apple ID 签名、插件市场与账号等功能的联网与数据上传范围以《隐私政策》为准。使用上述功能前请阅读《隐私政策》，你可以随时在「设置 → 隐私」中调整相关开关或退出登录。");
        H("10. 开源组件");
        P("本应用使用 .NET 8、Windows App SDK / WinUI 3、imobiledevice-net 托管封装，以及由 iMag 使用官方源码自行编译的 libimobiledevice、libplist、libusbmuxd、libimobiledevice-glue 等开源组件（LGPL-2.1）、OpenSSL（Apache-2.0）。这些原生库以独立 DLL 形式随应用分发，未静态链接进主程序，可按 LGPL-2.1 的要求替换。对应源码可从各项目官方仓库获取，也可向我们索取。iMag 客户端源代码以 GPL-3.0 开源。");
        H("11. 服务变更、中断与终止");
        P("我们可能新增、修改或下线部分功能，也可能因维护、升级、不可抗力或第三方服务变化而暂时中断服务。对因上述原因造成的服务中断或数据不可用，我们不承担赔偿责任。");
        H("12. 免责声明");
        P("本应用按「现状」提供，不对因使用或无法使用本应用、第三方服务或第三方插件造成的设备损坏、数据丢失或其他损失承担责任。进行任何操作前，请自行备份重要数据。");
        H("13. 协议变更");
        P("我们可能适时更新本协议。更新后会在应用内或官网公布并更新顶部的「最后更新」日期。对于重大变更，应用会在更新后的首次启动时展示新版本，并要求你在继续使用前重新阅读并确认；在你确认之前，应用会暂停设备读取与联网服务。如果你不同意更新后的协议，请停止使用本应用并退出。");
        P("你确认更新后的协议并继续使用本应用，即视为接受更新后的全部内容。");
        H("14. 联系我们");
        P("如对本协议有任何疑问，或需要报告安全漏洞，请联系：");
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

    /// <summary>以对话框展示完整用户协议（自带 ContentDialog 单开护栏）。</summary>
    public static async Task ShowAsync(XamlRoot xamlRoot)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("UserAgreement.Text.da058238", "iMag 用户协议"),
                Content = BuildContent(),
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = xamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("显示用户协议失败（忽略）: " + ex.Message);
        }
    }
}
