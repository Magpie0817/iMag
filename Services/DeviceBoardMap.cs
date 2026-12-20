using System;
using System.Globalization;

namespace iMag.Services;

/// <summary>
/// DFU 下的机型识别：CPID + BDID → 机型标识。
///
/// 为什么用这两个：
///   DFU 里只跑 bootrom，`irecovery -q` 能给的就是
///   `CPID`（芯片）、`BDID`（板级 ID）、`ECID`、`SRTG`（iBoot 版本串）。
///   - ECID 是设备唯一号，本身不含机型信息，只能拿去反查（服务器得先有记录）；
///   - SRTG 是 **同一个 iOS 版本全设备共用**，不能区分机型；
///   - 只有 **CPID + BDID** 是确定性的：同一块主板 = 同一种机型。
///
/// 实际映射由 RecoveryIdentify / RecoveryBoardDatabase 提供（libirecovery 完整设备数据库），
/// 这里保留字符串解析入口，供 WinUSB 实例路径和旧调用点使用。
/// </summary>
public static class DeviceBoardMap
{
    private static string Norm(string raw)
        => (raw ?? string.Empty).Trim()
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();

    /// <summary>按 CPID + BDID 取机型标识；认不出来返回 null。</summary>
    public static string? Resolve(string cpid, string bdid)
    {
        if (string.IsNullOrEmpty(Norm(cpid)) || string.IsNullOrEmpty(Norm(bdid))) return null;
        var (okCpid, cpidValue) = TryParseHex(cpid);
        var (okBdid, bdidValue) = TryParseHex(bdid);
        if (!okCpid || !okBdid) return null;
        return RecoveryIdentify.TryProductType(cpidValue, bdidValue);
    }

    /// <summary>取友好名（界面显示用）；认不出来返回 null。</summary>
    public static string? Describe(string cpid, string bdid)
    {
        string? identifier = Resolve(cpid, bdid);
        if (string.IsNullOrWhiteSpace(identifier)) return null;
        string name = DeviceModelMap.Resolve(identifier).Name;
        return string.IsNullOrWhiteSpace(name) || name == identifier ? identifier : name;
    }

    private static (bool Ok, uint Value) TryParseHex(string? raw)
    {
        string s = Norm(raw);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value)
            ? (true, value)
            : (false, 0);
    }

    /// <summary>
    /// 从"原始字符串"里抠 CPID / BDID。两种形态都要认：
    ///   1. irecovery -q 的多行输出： `CPID: 0x8930` / `BDID: 0x08`
    ///   2. WinUSB 设备实例路径（一行，&amp; 拼接）： `USB\VID_05AC&amp;PID_1227\CPID:8930&amp;BDID:08&amp;...`
    /// 所以不能按行匹配，直接在整串里找关键字后跟的十六进制。
    /// </summary>
    public static (string Cpid, string Bdid) ParseFromRaw(string? raw)
        => (Extract(raw, "CPID:"), Extract(raw, "BDID:"));

    private static string Extract(string? raw, string key)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        int at = raw.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return string.Empty;

        int i = at + key.Length;
        while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t')) i++;

        int start = i;
        // 只吃十六进制字符，遇到 & 换行 空白 就停
        while (i < raw.Length && Uri.IsHexDigit(raw[i])) i++;

        return i > start ? raw[start..i] : string.Empty;
    }
}
