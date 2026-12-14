using System;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 开发者模式的准入（2026-11-07 修订）。
///
/// 唯一放行条件：<b>已登录 + 令牌没有被服务器拒绝 + 后台给这个账号开了 can_developer</b>。
///   · 未登录：一律不放行。用户点「关于」页的版本号不会有任何反应。
///   · 已登录但没授权：同样没反应（只保留登录 / 账户功能）。
///   · 离线（令牌「未确认」）：按上次拿到的授权放行，这样断网时授权账号仍能用开发者模式；
///     服务器一旦明确回 401 / 封禁，就立刻收回。
///
/// 所有打开 / 保持开发者模式的路径都要经过这里（关于页 7 连点、设置里的开关、登录 / 退出、
/// 令牌校验结果变化）。退出登录必须把两个开关一起清掉 —— 只清「模式」不清「入口」，
/// 等于给未登录状态留了一个能进开发者设置的口子。
/// </summary>
public static class DeveloperAccess
{
    /// <summary>是否已登录。</summary>
    public static bool IsSignedIn
    {
        get
        {
            try { return AccountService.Instance.IsSignedIn; }
            catch { return false; }
        }
    }

    /// <summary>当前账号是否可以打开开发者模式（未登录 / 令牌被拒 / 后台未授权 一律 false）。</summary>
    public static bool Allowed
    {
        get
        {
            try
            {
                var acc = AccountService.Instance;
                if (!acc.IsSignedIn) return false;

                // 令牌状态是硬门槛：没令牌（None）或服务器已经拒绝（Invalid）都不放行；
                // Unknown = 离线 / 还没校验完，交给下面用上次的授权兜底。
                if (acc.TokenState == TokenState.None || acc.TokenState == TokenState.Invalid)
                    return false;

                return acc.CurrentUser?.CanDeveloper == true;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 「恢复默认视图」手动关掉开发者模式后置 true：本次运行内不再被自动识别重新打开
    /// （否则管理员授权账号刚点完隐藏，下一次账号变化又全被打开）。
    /// 注意它只挡「打开」，不挡「收回」。
    /// </summary>
    public static bool SuppressAuto { get; set; }

    /// <summary>
    /// 把开发者模式同步成准入结论：能开就开，不能开就把模式和设置入口一起收掉。
    /// 登录 / 退出 / 授权变化 / 令牌校验结果变化后都要调用（幂等，重复调无副作用）。
    /// </summary>
    public static void Enforce()
    {
        try
        {
            var s = AppSettings.Instance;

            if (!Allowed)
            {
                // ★ 收回不受 SuppressAuto 影响：退出登录、令牌失效、后台撤权都必须立刻生效，
                //   否则「登录过授权账号 → 退出」会留下一把没人管的钥匙。
                if (s.DeveloperMode) s.DeveloperMode = false;
                if (s.DeveloperOptionsUnlocked) s.DeveloperOptionsUnlocked = false;
                // 插件拦截（bbver）关系到财产安全判断，不是开发者就必须恢复开启，
                // 免得本地残留一个 false 让普通账号永远绕过去。
                if (!s.BbverGuard) s.BbverGuard = true;
                return;
            }

            if (SuppressAuto) return;

            if (!s.DeveloperMode) s.DeveloperMode = true;
            // 后台授权 = 全开：设置里的「开发人员选项」入口也一起显示出来，
            // 否则开关是开的却找不到逐项设置。
            if (!s.DeveloperOptionsUnlocked) s.DeveloperOptionsUnlocked = true;
        }
        catch (Exception ex) { DiagTracer.Trace("Dev", "开发者模式准入检查失败: " + ex.Message); }
    }

    /// <summary>设置页展示被拒原因。</summary>
    public static string DenyReason
    {
        get
        {
            if (!IsSignedIn)
                return "登录后自动判定。";

            var acc = AccountService.Instance;
            if (acc.TokenState == TokenState.Invalid)
                return "登录已失效，请重新登录。";

            return "当前账号没有开发者权限。";
        }
    }
}
