using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace iMag.Services;

/// <summary>
/// 从 Windows USB 栈读取已连接 Apple 设备（VID 0x05AC）所在 USB 端口的电流/电压，估算充电功率。
/// 这是「充电功率」的主数据源（见 LibiMobileDeviceService.ApplyWindowsChargingPower）；
/// libimobiledevice 取到的电池电流作为兜底。
///
/// 重要说明：标准 Windows 在无内核驱动时无法读取「实时瞬时电流」，本类取的是端口能力电流
/// （USB2.0 端口≈500mA、USB3.0+ 端口≈900mA）× 假定电压 5V 的估算值。
/// 若某机型 libimobiledevice 能给出真实电池电流，则由调用方在 Windows 读取失败时使用。
///
/// 实现遵循微软 USBView 样例：SetupAPI 枚举 USB hub 设备接口 → CreateFile 打开 hub →
/// IOCTL_USB_GET_NODE_INFORMATION 取端口数 → 逐端口 IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX
/// 取连接设备描述符（含 VID/PID 与速率）。
/// </summary>
public static class UsbPowerReader
{
    private static readonly Guid GuidDevInterfaceUsbHub =
        new("F18A0E88-C30C-11D0-8815-00A0C906BED8");

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint IOCTL_USB_GET_NODE_INFORMATION = 0x220408;
    private const uint IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX = 0x22040C;

    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private const int USB_CONNECTION_STATUS_DEVICE_CONNECTED = 1;
    private const int APPLE_USB_VID = 0x05AC;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct USB_DEVICE_DESCRIPTOR
    {
        public byte bLength;
        public byte bDescriptorType;
        public ushort bcdUSB;
        public byte bDeviceClass;
        public byte bDeviceSubClass;
        public byte bDeviceProtocol;
        public byte bMaxPacketSize0;
        public ushort idVendor;
        public ushort idProduct;
        public ushort bcdDevice;
        public byte iManufacturer;
        public byte iProduct;
        public byte iSerialNumber;
        public byte bNumConfigurations;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USB_NODE_CONNECTION_INFORMATION_EX
    {
        public uint ConnectionIndex;
        public USB_DEVICE_DESCRIPTOR DeviceDescriptor;
        public byte CurrentConfigurationValue;
        public byte Speed;
        public byte DeviceIsHub;
        public ushort DeviceAddress;
        public uint NumberOfOpenPipes;
        public int ConnectionStatus;
    }

    [DllImport("setupapi", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[] inBuffer, int nInBufferSize,
        byte[] outBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    public sealed class UsbPowerResult
    {
        public bool Success;
        public double CurrentMA;
        public double VoltageV = 5.0;
        public double PowerW => CurrentMA / 1000.0 * VoltageV;
        public string? Source;
        public string? Detail;
    }

    /// <summary>
    /// 枚举本机所有 USB hub，找出连接在端口上的 Apple 设备（VID 0x05AC），
    /// 依端口速率给出端口能力电流（USB3+=900mA，USB2=500mA）×5V 估算充电功率。
    /// 任何失败都返回 Success=false（调用方回退 libimobiledevice 值）。
    /// </summary>
    public static UsbPowerResult GetAppleDevicePower()
    {
        var result = new UsbPowerResult();
        IntPtr devInfo = IntPtr.Zero;
        try
        {
            var hubGuid = GuidDevInterfaceUsbHub;
            devInfo = SetupDiGetClassDevs(
                ref hubGuid, null, IntPtr.Zero,
                DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == IntPtr.Zero || IsInvalid(devInfo))
                return Fail(result, "SetupDiGetClassDevs 失败");

            uint index = 0;
            while (true)
            {
                var iface = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };
                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero,
                        ref hubGuid, index++, ref iface))
                    break;

                string? path = GetInterfaceDetailPath(devInfo, iface);
                if (path == null) continue;

                using var hub = CreateFile(path, GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (hub.IsInvalid) continue;

                int portCount = GetHubPortCount(hub);
                for (int p = 1; p <= portCount; p++)
                {
                    if (!TryGetConnectionInfo(hub, p, out var conn)) continue;
                    if (conn.ConnectionStatus != USB_CONNECTION_STATUS_DEVICE_CONNECTED) continue;
                    if (conn.DeviceIsHub != 0) continue; // v1 不递归下游 hub
                    if (conn.DeviceDescriptor.idVendor != APPLE_USB_VID) continue;

                    // 找到 Apple 设备：按速率估算端口能力电流
                    int currentMA = conn.Speed >= 4 ? 900 : 500;
                    result.Success = true;
                    result.CurrentMA = currentMA;
                    result.Source = "Windows USB 端口估算";
                    result.Detail = $"port={p} speed={conn.Speed} " +
                                    $"vid={conn.DeviceDescriptor.idVendor:X4} " +
                                    $"pid={conn.DeviceDescriptor.idProduct:X4}";
                    return result;
                }
            }

            return Fail(result, "未找到连接的 Apple USB 设备");
        }
        catch (Exception ex)
        {
            return Fail(result, "异常:" + ex.Message);
        }
        finally
        {
            if (devInfo != IntPtr.Zero) SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static bool IsInvalid(IntPtr h) => h == new IntPtr(-1);

    private static UsbPowerResult Fail(UsbPowerResult r, string msg)
    {
        r.Success = false;
        r.Detail = msg;
        return r;
    }

    private static string? GetInterfaceDetailPath(IntPtr devInfo, SP_DEVICE_INTERFACE_DATA iface)
    {
        // 第一次调用拿所需缓冲区大小（detail=NULL, size=0）
        SetupDiGetDeviceInterfaceDetail(devInfo, ref iface, IntPtr.Zero, 0, out uint needed, IntPtr.Zero);
        int err = Marshal.GetLastWin32Error();
        if (err != 0 && err != ERROR_INSUFFICIENT_BUFFER) return null;
        if (needed == 0) return null;

        IntPtr buf = IntPtr.Zero;
        try
        {
            buf = Marshal.AllocHGlobal((int)needed);
            // SP_DEVICE_INTERFACE_DETAIL_DATA.cbSize：x64=8，x86=6
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref iface, buf, needed, out _, IntPtr.Zero))
                return null;
            // DevicePath 位于结构体偏移 4
            return Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
        }
    }

    private static int GetHubPortCount(SafeFileHandle hub)
    {
        // USB_NODE_INFORMATION：NodeType(int) + HubInformation（含 USB_HUB_DESCRIPTOR）。
        // bPorts(端口数) 位于偏移 5：NodeType[0..3] + bDescriptorType[4] + bPorts[5]。
        var buf = new byte[32];
        BitConverter.GetBytes(0).CopyTo(buf, 0); // NodeType = UsbHub(0)
        if (!DeviceIoControl(hub, IOCTL_USB_GET_NODE_INFORMATION,
                buf, buf.Length, buf, buf.Length, out _, IntPtr.Zero))
            return 0;
        return buf[5];
    }

    private static bool TryGetConnectionInfo(SafeFileHandle hub, int port, out USB_NODE_CONNECTION_INFORMATION_EX conn)
    {
        conn = default;
        int size = Marshal.SizeOf<USB_NODE_CONNECTION_INFORMATION_EX>();
        var buf = new byte[size + 256]; // 多留空间容纳末尾 PipeList
        BitConverter.GetBytes(port).CopyTo(buf, 0); // 首字段 ConnectionIndex（1-based）
        if (!DeviceIoControl(hub, IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX,
                buf, buf.Length, buf, buf.Length, out _, IntPtr.Zero))
            return false;

        GCHandle h = GCHandle.Alloc(buf, GCHandleType.Pinned);
        try
        {
            conn = Marshal.PtrToStructure<USB_NODE_CONNECTION_INFORMATION_EX>(h.AddrOfPinnedObject());
            return true;
        }
        finally
        {
            h.Free();
        }
    }
}
