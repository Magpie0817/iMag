using System;

namespace iMag.Services;

/// <summary>
/// 内核 AMFI 绕过补丁（A4 / iOS 6.1.6 实测打通）。
///
/// 背景（2026-11-26 实测结论）：
///   6.1.6 的内核**不认** amfi_get_out_of_my_way / amfi=0xff / cs_enforcement_disable 这些启动参数
///   （字符串在核心里存在，但逻辑不读），所以改 iBEC 的 boot-args 在 6.1.6 上完全无效。
///   正确做法是在内核里改一处 4 字节，把完整性检查放行。
///
/// 补丁位置的特征（在解压后的内核里，32 字节窗口唯一）：
///   前 16 字节  5B 52 59 60 57 5E 55 5C 53 5A 00 01 00 00 80 71
///   补丁前      ED 7C 00 00
///   补丁后      EF 3C 00 00
///   后 12 字节  39 48 EE EE EE EE EE EE EE EE EE EE
///
/// 用法：内核必须是**解压后**的裸数据（xpwntool 不带 -decrypt 解出来的那份），
///       打完补丁再用 xpwntool -t &lt;原 IMG3&gt; 重新封装。
/// </summary>
public static class AmfiKernelPatch
{
    private static readonly byte[] Before = Convert.FromHexString("5B525960575E555C535A000100008071");
    private static readonly byte[] Target = Convert.FromHexString("ED7C0000");
    private static readonly byte[] After  = Convert.FromHexString("3948EEEEEEEEEEEEEEEEEEEE");
    private static readonly byte[] Patched = Convert.FromHexString("EF3C0000");

    /// <summary>窗口长度：16 + 4 + 12 = 32</summary>
    private const int Window = 32;
    /// <summary>补丁在窗口里的偏移</summary>
    private const int PatchOffset = 16;

    /// <summary>补丁是否已经打过（幂等）。</summary>
    public static bool IsPatched(ReadOnlySpan<byte> kernel)
        => FindWindow(kernel, Patched) >= 0;

    /// <summary>
    /// 就地打补丁。返回是否成功；失败时 <paramref name="reason"/> 给出原因（只写日志，不给界面看原文）。
    /// </summary>
    public static bool TryApply(byte[] kernel, out string? reason)
    {
        reason = null;
        if (kernel == null || kernel.Length < Window)
        {
            reason = "内核数据太短";
            return false;
        }

        // 幂等：已经改过就直接算成功
        if (IsPatched(kernel))
            return true;

        int at = FindWindow(kernel, Target);
        if (at < 0)
        {
            reason = "找不到 AMFI 补丁特征（内核版本不匹配）";
            return false;
        }

        Patched.CopyTo(kernel, at);
        return true;
    }

    /// <summary>在核心里找完整窗口，返回补丁 4 字节的绝对偏移；找不到返回 -1。</summary>
    private static int FindWindow(ReadOnlySpan<byte> kernel, ReadOnlySpan<byte> fourBytes)
    {
        int first = 0;
        while (true)
        {
            int rel = kernel[first..].IndexOf(fourBytes);
            if (rel < 0) return -1;

            int at = first + rel;
            int winStart = at - PatchOffset;
            if (winStart >= 0 && winStart + Window <= kernel.Length)
            {
                var win = kernel.Slice(winStart, Window);
                bool ok = win[..16].SequenceEqual(Before) && win[20..].SequenceEqual(After);
                if (ok) return at;
            }
            first = at + 1;
        }
    }

    /// <summary>
    /// 给上层用的说明文本（写日志用）。
    /// </summary>
    public static string Describe(bool applied) => applied
        ? "内核已打 AMFI 补丁（4 字节）"
        : "内核未打 AMFI 补丁";
}
