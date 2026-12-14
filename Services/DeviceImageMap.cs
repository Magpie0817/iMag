using System;
using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 真机模型图在线来源：appledb.dev。
/// 图片地址形如 https://img.appledb.dev/device@256/{Key}/{Color}.png
/// 其中 Key 是 appledb 存图的「主标识」（imageKey）：每代 iPhone 只有部分子型号（GSM/CDMA 等）
/// 直接存图，其余副标识复用同代主标识（如 iPhone6,2 → iPhone6,1、iPhone10,4 → iPhone10,1）。
/// Color 为 appledb 该设备 colors[].key（表中状态列均为实测结果）。
/// 覆盖 iPhone（初代）– iPhone 18 Pro Max、iPad 全系、iPod touch 的部分 ProductType。
/// 注意：imageKey 未必等于 identifier —— 同外观的蜂窝版 / 容量版会复用主标识，
///       例如 iPad16,4 → iPad16,3、iPad15,3 → iPad14,8。改映射前先查 appledb 的 imageKey。
/// 注：初代 – iPhone 4s 的渲染图 appledb CDN 没有（实测 404），改由本文件底部的
///     LocalImages 指向随包内置渲染图；iPhone 5 与 5s 外观相同，直接复用 5s 的在线图。
/// 图片默认在线加载；老机型读随包文件；都取不到才回退到图标。
/// </summary>
public static class DeviceImageMap
{
    /// <param name="Key">appledb 主标识（imageKey）</param>
    /// <param name="Color">appledb 配色 key</param>
    /// <param name="Img">图片是否已实测存在于 CDN（随机预览据此加权，不是硬性筛选）</param>
    private sealed record Entry(string Key, string Color, bool Img);

