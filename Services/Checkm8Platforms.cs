using System;

namespace iMag.Services;

/// <summary>
/// A6/A5 世代 checkm8 平台常量。
/// 一行 = 一个 (SoC, iBoot) 组合；数据来自 gaster 的 checkm8_check_usb_device()。
/// 这里只收录 ARMv7 路径（payload_dest 存在）的芯片 —— A7 之后是 TTBR0 ROP 那一套，另做。
/// </summary>
public sealed record Checkm8PlatformProfile
{
    public required string Platform { get; init; }   // "A6-8950-iBoot-1145.3"
    public required string Srtg { get; init; }       // " SRTG:[iBoot-1145.3]"，注意前导空格
    public required uint Cpid { get; init; }

    /// <summary>large_leak 次数；0 表示该平台走 hole 路径</summary>
    public required int LargeLeak { get; init; }

    /// <summary>hole 次数；0 表示不用</summary>
    public required int Hole { get; init; }

    public required int OverwritePad { get; init; }

    public required uint MemcpyAddr { get; init; }
    public required uint GUsbSerialNumber { get; init; }
    public required uint DfuHandleRequest { get; init; }
    public required uint PayloadDest { get; init; }
    public required uint UsbCoreDoTransfer { get; init; }
    public required uint DfuHandleBusReset { get; init; }
    public required uint InsecureMemoryBase { get; init; }
    public required uint HandleInterfaceRequest { get; init; }
    public required uint UsbCreateStringDescriptor { get; init; }
    public required uint UsbSerialNumberStringDescriptor { get; init; }

    /// <summary>是否走 large_leak（否则是 hole）路径</summary>
    public bool IsLargeLeak => LargeLeak > 0;

    /// <summary>展示用名称</summary>
    public string DisplayName => Platform;
}

