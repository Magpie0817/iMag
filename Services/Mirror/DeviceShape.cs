using System;

namespace iMag.Services.Mirror;

/// <summary>
/// 按机型给画面配一个外形圆角。
///
/// 截图服务给的是整块矩形帧缓冲，屏幕本身的圆角不在画面里，所以直角画出来跟真机对不上。
/// 这里只用「圆角半径占短边的比例」，不掺点与像素的换算：同一台设备无论投多大，
/// 圆角看起来都一致，也不需要知道它是 2x 还是 3x 屏。
///
/// 比例是照公开外观拟合的观感值，不是 Apple 的工业尺寸；认不出的机型一律不裁，
/// 宁可直角也不要把画面切掉一块。
/// </summary>
public static class DeviceShape
{
    /// <summary>全面屏（刘海 / 灵动岛）：39pt 圆角约占 375pt 宽度的十分之一。</summary>
    private const double NotchRatio = 0.100;

    /// <summary>带 Home 键的 iPhone：边角只是轻微倒角。</summary>
    private const double ClassicRatio = 0.028;

    /// <summary>iPad 与 iPod touch：圆角比手机小得多。</summary>
    private const double PadRatio = 0.020;

    /// <summary>圆角半径占画面短边的比例。0 表示不裁（直角）。</summary>
    public static double CornerRatio(string? productType)
    {
        if (string.IsNullOrWhiteSpace(productType)) return 0;
        var p = productType.Trim();

        if (StartsWith(p, "iPhone"))
        {
            if (!TryMajorMinor(p, "iPhone", out int major, out int minor)) return ClassicRatio;
            // iPhone10,3 / 10,6 是 iPhone X；10,1 / 10,2 / 10,4 / 10,5 还是带 Home 键的 8 系列
            bool notch = major > 10 || (major == 10 && (minor == 3 || minor == 6));
            return notch ? NotchRatio : ClassicRatio;
        }

        if (StartsWith(p, "iPad")) return PadRatio;
        if (StartsWith(p, "iPod")) return PadRatio;

        return 0;
    }

    private static bool StartsWith(string value, string prefix)
        => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>从 iPhone14,5 这样的标识里取出 14 和 5。</summary>
    private static bool TryMajorMinor(string value, string prefix, out int major, out int minor)
    {
        major = 0;
        minor = 0;

        int i = prefix.Length;
        if (i >= value.Length) return false;

        int start = i;
        while (i < value.Length && char.IsDigit(value[i])) i++;
        if (i == start) return false;
        if (!int.TryParse(value.Substring(start, i - start), out major)) return false;

        if (i < value.Length && (value[i] == ',' || value[i] == '.')) i++;
        start = i;
        while (i < value.Length && char.IsDigit(value[i])) i++;
        if (i > start) int.TryParse(value.Substring(start, i - start), out minor);

        return true;
    }
}
