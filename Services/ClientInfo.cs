using System;
using System.Net.Http;

namespace iMag.Services;

/// <summary>
/// 客户端身份：给发往自家服务端的请求统一带上版本号（X-Client-Version），
/// 服务端把它记在用户记录上，排查「是不是旧版本导致的问题」时不用再问用户。
///
/// 另一个头 X-Client-Anon 是安装级随机 id，只用来统计「今天有多少台设备来过」，
/// 让没登录的人也算进活跃。它不含硬件信息，卸载重装即换新的。
/// </summary>
public static class ClientInfo
{
    public const string VersionHeaderName = "X-Client-Version";
    public const string AnonHeaderName = "X-Client-Anon";
    private const string AnonSettingKey = "ClientAnonId";

    /// <summary>
    /// 版本号原样（如 25.11.14.123）。取不到或含非 ASCII 字符时退化成 unknown：
    /// HTTP 头按字节传，中文会被 HttpClient 在发送时直接拒绝。
    /// </summary>
    public static string VersionHeader { get; } = BuildHeaderValue();

    /// <summary>安装级随机 id（32 位小写十六进制）。取不到时为空串，服务端会忽略。</summary>
    public static string AnonymousId { get; } = LoadOrCreateAnonId();

    /// <summary>把身份头挂到客户端上（重复调用无副作用）。</summary>
    public static void Apply(HttpClient client)
    {
        try
        {
            if (!client.DefaultRequestHeaders.Contains(VersionHeaderName))
                client.DefaultRequestHeaders.Add(VersionHeaderName, VersionHeader);

            if (AnonymousId.Length == 32 && !client.DefaultRequestHeaders.Contains(AnonHeaderName))
                client.DefaultRequestHeaders.Add(AnonHeaderName, AnonymousId);
        }
        catch
        {
            // 头名/头值非法时忽略：这些只是统计线索，不能因此让请求发不出去
        }
    }

    private static string BuildHeaderValue()
    {
        string v;
        try { v = global::iMag.BuildVersion.Version; }
        catch { return "unknown"; }

        if (string.IsNullOrWhiteSpace(v)) return "unknown";
        foreach (char ch in v) if (ch > 127) return "unknown";
        return v.Replace(' ', '_');
    }

    /// <summary>
    /// 读本机已有的匿名 id，没有就生成一个存下来。
    /// 用 LocalSettings 而不是注册表/机器码：前者卸载即清，后者会把设备指纹带出去。
    /// </summary>
    private static string LoadOrCreateAnonId()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            if (values.TryGetValue(AnonSettingKey, out var raw) && raw is string s && s.Length == 32)
                return s.ToLowerInvariant();

            string id = Guid.NewGuid().ToString("N");
            values[AnonSettingKey] = id;
            return id;
        }
        catch
        {
            // 非打包运行 / 设置存储不可用：宁可不带这个头（少算一个游客），
            // 也不要每次启动都生成新 id 把数字虚增上去
            return string.Empty;
        }
    }
}
