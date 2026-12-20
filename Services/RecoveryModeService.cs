using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace iMag.Services;

public enum RecoveryMode { None, Recovery, Dfu, PwnedDfu }

public sealed class RecoveryDeviceInfo
{
    public RecoveryMode Mode { get; init; }
    public string ModeText { get; init; } = "";
    public string ModeHint { get; init; } = "";
    public string Model { get; init; } = "未知机型";
    public string ProductType { get; init; } = "";
    public string Ecid { get; init; } = "—";
    public string Serial { get; init; } = "—";
    public string Product { get; init; } = "";
    public string Cpid { get; init; } = "";
    public string Bdid { get; init; } = "";
    public string Srtg { get; init; } = "";
    /// <summary>PWND 标记里的方法名，例如 CHECKM8 / gaster。</summary>
    public string Pwned { get; init; } = "";

    /// <summary>CPID / BDID 的数值形式（0 表示没读到），用于板型识别。</summary>
    public uint CpidValue { get; init; }
    public uint BdidValue { get; init; }
    public string Raw { get; init; } = "";
    public bool CanExitRecovery => Mode == RecoveryMode.Recovery;
}

/// <summary>
/// 恢复模式 / DFU / pwned DFU 检测：进程内直接调用随程序部署的 irecovery.dll
/// （libirecovery），不再每次启动 irecovery.exe 子进程。
/// 检测字段与 irecovery -q 等价，退出恢复模式与 irecovery -n 等价。
/// </summary>
public static class RecoveryModeService
{
    private static readonly object IrecoveryGate = new();
    private static readonly Dictionary<string, string> IbootBuildCache = new(StringComparer.OrdinalIgnoreCase);
    private static bool _nativeChecked;
    private static bool _nativeReady;
    private static bool _queryErrorLogged;

