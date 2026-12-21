using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Windows.Storage;

namespace iMag.Services;

/// <summary>
/// ECID → 设备快照（iOS 版本 / 构建号 / iBoot 版本 / 机型标识）的小缓存。
///
/// 背景：恢复模式 / DFU / pwnedDFU 下 libirecovery 只能给出机型、ECID、iBoot 版本（SRTG），
/// **拿不到 iOS 版本**。要显示 iOS 版本就只能用「以前记下来的值」，但必须能证明这期间没刷过系统。
///
/// 采用的判据：**SRTG（iBoot 版本）只要刷机就会变**。
/// - 正常模式连接时记下 iOS 版本 + 构建号，同时记下 lockdown 的 FirmwareVersion
///   （与恢复模式的 SRTG 同源），这样第一次进恢复模式就能核对；
/// - 进入恢复 / DFU 时记下当前 SRTG；
/// - 下次再进恢复模式，只有「本次 SRTG == 上次记录的 SRTG」才认为没刷机，才使用记下的 iOS 版本；
///   不一致说明刷过系统，一律显示「—」。
///
/// 设备以前没在本机连过时，本地没有记录；恢复 / DFU 模式只用本次本机读到的 iBoot，
/// 读不到就保持未知，不用历史 iBoot 补全。服务器 iBoot→iOS 表只在本次读到 iBoot 时作对照。
/// iBoot 版本由本机直接读取设备 recovery 环境的 build-version。
/// </summary>
public static class DeviceIosCache
{
    private const string Key = "DeviceIosCache";
    private const int MaxEntries = 32;

    private sealed class Rec
    {
        public string Ios = "";
        public string Build = "";
        public string Srtg = "";
        public string ProductType = "";
    }

