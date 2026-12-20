using System;
using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 把 libimobiledevice 返回的 ProductType（如 iPhone15,2）映射为
/// 市场名称与芯片型号。未命中时回退为原始 ProductType。
/// </summary>
public static class DeviceModelMap
{
    private static readonly Dictionary<string, (string Name, string Cpu)> Map = new()
    {
        // iPhone
        ["iPhone15,3"] = ("iPhone 14 Pro Max", "A16 Bionic"),
        ["iPhone15,2"] = ("iPhone 14 Pro", "A16 Bionic"),
        ["iPhone14,7"] = ("iPhone 14", "A15 Bionic"),
        ["iPhone14,8"] = ("iPhone 14 Plus", "A15 Bionic"),
        ["iPhone14,6"] = ("iPhone SE (第 3 代)", "A15 Bionic"),
        ["iPhone14,5"] = ("iPhone 13", "A15 Bionic"),
        ["iPhone14,4"] = ("iPhone 13 mini", "A15 Bionic"),
        // iPhone14,2 = 13 Pro，iPhone14,3 = 13 Pro Max（此前两者写反，导致 13 Pro 被显示成 Pro Max）
        ["iPhone14,2"] = ("iPhone 13 Pro", "A15 Bionic"),
        ["iPhone14,3"] = ("iPhone 13 Pro Max", "A15 Bionic"),
        ["iPhone13,4"] = ("iPhone 12 Pro Max", "A14 Bionic"),
        ["iPhone13,3"] = ("iPhone 12 Pro", "A14 Bionic"),
        ["iPhone13,2"] = ("iPhone 12", "A14 Bionic"),
        ["iPhone13,1"] = ("iPhone 12 mini", "A14 Bionic"),
        ["iPhone12,8"] = ("iPhone SE (第 2 代)", "A13 Bionic"),
        ["iPhone12,5"] = ("iPhone 11 Pro Max", "A13 Bionic"),
        ["iPhone12,3"] = ("iPhone 11 Pro", "A13 Bionic"),
        ["iPhone12,1"] = ("iPhone 11", "A13 Bionic"),
        ["iPhone11,8"] = ("iPhone XR", "A12 Bionic"),
        ["iPhone11,6"] = ("iPhone XS Max", "A12 Bionic"),
        ["iPhone11,4"] = ("iPhone XS Max", "A12 Bionic"),
        ["iPhone11,2"] = ("iPhone XS", "A12 Bionic"),
        ["iPhone10,6"] = ("iPhone X", "A11 Bionic"),
        ["iPhone10,3"] = ("iPhone X", "A11 Bionic"),
        ["iPhone10,5"] = ("iPhone 8 Plus", "A11 Bionic"),
        ["iPhone10,4"] = ("iPhone 8", "A11 Bionic"),
        ["iPhone10,2"] = ("iPhone 8 Plus", "A11 Bionic"),
        ["iPhone10,1"] = ("iPhone 8", "A11 Bionic"),
        ["iPhone9,4"] = ("iPhone 7 Plus", "A10 Fusion"),
        ["iPhone9,3"] = ("iPhone 7", "A10 Fusion"),
        ["iPhone9,2"] = ("iPhone 7 Plus", "A10 Fusion"),
        ["iPhone9,1"] = ("iPhone 7", "A10 Fusion"),
        // iPhone 6 – SE2（原有）
        ["iPhone8,4"] = ("iPhone SE (第 1 代)", "A9"),
        ["iPhone8,2"] = ("iPhone 6s Plus", "A9"),
        ["iPhone8,1"] = ("iPhone 6s", "A9"),
        ["iPhone7,2"] = ("iPhone 6", "A8"),
        ["iPhone7,1"] = ("iPhone 6 Plus", "A8"),
        // iPhone（初代 – 5s：老机型，此前缺失导致只显示 ProductType、CPU 为 “—”）
        ["iPhone6,1"] = ("iPhone 5s", "A7"),
        ["iPhone6,2"] = ("iPhone 5s", "A7"),
        ["iPhone5,1"] = ("iPhone 5", "A6"),
        ["iPhone5,2"] = ("iPhone 5", "A6"),
        ["iPhone5,3"] = ("iPhone 5c", "A6"),
        ["iPhone5,4"] = ("iPhone 5c", "A6"),
        ["iPhone4,1"] = ("iPhone 4s", "A5"),
        ["iPhone3,1"] = ("iPhone 4", "A4"),
        ["iPhone3,2"] = ("iPhone 4 (Rev.A)", "A4"),
        ["iPhone3,3"] = ("iPhone 4 (CDMA)", "A4"),
        ["iPhone2,1"] = ("iPhone 3GS", "Samsung S5L8920"),
        ["iPhone1,2"] = ("iPhone 3G", "Samsung S5L8900"),
        ["iPhone1,1"] = ("iPhone (初代)", "Samsung S5L8900"),
        // iPhone 15 / 15 Plus / 15 Pro / 15 Pro Max（此前整段缺失，导致显示为编号）
        ["iPhone15,4"] = ("iPhone 15", "A16 Bionic"),
        ["iPhone15,5"] = ("iPhone 15 Plus", "A16 Bionic"),
        ["iPhone16,1"] = ("iPhone 15 Pro", "A17 Pro"),
        ["iPhone16,2"] = ("iPhone 15 Pro Max", "A17 Pro"),
        // iPhone 16 / 16e（此前错标为 “17 系列”）
        ["iPhone17,1"] = ("iPhone 16 Pro", "A18 Pro"),
        ["iPhone17,2"] = ("iPhone 16 Pro Max", "A18 Pro"),
        ["iPhone17,3"] = ("iPhone 16", "A18"),
        ["iPhone17,4"] = ("iPhone 16 Plus", "A18"),
        ["iPhone17,5"] = ("iPhone 16e", "A18"),
        // iPhone 17 系列（2025）
        ["iPhone18,1"] = ("iPhone 17 Pro", "A19 Pro"),
        ["iPhone18,2"] = ("iPhone 17 Pro Max", "A19 Pro"),
        ["iPhone18,3"] = ("iPhone 17", "A19"),
        ["iPhone18,4"] = ("iPhone Air", "A19 Pro"),
        ["iPhone18,5"] = ("iPhone 17e", "A19"),
        // iPhone 18 系列（2026）
        ["iPhone19,2"] = ("iPhone 18 Pro", "A20 Pro"),
        ["iPhone19,3"] = ("iPhone 18 Pro Max", "A20 Pro"),
        ["iPhone19,7"] = ("iPhone 18 Pro Max", "A20 Pro"),
        // iPhone Duo（2026，首款折叠）
        ["iPhone19,4"] = ("iPhone Duo", "A20 Pro"),
        // iPad
        // —— iPad 数字系列 ——
        ["iPad1,1"] = ("iPad", "A4"),
        ["iPad2,1"] = ("iPad 2", "A5"),
        ["iPad2,2"] = ("iPad 2", "A5"),
        ["iPad2,3"] = ("iPad 2", "A5"),
        ["iPad2,4"] = ("iPad 2", "A5"),
        ["iPad3,1"] = ("iPad (第 3 代)", "A5X"),
        ["iPad3,2"] = ("iPad (第 3 代)", "A5X"),
        ["iPad3,3"] = ("iPad (第 3 代)", "A5X"),
        ["iPad3,4"] = ("iPad (第 4 代)", "A6X"),
        ["iPad3,5"] = ("iPad (第 4 代)", "A6X"),
        ["iPad3,6"] = ("iPad (第 4 代)", "A6X"),
        ["iPad6,11"] = ("iPad (第 5 代)", "A9"),
        ["iPad6,12"] = ("iPad (第 5 代)", "A9"),
        ["iPad7,5"] = ("iPad (第 6 代)", "A10"),
        ["iPad7,6"] = ("iPad (第 6 代)", "A10"),
        ["iPad7,11"] = ("iPad (第 7 代)", "A10"),
        ["iPad7,12"] = ("iPad (第 7 代)", "A10"),
        ["iPad11,6"] = ("iPad (第 8 代)", "A12 Bionic"),
        ["iPad11,7"] = ("iPad (第 8 代)", "A12 Bionic"),
        ["iPad12,1"] = ("iPad (第 9 代)", "A13 Bionic"),
        ["iPad12,2"] = ("iPad (第 9 代)", "A13 Bionic"),
        ["iPad13,18"] = ("iPad (第 10 代)", "A14 Bionic"),
        ["iPad13,19"] = ("iPad (第 10 代)", "A14 Bionic"),
        ["iPad15,7"] = ("iPad (A16)", "A16"),
        ["iPad15,8"] = ("iPad (A16)", "A16"),
        // —— iPad mini ——
        ["iPad2,5"] = ("iPad mini", "A5"),
        ["iPad2,6"] = ("iPad mini", "A5"),
        ["iPad2,7"] = ("iPad mini", "A5"),
        ["iPad4,4"] = ("iPad mini 2", "A7"),
        ["iPad4,5"] = ("iPad mini 2", "A7"),
        ["iPad4,6"] = ("iPad mini 2", "A7"),
        ["iPad4,7"] = ("iPad mini 3", "A7"),
        ["iPad4,8"] = ("iPad mini 3", "A7"),
        ["iPad4,9"] = ("iPad mini 3", "A7"),
        ["iPad5,1"] = ("iPad mini 4", "A8"),
        ["iPad5,2"] = ("iPad mini 4", "A8"),
        ["iPad11,1"] = ("iPad mini (第 5 代)", "A12 Bionic"),
        ["iPad11,2"] = ("iPad mini (第 5 代)", "A12 Bionic"),
        ["iPad14,1"] = ("iPad mini (第 6 代)", "A15 Bionic"),
        ["iPad14,2"] = ("iPad mini (第 6 代)", "A15 Bionic"),
        ["iPad16,1"] = ("iPad mini (A17 Pro)", "A17 Pro"),
        ["iPad16,2"] = ("iPad mini (A17 Pro)", "A17 Pro"),
        ["iPad19,1"] = ("iPad mini (A20 Pro)", "A20 Pro"),
        ["iPad19,2"] = ("iPad mini (A20 Pro)", "A20 Pro"),
        // —— iPad Air ——
        ["iPad4,1"] = ("iPad Air", "A7"),
        ["iPad4,2"] = ("iPad Air", "A7"),
        ["iPad4,3"] = ("iPad Air", "A7"),
        ["iPad5,3"] = ("iPad Air 2", "A8X"),
        ["iPad5,4"] = ("iPad Air 2", "A8X"),
        ["iPad11,3"] = ("iPad Air (第 3 代)", "A12 Bionic"),
        ["iPad11,4"] = ("iPad Air (第 3 代)", "A12 Bionic"),
        ["iPad13,1"] = ("iPad Air (第 4 代)", "A14 Bionic"),
        ["iPad13,2"] = ("iPad Air (第 4 代)", "A14 Bionic"),
        ["iPad13,16"] = ("iPad Air (第 5 代)", "M1"),
        ["iPad13,17"] = ("iPad Air (第 5 代)", "M1"),
        ["iPad14,8"] = ("iPad Air 11 英寸 (M2)", "M2"),
        ["iPad14,9"] = ("iPad Air 11 英寸 (M2)", "M2"),
        ["iPad14,10"] = ("iPad Air 13 英寸 (M2)", "M2"),
        ["iPad14,11"] = ("iPad Air 13 英寸 (M2)", "M2"),
        ["iPad15,3"] = ("iPad Air 11 英寸 (M3)", "M3"),
        ["iPad15,4"] = ("iPad Air 11 英寸 (M3)", "M3"),
        ["iPad15,5"] = ("iPad Air 13 英寸 (M3)", "M3"),
        ["iPad15,6"] = ("iPad Air 13 英寸 (M3)", "M3"),
        ["iPad16,8"] = ("iPad Air 11 英寸 (M4)", "M4"),
        ["iPad16,9"] = ("iPad Air 11 英寸 (M4)", "M4"),
        ["iPad16,10"] = ("iPad Air 13 英寸 (M4)", "M4"),
        ["iPad16,11"] = ("iPad Air 13 英寸 (M4)", "M4"),
        // —— iPad Pro ——
        ["iPad6,3"] = ("iPad Pro 9.7 英寸", "A9X"),
        ["iPad6,4"] = ("iPad Pro 9.7 英寸", "A9X"),
        ["iPad6,7"] = ("iPad Pro 12.9 英寸 (第 1 代)", "A9X"),
        ["iPad6,8"] = ("iPad Pro 12.9 英寸 (第 1 代)", "A9X"),
        ["iPad7,1"] = ("iPad Pro 12.9 英寸 (第 2 代)", "A10X"),
        ["iPad7,2"] = ("iPad Pro 12.9 英寸 (第 2 代)", "A10X"),
        ["iPad7,3"] = ("iPad Pro 10.5 英寸", "A10X"),
        ["iPad7,4"] = ("iPad Pro 10.5 英寸", "A10X"),
        ["iPad8,1"] = ("iPad Pro 11 英寸 (第 1 代)", "A12X Bionic"),
        ["iPad8,2"] = ("iPad Pro 11 英寸 (第 1 代)", "A12X Bionic"),
        ["iPad8,3"] = ("iPad Pro 11 英寸 (第 1 代)", "A12X Bionic"),
        ["iPad8,4"] = ("iPad Pro 11 英寸 (第 1 代)", "A12X Bionic"),
        ["iPad8,5"] = ("iPad Pro 12.9 英寸 (第 3 代)", "A12X Bionic"),
        ["iPad8,6"] = ("iPad Pro 12.9 英寸 (第 3 代)", "A12X Bionic"),
        ["iPad8,7"] = ("iPad Pro 12.9 英寸 (第 3 代)", "A12X Bionic"),
        ["iPad8,8"] = ("iPad Pro 12.9 英寸 (第 3 代)", "A12X Bionic"),
        ["iPad8,9"] = ("iPad Pro 11 英寸 (第 2 代)", "A12Z Bionic"),
        ["iPad8,10"] = ("iPad Pro 11 英寸 (第 2 代)", "A12Z Bionic"),
        ["iPad8,11"] = ("iPad Pro 12.9 英寸 (第 4 代)", "A12Z Bionic"),
        ["iPad8,12"] = ("iPad Pro 12.9 英寸 (第 4 代)", "A12Z Bionic"),
        ["iPad13,4"] = ("iPad Pro 11 英寸 (第 3 代)", "M1"),
        ["iPad13,5"] = ("iPad Pro 11 英寸 (第 3 代)", "M1"),
        ["iPad13,6"] = ("iPad Pro 11 英寸 (第 3 代)", "M1"),
        ["iPad13,7"] = ("iPad Pro 11 英寸 (第 3 代)", "M1"),
        ["iPad13,8"] = ("iPad Pro 12.9 英寸 (第 5 代)", "M1"),
        ["iPad13,9"] = ("iPad Pro 12.9 英寸 (第 5 代)", "M1"),
        ["iPad13,10"] = ("iPad Pro 12.9 英寸 (第 5 代)", "M1"),
        ["iPad13,11"] = ("iPad Pro 12.9 英寸 (第 5 代)", "M1"),
        ["iPad14,3"] = ("iPad Pro 11 英寸 (第 4 代)", "M2"),
        ["iPad14,4"] = ("iPad Pro 11 英寸 (第 4 代)", "M2"),
        ["iPad14,5"] = ("iPad Pro 12.9 英寸 (第 6 代)", "M2"),
        ["iPad14,6"] = ("iPad Pro 12.9 英寸 (第 6 代)", "M2"),
        ["iPad16,3"] = ("iPad Pro 11 英寸 (M4)", "M4"),
        ["iPad16,4"] = ("iPad Pro 11 英寸 (M4)", "M4"),
        ["iPad16,5"] = ("iPad Pro 13 英寸 (M4)", "M4"),
        ["iPad16,6"] = ("iPad Pro 13 英寸 (M4)", "M4"),
        ["iPad17,1"] = ("iPad Pro 11 英寸 (M5)", "M5"),
        ["iPad17,2"] = ("iPad Pro 11 英寸 (M5)", "M5"),
        ["iPad17,3"] = ("iPad Pro 13 英寸 (M5)", "M5"),
        ["iPad17,4"] = ("iPad Pro 13 英寸 (M5)", "M5"),

        // iPod touch
        ["iPod1,1"] = ("iPod touch (第 1 代)", "Samsung S5L8900"),
        ["iPod2,1"] = ("iPod touch (第 2 代)", "Samsung S5L8720"),
        ["iPod3,1"] = ("iPod touch (第 3 代)", "Samsung S5L8922"),
        ["iPod9,1"] = ("iPod touch (第 7 代)", "A10 Fusion"),
        ["iPod7,1"] = ("iPod touch (第 6 代)", "A8"),
        ["iPod5,1"] = ("iPod touch (第 5 代)", "A5"),
        ["iPod4,1"] = ("iPod touch (第 4 代)", "A4"),
    };

