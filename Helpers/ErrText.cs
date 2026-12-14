using System;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 界面文案守门。
///
/// 服务端返回的原始原因（未配置密钥、上游失败、额度用完、数据库异常…）一律**不允许**
/// 原样贴到界面上 —— 那些话等于把服务端的实现、配置和计费状态摊开给用户看。
/// 规则：
///   · 原文只写本地日志，方便排查；
///   · 界面一律显示通用文案；
///   · 只有开发人员模式（本机排查）才回显原文。
///
/// 业务提示（用户名已被占用、密码不正确）可以显示，但要过一遍技术词过滤，
/// 避免服务端某处顺手把内部细节塞进 message。
/// </summary>
public static class ErrText
{
    /// <summary>命中任一即为服务端实现 / 配置 / 计费类信息，普通界面不显示。</summary>
    private static readonly string[] Technical =
    {
        "密钥", "配置", "上游", "数据库", "SQL", "接口", "服务器", "服务端",
        "余额", "额度", "API", "token", "Token", "provider", "channel", "curl",
    };

    /// <summary>
    /// 技术性原因：界面只给通用文案，开发人员模式才回显原文。
    /// 原文同时写进本地日志，出问题看日志即可。
    /// </summary>
    public static string Detail(string? detail, string fallback)
    {
        if (string.IsNullOrWhiteSpace(detail)) return fallback;

        var d = detail.Trim();
        App.Log("服务端提示: " + d);
        return AppSettings.Instance.DeveloperMode ? d : fallback;
    }

    /// <summary>
    /// 只在日志里留原文，界面**任何模式**都只给通用文案。
    /// 给主页、列表这类日常界面用 —— 开发人员模式也不该把这些话糊在用户看得见的地方，
    /// 排查请去「专业验机」或本地日志。
    /// </summary>
    public static string LogOnly(string? detail, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(detail)) App.Log("服务端提示: " + detail.Trim());
        return fallback;
    }

    /// <summary>
    /// 业务提示：可以显示，但含技术词、或长到像异常堆栈时一律回退。
    /// </summary>
    public static string Message(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message)) return fallback;

        var m = message.Trim();
        if (m.Length > 80) return fallback;

        foreach (var w in Technical)
        {
            if (m.Contains(w, StringComparison.OrdinalIgnoreCase))
            {
                App.Log("已拦截的服务端提示: " + m);
                return fallback;
            }
        }
        return m;
    }
}
