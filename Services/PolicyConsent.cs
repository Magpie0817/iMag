using System;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 政策同意闸门（2026-11-08 引入）。
///
/// 规则：
///   · 首次安装 —— 在第一页勾选同意后，把当时的版本记进 <see cref="AppSettings.PolicyConsentVersion"/>；
///   · 之后任一版本（内置正文或服务器下发的正文）比已确认的版本新 —— 更新后的首次启动必须
///     像首次安装一样整页展示新版本，勾选「同意并继续」才能继续使用；不同意则退出应用；
///   · 未确认期间 <see cref="Blocking"/> 为 true：设备轮询、消息轮询、启动远程任务、崩溃日志补传
///     全部暂停（只读取设置里的版本号就能判断，不依赖网络）。
///
/// 版本号用日期串（如 2026-11-08），可以直接按字符串比较新旧。
/// </summary>
public static class PolicyConsent
{
    /// <summary>服务器上发现了更新的版本（本地判断不出来的那种）。</summary>
    private static int _remoteNewer;

    /// <summary>随应用发布的政策版本（两份文档取较新者）。</summary>
    public static readonly string BuiltInVersion =
        Newer(PrivacyPolicy.LastUpdated, UserAgreement.LastUpdated);

    /// <summary>
    /// 本次启动判定的生效版本：内置 / 本地缓存 / 服务器三者取最新。
    /// 调用 <see cref="ResolveAsync"/> 之前等于内置版本。
    /// </summary>
    public static string EffectiveVersion { get; private set; } = BuiltInVersion;

    /// <summary>用户已经确认过的版本（没记录过则为空串）。</summary>
    public static string AcceptedVersion => AppSettings.Instance.PolicyConsentVersion ?? "";

    /// <summary>本地即可判定需要重新确认：已确认版本低于随应用发布的版本。</summary>
    public static bool LocalNeedsConsent => IsOlder(AcceptedVersion, BuiltInVersion);

    /// <summary>是否需要重新确认（含服务器上发现更新版本的情况）。</summary>
    public static bool NeedsConsent => IsOlder(AcceptedVersion, EffectiveVersion);

    /// <summary>
    /// 是否应暂停设备读取与联网服务。只看设置里记录的版本，所以 App 启动最早期
    /// （设备轮询、崩溃日志补传）读到的就是正确结果。
    /// </summary>
    public static bool Blocking => Volatile.Read(ref _remoteNewer) == 1 || LocalNeedsConsent;

    /// <summary>纯字符串比较：a 比 b 旧返回 true。空串视为最旧。</summary>
    public static bool IsOlder(string? a, string? b)
        => string.CompareOrdinal(a ?? "", b ?? "") < 0;

    /// <summary>取两个版本号里较新的一个（空串忽略）。</summary>
    public static string Newer(string? a, string? b)
        => string.CompareOrdinal(a ?? "", b ?? "") >= 0 ? (a ?? "") : (b ?? "");

    /// <summary>
    /// 确定当前生效的政策版本：先读本地缓存，再看服务器（最多等 <paramref name="budget"/>）。
    /// 只有「本地 / 缓存已经能判定需要重新确认」时才跳过网络等待 —— 其余情况最多等 budget。
    /// 任何异常都不抛出，最差也只会用内置版本判断。
    /// </summary>
    public static async Task<string> ResolveAsync(TimeSpan budget)
    {
        try
        {
            await PolicyService.EnsureCacheLoadedAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            App.Log("政策缓存读取失败（继续用内置版本）: " + ex.Message);
        }

        var best = NewestKnown();

        // 本地就能判定：不必等网络，直接弹更新页
        if (IsOlder(AcceptedVersion, best))
        {
            EffectiveVersion = best;
            return best;
        }

        var s = AppSettings.Instance;
        if (s.PrivacyAccepted && OnlineGate.Allowed && !string.IsNullOrWhiteSpace(s.ApiBaseUrl))
        {
            var fetch = PolicyService.SyncAllAsync();
            var finished = await Task.WhenAny(fetch, Task.Delay(budget)).ConfigureAwait(true);
            if (ReferenceEquals(finished, fetch))
            {
                try { await fetch.ConfigureAwait(true); }
                catch (Exception ex) { App.Log("政策同步失败（用本地版本判断）: " + ex.Message); }
            }
            else
            {
                App.Log($"政策同步超过 {budget.TotalMilliseconds:0} ms，本次先用本地 / 缓存版本判断");
            }
        }

        best = NewestKnown();
        EffectiveVersion = best;

        if (IsOlder(AcceptedVersion, best))
        {
            Volatile.Write(ref _remoteNewer, 1);
            App.Log($"服务器政策版本 {best} 比已确认的 {AcceptedVersion} 新，需要重新确认");
        }

        return best;
    }

    /// <summary>用户点了「同意并继续」：记下本次生效版本，解除服务暂停。</summary>
    public static void AcceptCurrent()
    {
        AppSettings.Instance.PolicyConsentVersion = EffectiveVersion;
        Volatile.Write(ref _remoteNewer, 0);
        App.Log("政策已确认，版本 " + EffectiveVersion);
    }

    private static string NewestKnown()
        => Newer(Newer(BuiltInVersion, PolicyService.Privacy?.Version), PolicyService.Terms?.Version);
}
