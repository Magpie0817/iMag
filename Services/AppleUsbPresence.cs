using System;
using System.Runtime.InteropServices;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 极快的 Apple USB 物理存在检查（DFU / 恢复 / 正常模式）。
///
/// 故意不查询 WinRT DeviceInformation（它在部分机器上会在拔线瞬间卡住/返回旧结果），
/// 也不启动 irecovery.exe；只枚举 Windows USB 类设备节点，并顺带复用 WinUsbDfu 的设备接口枚举。
/// 任何查询异常都按“仍连接”处理，宁可慢一点也不能在设备还连着时误判拔线。
/// </summary>
internal static class AppleUsbPresence
{
    private static readonly Guid UsbClassGuid = new("36fc9e60-c465-11cf-8056-444553540000");
    private static readonly ushort[] DfuRecoveryPids = { 0x1222, 0x1227, 0x1281, 0x1283 };

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public int DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    /// <summary>当前总线上是否还有 Apple DFU / Recovery 设备。查询过程不等待任何外部进程。</summary>
    internal static bool HasDfuOrRecoveryDevice()
    {
        bool queryFailed = false;

        try
        {
            if (HasUsbClassDfuOrRecovery()) return true;
        }
        catch { queryFailed = true; }

        try
        {
            if (WinUsbDfu.Enumerate().Count > 0) return true;
        }
        catch { queryFailed = true; }

        // 任何一路查询失败都保守地认为仍连接，避免驱动/系统抖动时误踢用户。
        return queryFailed;
    }

    /// <summary>
    /// 指定的正常模式设备是否仍以 USB 设备节点存在（按 UDID 匹配 PnP 实例 ID）。
    /// 只用于正常拔线时的快速初筛；Wi-Fi 是否还有连接由调用方再枚举 usbmux 确认。
    /// </summary>
    internal static bool HasNormalDevice(string? udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return false;
        // 新版设备的 UDID 可能带连字符，而 PnP 实例 ID 里不会带，比较前统一去掉。
        string idNeedle = udid.Trim().Replace("-", "");
        if (idNeedle.Length == 0) return false;

        Guid classGuid = UsbClassGuid;
        IntPtr set = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, 0x02);
        if (set == new IntPtr(-1))
            throw new InvalidOperationException("SetupDiGetClassDevsW failed: " + Marshal.GetLastWin32Error());

        try
        {
            for (uint i = 0; i < 400; i++)
            {
                var info = new SP_DEVINFO_DATA();
                info.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                if (!SetupDiEnumDeviceInfo(set, i, ref info)) break;

                var id = new StringBuilder(1024);
                if (!SetupDiGetDeviceInstanceIdW(set, ref info, id, (uint)id.Capacity, out _))
                    continue;

                string instanceId = id.ToString();
                if (IsAppleDfuOrRecovery(instanceId)) continue;
                if (instanceId.IndexOf("VID_05AC", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    instanceId.Replace("-", "").IndexOf(idNeedle, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return false;
    }

    /// <summary>
    /// 当前是否有任意一台正常模式 Apple 移动设备（用于接入瞬间显示“正在连接设备”）。
    /// 只认 UDID 形式的 PnP 实例（40 位或 24 位十六进制），避免把 Apple 键盘/鼠标等外设当成手机。
    /// </summary>
    internal static bool HasAnyNormalDevice()
    {
        Guid classGuid = UsbClassGuid;
        IntPtr set = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, 0x02);
        if (set == new IntPtr(-1))
            throw new InvalidOperationException("SetupDiGetClassDevsW failed: " + Marshal.GetLastWin32Error());

        try
        {
            for (uint i = 0; i < 400; i++)
            {
                var info = new SP_DEVINFO_DATA();
                info.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                if (!SetupDiEnumDeviceInfo(set, i, ref info)) break;

                var id = new StringBuilder(1024);
                if (!SetupDiGetDeviceInstanceIdW(set, ref info, id, (uint)id.Capacity, out _))
                    continue;

                string instanceId = id.ToString();
                if (instanceId.IndexOf("VID_05AC", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (IsAppleDfuOrRecovery(instanceId)) continue;

                int slash = instanceId.LastIndexOf('\\');
                string tail = slash >= 0 ? instanceId.Substring(slash + 1) : instanceId;
                string normalized = tail.Replace("-", "");
                if (normalized.Length != 24 && normalized.Length != 40) continue;

                bool hex = true;
                for (int c = 0; c < normalized.Length; c++)
                {
                    if (!Uri.IsHexDigit(normalized[c]))
                    {
                        hex = false;
                        break;
                    }
                }
                if (hex) return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return false;
    }

    private static bool HasUsbClassDfuOrRecovery()
    {
        Guid classGuid = UsbClassGuid;
        IntPtr set = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, 0x02);
        if (set == new IntPtr(-1))
            throw new InvalidOperationException("SetupDiGetClassDevsW failed: " + Marshal.GetLastWin32Error());

        try
        {
            for (uint i = 0; i < 400; i++)
            {
                var info = new SP_DEVINFO_DATA();
                info.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                if (!SetupDiEnumDeviceInfo(set, i, ref info)) break;

                var id = new StringBuilder(1024);
                if (!SetupDiGetDeviceInstanceIdW(set, ref info, id, (uint)id.Capacity, out _))
                    continue;
                if (IsAppleDfuOrRecovery(id.ToString())) return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return false;
    }

    private static bool IsAppleDfuOrRecovery(string instanceId)
    {
        if (instanceId.IndexOf("VID_05AC", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        foreach (ushort pid in DfuRecoveryPids)
        {
            string needle = "PID_" + pid.ToString("X4");
            if (instanceId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }
}
