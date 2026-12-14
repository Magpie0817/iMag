using iMag.Services;
using System;
using System.Globalization;

namespace iMag.Helpers;

/// <summary>
/// 「最后活跃时间」的统一解析与文案。
///
/// 为什么单独抽出来：好友列表、好友主页、消息页以前各写了一套判断，
/// 阈值（1.5 分钟）和措辞稍有出入，同一个时间点在三处能显示成三种样子。
/// 现在全部走这里，只改一处就能一起变。
///
/// 时间来源优先用服务端给的 Unix 时间戳（<c>lastActiveTs</c>）：
/// MySQL 的 DATETIME 字符串不带时区，服务器和客户端不在同一时区时会整体偏差几个小时。
/// </summary>
public static class Presence
{
    /// <summary>最近这么久内有心跳就算在线（与后台的 90 秒判定对齐）。</summary>
    public const double OnlineMinutes = 1.5;

    /// <summary>
    /// 还原成客户端本地时间。时间戳优先；没有时间戳时退回解析字符串，
    /// 按「无时区」处理（也就是当作本地时间），保持旧数据仍能显示。
    /// </summary>
    public static bool TryParse(string? raw, long timestamp, out DateTime localTime)
    {
        localTime = default;
        if (timestamp > 0)
        {
            try
            {
                localTime = DateTimeOffset.FromUnixTimeSeconds(timestamp).LocalDateTime;
                return true;
            }
            catch { /* 超出范围的时间戳按无效处理 */ }
        }

        if (string.IsNullOrWhiteSpace(raw)) return false;
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out localTime);
    }

    /// <summary>生成统一文案，例如「在线」「12 分钟前活跃」「3 天前活跃」。</summary>
    public static (string Text, bool Online) Describe(string? raw, long timestamp = 0)
    {
        if (!TryParse(raw, timestamp, out var time)) return ("未知活跃时间", false);

        var span = DateTime.Now - time;
        if (span.TotalMinutes < OnlineMinutes) return ("在线", true);
        if (span.TotalMinutes < 60) return (L.F("Presence.F.e7c98394", "{0} 分钟前活跃", "", (int)span.TotalMinutes), false);
        if (span.TotalHours < 24) return (L.F("Presence.F.ce4d011a", "{0} 小时前活跃", "", (int)span.TotalHours), false);
        if (span.TotalDays < 30) return (L.F("Presence.F.48eeeebc", "{0} 天前活跃", "", (int)span.TotalDays), false);
        return ("很久没活跃了", false);
    }

    /// <summary>只取文案。</summary>
    public static string Text(string? raw, long timestamp = 0) => Describe(raw, timestamp).Text;

    /// <summary>首页/列表里带前缀的写法：「● 在线」或「3 小时前活跃」。</summary>
    public static string Dotted(string? raw, long timestamp = 0)
    {
        var (text, online) = Describe(raw, timestamp);
        return online ? "● 在线" : text;
    }
}