    // 服务器下发的覆盖项（运行时合并，优先级高于内置 Map）
    private static readonly Dictionary<string, (string Name, string Cpu)> _overrides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>把服务器下发的机型名映射合并进来（覆盖 / 新增）。</summary>
    public static void MergeModels(IReadOnlyDictionary<string, (string Name, string Cpu)> items)
    {
        if (items == null) return;
        foreach (var kv in items)
            _overrides[kv.Key] = kv.Value;
    }

    /// <summary>全部机型（ProductType → 市场名），供固件浏览页的型号下拉使用。</summary>
    public static IReadOnlyList<(string ProductType, string Name)> All()
    {
        var list = new List<(string ProductType, string Name)>();
        foreach (var kv in Map) list.Add((kv.Key, kv.Value.Name));
        foreach (var kv in _overrides)
            if (!Map.ContainsKey(kv.Key)) list.Add((kv.Key, kv.Value.Name));
        return list;
    }

    public static (string Name, string Cpu) Resolve(string? productType)
    {
        if (!string.IsNullOrEmpty(productType))
        {
            if (_overrides.TryGetValue(productType, out var v)) return v;
            if (Map.TryGetValue(productType, out v)) return v;
        }
        return (productType ?? "未知设备", "—");
    }

    /// <summary>
    /// 市场名反查 ProductType（分享图按机型取渲染图用）。
    ///
    /// 有些记录只有「iPad Pro 11 英寸 (第 4 代)」这样的名字、没有 ProductType
    /// （早期上传的云验机报告就是这样），而 appledb 的图必须用 ProductType 才取得到。
    /// 全表反向查一遍，名字相同取字典序最小的那个（同代 WiFi/蜂窝共用一张图）。
    /// 名字里带容量 / 颜色后缀也能命中：先精确匹配，再退到「以名字开头」。
    /// </summary>
    public static string? ResolveProductType(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string want = name.Trim();
        if (want.Length == 0) return null;

        string? exact = null, prefix = null;
        int prefixLen = -1;

        void Consider(string productType, string modelName)
        {
            if (modelName.Length == 0) return;
            if (modelName.Equals(want, StringComparison.OrdinalIgnoreCase))
            {
                if (exact == null || string.CompareOrdinal(productType, exact) < 0) exact = productType;
                return;
            }
            if (modelName.StartsWith(want, StringComparison.OrdinalIgnoreCase) ||
                want.StartsWith(modelName, StringComparison.OrdinalIgnoreCase))
            {
                // 越长的名字越贴近（避免「iPad」这一个词把整张表都命中）
                if (modelName.Length > prefixLen)
                {
                    prefixLen = modelName.Length;
                    prefix = productType;
                }
            }
        }

        foreach (var kv in Map) Consider(kv.Key, kv.Value.Name);
        foreach (var kv in _overrides) Consider(kv.Key, kv.Value.Name);

        return exact ?? prefix;
    }

