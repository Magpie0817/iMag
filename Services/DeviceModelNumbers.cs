using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// ProductType（如 iPhone14,6）→ A 开头型号（如 A2785）映射。
/// 同一内部标识有多个地区变体：US=美国（无 SIM 卡槽 eSIM 版）、CN=中国大陆/港澳、
/// Other=其他国家和地区（全球版）。Resolve 按 lockdown 解析出的地区码优先匹配：
/// CH→CN，LL→US，其余→Other；无匹配时回退 Other，再回退第一项。
/// </summary>
public static class DeviceModelNumbers
{
    private sealed class V
    {
        public string ANumber { get; }
        public string Tag { get; }
        public V(string aNumber, string tag) { ANumber = aNumber; Tag = tag; }
    }

    private static readonly Dictionary<string, V[]> Map = new()
    {
        // ---- iPhone ----
        // 早期机型（此前整段缺失 → 5/5c/5s/4/4s 的「监管型号」一直显示「—」）
        ["iPhone1,1"] = new[] { new V("A1203", "Other") },                                          // 2G
        ["iPhone1,2"] = new[] { new V("A1241", "Other") },                                          // 3G
        ["iPhone2,1"] = new[] { new V("A1303", "Other") },                                          // 3GS
        ["iPhone3,1"] = new[] { new V("A1332", "Other") },                                          // 4 (GSM)
        ["iPhone3,2"] = new[] { new V("A1332", "Other") },                                          // 4 (2012 修订)
        ["iPhone3,3"] = new[] { new V("A1349", "US") },                                             // 4 (CDMA)
        ["iPhone4,1"] = new[] { new V("A1387", "Other"), new V("A1431", "CN") },                    // 4s
        ["iPhone5,1"] = new[] { new V("A1428", "US"), new V("A1429", "Other") },                    // 5 (GSM)
        ["iPhone5,2"] = new[] { new V("A1429", "Other"), new V("A1442", "CN") },                    // 5 (Global)
        ["iPhone5,3"] = new[] { new V("A1456", "US"), new V("A1507", "Other"), new V("A1529", "CN") }, // 5c
        ["iPhone5,4"] = new[] { new V("A1507", "Other"), new V("A1529", "CN") },                    // 5c (CDMA)
        ["iPhone6,1"] = new[] { new V("A1533", "US"), new V("A1453", "Other"), new V("A1528", "CN") }, // 5s
        ["iPhone6,2"] = new[] { new V("A1457", "Other"), new V("A1528", "CN"), new V("A1530", "CN") }, // 5s (Global)
        ["iPhone7,1"] = new[] { new V("A1522", "Other"), new V("A1593", "CN") },                    // 6 Plus
        ["iPhone7,2"] = new[] { new V("A1549", "Other"), new V("A1586", "CN") },                    // 6
        ["iPhone8,1"] = new[] { new V("A1633", "US"),  new V("A1700", "CN"), new V("A1688", "Other") }, // 6s
        ["iPhone8,2"] = new[] { new V("A1634", "US"),  new V("A1699", "CN"), new V("A1687", "Other") }, // 6s Plus
        ["iPhone8,4"] = new[] { new V("A1662", "US"),  new V("A1723", "CN"), new V("A1662", "Other") }, // SE 1
        ["iPhone9,1"] = new[] { new V("A1660", "CN") },                                             // 7
        ["iPhone9,2"] = new[] { new V("A1661", "CN") },                                             // 7 Plus
        ["iPhone9,3"] = new[] { new V("A1778", "Other") },                                          // 7 (GSM)
        ["iPhone9,4"] = new[] { new V("A1784", "Other") },                                          // 7 Plus (GSM)
        ["iPhone10,1"] = new[] { new V("A1863", "CN") },                                            // 8
        ["iPhone10,2"] = new[] { new V("A1864", "CN") },                                            // 8 Plus
        ["iPhone10,3"] = new[] { new V("A1865", "CN") },                                            // X
        ["iPhone10,4"] = new[] { new V("A1905", "Other") },                                         // 8 (GSM)
        ["iPhone10,5"] = new[] { new V("A1897", "Other") },                                         // 8 Plus (GSM)
        ["iPhone10,6"] = new[] { new V("A1901", "Other") },                                         // X (GSM)
        ["iPhone11,2"] = new[] { new V("A1920", "US"), new V("A2098", "Other") },                   // XS
        ["iPhone11,4"] = new[] { new V("A1921", "US"), new V("A2101", "Other") },                   // XS Max
        ["iPhone11,6"] = new[] { new V("A2104", "CN") },                                            // XS Max (CN)
        ["iPhone11,8"] = new[] { new V("A1984", "US"), new V("A2108", "CN"), new V("A2105", "Other") }, // XR
        ["iPhone12,1"] = new[] { new V("A2111", "US"), new V("A2223", "CN"), new V("A2221", "Other") }, // 11
        ["iPhone12,3"] = new[] { new V("A2160", "US"), new V("A2217", "CN"), new V("A2215", "Other") }, // 11 Pro
        ["iPhone12,5"] = new[] { new V("A2161", "US"), new V("A2220", "CN"), new V("A2218", "Other") }, // 11 Pro Max
        ["iPhone12,8"] = new[] { new V("A2275", "US"), new V("A2298", "CN"), new V("A2296", "Other") }, // SE 2
        ["iPhone13,1"] = new[] { new V("A2176", "US"), new V("A2400", "CN"), new V("A2398", "Other") }, // 12 mini
        ["iPhone13,2"] = new[] { new V("A2172", "US"), new V("A2404", "CN"), new V("A2402", "Other") }, // 12
        ["iPhone13,3"] = new[] { new V("A2341", "US"), new V("A2408", "CN"), new V("A2406", "Other") }, // 12 Pro
        ["iPhone13,4"] = new[] { new V("A2342", "US"), new V("A2412", "CN"), new V("A2410", "Other") }, // 12 Pro Max
        ["iPhone14,2"] = new[] { new V("A2636", "US"), new V("A2640", "CN"), new V("A2639", "Other") }, // 13 Pro
        ["iPhone14,3"] = new[] { new V("A2641", "US"), new V("A2644", "CN"), new V("A2643", "Other") }, // 13 Pro Max
        ["iPhone14,4"] = new[] { new V("A2481", "US"), new V("A2630", "CN"), new V("A2628", "Other") }, // 13 mini
        ["iPhone14,5"] = new[] { new V("A2482", "US"), new V("A2634", "CN"), new V("A2633", "Other") }, // 13
        ["iPhone14,6"] = new[] { new V("A2595", "US"), new V("A2782", "CN"), new V("A2785", "Other") }, // SE 3
        ["iPhone14,7"] = new[] { new V("A2649", "US"), new V("A2884", "CN"), new V("A2882", "Other") }, // 14
        ["iPhone14,8"] = new[] { new V("A2632", "US"), new V("A2888", "CN"), new V("A2886", "Other") }, // 14 Plus
        ["iPhone15,2"] = new[] { new V("A2650", "US"), new V("A2892", "CN"), new V("A2890", "Other") }, // 14 Pro
        ["iPhone15,3"] = new[] { new V("A2651", "US"), new V("A2896", "CN"), new V("A2894", "Other") }, // 14 Pro Max
        ["iPhone15,4"] = new[] { new V("A2846", "US"), new V("A3092", "CN"), new V("A3090", "Other") }, // 15
        ["iPhone15,5"] = new[] { new V("A2847", "US"), new V("A3096", "CN"), new V("A3094", "Other") }, // 15 Plus
        ["iPhone16,1"] = new[] { new V("A2848", "US"), new V("A3104", "CN"), new V("A3102", "Other") }, // 15 Pro
        ["iPhone16,2"] = new[] { new V("A2849", "US"), new V("A3108", "CN"), new V("A3106", "Other") }, // 15 Pro Max
        ["iPhone17,1"] = new[] { new V("A3083", "US"), new V("A3294", "CN"), new V("A3293", "Other") }, // 16 Pro
        ["iPhone17,2"] = new[] { new V("A3084", "US"), new V("A3297", "CN"), new V("A3296", "Other") }, // 16 Pro Max
        ["iPhone17,3"] = new[] { new V("A3081", "US"), new V("A3288", "CN"), new V("A3287", "Other") }, // 16
        ["iPhone17,4"] = new[] { new V("A3082", "US"), new V("A3291", "CN"), new V("A3290", "Other") }, // 16 Plus
        ["iPhone17,5"] = new[] { new V("A3212", "US"), new V("A3410", "CN"), new V("A3409", "Other") }, // 16e
        ["iPhone18,1"] = new[] { new V("A3256", "US"), new V("A3524", "CN"), new V("A3523", "Other") }, // 17 Pro
        ["iPhone18,2"] = new[] { new V("A3257", "US"), new V("A3527", "CN"), new V("A3526", "Other") }, // 17 Pro Max
        ["iPhone18,3"] = new[] { new V("A3258", "US"), new V("A3521", "CN"), new V("A3520", "Other") }, // 17
        ["iPhone18,4"] = new[] { new V("A3260", "US"), new V("A3518", "CN"), new V("A3517", "Other") }, // Air
        ["iPhone18,5"] = new[] { new V("A3575", "US"), new V("A3635", "CN"), new V("A3634", "Other") }, // 17e

        // ---- iPad（主型号取 Wi-Fi 版，蜂窝版在详情中差异较小，仅列主变体） ----
        ["iPad7,1"] = new[] { new V("A1670", "Other") },   // Pro 12.9 2
        ["iPad7,2"] = new[] { new V("A1671", "Other") },
        ["iPad7,3"] = new[] { new V("A1701", "Other") },   // Pro 10.5
        ["iPad7,4"] = new[] { new V("A1709", "Other") },
        ["iPad7,5"] = new[] { new V("A1893", "Other") },   // iPad 6
        ["iPad7,6"] = new[] { new V("A1954", "Other") },
        ["iPad7,11"] = new[] { new V("A2197", "Other") },  // iPad 7
        ["iPad7,12"] = new[] { new V("A2200", "Other") },
        ["iPad8,1"] = new[] { new V("A1980", "Other") },   // Pro 11 1
        ["iPad8,2"] = new[] { new V("A1980", "Other") },
        ["iPad8,3"] = new[] { new V("A1934", "Other") },
        ["iPad8,4"] = new[] { new V("A1979", "Other") },
        ["iPad8,5"] = new[] { new V("A1876", "Other") },   // Pro 12.9 3
        ["iPad8,6"] = new[] { new V("A2014", "Other") },
        ["iPad8,7"] = new[] { new V("A1895", "Other") },
        ["iPad8,8"] = new[] { new V("A1983", "Other") },
        ["iPad8,9"] = new[] { new V("A2228", "Other") },   // Pro 11 2
        ["iPad8,10"] = new[] { new V("A2068", "Other") },
        ["iPad8,11"] = new[] { new V("A2229", "Other") },  // Pro 12.9 4
        ["iPad8,12"] = new[] { new V("A2069", "Other") },
        ["iPad11,1"] = new[] { new V("A2133", "Other") },  // mini 5
        ["iPad11,2"] = new[] { new V("A2124", "Other") },
        ["iPad11,3"] = new[] { new V("A2152", "Other") },  // Air 3
        ["iPad11,4"] = new[] { new V("A2123", "Other") },
        ["iPad12,1"] = new[] { new V("A2602", "Other") },  // iPad 9
        ["iPad12,2"] = new[] { new V("A2603", "Other") },
        ["iPad13,1"] = new[] { new V("A2316", "Other") },  // Air 4
        ["iPad13,2"] = new[] { new V("A2324", "Other") },
        ["iPad13,4"] = new[] { new V("A2377", "Other") },  // Pro 11 3 (M1)
        ["iPad13,5"] = new[] { new V("A2459", "Other") },
        ["iPad13,6"] = new[] { new V("A2301", "Other") },
        ["iPad13,7"] = new[] { new V("A2460", "Other") },
        ["iPad13,8"] = new[] { new V("A2378", "Other") },  // Pro 12.9 5 (M1)
        ["iPad13,9"] = new[] { new V("A2461", "Other") },
        ["iPad13,10"] = new[] { new V("A2379", "Other") },
        ["iPad13,11"] = new[] { new V("A2462", "Other") },
        ["iPad13,16"] = new[] { new V("A2588", "Other") }, // Air 5 (M1)
        ["iPad13,17"] = new[] { new V("A2591", "Other") },
        ["iPad13,18"] = new[] { new V("A2696", "Other") }, // iPad 10
        ["iPad13,19"] = new[] { new V("A2757", "Other") },
        ["iPad14,1"] = new[] { new V("A2567", "Other") },  // mini 6
        ["iPad14,2"] = new[] { new V("A2568", "Other") },
        ["iPad14,3"] = new[] { new V("A2759", "Other") },  // Pro 11 4 (M2)
        ["iPad14,4"] = new[] { new V("A2761", "Other") },
        ["iPad14,5"] = new[] { new V("A2764", "Other") },  // Pro 12.9 6 (M2)
        ["iPad14,6"] = new[] { new V("A2766", "Other") },
        ["iPad15,3"] = new[] { new V("A2903", "Other") },  // Air 11 (M2)
        ["iPad15,4"] = new[] { new V("A2904", "Other") },
        ["iPad15,5"] = new[] { new V("A2898", "Other") },  // Air 13 (M2)
        ["iPad15,6"] = new[] { new V("A2899", "Other") },
        ["iPad15,7"] = new[] { new V("A2903", "Other") },  // Air 11 (M3)
        ["iPad15,8"] = new[] { new V("A2904", "Other") },
        ["iPad16,1"] = new[] { new V("A2995", "Other") },  // mini 7 (A17 Pro)
        ["iPad16,2"] = new[] { new V("A2996", "Other") },
        ["iPad16,3"] = new[] { new V("A3006", "Other") },  // Pro 11 (M4)
        ["iPad16,4"] = new[] { new V("A3007", "Other") },
        ["iPad16,5"] = new[] { new V("A2926", "Other") },  // Pro 13 (M4)
        ["iPad16,6"] = new[] { new V("A2925", "Other") },
    };

    /// <summary>根据 ProductType 与地区码（CH/LL/JP…，可空）解析最佳 A 型号。</summary>
    public static string? Resolve(string? productType, string? regionCode)
    {
        if (string.IsNullOrEmpty(productType) || !Map.TryGetValue(productType, out var variants))
            return null;

        // 地区码 → 变体标签：CH(MO/HK)→CN；LL→US；其余→Other
        string wantTag = regionCode switch
        {
            "CH" or "MO" or "HK" => "CN",
            "LL" => "US",
            _ => "Other",
        };

        foreach (var v in variants)
            if (v.Tag == wantTag) return v.ANumber;
        // 回退：先找 Other，再取第一项
        foreach (var v in variants)
            if (v.Tag == "Other") return v.ANumber;
        return variants[0].ANumber;
    }
}
