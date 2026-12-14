using System;
using System.Net;
using System.Text.Json;
using Windows.Storage;

using iMag.Helpers;

namespace iMag.Services;

/// <summary>
/// 账号封禁状态的总闸门。
///
/// 远端把 users.status 置 0 后，服务端会把所有带 token 的账号请求统一回
/// 403 / {"error":"account_disabled"}。客户端一旦收到就立刻进入「已封禁」：
/// 保留本地身份仅用于展示，但所有在线功能一律停掉，本地设备管理照常可用。
///
/// 状态持久化到 LocalSettings，重启后仍然是封禁态；只有管理员解封后用户在
/// 「已封禁」页点「重新检查状态」、或重新登录成功，才会解除。
/// </summary>
public static class OnlineGate
{
    private const string ContainerName = "iMag";
    private const string BannedKey = "AccountBanned";
    private const string ReasonKey = "AccountBanReason";

    public static bool Banned { get; private set; }

    public static string Reason { get; private set; } = "";

    /// <summary>是否允许发起任何在线请求。所有 Service 的联网入口都要先查它。</summary>
    public static bool Allowed => !Banned;

    public static string BlockedMessage => string.IsNullOrWhiteSpace(Reason)
        ? "已封禁：在线功能已停用"
        : Reason;

    /// <summary>封禁状态变化（true = 被封禁）。可能来自后台线程，订阅方需自行切回 UI 线程。</summary>
    public static event Action<bool>? Changed;

    static OnlineGate()
    {
        try
        {
            var c = ApplicationData.Current?.LocalSettings?
                .CreateContainer(ContainerName, ApplicationDataCreateDisposition.Always);
            if (c == null) return;
            if (c.Values.TryGetValue(BannedKey, out var v) && v is bool b) Banned = b;
            if (c.Values.TryGetValue(ReasonKey, out var r) && r is string s) Reason = s;
        }
        catch { }
    }

    public static void SetBanned(bool banned, string reason = "")
    {
        bool changed = Banned != banned || (banned && Reason != reason);
        Banned = banned;
        Reason = banned ? (reason ?? "") : "";

        try
        {
            var c = ApplicationData.Current?.LocalSettings?
                .CreateContainer(ContainerName, ApplicationDataCreateDisposition.Always);
            if (c != null)
            {
                c.Values[BannedKey] = banned;
                c.Values[ReasonKey] = Reason;
            }
        }
        catch { }

        if (changed) Changed?.Invoke(banned);
    }

    /// <summary>
    /// 统一识别服务端封禁响应：403 + error=account_disabled / disabled / banned。
    /// 命中即写入本地封禁状态并广播。返回 true 表示这个响应就是封禁信号。
    /// </summary>
    public static bool DetectBan(HttpStatusCode code, string json)
    {
        if ((int)code != 403) return false;

        string msg = "";
        string err = "";
        try
        {
            using var doc = JsonDocument.Parse(json ?? "");
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return false;
            if (r.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                msg = m.GetString() ?? "";
            if (r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                err = e.GetString() ?? "";
        }
        catch { return false; }

        bool isBan = err.Equals("account_disabled", StringComparison.OrdinalIgnoreCase)
                  || err.Contains("disabled", StringComparison.OrdinalIgnoreCase)
                  || err.Contains("banned", StringComparison.OrdinalIgnoreCase)
                  || msg.Contains("封禁", StringComparison.OrdinalIgnoreCase)
                  || msg.Contains("已被禁用", StringComparison.OrdinalIgnoreCase);
        if (!isBan) return false;

        // 封禁文案允许显示，但仍要过一遍技术词过滤（message 是第一处可能带出
        // 服务端实现的地方；判定用的是 error 码与关键词，不依赖这句话）
        SetBanned(true, ErrText.Message(msg, "该账号已被封禁，所有在线功能已暂停"));
        return true;
    }
}