    /// <summary>
    /// 是否 32 位设备（iPhone 4s / 5 / 5c / 5s，即 iPhone1,1 ~ iPhone6,2 这一代）。
    ///
    /// 用途：这代机器的序列号能直接反查保修与激活状态，属于可被滥用的信息。
    /// 好友主页的设备卡片对它们不展示序列号（其它机型照常显示掩码）。
    /// </summary>
    public static bool Is32BitDevice(string? productType)
    {
        if (string.IsNullOrWhiteSpace(productType)) return false;
        var text = productType.Trim();

        if (text.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            var body = text.Substring("iPhone".Length);
            var parts = body.Split(',');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], out int major) &&
                int.TryParse(parts[1], out int minor))
            {
                // iPhone6,1 / iPhone6,2 就是 iPhone 5s，是最后一款 32 位 iPhone
                return major < 6 || (major == 6 && minor <= 2);
            }
            return false;
        }

        // iPad：iPad1,1 ~ iPad4,x 全部是 32 位（iPad 4 是最后一款 32 位 iPad）
        if (text.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            var body = text.Substring("iPad".Length);
            var parts = body.Split(',');
            if (parts.Length == 2 && int.TryParse(parts[0], out int major)) return major <= 4;
        }
        return false;
    }

    /// <summary>
    /// 芯片低于 A7 的真正 32 位设备（按机型编号精确判定）：
    ///   iPhone1,1 ~ iPhone5,4（到 iPhone 5c 为止，iPhone6,x = 5s 是 A7，不含）
    ///   iPad1,1 ~ iPad3,6（iPad 4 是 iPad3,4~3,6；iPad4,x = Air / mini 2 是 A7，不含）
    ///   iPod1,1 ~ iPod5,1（iPod touch 5 是 A5；iPod7,1 = touch 6 是 A8，不含）
    /// 与 <see cref="Is32BitDevice"/> 不同：后者把 5s / iPad Air 也算进去（为序列号脱敏用）。
    /// </summary>
    public static bool IsLegacy32Bit(string? productType)
    {
        if (string.IsNullOrWhiteSpace(productType)) return false;
        var text = productType.Trim();
        int comma = text.IndexOf(',');
        if (comma <= 0 || comma >= text.Length - 1) return false;

        string head = text[..comma].Trim();
        if (!int.TryParse(text[(comma + 1)..].Trim(), out _)) return false;

        if (head.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(head["iPhone".Length..], out int im))
            return im >= 1 && im <= 5;

        if (head.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(head["iPad".Length..], out int ip))
            return ip >= 1 && ip <= 3;

        if (head.StartsWith("iPod", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(head["iPod".Length..], out int io))
            return io >= 1 && io <= 5;

        return false;
    }
}