    public static RecoveryDeviceInfo? TryDetect()
    {
        var text = QueryDeviceRaw();
        if (string.IsNullOrWhiteSpace(text))
        {
            ClearIbootCache();
            return null;
        }

        var dict = Parse(text);
        if (!dict.TryGetValue("MODE", out var modeRaw) || string.IsNullOrWhiteSpace(modeRaw))
        {
            ClearIbootCache();
            return null;
        }

        var modeUpper = modeRaw.ToUpperInvariant();
        var pwnedName = "";
        if (dict.TryGetValue("PWND", out var pwnd) &&
            !string.IsNullOrWhiteSpace(pwnd) &&
            !pwnd.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            pwnedName = pwnd.Trim();
        bool pwned = pwnedName.Length > 0;

        RecoveryMode mode;
        string modeText, modeHint;
        if (modeUpper.Contains("WTF"))
        {
            mode = RecoveryMode.PwnedDfu;
            modeText = "Pwned DFU模式";
            modeHint = "设备处于 Pwned DFU 模式，需手动退出。";
        }
        else if (modeUpper.Contains("DFU"))
        {
            mode = pwned ? RecoveryMode.PwnedDfu : RecoveryMode.Dfu;
            modeText = pwned ? "Pwned DFU模式" : "DFU 模式";
            modeHint = pwned
                ? "设备处于 Pwned DFU 模式，需手动退出。"
                : "设备处于 DFU 模式，需按机型对应的按键组合强制重启。";
        }
        else if (modeUpper.Contains("RECOVERY"))
        {
            mode = RecoveryMode.Recovery;
            modeText = "恢复模式";
            modeHint = "设备处于恢复模式，可尝试退出。";
        }
        else
        {
            ClearIbootCache();
            return null;
        }

        // 注意：很多机型在恢复模式下只给 CPID/BDID/ECID/SRNM/MODE，PRODUCT 与 SRTG 都是 N/A，
        // 所以这里统一过滤 N/A，越权值交给上层做多层本地识别（RecoveryIdentify / 缓存 / build-version）。
        var product = Clean(Get(dict, "PRODUCT"));
        var name = Clean(Get(dict, "NAME"));
        var modelRaw = Clean(Get(dict, "MODEL"));
        var ecid = Clean(Get(dict, "ECID"));
        var serial = Clean(Get(dict, "SRNM"));
        var cpidRaw = Clean(Get(dict, "CPID"));
        var bdidRaw = Clean(Get(dict, "BDID"));
        var srtg = Clean(Get(dict, "SRTG"));
        // 部分 32 位机型（例如这台 iPhone 5c）在恢复模式里 SRTG 为 N/A，
        // 但 iBoot 的 recovery 环境仍提供 build-version。由本机通过 libirecovery
        // 直接读取，不向任何服务器查询或补全。
        if (string.IsNullOrWhiteSpace(srtg) && mode == RecoveryMode.Recovery)
            srtg = ReadIbootBuildVersion(ecid) ?? "";
        uint cpidValue = RecoveryIdentify.ParseUInt(cpidRaw);
        uint bdidValue = RecoveryIdentify.ParseUInt(bdidRaw);

        if (string.IsNullOrWhiteSpace(ecid)) ecid = "—";
        if (string.IsNullOrWhiteSpace(serial)) serial = "—";

        (string productType, string model) = ResolveIdentity(
            product, name, modelRaw, ecid, cpidValue, bdidValue);

        // DFU 的退出方式随机型不同，页面直接使用这里生成的按键步骤。
        if (mode is RecoveryMode.Dfu or RecoveryMode.PwnedDfu)
            modeHint = DfuExitGuide.Build(productType);

        return new RecoveryDeviceInfo
        {
            Mode = mode,
            ModeText = modeText,
            ModeHint = modeHint,
            Model = model,
            ProductType = productType,
            Ecid = ecid,
            Serial = serial,
            Product = product,
            Cpid = string.IsNullOrWhiteSpace(cpidRaw) ? "—" : cpidRaw,
            Bdid = string.IsNullOrWhiteSpace(bdidRaw) ? "—" : bdidRaw,
            CpidValue = cpidValue,
            BdidValue = bdidValue,
            Srtg = srtg,
            Pwned = pwnedName.ToLowerInvariant(),
            Raw = text
        };
    }

    /// <summary>让恢复模式设备重启回正常系统（DFU/pwnedDFU 不要调用）。</summary>
    public static (bool ok, string output) ExitRecovery()
    {
        try
        {
            lock (IrecoveryGate)
            {
                if (!EnsureNative()) return (false, "无法加载 irecovery.dll");
                if (IrecoveryNative.irecv_open_with_ecid(out var client, 0) != 0 || client == IntPtr.Zero)
                    return (false, "无法连接恢复模式设备");

                try
                {
                    // 与 irecovery -n 完全一致：自动启动 -> 保存环境 -> 重启。
                    var err = IrecoveryNative.irecv_setenv(client, "auto-boot", "true");
                    if (err != 0) return (false, "设置 auto-boot 失败：" + ErrorText(err));
                    err = IrecoveryNative.irecv_saveenv(client);
                    if (err != 0) return (false, "保存环境失败：" + ErrorText(err));
                    err = IrecoveryNative.irecv_reboot(client);
                    if (err != 0) return (false, "发送重启指令失败：" + ErrorText(err));
                    return (true, "已通知设备重启");
                }
                finally
                {
                    IrecoveryNative.irecv_close(client);
                }
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>把 "N/A" / 空串统一成空字符串。</summary>
    private static string Clean(string? v)
        => string.IsNullOrWhiteSpace(v) || v.Equals("N/A", StringComparison.OrdinalIgnoreCase) ? "" : v.Trim();

    /// <summary>
    /// 识别恢复 / DFU 机型的标识与显示名：
    /// PRODUCT → 正常模式缓存（ECID）→ CPID+BDID 板型表 → 原始 NAME / MODEL。
    /// </summary>
    private static (string ProductType, string Model) ResolveIdentity(
        string product, string name, string modelRaw, string ecid, uint cpid, uint bdid)
    {
        string productType = "";
        if (!string.IsNullOrWhiteSpace(product))
        {
            productType = product;
        }
        else
        {
            string? cached = DeviceIosCache.LookupProductType(ecid);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                productType = cached;
            }
            else
            {
                string? board = RecoveryIdentify.TryProductType(cpid, bdid);
                if (!string.IsNullOrWhiteSpace(board)) productType = board;
            }
        }

        if (!string.IsNullOrWhiteSpace(productType))
        {
            string display = DeviceModelMap.Resolve(productType).Name;
            if (string.IsNullOrWhiteSpace(display) ||
                display.Equals(productType, StringComparison.OrdinalIgnoreCase))
            {
                display = string.IsNullOrWhiteSpace(name) ? productType : name;
            }

            return (productType, display);
        }

        if (!string.IsNullOrWhiteSpace(name)) return ("", name);
        if (!string.IsNullOrWhiteSpace(modelRaw)) return ("", modelRaw);
        return ("", "");
    }

    /// <summary>
    /// 读取恢复模式 iBoot 的 build-version（例如 iBoot-1940.10.58）。
    /// 某些机型 SRTG 为 N/A，但 recovery 环境仍能通过 libirecovery 的 getenv 取到；
    /// 只连接本机 USB 设备，不请求服务器。按 ECID 缓存，避免每次轮询都重连。
    /// </summary>
    private static string? ReadIbootBuildVersion(string? ecid)
    {
        var key = (ecid ?? "").Trim();
        if (key.Length == 0) return null;

        lock (IrecoveryGate)
        {
            if (IbootBuildCache.TryGetValue(key, out var cached)) return cached;
            if (!EnsureNative()) return null;
            if (!TryParseEcid(key, out var id)) return null;

            IntPtr client = IntPtr.Zero;
            IntPtr value = IntPtr.Zero;
            try
            {
                if (IrecoveryNative.irecv_open_with_ecid(out client, id) != 0 ||
                    client == IntPtr.Zero)
                    return null;
                if (IrecoveryNative.irecv_getenv(client, "build-version", out value) != 0 ||
                    value == IntPtr.Zero)
                    return null;

                var ver = Marshal.PtrToStringAnsi(value)?.Trim();
                if (string.IsNullOrWhiteSpace(ver) ||
                    !ver.StartsWith("iBoot-", StringComparison.OrdinalIgnoreCase))
                    return null;

                IbootBuildCache[key] = ver;
                App.Log("恢复模式 iBoot 本机读取: " + ver);
                return ver;
            }
            catch (Exception ex)
            {
                App.Log("恢复模式 iBoot 本机读取失败（忽略）: " + ex.Message);
                return null;
            }
            finally
            {
                if (value != IntPtr.Zero) IrecoveryNative.free(value);
                if (client != IntPtr.Zero) IrecoveryNative.irecv_close(client);
            }
        }
    }

    private static bool EnsureNative()
    {
        if (_nativeChecked) return _nativeReady;
        _nativeChecked = true;
        try
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "irecovery.dll");
            if (!File.Exists(dll)) return false;
            if (IrecoveryNative.LoadLibraryW(dll) == IntPtr.Zero) return false;
            IrecoveryNative.irecv_init();
            _nativeReady = true;
            return true;
        }
        catch (Exception ex)
        {
            App.Log("libirecovery 初始化失败（忽略）: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 进程内读取恢复 / DFU 设备查询结果。输出字段与随包旧 irecovery.exe -q 一致：
    /// CPID / CPRV / BDID / ECID / CPFM / SCEP / IBFL / SRTG / SRNM / IMEI / PWND / MODE。
    /// </summary>
    private static string? QueryDeviceRaw()
    {
        try
        {
            lock (IrecoveryGate)
            {
                if (!EnsureNative()) return null;

                IntPtr client = IntPtr.Zero;
                try
                {
                    if (IrecoveryNative.irecv_open_with_ecid(out client, 0) != 0 || client == IntPtr.Zero)
                        return null;

                    var sb = new StringBuilder();
                    IntPtr infoPtr = IrecoveryNative.irecv_get_device_info(client);
                    if (infoPtr != IntPtr.Zero)
                    {
                        var info = Marshal.PtrToStructure<IrecvDeviceInfo>(infoPtr);
                        sb.Append("CPID: 0x").Append(info.cpid.ToString("x4", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("CPRV: 0x").Append(info.cprv.ToString("x2", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("BDID: 0x").Append(info.bdid.ToString("x2", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("ECID: 0x").Append(info.ecid.ToString("x16", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("CPFM: 0x").Append(info.cpfm.ToString("x2", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("SCEP: 0x").Append(info.scep.ToString("x2", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("IBFL: 0x").Append(info.ibfl.ToString("x2", CultureInfo.InvariantCulture)).AppendLine();
                        sb.Append("SRTG: ").AppendLine(PtrText(info.srtg));
                        sb.Append("SRNM: ").AppendLine(PtrText(info.srnm));
                        sb.Append("IMEI: ").AppendLine(PtrText(info.imei));

                        var serial = PtrText(info.serial_string);
                        int pwndStart = serial.IndexOf("PWND:[", StringComparison.Ordinal);
                        if (pwndStart >= 0)
                        {
                            int pwndEnd = serial.IndexOf(']', pwndStart + 6);
                            if (pwndEnd > pwndStart)
                                sb.Append("PWND: ").Append(serial, pwndStart + 6, pwndEnd - pwndStart - 6).AppendLine();
                        }
                    }

                    if (IrecoveryNative.irecv_get_mode(client, out int mode) == 0)
                        sb.Append("MODE: ").AppendLine(ModeText(mode));

                    return sb.ToString();
                }
                finally
                {
                    if (client != IntPtr.Zero) IrecoveryNative.irecv_close(client);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_queryErrorLogged)
            {
                _queryErrorLogged = true;
                App.Log("libirecovery 查询失败（忽略）: " + ex.Message);
            }
            return null;
        }
    }

    private static string PtrText(IntPtr ptr)
        => ptr == IntPtr.Zero ? "N/A" : (Marshal.PtrToStringAnsi(ptr) ?? "N/A");

    private static string ModeText(int mode) => mode switch
    {
        0x1280 or 0x1281 or 0x1282 or 0x1283 => "Recovery",
        0x1227 => "DFU",
        0x1222 => "WTF",
        _ => "Unknown"
    };

    private static string ErrorText(int code)
    {
        try
        {
            var text = Marshal.PtrToStringAnsi(IrecoveryNative.irecv_strerror(code));
            if (!string.IsNullOrWhiteSpace(text)) return $"{code} ({text})";
        }
        catch { }
        return code.ToString(CultureInfo.InvariantCulture);
    }

    private static void ClearIbootCache()
    {
        lock (IrecoveryGate) IbootBuildCache.Clear();
    }

    private static bool TryParseEcid(string text, out ulong ecid)
    {
        ecid = 0;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(s.AsSpan(2), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out ecid);
        }
        return ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ecid);
    }

    /// <summary>libirecovery 1.0.0 的 irecv_device_info 布局（已按 DFU 设备实测）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct IrecvDeviceInfo
    {
        public uint cpid;
        public uint cprv;
        public uint cpfm;
        public uint scep;
        public uint bdid;
        public ulong ecid;
        public uint ibfl;
        public IntPtr srnm;
        public IntPtr imei;
        public IntPtr srtg;
        public IntPtr serial_string;
        public IntPtr ap_nonce;
        public uint ap_nonce_size;
        public IntPtr sep_nonce;
        public uint sep_nonce_size;
    }

    /// <summary>随包的 libirecovery（Windows x64）导出接口。</summary>
    private static class IrecoveryNative
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibraryW(string path);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_init", ExactSpelling = true)]
        public static extern void irecv_init();

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_open_with_ecid", ExactSpelling = true)]
        public static extern int irecv_open_with_ecid(out IntPtr client, ulong ecid);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_getenv", ExactSpelling = true, CharSet = CharSet.Ansi)]
        public static extern int irecv_getenv(IntPtr client, string variable, out IntPtr value);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_get_device_info", ExactSpelling = true)]
        public static extern IntPtr irecv_get_device_info(IntPtr client);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_get_mode", ExactSpelling = true)]
        public static extern int irecv_get_mode(IntPtr client, out int mode);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_setenv", ExactSpelling = true, CharSet = CharSet.Ansi)]
        public static extern int irecv_setenv(IntPtr client, string variable, string value);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_saveenv", ExactSpelling = true)]
        public static extern int irecv_saveenv(IntPtr client);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_reboot", ExactSpelling = true)]
        public static extern int irecv_reboot(IntPtr client);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_strerror", ExactSpelling = true)]
        public static extern IntPtr irecv_strerror(int error);

        [DllImport("irecovery.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "irecv_close", ExactSpelling = true)]
        public static extern void irecv_close(IntPtr client);

        [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "free", ExactSpelling = true)]
        public static extern void free(IntPtr ptr);
    }

    private static string Get(Dictionary<string, string> dict, string key)
        => dict.TryGetValue(key, out var v) ? v : "";

    private static Dictionary<string, string> Parse(string text)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var key = line[..idx].Trim();
            var val = line[(idx + 1)..].Trim();
            if (key.Length == 0) continue;
            dict[key] = val;
        }
        return dict;
    }

}
