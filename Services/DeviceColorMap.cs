using System;
using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 设备颜色归一到中文名。
///
/// lockdown 的 DeviceColor 在不同世代用过三种写法：数字档位（"1".."12"）、
/// 十六进制（"#3b3b3c"，iPhone 5s 之后基本都是这种）、以及少数机型直接给英文名。
/// 直接把原值摆到界面上就会出现「16 GB | #3b3b3c」，所以统一在这里换算。
///
/// 十六进制先查已知表；查不到时按 RGB 距离找最接近的颜色名，
/// 保证任何取值都能落成中文，不会再把十六进制代码漏到界面上。
///
/// 机型相关的数字档位（同一数字在不同代际代表不同颜色）由
/// <see cref="DeviceColorTable"/> / <see cref="DeviceColorRules"/> 处理；
/// 这里的数字映射只作为最后的兜底。
/// </summary>
public static class DeviceColorMap
{
    /// <summary>未知十六进制时的兜底调色板：名字 + 代表色。</summary>
    private static readonly (string Name, int R, int G, int B)[] Palette =
    {
        ("黑色",     0x1B, 0x1B, 0x1D),
        ("深空灰",   0x3B, 0x3B, 0x3C),
        ("石墨色",   0x1F, 0x20, 0x20),
        ("灰色",     0x8E, 0x8E, 0x93),
        ("银色",     0xB4, 0xB2, 0xB3),
        ("白色",     0xF5, 0xF5, 0xF7),
        ("星光色",   0xF0, 0xE4, 0xD3),
        ("午夜色",   0x2C, 0x2C, 0x2E),
        ("金色",     0xF9, 0xE5, 0xC9),
        ("玫瑰金",   0xF7, 0xCF, 0xC1),
        ("粉色",     0xF6, 0xD3, 0xD8),
        ("红色",     0xB3, 0x12, 0x2B),
        ("橙色",     0xF1, 0x9A, 0x38),
        ("黄色",     0xF7, 0xE0, 0x4A),
        ("绿色",     0xA8, 0xD8, 0xB9),
        ("午夜绿",   0x38, 0x4C, 0x4B),
        ("苍岭绿",   0x5F, 0x71, 0x70),
        ("蓝色",     0x27, 0x67, 0x87),
        ("深蓝色",   0x1E, 0x3A, 0x5F),
        ("远峰蓝",   0xA7, 0xC1, 0xD9),
        ("紫色",     0xB9, 0xA7, 0xCD),
        ("珊瑚色",   0xF8, 0x8A, 0x80),
    };

    /// <summary>十六进制 → 颜色名。同一颜色在不同机型上有多个取值，所以是多对一。</summary>
    private static readonly Dictionary<string, string> KnownHex = new(StringComparer.OrdinalIgnoreCase)
    {
        // 黑 / 深空灰 / 石墨
        ["#000000"] = "黑色",
        ["#1b1b1d"] = "黑色",
        ["#1f2020"] = "石墨色",
        ["#2c2c2e"] = "午夜色",
        ["#464646"] = "黑色",
        ["#3b3b3c"] = "深空灰",
        ["#2e3641"] = "深空灰",
        ["#4e5851"] = "深空灰",
        ["#4d4d4d"] = "深空灰",
        ["#99989b"] = "深空灰",   // iPhone 5s / iPad Air / mini 2 背面
        ["#b4b5b9"] = "深空灰",   // iPad Air 2 / iPad Pro 系列背面
        ["#b9b7ba"] = "深空灰",   // iPhone 6s 深空灰背面
        ["#aeb1b8"] = "深空灰",   // iPhone SE（第 1 代）/ 6s 深空灰背面

        // 银 / 白 / 灰
        ["#b4b2b3"] = "银色",
        ["#dcdede"] = "银色",     // iPhone SE（第 1 代）银色背面
        ["#d6d3d8"] = "银色",
        ["#d7d4d6"] = "银色",
        ["#d7d9d8"] = "银色",     // iPhone 5s / iPad Air 系列银色背面
        ["#dadcdb"] = "银色",     // iPhone 6s / iPad Pro 银色背面
        ["#d9d9d9"] = "银色",   // iPhone SE（第 1 代）/ 6s 银色：纯灰阶，不带一点蓝
        ["#dcdcdc"] = "银色",
        ["#e2e3e4"] = "银色",
        ["#f2f1ed"] = "银色",
        ["#e4e7e8"] = "银色",
        ["#e1e4e3"] = "银色",
        ["#e5e5ea"] = "银色",
        ["#ffffff"] = "白色",
        ["#f9f6ef"] = "白色",   // iPhone 11 白色
        ["#f5f4f7"] = "白色",     // iPhone 5c 白色背面
        ["#f5f5f0"] = "星光色",
        ["#f2f2f0"] = "星光色",
        ["#a8a8a8"] = "灰色",

        // 金 / 玫瑰金 / 粉
        ["#f9e5c9"] = "金色",
        ["#fad7bd"] = "金色",
        ["#fae7cf"] = "金色",
        ["#d4c5b3"] = "金色",     // iPhone 5s 金色背面
        ["#e1ccb5"] = "金色",     // iPhone 6 / iPad Air 2 等金色背面
        ["#e1ccb7"] = "金色",     // iPhone 6s 金色背面
        ["#d6c8b9"] = "金色",     // iPhone SE（第 1 代）金色背面
        ["#f7cfc1"] = "玫瑰金",
        ["#e4c1b9"] = "玫瑰金",   // iPhone 6s 玫瑰金背面
        ["#e5bdb5"] = "玫瑰金",   // iPhone SE（第 1 代）玫瑰金背面
        ["#fdd5d8"] = "粉色",
        ["#fe767a"] = "粉色",     // iPhone 5c 粉色背面

        // 红 / 橙 / 黄
        ["#a50011"] = "红色",
        ["#bf0013"] = "红色",
        ["#b3122b"] = "红色",
        ["#d70015"] = "红色",
        ["#f19a38"] = "橙色",
        ["#faf189"] = "黄色",     // iPhone 5c 黄色背面
        ["#f7e04a"] = "黄色",
        ["#fee3b2"] = "黄色",

        // 绿 / 蓝 / 紫
        ["#384c4b"] = "午夜绿",
        ["#5f7170"] = "苍岭绿",
        ["#576856"] = "绿色",
        ["#a8d8b9"] = "绿色",
        ["#d4e4c1"] = "绿色",
        ["#a1e877"] = "绿色",     // iPhone 5c 绿色背面
        ["#276787"] = "蓝色",
        ["#46abe0"] = "蓝色",     // iPhone 5c 蓝色背面
        ["#1e3a5f"] = "深蓝色",
        ["#2f4f6f"] = "深蓝色",
        ["#a7c1d9"] = "远峰蓝",
        ["#cbe0ee"] = "蓝色",
        ["#b9a7cd"] = "紫色",
        ["#d1cdda"] = "紫色",
        ["#f8c8d8"] = "粉色",
        ["#fdcbd2"] = "粉色",
        ["#f88a80"] = "珊瑚色",
    };

