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
    public const string LastUpdated = "2026-11-08";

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
        P("iMag 是一款运行于 Windows 的 iOS 设备信息与管理工具，提供设备信息查看、电池与基带信息读取、应用管理（含安装 .ipa 安装包）、数据管理（照片 / 视频 / 通讯录 / 书签的本地读取与导入导出）、越狱状态检测、验机比对、进入恢复模式、日志诊断等功能。本应用按现状提供，具体功能以实际版本为准。");
        P("本应用的部分功能（验机记录同步、好友、私信、开发者权限申请等）需要注册并登录 iMarth Passport 账号后才能使用；其余功能可以匿名离线使用。");

        H("2. 账号与登录");
        Li("注册时你提供用户 ID、用户名、邮箱（可选）与密码。用户 ID 注册后不可自行更改，用户名可以随时修改。");
        Li("你应妥善保管账号与密码，并对该账号下发生的行为负责。发现账号被盗用请立即联系我们。");
        Li("账号仅限你本人使用，不得出借、转让或出售。");
        Li("如果你违反本协议或相关法律法规，我们有权视情节对账号采取警告、限制功能、暂停或终止服务的措施。");
        Li("你可以随时退出登录，或联系我们注销账号；注销后与该账号关联的验机记录、好友关系等将被删除且不可恢复。");

        H("3. 使用许可");
        P("我们授予你一项非独占、不可转让的许可，用于在你自己拥有或有权管理的设备上使用本应用。你不得将本应用用于未经授权的设备或他人设备。");

        H("4. 用户义务");
        Li("遵守你所在地区的法律法规以及 Apple 的相关协议；");
        Li("仅在你拥有或已获得明确授权的设备上使用本应用；");
        Li("妥善保管设备与数据，自行承担操作风险；");
        Li("对你通过本应用安装的 .ipa 安装包来源合法性负责；");
        Li("不得利用本应用或 iMarth Passport 从事任何危害网络安全、侵害他人合法权益的活动。");

        H("5. 禁止行为");
        Li("不得使用本应用进行未经授权的访问、破解、绕过激活锁或其他规避安全机制的行为；");
        Li("不得使用本应用安装、传播盗版应用或侵犯他人知识产权的内容；");
        Li("不得将本应用用于侵犯他人隐私、知识产权或其他合法权益；");
        Li("不得对本应用进行反向工程、二次分发或商业转售（除非获得我们的书面许可）。");

        H("6. 网络安全与法律责任");
        P("iMag 客户端、iMarth Passport 账号服务，以及我们运营的服务器、接口与数据（以下合称\"本服务\"）均受法律保护。你不得对本服务实施或尝试实施任何黑客行为或网络攻击，包括但不限于：");
        Li("未经授权访问、探测、扫描或测试我们的服务器、接口、账号系统与数据库；");
        Li("绕过、破解或规避登录、身份验证、权限校验、频次限制等安全机制；");
        Li("注入、篡改、伪造请求或响应，冒用他人身份、令牌、设备标识或会话；");
        Li("对服务发起拒绝服务攻击、压力测试，或以其他方式干扰服务的正常运行；");
        Li("破解、反编译、修改 iMag 客户端，或制作、传播用于上述目的的工具、脚本与教程；");
        Li("批量爬取、导出、转卖服务中的数据，或未经允许公开披露尚未修复的漏洞细节。");
        P("黑客行为可能构成非法侵入计算机信息系统、破坏计算机信息系统等违法犯罪，会受到法律制裁。上述行为一经发现，我们有权立即中止或终止服务、永久封禁相关账号、删除相关数据，并保留追究民事责任、向公安机关报案或依法提起刑事诉讼的权利。因你的行为给我们或第三方造成损失的，你应依法承担赔偿责任。");
        P("如果你是安全研究者，希望以合规方式报告漏洞，请先通过本协议末尾的邮箱联系我们，不要直接对线上服务进行探测或测试。");

        H("7. 应用安装与设备操作风险");
        P("\"安装应用\"功能会把你自己选择的 .ipa 文件写入设备并交给 iOS 的安装服务处理。我们不对安装包的内容、签名有效性、兼容性作任何保证，安装失败、安装后闪退、应用被系统吊销或设备数据丢失的风险由你自行承担。请只安装你有权使用的应用，并在操作前备份重要数据。");
        P("进入恢复模式、刷机等操作可能清空设备数据。这类操作不可撤销，请务必确认已备份。");

        H("8. 设备与数据");
        P("设备信息默认仅保存在你的本机；验机数据上传可在\"设置 → 隐私\"中关闭。\"数据管理\"读取的照片、视频、通讯录与书签只在你主动操作时于本机展示和导出，不会上传。数据处理的详细说明请参阅《隐私政策》。");

        H("9. 开源组件");
        P("本应用使用 .NET 8、Windows App SDK / WinUI 3、imobiledevice-net 托管封装，以及由 iMag 使用官方源码自行编译的 libimobiledevice、libplist、libusbmuxd、libimobiledevice-glue 等开源组件（LGPL-2.1）、OpenSSL（Apache-2.0）。这些原生库以独立 DLL 形式随应用分发，未静态链接进主程序，可按 LGPL-2.1 的要求替换。对应源码可从各项目官方仓库获取，也可向我们索取。");

        H("10. 服务变更、中断与终止");
        P("我们可能新增、修改或下线部分功能，也可能因维护、升级、不可抗力或第三方服务变化而暂时中断服务。对因上述原因造成的服务中断或数据不可用，我们不承担赔偿责任。");

        H("11. 免责声明");
        P("本应用按\"现状\"提供，不对因使用或无法使用本应用造成的设备损坏、数据丢失或其他损失承担责任。进行任何操作前，请自行备份重要数据。");

        H("12. 协议变更");
        P("我们可能适时更新本协议。更新后会在应用内或官网公布并更新顶部的\"最后更新\"日期。对于重大变更，应用会在更新后的首次启动时展示新版本，并要求你在继续使用前重新阅读并确认；在你确认之前，应用会暂停设备读取与联网服务。如果你不同意更新后的协议，请停止使用本应用并退出。");
        P("你确认更新后的协议并继续使用本应用，即视为接受更新后的全部内容。");

        H("13. 联系我们");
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
