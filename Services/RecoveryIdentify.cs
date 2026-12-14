using System;
using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 恢复 / DFU 模式下的设备识别。
///
/// `irecovery -q` 在部分机型上**不返回 PRODUCT**（机型标识），只给 CPID / BDID / ECID / SRNM / MODE：
///   CPID: 0x8950   BDID: 0x0e   ECID: 0x0000...   SRNM: F78LXRNXFR8F
/// 因此这里按可靠性从高到低做多层识别：
///   1) PRODUCT（有就用，最准）；
///   2) 序列号 → 服务器（客户端正常模式上传过验机快照时最准）；
///   3) ECID → 本机缓存（这台设备以前在正常模式连过）；
///   4) CPID + BDID → 内置板型表（只收录实测确认过的组合）；
///   5) 兜底：显示 SoC 名称 + BDID，不瞎猜具体型号。
/// </summary>
public static class RecoveryIdentify
{
    /// <summary>CPID → SoC 名称（Apple 芯片编号，公开资料）。</summary>
    public static string SoCName(uint cpid) => cpid switch
    {
        0x8900 => "S5L8900",
        0x8720 => "S5L8720",
        0x8920 => "S5L8920",
        0x8922 => "S5L8922",
        0x8930 => "Apple A4",
        0x8940 => "Apple A5",
        0x8942 => "Apple A5",
        0x8945 => "Apple A5X",
        0x8947 => "Apple A5",
        0x8950 => "Apple A6",
        0x8955 => "Apple A6X",
        0x8960 => "Apple A7",
        0x7000 => "Apple A8",
        0x7001 => "Apple A8X",
        0x8000 => "Apple A9",
        0x8001 => "Apple A9X",
        0x8010 => "Apple A10",
        0x8011 => "Apple A10X",
        0x8015 => "Apple A11",
        0x8020 => "Apple A12",
        0x8027 => "Apple A12X / A12Z",
        0x8030 => "Apple A13",
        0x8101 => "Apple A14",
        0x8110 => "Apple A15",
        0x8120 => "Apple A16",
        0x8130 => "Apple A17 Pro",
        0x8140 => "Apple A18",
        _ => ""
    };

    /// <summary>
    /// 实测确认过的 CPID + BDID → ProductType。
    /// 只放**验证过**的组合：BDID 是板级编号，猜错会显示成别的机型，比"未知"更糟。
    /// </summary>
    private static readonly Dictionary<(uint Cpid, uint Bdid), string> Boards = new()
    {
        // n49ap · iPhone 5c（Global）
        [(0x8950, 0x0E)] = "iPhone5,4",
    };

    /// <summary>CPID + BDID 能否定位到具体机型；不能返回 null。</summary>
    public static string? TryProductType(uint cpid, uint bdid)
        => Boards.TryGetValue((cpid, bdid), out var pt) ? pt : null;

    /// <summary>认不出机型时的兜底文案：带上 SoC 与板号，方便用户/管理员判断。</summary>
    public static string DescribeUnknown(uint cpid, uint bdid)
    {
        var soc = SoCName(cpid);
        return string.IsNullOrEmpty(soc)
            ? $"未知机型（CPID 0x{cpid:X4}，BDID 0x{bdid:X2}）"
            : $"未知机型（{soc}，BDID 0x{bdid:X2}）";
    }

    /// <summary>把 "0x8950" / "0X8950" / "35152" 这类字符串解析成数值，失败返回 0。</summary>
    public static uint ParseUInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var s = raw.Trim();
        if (s.Equals("N/A", StringComparison.OrdinalIgnoreCase)) return 0;

        try
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return uint.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var hex) ? hex : 0;

            return uint.TryParse(s, out var dec) ? dec : 0;
        }
        catch { return 0; }
    }
}
