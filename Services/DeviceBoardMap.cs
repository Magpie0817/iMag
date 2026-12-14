using System;
using System.Collections.Generic;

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
/// 这张表是逐台实测出来的，加新机型的方法：
///   1. 设备进 DFU；
///   2. `irecovery -q`，记下 `CPID` 和 `BDID`；
///   3. 在下面补一行，并注明实测日期。
///
/// 已知实测：
///   iPod4,1  CPID 0x8930  BDID 0x08   （2026-11-26，iPod touch 4 6.1.6）
/// </summary>
public static class DeviceBoardMap
{
    private sealed record Board(string Identifier, string Name);

    /// <summary>(CPID, BDID) → 机型。键统一成小写十六进制、不带 0x。</summary>
    private static readonly Dictionary<(string Cpid, string Bdid), Board> Map = new()
    {
        // ---- A4 / S5L8930 ----
        [("8930", "08")] = new("iPod4,1", "iPod touch 4"),
        // 下面三条是公开资料里的板级 ID，**尚未在真机上实测**，用到之前先确认一次：
        // [("8930", "00")] = new("iPhone3,1", "iPhone 4"),
        // [("8930", "02")] = new("iPhone3,3", "iPhone 4 (CDMA)"),
        // [("8930", "06")] = new("iPad1,1",  "iPad"),
    };

    private static string Norm(string raw)
        => (raw ?? string.Empty).Trim()
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();

    /// <summary>按 CPID + BDID 取机型标识；认不出来返回 null。</summary>
    public static string? Resolve(string cpid, string bdid)
    {
        var key = (Norm(cpid), Norm(bdid));
        if (string.IsNullOrEmpty(key.Item1) || string.IsNullOrEmpty(key.Item2)) return null;
        return Map.TryGetValue(key, out var b) ? b.Identifier : null;
    }

    /// <summary>取友好名（界面显示用）；认不出来返回 null。</summary>
    public static string? Describe(string cpid, string bdid)
    {
        var key = (Norm(cpid), Norm(bdid));
        return Map.TryGetValue(key, out var b) ? b.Name : null;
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