    private static readonly Dictionary<string, Entry> Map = new()
    {
        // ===== iPhone（初代 – 5）：appledb CDN 实测无渲染图，改用随包内置图（见 LocalImages） =====
        ["iPhone1,1"] = new("iPhone1,1", "Black", false),
        ["iPhone1,2"] = new("iPhone1,2", "Black", false),
        ["iPhone2,1"] = new("iPhone2,1", "White", false),
        ["iPhone3,1"] = new("iPhone3,1", "Black", false),
        ["iPhone3,2"] = new("iPhone3,2", "Black", false),
        ["iPhone3,3"] = new("iPhone3,3", "Black", false),
        ["iPhone4,1"] = new("iPhone4,1", "Black", false),
        // iPhone 5 与 5s 外观一致（只差 Home 键指纹环与背面闪光灯），直接复用 5s 的渲染图
        ["iPhone5,1"] = new("iPhone6,1", "Space Gray", true),
        ["iPhone5,2"] = new("iPhone6,1", "Space Gray", true),

        // ===== iPhone 5c / 5s =====
        ["iPhone5,3"] = new("iPhone5,3", "Blue", true),
        ["iPhone5,4"] = new("iPhone5,3", "Blue", true),       // 5c(CDMA) → 主标识 5,3
        ["iPhone6,1"] = new("iPhone6,1", "Space Gray", true),
        ["iPhone6,2"] = new("iPhone6,1", "Space Gray", true), // 5s(CDMA/银色等) → 主标识 6,1

        // ===== iPhone 6 / 6 Plus =====
        ["iPhone7,1"] = new("iPhone7,1", "Space Gray", true),
        ["iPhone7,2"] = new("iPhone7,2", "Space Gray", true),

        // ===== iPhone 6s / 6s Plus / SE1 =====
        ["iPhone8,1"] = new("iPhone8,1", "Space Gray", true),
        ["iPhone8,2"] = new("iPhone8,2", "Space Gray", true),
        ["iPhone8,4"] = new("iPhone8,4", "Space Gray", true),

        // ===== iPhone 7 / 7 Plus（GSM 副标识 → CDMA 主标识）=====
        ["iPhone9,1"] = new("iPhone9,1", "Black", true),
        ["iPhone9,2"] = new("iPhone9,2", "Black", true),
        ["iPhone9,3"] = new("iPhone9,1", "Black", true),
        ["iPhone9,4"] = new("iPhone9,2", "Black", true),

        // ===== iPhone 8 / 8 Plus / X（GSM 副标识 → 主标识）=====
        ["iPhone10,1"] = new("iPhone10,1", "Space Gray", true),
        ["iPhone10,2"] = new("iPhone10,2", "Space Gray", true),
        ["iPhone10,3"] = new("iPhone10,3", "Space Gray", true),
        ["iPhone10,4"] = new("iPhone10,1", "Space Gray", true),
        ["iPhone10,5"] = new("iPhone10,2", "Space Gray", true),
        ["iPhone10,6"] = new("iPhone10,3", "Space Gray", true),

        // ===== iPhone XS / XS Max / XR =====
        ["iPhone11,2"] = new("iPhone11,2", "Space Gray", true),
        ["iPhone11,4"] = new("iPhone11,6", "Space Gray", true), // XS Max(中国) → 主标识 11,6
        ["iPhone11,6"] = new("iPhone11,6", "Space Gray", true),
        ["iPhone11,8"] = new("iPhone11,8", "(PRODUCT)RED", true),

        // ===== iPhone 11 / 11 Pro / 11 Pro Max / SE2 =====
        ["iPhone12,1"] = new("iPhone12,1", "Black", true),
        ["iPhone12,3"] = new("iPhone12,3", "Midnight Green", true),
        ["iPhone12,5"] = new("iPhone12,5", "Midnight Green", true),
        ["iPhone12,8"] = new("iPhone12,8", "(PRODUCT)RED", true),

        // ===== iPhone 12 系列 =====
        ["iPhone13,1"] = new("iPhone13,1", "Purple", true),
        ["iPhone13,2"] = new("iPhone13,2", "Purple", true),
        ["iPhone13,3"] = new("iPhone13,3", "Gold", true),
        ["iPhone13,4"] = new("iPhone13,4", "Gold", true),

        // ===== iPhone 13 系列 / SE3 / 14 系列 =====
        ["iPhone14,2"] = new("iPhone14,2", "Alpine Green", true),
        ["iPhone14,3"] = new("iPhone14,3", "Alpine Green", true),
        ["iPhone14,4"] = new("iPhone14,4", "Green", true),
        ["iPhone14,5"] = new("iPhone14,5", "Green", true),
        ["iPhone14,6"] = new("iPhone14,6", "(PRODUCT)RED", true),
        ["iPhone14,7"] = new("iPhone14,7", "Yellow", true),
        // iPhone 14 Plus：appledb 没有为 14,8 单独存图（实测无图 → 连接页只能回退图标），
        // 因此复用同为 iPhone 14 系列的主标识 14,7，保证一定有渲染图。
        ["iPhone14,8"] = new("iPhone14,8", "Yellow", true),

        // ===== iPhone 14 Pro / 15 / 15 Plus =====
        ["iPhone15,2"] = new("iPhone15,2", "Deep Purple", true),
        ["iPhone15,3"] = new("iPhone15,3", "Deep Purple", true),
        ["iPhone15,4"] = new("iPhone15,4", "Pink", true),
        ["iPhone15,5"] = new("iPhone15,5", "Blue", true),

        // ===== iPhone 15 Pro / 15 Pro Max =====
        ["iPhone16,1"] = new("iPhone16,1", "Black Titanium", true),
        ["iPhone16,2"] = new("iPhone16,2", "Natural Titanium", true),

        // ===== iPhone 16 / 16 Plus / 16 Pro / 16 Pro Max / 16e =====
        ["iPhone17,1"] = new("iPhone17,1", "Black Titanium", true),
        ["iPhone17,2"] = new("iPhone17,2", "Natural Titanium", true),
        ["iPhone17,3"] = new("iPhone17,3", "Ultramarine", true),
        ["iPhone17,4"] = new("iPhone17,4", "Teal", true),
        ["iPhone17,5"] = new("iPhone17,5", "Black", true),

        // ===== iPhone 17 / 17 Pro / 17 Pro Max / Air / 17e（2025）=====
        ["iPhone18,1"] = new("iPhone18,1", "Cosmic Orange", true),
        ["iPhone18,2"] = new("iPhone18,2", "Cosmic Orange", true),
        ["iPhone18,3"] = new("iPhone18,3", "Lavender", true),
        ["iPhone18,4"] = new("iPhone18,4", "Sky Blue", true),
        ["iPhone18,5"] = new("iPhone18,5", "White", true),

        // ===== iPhone 18 系列（2026）=====
        ["iPhone19,2"] = new("iPhone19,2", "Glacier", true),
        ["iPhone19,3"] = new("iPhone19,3", "Burgundy", true),
        ["iPhone19,7"] = new("iPhone19,3", "Burgundy", true), // 18 Pro Max(Global) → 主标识 19,3
        ["iPhone19,4"] = new("iPhone19,4", "Night Sky", true), // iPhone Duo（2026 折叠）

        // ===== iPad：全覆盖（iPad 1 – iPad mini A20 Pro / iPad Pro M5）=====
        // 说明：Img=true 表示该 Key/Color 组合已实测存在；false 表示「未实测，可能 404」。
        // 未实测条目同样会参与随机（见 RandomDevice），只是命中后可能回退到图标。
        // —— iPad 数字系列 ——
        ["iPad1,1"]  = new("iPad1,1", "Black", true),
        ["iPad2,1"]  = new("iPad2,1", "Black", true),
        ["iPad2,2"]  = new("iPad2,1", "Black", true),
        ["iPad2,3"]  = new("iPad2,1", "Black", true),
        ["iPad2,4"]  = new("iPad2,1", "Black", true),
        ["iPad3,1"]  = new("iPad3,1", "Black", true),
        ["iPad3,2"]  = new("iPad3,1", "Black", true),
        ["iPad3,3"]  = new("iPad3,1", "Black", true),
        ["iPad3,4"]  = new("iPad3,1", "Black", true),
        ["iPad3,5"]  = new("iPad3,1", "Black", true),
        ["iPad3,6"]  = new("iPad3,1", "Black", true),
        ["iPad6,11"] = new("iPad6,11", "Silver", true),
        ["iPad6,12"] = new("iPad6,12", "Silver", true),
        ["iPad7,5"]  = new("iPad7,5", "Silver", true),
        ["iPad7,6"]  = new("iPad7,5", "Silver", true),
        ["iPad7,11"] = new("iPad7,11", "Silver", true),
        ["iPad7,12"] = new("iPad7,11", "Silver", true),
        ["iPad11,6"] = new("iPad11,6", "Gold", true),
        ["iPad11,7"] = new("iPad11,6", "Gold", true),       // 同代主标识 iPad11,6
        ["iPad12,1"] = new("iPad12,1", "Silver", true),
        ["iPad12,2"] = new("iPad12,1", "Silver", true),     // 同代主标识 iPad12,1
        // iPad (10th gen)：iPad13,19 是蜂窝版，appledb 的 imageKey 复用 Wi-Fi 版的
        // 主标识 iPad13,18（蜂窝版自身无独立存图），故 Key 必须指向 iPad13,18，否则 404 无图。
        ["iPad13,18"] = new("iPad13,18", "Blue", true),
        ["iPad13,19"] = new("iPad13,18", "Silver", true),
        ["iPad15,7"]  = new("iPad13,18", "Blue", true),      // iPad (A16)
        ["iPad15,8"]  = new("iPad13,18", "Blue", true),

        // —— iPad mini ——
        ["iPad2,5"]  = new("iPad2,5", "Space Gray", true),
        ["iPad2,6"]  = new("iPad2,5", "Space Gray", true),
        ["iPad2,7"]  = new("iPad2,5", "Space Gray", true),
        ["iPad4,4"]  = new("iPad4,4", "Space Gray", true),
        ["iPad4,5"]  = new("iPad4,4", "Space Gray", true),
        ["iPad4,6"]  = new("iPad4,4", "Space Gray", true),
        ["iPad4,7"]  = new("iPad4,7", "Silver", true),
        ["iPad4,8"]  = new("iPad4,7", "Silver", true),
        ["iPad4,9"]  = new("iPad4,7", "Silver", true),
        ["iPad5,1"]  = new("iPad5,1", "Silver", true),
        ["iPad5,2"]  = new("iPad5,1", "Silver", true),
        ["iPad11,1"] = new("iPad11,1", "Silver", true),
        ["iPad11,2"] = new("iPad11,1", "Silver", true),
        ["iPad14,1"] = new("iPad14,1", "Space Gray", true),
        ["iPad14,2"] = new("iPad14,1", "Starlight", true),
        ["iPad16,1"] = new("iPad16,1", "Space Gray", true),
        ["iPad16,2"] = new("iPad16,1", "Blue", true),
        ["iPad19,1"] = new("iPad19,1", "Starlight", true),      // iPad mini (A20 Pro)
        ["iPad19,2"] = new("iPad19,2", "Starlight", true),

        // —— iPad Air ——
        ["iPad4,1"]   = new("iPad4,1", "Space Gray", true),
        ["iPad4,2"]   = new("iPad4,1", "Space Gray", true),
        ["iPad4,3"]   = new("iPad4,1", "Space Gray", true),
        ["iPad5,3"]   = new("iPad5,3", "Space Gray", true),
        ["iPad5,4"]   = new("iPad5,3", "Space Gray", true),
        ["iPad11,3"]  = new("iPad11,3", "Gold", true),
        ["iPad11,4"]  = new("iPad11,3", "Gold", true),       // 同代主标识 iPad11,3
        ["iPad13,1"]  = new("iPad13,1", "Green", true),
        ["iPad13,2"]  = new("iPad13,1", "Green", true),      // 同代主标识 iPad13,1
        ["iPad13,16"] = new("iPad13,16", "Space Gray", true),
        ["iPad13,17"] = new("iPad13,16", "Starlight", true),
        ["iPad14,8"]  = new("iPad14,8", "Space Gray", true),
        ["iPad14,9"]  = new("iPad14,8", "Blue", true),
        ["iPad14,10"] = new("iPad14,10", "Space Gray", true),
        ["iPad14,11"] = new("iPad14,10", "Space Gray", true),
        ["iPad15,3"]  = new("iPad14,8", "Space Gray", true),   // Air 11 (M3)：appledb imageKey 复用 M2 的 iPad14,8
        ["iPad15,4"]  = new("iPad14,8", "Space Gray", true),   // Air 11 (M3) 蜂窝版，同上
        ["iPad15,5"]  = new("iPad14,10", "Space Gray", true),  // Air 13 (M3)：imageKey 复用 M2 的 iPad14,10
        ["iPad15,6"]  = new("iPad14,10", "Space Gray", true),  // Air 13 (M3) 蜂窝版，同上
        ["iPad15,5"]  = new("iPad14,10", "Starlight", true),
        ["iPad15,6"]  = new("iPad14,10", "Starlight", true),
        ["iPad16,8"]  = new("iPad14,8", "Blue", true),
        ["iPad16,9"]  = new("iPad14,8", "Blue", true),
        ["iPad16,10"] = new("iPad14,10", "Blue", true),
        ["iPad16,11"] = new("iPad14,10", "Blue", true),

        // —— iPad Pro ——
        ["iPad6,3"]  = new("iPad6,3", "Silver", true),
        ["iPad6,4"]  = new("iPad6,3", "Silver", true),
        ["iPad6,7"]  = new("iPad6,7", "Space Gray", true),
        ["iPad6,8"]  = new("iPad6,7", "Space Gray", true),
        ["iPad7,1"]  = new("iPad7,1", "Space Gray", true),
        ["iPad7,2"]  = new("iPad7,1", "Space Gray", true),
        ["iPad7,3"]  = new("iPad7,3", "Space Gray", true),
        ["iPad7,4"]  = new("iPad7,3", "Space Gray", true),
        ["iPad8,1"]  = new("iPad8,1", "Space Gray", true),
        ["iPad8,2"]  = new("iPad8,1", "Space Gray", true),
        ["iPad8,3"]  = new("iPad8,1", "Space Gray", true),
        ["iPad8,4"]  = new("iPad8,1", "Space Gray", true),
        ["iPad8,5"]  = new("iPad8,5", "Space Gray", true),
        ["iPad8,6"]  = new("iPad8,5", "Space Gray", true),
        ["iPad8,7"]  = new("iPad8,5", "Space Gray", true),
        ["iPad8,8"]  = new("iPad8,5", "Space Gray", true),
        ["iPad8,9"]  = new("iPad8,9", "Silver", true),
        ["iPad8,10"] = new("iPad8,9", "Silver", true),
        ["iPad8,11"] = new("iPad8,11", "Space Gray", true),
        ["iPad8,12"] = new("iPad8,11", "Space Gray", true),
        ["iPad13,4"] = new("iPad13,4", "Silver", true),
        ["iPad13,5"] = new("iPad13,4", "Silver", true),
        ["iPad13,6"] = new("iPad13,4", "Silver", true),      // 同代主标识 iPad13,4
        ["iPad13,7"] = new("iPad13,4", "Silver", true),      // 同代主标识 iPad13,4（此前误指向 13,8）
        ["iPad13,8"] = new("iPad13,8", "Silver", true),
        ["iPad13,9"] = new("iPad13,8", "Silver", true),
        ["iPad13,10"] = new("iPad13,8", "Silver", true),
        ["iPad13,11"] = new("iPad13,8", "Silver", true),
        ["iPad14,3"] = new("iPad14,3", "Space Gray", true),
        ["iPad14,4"] = new("iPad14,3", "Silver", true),
        ["iPad14,5"] = new("iPad14,5", "Space Gray", true),
        ["iPad14,6"] = new("iPad14,5", "Space Gray", true),
        ["iPad16,3"] = new("iPad16,3", "Space Black", true),
        ["iPad16,4"] = new("iPad16,3", "Silver", true),
        ["iPad16,5"] = new("iPad16,5", "Space Black", true),
        ["iPad16,6"] = new("iPad16,5", "Silver", true),
        ["iPad17,1"] = new("iPad16,3", "Space Black", true),
        ["iPad17,2"] = new("iPad16,3", "Space Black", true),
        ["iPad17,3"] = new("iPad16,5", "Space Black", true),
        ["iPad17,4"] = new("iPad16,5", "Space Black", true),

        // ===== iPod touch：无 imageKey，Key 直接用 identifier；appledb 已收录渲染图 =====
        // 颜色 key 取自 Apple 官方配色（美式拼写），加载失败会回退图标。
        ["iPod1,1"] = new("iPod1,1", "Black", true),      // iPod touch (第 1 代)
        ["iPod2,1"] = new("iPod2,1", "Black", true),      // iPod touch (第 2 代)
        ["iPod3,1"] = new("iPod3,1", "Black", true),      // iPod touch (第 3 代)
        ["iPod9,1"] = new("iPod9,1", "Blue", true),        // iPod touch (第 7 代)
        ["iPod7,1"] = new("iPod7,1", "Space Gray", true),  // iPod touch (第 6 代)
        ["iPod5,1"] = new("iPod5,1", "Space Gray", true),  // iPod touch (第 5 代)
        ["iPod4,1"] = new("iPod4,1", "White", true),       // iPod touch (第 4 代)
    };

