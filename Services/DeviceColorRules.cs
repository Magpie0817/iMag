using System;
using System.Collections.Generic;
using System.Globalization;

namespace iMag.Services;

/// <summary>设备颜色按照机型划分的读取分组。</summary>
public enum DeviceColorReadGroup
{
    Unknown,
    LegacyBlack,
    FrontBlackWhite,
    BackBlackSilver,
    BackSpaceGraySilver,
    BackBlackSpaceGraySilver,
    BackFull,
}

/// <summary>
/// 设备颜色读取规则：
///
/// - iPhone 初代～3GS、iPad 1、iPod touch 1～3：统一显示黑色。
/// - iPhone 4 / 4s、iPad 2～4、iPod touch 4：读取正面（DeviceColor），只显示黑色 / 白色。
/// - iPhone 5：读取背面（DeviceEnclosureColor），只显示黑色 / 银色。
/// - iPad Air / iPad mini 2：读取背面，只显示深空灰 / 银色。
/// - iPad mini 1：读取背面，显示黑色 / 深空灰 / 银色；旧系统的背面值可能为空，
///   此时结合正面黑色（对应深空灰版本）或白色（对应银色版本）区分。
/// - iPhone 5s / 5c 起、iPad Air 2 / mini 3 起、iPod touch 5 起：读取背面，显示完整背面颜色。
///
/// 设备实际回传的背面值会随系统版本在数字档位、十六进制、英文名之间变化，
/// 因此按产品类型优先查 <see cref="DeviceColorTable"/>（i4Tools 缓存中的颜色对照表），
/// 查不到时再回退到 <see cref="DeviceColorMap"/>，最后按上面的规则归一化标签。
/// </summary>
public static class DeviceColorRules
{
    private static readonly HashSet<string> LightLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "白色", "银色", "星光色", "星光白色",
    };

    public static DeviceColorReadGroup Classify(string? productType)
    {
        if (string.IsNullOrWhiteSpace(productType)) return DeviceColorReadGroup.Unknown;
        if (!TryParseProductType(productType.Trim(), out var family, out int major, out int minor))
            return DeviceColorReadGroup.Unknown;

        if (family == "iPhone")
        {
            if (major <= 2) return DeviceColorReadGroup.LegacyBlack;
            if (major == 3 || major == 4) return DeviceColorReadGroup.FrontBlackWhite;
            if (major == 5)
                return minor <= 2 ? DeviceColorReadGroup.BackBlackSilver : DeviceColorReadGroup.BackFull;
            return DeviceColorReadGroup.BackFull;
        }

        if (family == "iPad")
        {
            if (major <= 1) return DeviceColorReadGroup.LegacyBlack;
            if (major == 2)
            {
                if (minor <= 4) return DeviceColorReadGroup.FrontBlackWhite;
                if (minor <= 7) return DeviceColorReadGroup.BackBlackSpaceGraySilver;
                return DeviceColorReadGroup.Unknown;
            }
            if (major == 3) return DeviceColorReadGroup.FrontBlackWhite;
            if (major == 4)
            {
                if (minor <= 6) return DeviceColorReadGroup.BackSpaceGraySilver;
                if (minor <= 9) return DeviceColorReadGroup.BackFull;
                return DeviceColorReadGroup.Unknown;
            }
            return DeviceColorReadGroup.BackFull;
        }

        if (family == "iPod")
        {
            if (major <= 3) return DeviceColorReadGroup.LegacyBlack;
            if (major == 4) return DeviceColorReadGroup.FrontBlackWhite;
            if (major >= 5) return DeviceColorReadGroup.BackFull;
        }

        return DeviceColorReadGroup.Unknown;
    }

    public static bool NeedsEnclosureColor(DeviceColorReadGroup group)
        => group is DeviceColorReadGroup.BackBlackSilver
                 or DeviceColorReadGroup.BackSpaceGraySilver
                 or DeviceColorReadGroup.BackBlackSpaceGraySilver
                 or DeviceColorReadGroup.BackFull;

    public static string? Resolve(
        DeviceColorReadGroup group,
        string? productType,
        string? modelNumber,
        string? frontRaw,
        string? enclosureRaw)
    {
        switch (group)
        {
            case DeviceColorReadGroup.LegacyBlack:
                return "黑色";

            case DeviceColorReadGroup.FrontBlackWhite:
                var front = ResolveFrontColor(productType, frontRaw);
                if (front == null && IsIPodTouch4(productType))
                    front = ResolveIPodTouch4PanelColor(modelNumber);
                return NormalizeFront(front);

            case DeviceColorReadGroup.BackBlackSilver:
                return NormalizePair(
                    ResolveBackOrFront(productType, frontRaw, enclosureRaw),
                    "黑色", "银色");

            case DeviceColorReadGroup.BackSpaceGraySilver:
                return NormalizePair(
                    ResolveBackOrFront(productType, frontRaw, enclosureRaw),
                    "深空灰", "银色");

            case DeviceColorReadGroup.BackBlackSpaceGraySilver:
                return ResolveIPadMiniOne(productType, frontRaw, enclosureRaw);

            case DeviceColorReadGroup.BackFull:
                return ResolveFullBackColor(productType, frontRaw, enclosureRaw);

            default:
                // 未识别的 Apple 设备保持原来的正面颜色行为。
                return DeviceColorMap.Resolve(frontRaw);
        }
    }

    private static string? ResolveFullBackColor(string? productType, string? frontRaw, string? enclosureRaw)
    {
        var back = ResolveBackColor(productType, enclosureRaw);
        return back ?? ResolveFrontColor(productType, frontRaw);
    }

    private static string? ResolveBackOrFront(string? productType, string? frontRaw, string? enclosureRaw)
        => ResolveBackColor(productType, enclosureRaw) ?? ResolveFrontColor(productType, frontRaw);

    private static string? ResolveFrontColor(string? productType, string? raw)
        => DeviceColorTable.ResolveFront(productType, raw) ?? DeviceColorMap.ResolveKnown(raw);

    private static string? ResolveBackColor(string? productType, string? raw)
        => DeviceColorTable.ResolveBack(productType, raw) ?? DeviceColorMap.ResolveKnown(raw);

    private static string? NormalizeFront(string? color)
    {
        if (color == null) return null;
        return LightLabels.Contains(color) ? "白色" : "黑色";
    }

    private static string? NormalizePair(string? color, string darkLabel, string lightLabel)
    {
        if (color == null) return null;
        return LightLabels.Contains(color) ? lightLabel : darkLabel;
    }

    /// <summary>
    /// iPad mini 1 在 i4Tools 颜色表里只列出了 Slate（归入黑色）和 Silver；
    /// 实际历史数据中黑色面板设备的背面色还可能为空 / unknown（对应深空灰版本），
    /// 白色面板设备对应银色。这样三种版本都能落到用户要求的三种标签上。
    /// </summary>
    private static string? ResolveIPadMiniOne(string? productType, string? frontRaw, string? enclosureRaw)
    {
        var front = ResolveFrontColor(productType, frontRaw);
        var back = ResolveBackColor(productType, enclosureRaw);

        if (IsLight(front) || IsLight(back)) return "银色";
        if (back != null) return back == "黑色" ? "黑色" : "深空灰";
        if (front != null) return "深空灰";
        return null;
    }

    private static bool IsLight(string? color) => color != null && LightLabels.Contains(color);

    private static bool IsIPodTouch4(string? productType)
        => string.Equals(productType?.Trim(), "iPod4,1", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// iPod touch 4 的 DeviceColor 在旧系统上是 iPodShinyMetal，无法区分黑白。
    /// 按销售型号回退：MC540 / MC544 / MC547 为黑色，MD057 / MD058 / MD059 / ME179 为白色。
    /// </summary>
    private static string? ResolveIPodTouch4PanelColor(string? modelNumber)
    {
        if (string.IsNullOrWhiteSpace(modelNumber)) return null;
        var model = modelNumber.Trim().ToUpperInvariant();
        if (model.StartsWith("MD057", StringComparison.Ordinal) ||
            model.StartsWith("MD058", StringComparison.Ordinal) ||
            model.StartsWith("MD059", StringComparison.Ordinal) ||
            model.StartsWith("ME179", StringComparison.Ordinal))
            return "白色";
        if (model.StartsWith("MC540", StringComparison.Ordinal) ||
            model.StartsWith("MC544", StringComparison.Ordinal) ||
            model.StartsWith("MC547", StringComparison.Ordinal))
            return "黑色";
        return null;
    }

    private static bool TryParseProductType(string productType, out string family, out int major, out int minor)
    {
        family = "";
        major = 0;
        minor = 0;

        int prefixLength;
        if (productType.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            family = "iPhone";
            prefixLength = 6;
        }
        else if (productType.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            family = "iPad";
            prefixLength = 4;
        }
        else if (productType.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
        {
            family = "iPod";
            prefixLength = 4;
        }
        else
        {
            return false;
        }

        var rest = productType.Substring(prefixLength);
        int comma = rest.IndexOf(',');
        var majorText = comma >= 0 ? rest.Substring(0, comma) : rest;
        if (majorText.Length == 0 ||
            !int.TryParse(majorText, NumberStyles.None, CultureInfo.InvariantCulture, out major))
            return false;

        if (comma >= 0)
        {
            var minorText = rest.Substring(comma + 1);
            if (minorText.Length == 0 ||
                !int.TryParse(minorText, NumberStyles.None, CultureInfo.InvariantCulture, out minor))
                return false;
        }
        return true;
    }
}
