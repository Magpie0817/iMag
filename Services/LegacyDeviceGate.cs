using System;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 32 位老设备门禁（芯片低于 A7：iPhone 5c 及以前、iPad 4 及以前含 mini 1、iPod touch 5 及以前）。
/// 屏蔽/还原基带、读屏锁版本这类照搬 32 位降级工具的功能只对这些机型开放，
/// 其它设备统一显示「尚不支持此设备」。
/// </summary>
public static class LegacyDeviceGate
{
    public const string UnsupportedText = "尚不支持此设备";

    public static bool IsSupported(string? productType) => DeviceModelMap.IsLegacy32Bit(productType);

    /// <summary>
    /// 判断当前是不是 32 位老设备：true=支持，false=不支持，null=判断不了。
    /// 先看当前 SSH 会话登记的机型（ramdisk 工具带过来的），再读正常连接设备的详情。
    /// 注意里面有原生调用，调用方放到后台线程。
    /// </summary>
    public static bool? TryResolve(string? udid)
    {
        // 正常连接的设备：以设备详情里的机型为准
        if (!string.IsNullOrWhiteSpace(udid))
        {
            try
            {
                var details = new LibiMobileDeviceService().GetDeviceDetails(udid!, allowPair: false);
                if (!string.IsNullOrWhiteSpace(details?.ProductType))
                    return IsSupported(details!.ProductType);
            }
            catch { }
        }

        // 设备不在正常列表里（典型是 ramdisk 里）：用建立 SSH 会话时记下的机型
        var s = SshSessions.Current;
        if (!string.IsNullOrWhiteSpace(s?.ProductType))
            return IsSupported(s!.ProductType);

        return null;
    }

    /// <summary>
    /// SSH 里看内核架构兜底：true = arm64（不支持），false = armv7（支持），null = 未知。
    /// 用于 ramdisk 里拿不到机型标识的情况。
    /// </summary>
    public static async Task<bool?> ProbeArm64ViaSshAsync(CancellationToken ct = default)
    {
        var (ok, stdout) = await Task.Run(() =>
        {
            bool r = SshSessions.TryRun(SshToolOps.BuildArchProbeScript(), TimeSpan.FromSeconds(12),
                out var o, out _, out _);
            return (r, o ?? "");
        }, ct).ConfigureAwait(false);

        if (!ok) return null;
        if (stdout.Contains("16777228", StringComparison.Ordinal) ||
            stdout.Contains("arm64", StringComparison.OrdinalIgnoreCase))
            return true;
        if (stdout.Contains("armv7", StringComparison.OrdinalIgnoreCase) ||
            stdout.Contains("CT=12", StringComparison.Ordinal))
            return false;
        return null;
    }
}