    /// <summary>
    /// appledb CDN 没有收录渲染图的老机型 → 随包内置的正面渲染图。
    ///
    /// 这些图是按真机比例绘制的（Assets/DeviceImages，由 .workbuddy/tmp/make_device_images.py 生成），
    /// 目的不是冒充官方渲染图，而是让老机器的卡片 / 分享图不出现空白或错误机型。
    /// 服务器下发同名 ProductType 时以服务器为准（appledb 将来补图可直接覆盖）。
    /// </summary>
    private static readonly Dictionary<string, string> LocalImages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["iPhone1,1"] = "ms-appx:///Assets/DeviceImages/iphone-classic.png",
        ["iPhone1,2"] = "ms-appx:///Assets/DeviceImages/iphone-classic.png",
        ["iPhone2,1"] = "ms-appx:///Assets/DeviceImages/iphone-classic.png",
        ["iPhone3,1"] = "ms-appx:///Assets/DeviceImages/iphone-4.png",
        ["iPhone3,2"] = "ms-appx:///Assets/DeviceImages/iphone-4.png",
        ["iPhone3,3"] = "ms-appx:///Assets/DeviceImages/iphone-4.png",
        ["iPhone4,1"] = "ms-appx:///Assets/DeviceImages/iphone-4.png",
    };

    /// <summary>在线真机模型图地址；老机型返回随包内置图；无命中返回 null（调用方回退到本地图标）。</summary>
    public static string? UrlFor(string? productType)
    {
        if (string.IsNullOrEmpty(productType)) return null;
        // 内置图不联网：封禁态照样能显示。
        // 服务器只有明确给了「已实测有图」的替代项（img=true）时才盖过内置图，
        // 否则线上那份旧 payload 会把老机型的图重新打回 404。
        if (LocalImages.TryGetValue(productType, out var local) &&
            (!_overrides.TryGetValue(productType, out var ov) || !ov.Img))
            return local;
        // 封禁态：不发起 appledb.dev 图片请求，调用方统一回退到本地图标
        if (!OnlineGate.Allowed) return null;
        if (!_overrides.TryGetValue(productType, out var e) && !Map.TryGetValue(productType, out e))
            return null;
        var key = System.Uri.EscapeDataString(e!.Key);
        var color = System.Uri.EscapeDataString(e!.Color);
        return $"https://img.appledb.dev/device@256/{key}/{color}.png";
    }

    private static readonly System.Random Rng = new();

    // 服务器下发的覆盖项（运行时合并，优先级高于内置 Map）
    private static readonly Dictionary<string, Entry> _overrides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>把服务器下发的设备图片映射合并进来（覆盖 / 新增）。</summary>
    public static void MergeImages(IReadOnlyDictionary<string, (string Key, string Color, bool Img)> items)
    {
        if (items == null) return;
        foreach (var kv in items)
            _overrides[kv.Key] = new Entry(kv.Value.Key, kv.Value.Color, kv.Value.Img);
    }

    private static Entry? GetEntry(string key)
    {
        if (_overrides.TryGetValue(key, out var o)) return o;
        return Map.TryGetValue(key, out var e) ? e : null;
    }

    /// <summary>
    /// 随机返回一台机型及其图片地址（等待连接页展示用）。
    ///
    /// 修复说明：旧实现只从 Img=true 的条目里挑，导致 iPhone 2G/3G/3GS/4/4S/5 这类
    /// appledb 尚未收录渲染图的机型永远不可能被随机到。现在**所有机型都参与随机**，
    /// 只用 Img 做权重偏好（有实测图的权重 4，未实测的权重 1），
    /// 这样老机型也会出现，同时大概率仍是真机渲染图。
    /// 无命中返回 null。
    /// </summary>
    public static (string ProductType, string Url)? RandomDevice()
    {
        // 封禁态：引导页的随机真机图也必须停用在线下载，统一回退到本地图标 / 绘制线缆。
        // 注意这里不能只靠 UrlFor() 把关——引导页走的是本方法自己拼的 appledb 地址。
        if (!OnlineGate.Allowed) return null;

        var keys = new List<string>(Map.Keys);
        foreach (var k in _overrides.Keys)
            if (!keys.Contains(k)) keys.Add(k);
        if (keys.Count == 0) return null;

        int total = 0;
        foreach (var k in keys) total += Weight(GetEntry(k));

        string? pick = null;
        if (total > 0)
        {
            int r = Rng.Next(total);
            foreach (var k in keys)
            {
                r -= Weight(GetEntry(k));
                if (r < 0) { pick = k; break; }
            }
        }
        pick ??= keys[Rng.Next(keys.Count)];

        // 走 UrlFor 统一取址：老机型会拿到随包内置图（ms-appx:///），不会拼出 CDN 上的 404 地址
        if (UrlFor(pick) is not { } url) return null;
        return (pick, url);
    }

    /// <summary>随机权重：有实测渲染图的条目权重更高，但任何条目都 > 0（保证都能被抽到）。</summary>
    private static int Weight(Entry? e) => e is { Img: true } ? 4 : 1;
}