    /// <summary>英文写法（少数机型 / 服务端下发）→ 中文。</summary>
    private static readonly Dictionary<string, string> KnownText = new(StringComparer.OrdinalIgnoreCase)
    {
        ["black"] = "黑色",
        ["space gray"] = "深空灰",
        ["space grey"] = "深空灰",
        ["graphite"] = "石墨色",
        ["gray"] = "灰色",
        ["grey"] = "灰色",
        ["silver"] = "银色",
        ["white"] = "白色",
        ["starlight"] = "星光色",
        ["midnight"] = "午夜色",
        ["gold"] = "金色",
        ["rose gold"] = "玫瑰金",
        ["pink"] = "粉色",
        ["(product)red"] = "红色",
        ["red"] = "红色",
        ["orange"] = "橙色",
        ["yellow"] = "黄色",
        ["green"] = "绿色",
        ["midnight green"] = "午夜绿",
        ["alpine green"] = "苍岭绿",
        ["blue"] = "蓝色",
        ["sierra blue"] = "远峰蓝",
        ["pacific blue"] = "深蓝色",
        ["purple"] = "紫色",
        ["coral"] = "珊瑚色",
        // 带连字符的写法（i4Tools / 部分系统版本）
        ["space-gray"] = "深空灰",
        ["space-grey"] = "深空灰",
        ["rose-gold"] = "玫瑰金",
        ["midnight-green"] = "午夜绿",
        ["sierra-blue"] = "远峰蓝",
        ["alpine-green"] = "苍岭绿",
        ["pacific-blue"] = "深蓝色",
        ["product red"] = "红色",
        ["product-red"] = "红色",
        ["slate"] = "黑色",
        ["sparrow"] = "深空灰",
        ["jet black"] = "亮黑色",
        ["jet-black"] = "亮黑色",
        ["matte black"] = "黑色",
        ["matte-black"] = "黑色",
        // 较新机型 / iPad 的官方配色
        ["space black"] = "深空黑色",
        ["space-black"] = "深空黑色",
        ["black titanium"] = "黑色钛金属",
        ["black-titanium"] = "黑色钛金属",
        ["white titanium"] = "白色钛金属",
        ["white-titanium"] = "白色钛金属",
        ["blue titanium"] = "蓝色钛金属",
        ["blue-titanium"] = "蓝色钛金属",
        ["natural titanium"] = "原色钛金属",
        ["natural-titanium"] = "原色钛金属",
        ["desert titanium"] = "沙漠色钛金属",
        ["desert-titanium"] = "沙漠色钛金属",
        ["deep purple"] = "暗紫色",
        ["deep-purple"] = "暗紫色",
        ["burgundy"] = "勃艮第酒红色",
        ["glacier"] = "冰川蓝色",
        ["glacier blue"] = "冰川蓝色",
        ["glacier-blue"] = "冰川蓝色",
        ["night sky"] = "夜空色",
        ["night-sky"] = "夜空色",
        ["star white"] = "星光白色",
        ["star-white"] = "星光白色",
        ["cosmic orange"] = "星宇橙色",
        ["cosmic-orange"] = "星宇橙色",
        ["deep blue"] = "深蓝色",
        ["deep-blue"] = "深蓝色",
        ["mist blue"] = "青雾蓝色",
        ["mist-blue"] = "青雾蓝色",
        ["lavender"] = "薰衣草紫色",
        ["sage"] = "鼠尾草绿色",
        ["cloud white"] = "云白色",
        ["cloud-white"] = "云白色",
        ["soft pink"] = "浅粉红",
        ["soft-pink"] = "浅粉红",
        ["light gold"] = "浅金色",
        ["light-gold"] = "浅金色",
        ["ultramarine"] = "群青色",
        ["teal"] = "深青色",
        ["sky blue"] = "天蓝色",
        ["sky-blue"] = "天蓝色",
    };