    private static readonly Dictionary<string, Rec> Map = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    /// <summary>把 ECID 归一化成纯十进制字符串：兼容 "0x1234ABCD"、带空格、纯数字等写法。</summary>
    public static string Normalize(string? ecid)
    {
        if (string.IsNullOrWhiteSpace(ecid)) return "";
        var s = ecid.Trim();
        try
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ulong.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var v))
                    return v.ToString();
            }
            if (ulong.TryParse(s, out var dec)) return dec.ToString();
        }
        catch { }
        return s;
    }

    /// <summary>
    /// 正常模式连接时记录：iOS 版本 + 构建号 + iBoot 版本。
    /// iBoot（FirmwareVersion）与恢复模式的 SRTG 同源，记下来之后第一次进恢复模式就能核对。
    /// </summary>
    public static void RememberNormal(string? ecid, string? iosVersion, string? buildVersion,
                                      string? firmwareVersion = null, string? productType = null)
    {
        try
        {
            var k = Normalize(ecid);
            if (string.IsNullOrEmpty(k)) return;
            if (string.IsNullOrWhiteSpace(iosVersion) &&
                string.IsNullOrWhiteSpace(buildVersion) &&
                string.IsNullOrWhiteSpace(productType))
                return;

            EnsureLoaded();
            if (!Map.TryGetValue(k, out var r)) { r = new Rec(); Map[k] = r; }
            if (!string.IsNullOrWhiteSpace(iosVersion)) r.Ios = iosVersion.Trim();
            if (!string.IsNullOrWhiteSpace(buildVersion)) r.Build = buildVersion.Trim();
            if (!string.IsNullOrWhiteSpace(firmwareVersion)) r.Srtg = firmwareVersion.Trim();
            if (!string.IsNullOrWhiteSpace(productType)) r.ProductType = productType.Trim();
            TrimAndSave();
        }
        catch { }
    }

    /// <summary>进入恢复 / DFU 模式时记录当前 SRTG（iBoot 版本，刷机必变）。</summary>
    public static void RememberSrtg(string? ecid, string? srtg)
    {
        try
        {
            var k = Normalize(ecid);
            if (string.IsNullOrEmpty(k) || string.IsNullOrWhiteSpace(srtg)) return;
            var v = srtg.Trim();

            EnsureLoaded();
            if (!Map.TryGetValue(k, out var r)) { r = new Rec(); Map[k] = r; }

            // iBoot 与上次记录不一致 = 这期间刷过机：之前记的 iOS 版本作废，
            // 不清掉的话下次再进恢复模式会因为「SRTG 对上了」而显示上一次的旧版本。
            if (!string.IsNullOrWhiteSpace(r.Srtg) &&
                !string.Equals(r.Srtg, v, StringComparison.OrdinalIgnoreCase))
            {
                r.Ios = "";
                r.Build = "";
            }

            r.Srtg = v;
            TrimAndSave();
        }
        catch { }
    }

    /// <summary>
    /// 仅在「本次 SRTG 与上次记录一致」时返回缓存的 iOS 版本，否则返回 null。
    /// 用于恢复 / DFU 模式 —— 证明不了没刷机就不显示。
    /// </summary>
    public static string? LookupVerified(string? ecid, string? srtg)
    {
        try
        {
            var k = Normalize(ecid);
            if (string.IsNullOrEmpty(k) || string.IsNullOrWhiteSpace(srtg)) return null;
            EnsureLoaded();
            if (!Map.TryGetValue(k, out var r)) return null;
            if (string.IsNullOrWhiteSpace(r.Srtg)) return null;
            if (!string.Equals(r.Srtg, srtg.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
            return string.IsNullOrWhiteSpace(r.Ios) ? null : r.Ios;
        }
        catch { return null; }
    }

    /// <summary>上次记录到的 SRTG（正常模式上传验机快照时一并带上，供服务器侧比对）。</summary>
    public static string? LookupSrtg(string? ecid)
    {
        try
        {
            var k = Normalize(ecid);
            if (string.IsNullOrEmpty(k)) return null;
            EnsureLoaded();
            return Map.TryGetValue(k, out var r) && !string.IsNullOrWhiteSpace(r.Srtg) ? r.Srtg : null;
        }
        catch { return null; }
    }

    /// <summary>不做刷机校验地取 iOS 版本（正常模式显示用）。</summary>
    public static string? Lookup(string? ecid)
    {
        try
        {
            var k = Normalize(ecid);
            if (string.IsNullOrEmpty(k)) return null;
            EnsureLoaded();
            return Map.TryGetValue(k, out var r) && !string.IsNullOrWhiteSpace(r.Ios) ? r.Ios : null;
        }
        catch { return null; }
    }

    /// <summary>ECID → 之前正常模式识别到的 ProductType；物理机型不会变，不做 SRTG 校验。</summary>
    public static string? LookupProductType(string? ecid)
    {
        try
        {
            var k = Normalize(ecid);
            if (string.IsNullOrEmpty(k)) return null;
            EnsureLoaded();
            return Map.TryGetValue(k, out var r) && !string.IsNullOrWhiteSpace(r.ProductType)
                ? r.ProductType
                : null;
        }
        catch { return null; }
    }

    // ---- 持久化（LocalSettings 单键，格式 ecid=ios|build|srtg|productType;ecid=...）----

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var container = ApplicationData.Current?.LocalSettings?
                .CreateContainer("iMag", ApplicationDataCreateDisposition.Always);
            if (container?.Values.TryGetValue(Key, out var raw) == true && raw is string s)
            {
                foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int i = part.IndexOf('=');
                    if (i <= 0 || i >= part.Length - 1) continue;
                    var fields = part[(i + 1)..].Split('|');
                    Map[part[..i]] = new Rec
                    {
                        Ios = fields.Length > 0 ? fields[0] : "",
                        Build = fields.Length > 1 ? fields[1] : "",
                        ProductType = fields.Length > 3 ? fields[3] : "",
                        Srtg = fields.Length > 2 ? fields[2] : ""
                    };
                }
            }
        }
        catch { }
    }

    private static void TrimAndSave()
    {
        while (Map.Count > MaxEntries)
        {
            var first = Map.Keys.FirstOrDefault();
            if (first == null) break;
            Map.Remove(first);
        }

        try
        {
            var sb = new StringBuilder();
            foreach (var kv in Map)
            {
                if (sb.Length > 0) sb.Append(';');
                sb.Append(kv.Key).Append('=')
                  .Append(kv.Value.Ios).Append('|')
                  .Append(kv.Value.Build).Append('|')
                  .Append(kv.Value.Srtg).Append('|')
                  .Append(kv.Value.ProductType);
            }
            var container = ApplicationData.Current?.LocalSettings?
                .CreateContainer("iMag", ApplicationDataCreateDisposition.Always);
            if (container != null) container.Values[Key] = sb.ToString();
        }
        catch { }
    }
}
