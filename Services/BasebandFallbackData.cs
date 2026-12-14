using System;
using System.Collections.Generic;
using System.Linq;

namespace iMag.Services;

/// <summary>
/// 内置基带对照（离线兜底库，无网络时仍可判定）。
///
/// 目前收录 iPhone 4S（iPhone4,1）全部 44 个官方固件版本，逐行对应
/// <c>docs/BasebandMapping.csv</c>（来源：官方固件基带对照表，人工整理）。
/// 新增机型时只需追加 <c>ProductType</c> 与数据行，生成脚本见 <c>docs/build_baseband_map.py</c>。
///
/// 行格式：<c>iOS版本|构建号|基带版本</c>。
/// 构建号必须保留：同一 iOS 版本可能存在多个构建（如 5.0.1 的 9A405 与 9A406），
/// 两者的基带并不相同（1.0.13 / 1.0.14），只按版本号匹配会把其中一台误判成非原生。
/// </summary>
internal static class BasebandFallbackData
{
    /// <summary>机型标识（ProductType）。</summary>
    public const string ProductType = "iPhone4,1";

    private const string Raw = """
5.0|9A334|1.0.11
5.0.1|9A405|1.0.13
5.0.1|9A406|1.0.14
5.1|9B176|2.0.10
5.1.1|9B206|2.0.12
6.0|10A403|3.0.04
6.0.1|10A523|3.0.04
6.1|10B144|3.4.01
6.1.1|10B142|3.4.02
6.1.2|10B146|3.4.02
6.1.3|10B329|3.4.03
7.0|11A465|5.0.00
7.0.2|11A501|5.0.00
7.0.3|11B511|5.0.02
7.0.4|11B554a|5.0.02
7.0.6|11B651|5.0.02
7.1|11D169|5.2.00
7.1.1|11D201|5.2.00
7.1.2|11D257|5.2.00
8.0|12A365|5.4.00
8.0.1|12A402|5.4.00
8.0.2|12A405|5.4.00
8.1|12B411|5.4.00
8.1.1|12B435|5.4.00
8.1.2|12B440|5.4.00
8.1.3|12B466|5.4.00
8.2|12D508|5.4.00
8.3|12F70|5.4.00
8.4|12H143|5.5.00
8.4.1|12H321|5.5.00
9.0|13A344|6.0.00
9.0.1|13A404|6.0.00
9.0.2|13A452|6.0.00
9.1|13B143|6.0.00
9.2|13C75|6.0.00
9.2.1|13D15|6.0.00
9.3|13E233|6.0.00
9.3|13E237|6.0.00
9.3.1|13E238|6.0.00
9.3.2|13F69|6.0.00
9.3.3|13G34|6.0.00
9.3.4|13G35|6.0.00
9.3.5|13G36|6.0.00
9.3.6|13G37|6.7.00
""";

    /// <summary>key = <c>ProductType|iOS版本[|构建号]</c>，value = 期望基带版本。</summary>
    public static readonly IReadOnlyDictionary<string, string> Entries = Build();

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var perVersion = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in Raw.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split('|');
            if (parts.Length < 3) continue;

            var ios = parts[0].Trim();
            var build = parts[1].Trim();
            var bb = parts[2].Trim();
            if (ios.Length == 0 || build.Length == 0 || bb.Length == 0) continue;

            map[$"{ProductType}|{ios}|{build}"] = bb;

            if (!perVersion.TryGetValue(ios, out var set))
                perVersion[ios] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(bb);
        }

        // 同一版本的所有构建基带一致时，补一条版本级条目：设备读不到构建号（或旧版逻辑）也能命中。
        // 有歧义的版本（5.0.1）刻意不补，宁可判「无法判定」也不误判成非原生。
        // 5.0 也不补：它的下一版 5.0.1 正是有歧义的那一个，写了版本级会让旧逻辑拿 1.0.11
        // 去比对 5.0.1 的 1.0.13/1.0.14，两台原装机都会被判成非原生。
        foreach (var kv in perVersion)
            if (kv.Value.Count == 1 && kv.Key != "5.0")
                map[$"{ProductType}|{kv.Key}"] = kv.Value.First();

        return map;
    }
}