    /// <summary>数字档位（早期 lockdown 的写法）。</summary>
    private static readonly Dictionary<string, string> KnownNumber = new()
    {
        ["1"] = "黑色", ["2"] = "白色", ["3"] = "金色", ["4"] = "深空灰",
        ["5"] = "银色", ["6"] = "玫瑰金", ["7"] = "红色", ["8"] = "蓝色",
        ["9"] = "绿色", ["10"] = "紫色", ["11"] = "黄色", ["12"] = "橙色",
    };

    /// <summary>把 lockdown 的原始取值换算成中文颜色名。</summary>
    public static string? Resolve(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        return ResolveKnown(text) ?? text;
    }

    /// <summary>
    /// 与 <see cref="Resolve"/> 相同，但只接受已知颜色；无法识别时返回 null。
    /// 供 <see cref="DeviceColorRules"/> 判断“背面是否真的读到了颜色”后再回退正面。
    /// </summary>
    public static string? ResolveKnown(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();

        if (KnownNumber.TryGetValue(text, out var byNumber)) return byNumber;
        if (KnownText.TryGetValue(text, out var byText)) return byText;

        // 十六进制（lockdown 带 #，少数来源不带）
        var hex = text.StartsWith("#", StringComparison.Ordinal) ? text.Substring(1) : text;
        if ((hex.Length == 3 || hex.Length == 6) && IsHex(hex))
        {
            if (KnownHex.TryGetValue("#" + hex, out var byHex)) return byHex;
            if (TryParseHex("#" + hex, out int r, out int g, out int b)) return Nearest(r, g, b);
        }
        return null;
    }

    private static bool IsHex(string text)
    {
        foreach (var c in text)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    private static bool TryParseHex(string text, out int r, out int g, out int b)
    {
        r = g = b = 0;
        var hex = text.TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
        if (hex.Length != 6) return false;
        if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                          System.Globalization.CultureInfo.InvariantCulture, out int value)) return false;
        r = (value >> 16) & 0xFF;
        g = (value >> 8) & 0xFF;
        b = value & 0xFF;
        return true;
    }

    /// <summary>
    /// 按加权 RGB 距离找最接近的调色板颜色（人眼对绿色更敏感，权重略高）。
    ///
    /// ★ 必须先分「无彩色 / 有彩色」再比距离：纯灰阶（#d9d9d9，iPhone SE 的银色）
    ///   在 RGB 空间里离浅蓝（远峰蓝 #a7c1d9）比离调色板里的银色代表色还近，
    ///   于是银色被判成远峰蓝。灰阶一律只在灰阶档位里按明度落档，不参与彩色比较。
    /// </summary>
    private static string Nearest(int r, int g, int b)
    {
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        // 饱和度 < 8% 即视为无彩色（纯灰、银、白、黑）
        double saturation = max == 0 ? 0 : (double)(max - min) / max;
        if (saturation < 0.08) return Neutral(r, g, b, max);

        string best = Palette[0].Name;
        double bestDistance = double.MaxValue;
        foreach (var (name, pr, pg, pb) in Palette)
        {
            double dr = r - pr, dg = g - pg, db = b - pb;
            double distance = 2 * dr * dr + 4 * dg * dg + 3 * db * db;
            if (distance < bestDistance) { bestDistance = distance; best = name; }
        }
        return best;
    }

    /// <summary>无彩色按明度落档；阈值取自苹果各代银 / 灰 / 黑的常见取值。</summary>
    private static string Neutral(int r, int g, int b, int max)
    {
        if (max < 20) return "黑色";
        if (max < 52) return "午夜色";     // #2c2c2e 一带
        if (max < 95) return "深空灰";     // #3b3b3c / #4e5851 / #4d4d4d
        if (max < 165) return "灰色";
        if (max < 232) return "银色";      // #b4b2b3 / #d6d3d8 / #d9d9d9
        // 很亮且轻微偏暖的是星光色（#f5f5f0），否则按白色
        return r - b >= 6 ? "星光色" : "白色";
    }
}