public static class Checkm8Platforms
{
    /// <summary>
    /// 已知平台表。加机型只改这里。
    /// 顺序无关，Resolve 用 SRTG 子串匹配。
    /// </summary>
    public static readonly Checkm8PlatformProfile[] All = new[]
    {
        // ---- A6 ----
        new Checkm8PlatformProfile
        {
            Platform = "A6-8950-iBoot-1145.3", Srtg = " SRTG:[iBoot-1145.3]", Cpid = 0x8950,
            LargeLeak = 659, Hole = 0, OverwritePad = 0x640,
            MemcpyAddr = 0x9ACC, GUsbSerialNumber = 0x10061F80, DfuHandleRequest = 0x10061A24,
            PayloadDest = 0x10079800, UsbCoreDoTransfer = 0x7621, DfuHandleBusReset = 0x10061A3C,
            InsecureMemoryBase = 0x10000000, HandleInterfaceRequest = 0x8161,
            UsbCreateStringDescriptor = 0x7C55, UsbSerialNumberStringDescriptor = 0x100600D8,
        },
        new Checkm8PlatformProfile
        {
            Platform = "A6X-8955-iBoot-1145.3.3", Srtg = " SRTG:[iBoot-1145.3.3]", Cpid = 0x8955,
            LargeLeak = 659, Hole = 0, OverwritePad = 0x640,
            MemcpyAddr = 0x9B0C, GUsbSerialNumber = 0x10061F80, DfuHandleRequest = 0x10061A24,
            PayloadDest = 0x10079800, UsbCoreDoTransfer = 0x7661, DfuHandleBusReset = 0x10061A3C,
            InsecureMemoryBase = 0x10000000, HandleInterfaceRequest = 0x81A1,
            UsbCreateStringDescriptor = 0x7C95, UsbSerialNumberStringDescriptor = 0x100600D8,
        },
        new Checkm8PlatformProfile
        {
            Platform = "A5-8947-iBoot-1458.2", Srtg = " SRTG:[iBoot-1458.2]", Cpid = 0x8947,
            LargeLeak = 626, Hole = 0, OverwritePad = 0x660,
            MemcpyAddr = 0x9A3C, GUsbSerialNumber = 0x3402DDF8, DfuHandleRequest = 0x3402D92C,
            PayloadDest = 0x34039800, UsbCoreDoTransfer = 0x79ED, DfuHandleBusReset = 0x3402D944,
            InsecureMemoryBase = 0x34000000, HandleInterfaceRequest = 0x7BC9,
            UsbCreateStringDescriptor = 0x72A9, UsbSerialNumberStringDescriptor = 0x3402C2DA,
        },

        // ---- A5 世代（hole 路径，pwn 的 spray 循环写法不同） ----
        new Checkm8PlatformProfile
        {
            Platform = "A5-7002-iBoot-2098.0.0.2.4", Srtg = " SRTG:[iBoot-2098.0.0.2.4]", Cpid = 0x7002,
            LargeLeak = 0, Hole = 0, OverwritePad = 0x500,
            MemcpyAddr = 0x89F4, GUsbSerialNumber = 0x46005958, DfuHandleRequest = 0x46005898,
            PayloadDest = 0x46007800, UsbCoreDoTransfer = 0x6E59, DfuHandleBusReset = 0x460058B0,
            InsecureMemoryBase = 0x46018000, HandleInterfaceRequest = 0x7081,
            UsbCreateStringDescriptor = 0x6745, UsbSerialNumberStringDescriptor = 0x4600034A,
        },
        new Checkm8PlatformProfile
        {
            Platform = "A5X-8002-iBoot-2651.0.0.1.31", Srtg = " SRTG:[iBoot-2651.0.0.1.31]", Cpid = 0x8002,
            LargeLeak = 0, Hole = 5, OverwritePad = 0x5C0,
            MemcpyAddr = 0xB6F8, GUsbSerialNumber = 0x48802AB8, DfuHandleRequest = 0x48806344,
            PayloadDest = 0x48806E00, UsbCoreDoTransfer = 0x9411, DfuHandleBusReset = 0x4880635C,
            InsecureMemoryBase = 0x48818000, HandleInterfaceRequest = 0x95F1,
            UsbCreateStringDescriptor = 0x8CA5, UsbSerialNumberStringDescriptor = 0x4880037A,
        },
        new Checkm8PlatformProfile
        {
            Platform = "A5X-8004-iBoot-2651.0.0.3.3", Srtg = " SRTG:[iBoot-2651.0.0.3.3]", Cpid = 0x8004,
            LargeLeak = 0, Hole = 5, OverwritePad = 0x5C0,
            MemcpyAddr = 0xA884, GUsbSerialNumber = 0x48802AE8, DfuHandleRequest = 0x48806384,
            PayloadDest = 0x48806E00, UsbCoreDoTransfer = 0x85A1, DfuHandleBusReset = 0x4880639C,
            InsecureMemoryBase = 0x48818000, HandleInterfaceRequest = 0x877D,
            UsbCreateStringDescriptor = 0x7E35, UsbSerialNumberStringDescriptor = 0x488003CA,
        },
    };

    /// <summary>
    /// 从 DFU 序列号解析平台。认不出返回 null —— 不要拿默认值硬套。
    /// 典型输入：CPID:8950 ... SRTG:[iBoot-1145.3]
    /// </summary>
    public static Checkm8PlatformProfile? Resolve(string? dfuSerial)
    {
        if (string.IsNullOrEmpty(dfuSerial)) return null;
        foreach (var p in All)
            if (dfuSerial.Contains(p.Srtg, StringComparison.Ordinal))
                return p;
        return null;
    }

    /// <summary>从序列号里取 ECID（纯展示用）</summary>
    public static string? TryGetEcid(string? dfuSerial)
    {
        if (string.IsNullOrEmpty(dfuSerial)) return null;
        const string tag = "ECID:";
        int i = dfuSerial.IndexOf(tag, StringComparison.Ordinal);
        if (i < 0) return null;
        int s = i + tag.Length;
        int e = s;
        while (e < dfuSerial.Length && Uri.IsHexDigit(dfuSerial[e])) e++;
        return e > s ? dfuSerial[s..e] : null;
    }
}
