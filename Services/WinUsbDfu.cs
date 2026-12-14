using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace iMag.Services;

/// <summary>
/// 直接走 WinUSB API 访问 DFU 设备。
///
/// 不用 libusb 的原因：libusb 在 Windows 上靠设备接口 GUID 找设备，
/// 苹果自带驱动和 libusbK 各自注册的 GUID 都不一样，匹配不上就崩或者打不开。
/// WinUSB 这条路对着设备路径直接 CreateFile，再 <see cref="WinUsb_Initialize"/>，
/// 由 libusbK.dll（随驱动安装，自带 WinUSB 兼容层）完成后续 IOCTL。
///
/// limera1n 需要「传一次 0x800 并在中途掐断」，这里用
/// <see cref="WinUsb_SetPipePolicy"/> 把控制管道（pipe 0）的传输超时设成 10 毫秒，
/// 超时后驱动会取消这次传输 —— 与 macOS 上 abort pipe 0 等效。
/// </summary>
internal static class WinUsbDfu
{
    public const ushort AppleVid = 0x05AC;

    /// <summary>DFU 模式的 PID。</summary>
    private static readonly ushort[] DfuPids = { 0x1227, 0x1222 };

    /// <summary>Recovery / WTF 模式的 PID（只用来识别设备存在，不能用 DFU 协议发文件）。</summary>
    private static readonly ushort[] RecoveryPids = { 0x1281, 0x1283 };

    /// <summary>所有会关注的 PID。</summary>
    private static readonly ushort[] WatchPids = { 0x1227, 0x1222, 0x1281, 0x1283 };

    /// <summary>GUID_DEVINTERFACE_USB_DEVICE，所有 USB 设备节点都注册了这个接口。</summary>
    private static readonly Guid UsbDeviceInterface = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    private const int DIGCF_PRESENT = 0x02;
    private const int DIGCF_DEVICEINTERFACE = 0x10;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    private const int ERROR_IO_PENDING = 997;
    private const int ERROR_IO_INCOMPLETE = 996;
    private const int ERROR_OPERATION_ABORTED = 995;

    /// <summary>PIPE_TRANSFER_TIMEOUT，只对 pipe 0（控制管道）有意义。</summary>
    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;

    /// <summary>设备和路径的对应关系（InstanceId 里带着 CPID / ECID / SRTG / PWND）。</summary>
    public sealed class Device
    {
        public string Path { get; init; } = "";
        public string InstanceId { get; init; } = "";
        public ushort Pid { get; init; }

        /// <summary>DFU / Recovery。</summary>
        public string Mode =>
            Array.IndexOf(DfuPids, Pid) >= 0 ? "DFU" :
            Array.IndexOf(RecoveryPids, Pid) >= 0 ? "Recovery" : "";

        /// <summary>已经过漏洞利用（串口带 PWND:[]）。</summary>
        public bool Pwned => InstanceId.Contains("PWND:[", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ 枚举

    /// <summary>列出所有 Apple DFU 接口。没有设备时返回空表。</summary>
    public static List<Device> Enumerate()
    {
        var list = new List<Device>();
        var guid = UsbDeviceInterface;
        IntPtr set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1)) return list;

        try
        {
            var did = new SpDeviceInterfaceData();
            did.cbSize = Marshal.SizeOf<SpDeviceInterfaceData>();

            for (int i = 0; ; i++)
            {
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref did)) break;

                // 第一次调用只问大小，返回 false + ERROR_INSUFFICIENT_BUFFER 是正常现象
                SetupDiGetDeviceInterfaceDetailW(set, ref did, IntPtr.Zero, 0, out int need, IntPtr.Zero);
                if (need <= 0) continue;

                IntPtr buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref did, buf, need, out _, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(buf + 4) ?? "";

                    if (path.IndexOf("vid_05ac", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    ushort pid = 0;
                    foreach (var p in WatchPids)
                        if (path.IndexOf("pid_" + p.ToString("x4"), StringComparison.OrdinalIgnoreCase) >= 0) pid = p;
                    if (pid == 0) continue;

                    list.Add(new Device { Path = path, InstanceId = InstanceFromPath(path), Pid = pid });
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        return list;
    }

    /// <summary>诊断：把 USB 设备接口的枚举过程原样写出来。</summary>
    public static string Diagnose()
    {
        var sb = new StringBuilder();
        var guid = UsbDeviceInterface;
        IntPtr set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        sb.AppendLine($"set={set} err={Marshal.GetLastWin32Error()}");
        if (set == new IntPtr(-1)) return sb.ToString();

        try
        {
            var did = new SpDeviceInterfaceData();
            did.cbSize = Marshal.SizeOf<SpDeviceInterfaceData>();
            sb.AppendLine($"cbSize={did.cbSize}");

            for (int i = 0; i < 400; i++)
            {
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref did))
                {
                    sb.AppendLine($"stop at {i} err={Marshal.GetLastWin32Error()}");
                    break;
                }

                SetupDiGetDeviceInterfaceDetailW(set, ref did, IntPtr.Zero, 0, out int need, IntPtr.Zero);
                if (need <= 0)
                {
                    sb.AppendLine($"[{i}] detail size fail err={Marshal.GetLastWin32Error()}");
                    continue;
                }

                IntPtr buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref did, buf, need, out _, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(buf + 4) ?? "";
                    if (path.IndexOf("vid_05ac", StringComparison.OrdinalIgnoreCase) >= 0)
                        sb.AppendLine($"[{i}] {path}");
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        return sb.ToString();
    }

    /// <summary>
    /// 从设备路径还原 InstanceId：
    /// \\?\usb#vid_05ac&amp;pid_1227#cpid:8930_..._srtg:[iboot-574.4]#{guid}
    /// → USB\VID_05AC&amp;PID_1227\CPID:8930_..._SRTG:[IBOOT-574.4]
    /// </summary>
    private static string InstanceFromPath(string path)
    {
        int at = path.IndexOf("usb#", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return "";
        string tail = path[(at + 4)..];
        int guid = tail.LastIndexOf('#');
        if (guid > 0) tail = tail[..guid];
        return "USB\\" + tail.Replace('#', '\\').ToUpperInvariant();
    }

    // ------------------------------------------------------------------ 会话

    /// <summary>一次打开的设备会话。用完必须 Dispose。</summary>
    public sealed class Session : IDisposable
    {
        /// <summary>设备当前挂的是哪套驱动。两套 DLL 导出同名函数，但只认自己的驱动。</summary>
        private enum Backend { None, WinUsb, LibusbK }

        private IntPtr _file = new(-1);
        private IntPtr _wu = IntPtr.Zero;
        private Backend _backend = Backend.None;

        public bool IsOpen => _wu != IntPtr.Zero;

        /// <summary>打开设备。失败时 <paramref name="error"/> 给出说明（含 Win32 码）。</summary>
        public static Session? Open(Device dev, out string error)
        {
            error = "";
            IntPtr file = CreateFileW(dev.Path, GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED, IntPtr.Zero);

            if (file == new IntPtr(-1))
            {
                error = "CreateFile 失败 " + Marshal.GetLastWin32Error();
                return null;
            }

            // 先试系统的 winusb.dll（我们的 inf 把设备装成 WINUSB 服务），
            // 不行再退回 libusbK.dll（旧版 WinRa1n / Zadig 装出来的驱动）。
            IntPtr wu;
            Backend backend;
            if (WinUsb_Initialize(file, out wu))
            {
                backend = Backend.WinUsb;
            }
            else
            {
                int winusbErr = Marshal.GetLastWin32Error();
                if (LibusbK_Initialize(file, out wu))
                {
                    backend = Backend.LibusbK;
                }
                else
                {
                    error = "WinUsb_Initialize 失败 " + winusbErr +
                            "，libusbK 也不认 " + Marshal.GetLastWin32Error();
                    CloseHandle(file);
                    return null;
                }
            }

            return new Session { _file = file, _wu = wu, _backend = backend };
        }

        /// <summary>设控制管道的传输超时（毫秒）。limera1n 的触发点就是这里设 10。</summary>
        public bool SetTimeout(uint milliseconds)
        {
            if (_wu == IntPtr.Zero) return false;
            var value = BitConverter.GetBytes(milliseconds);
            uint len = (uint)value.Length;
            return _backend == Backend.WinUsb
                ? WinUsb_SetPipePolicy(_wu, 0, PIPE_TRANSFER_TIMEOUT, len, value)
                : LibusbK_SetPipePolicy(_wu, 0, PIPE_TRANSFER_TIMEOUT, len, value);
        }

        /// <summary>
        /// 发一次控制传输。返回实际字节数；失败返回 -1，<paramref name="win32"/> 给错误码
        /// （121 = ERROR_SEM_TIMEOUT，正是 limera1n 要的「中途掐断」）。
        /// </summary>
        public int Control(byte requestType, byte request, ushort value, ushort index,
            byte[]? data, ushort length, out int win32)
        {
            win32 = 0;
            if (_wu == IntPtr.Zero) { win32 = 6; return -1; }

            // WinUSB 不接受空指针，零长度请求也给一块有效缓冲
            var buffer = data ?? new byte[1];
            var packet = new WinUsbSetupPacket
            {
                RequestType = requestType,
                Request = request,
                Value = value,
                Index = index,
                Length = length,
            };

            bool ok = _backend == Backend.WinUsb
                ? WinUsb_ControlTransfer(_wu, packet, buffer, length, out uint transferred, IntPtr.Zero)
                : LibusbK_ControlTransfer(_wu, packet, buffer, length, out transferred, IntPtr.Zero);

            if (!ok)
            {
                win32 = Marshal.GetLastWin32Error();
                return -1;
            }
            return (int)transferred;
        }

        /// <summary>
        /// 异步发一次控制传输，<paramref name="milliseconds"/> 毫秒后由主机侧取消。
        ///
        /// 与 libusb 的 timeout 完全等价（libusb 在 Windows 上也是计时后 CancelIoEx）：
        /// 请求已经在总线上、设备正在收数据，主机这时撤掉 URB —— limera1n 要的就是这个瞬间。
        /// 返回 true 表示确实在传输途中被中止。
        /// </summary>
        public bool AbortAfter(byte requestType, byte request, byte[] data, ushort length,
            double milliseconds, out string detail, out bool completed)
        {
            detail = "";
            completed = false;
            if (_wu == IntPtr.Zero) { detail = "设备未打开"; return false; }

            IntPtr evt = CreateEventW(IntPtr.Zero, true, false, null);
            if (evt == IntPtr.Zero) { detail = "CreateEvent 失败 " + Marshal.GetLastWin32Error(); return false; }

            var packet = new WinUsbSetupPacket
            {
                RequestType = requestType,
                Request = request,
                Value = 0,
                Index = 0,
                Length = length,
            };
            var ov = new NativeOverlapped { EventHandle = evt };

            try
            {
                uint done;
                bool started = _backend == Backend.WinUsb
                    ? WinUsb_ControlTransferAsync(_wu, packet, data, length, out done, ref ov)
                    : LibusbK_ControlTransferAsync(_wu, packet, data, length, out done, ref ov);

                if (started)
                {
                    detail = $"传输在 {milliseconds} ms 内就完成了（未中止），字节 {done}";
                    completed = true;
                    return false;
                }

                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING)
                {
                    detail = "发起传输失败 win32=" + err;
                    return false;
                }

                // 中止窗口只有一毫秒量级，Thread.Sleep 的精度根本不够，这里忙等。
                // IMAG_LIMERA1N_ABORT_STYLE=legacy 时退回最早跑通的那版（Sleep + 阻塞等），用于对照。
                bool legacy = string.Equals(Environment.GetEnvironmentVariable("IMAG_LIMERA1N_ABORT_STYLE"),
                    "legacy", StringComparison.OrdinalIgnoreCase);
                double elapsed;
                if (legacy)
                {
                    Thread.Sleep((int)milliseconds);
                    elapsed = milliseconds;
                }
                else
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (clock.Elapsed.TotalMilliseconds < milliseconds)
                        Thread.SpinWait(40);
                    elapsed = clock.Elapsed.TotalMilliseconds;
                }

                bool cancelled = CancelIoEx(_file, ref ov);
                int cancelErr = cancelled ? 0 : Marshal.GetLastWin32Error();

                // 取消后设备可能赖着不回 URB，这里最多等 3 秒，绝不无限挂住。
                bool ok = false;
                uint transferred = 0;
                int last = 0;
                if (legacy)
                {
                    ok = GetOverlappedResult(_file, ref ov, out transferred, true);
                    last = Marshal.GetLastWin32Error();
                }
                else
                {
                    for (int i = 0; i < 300; i++)
                    {
                        ok = GetOverlappedResult(_file, ref ov, out transferred, false);
                        last = Marshal.GetLastWin32Error();
                        if (ok || last != ERROR_IO_INCOMPLETE) break;
                        Thread.Sleep(10);
                    }
                }

                detail = $"elapsed={elapsed:F2}ms cancelled={cancelled} transferred={transferred} " +
                         $"win32={last} cancelErr={cancelErr}";
                // ok + 满字节数：传输自己跑完了（取消晚了），这一档就是数据阶段的时长上界
                if (ok && transferred >= length) completed = true;
                return !ok && last == ERROR_OPERATION_ABORTED;
            }
            finally
            {
                CloseHandle(evt);
            }
        }

        public void Dispose()
        {
            if (_wu != IntPtr.Zero)
            {
                if (_backend == Backend.WinUsb) WinUsb_Free(_wu);
                else if (_backend == Backend.LibusbK) LibusbK_Free(_wu);
                _wu = IntPtr.Zero;
            }
            if (_file != new IntPtr(-1)) { CloseHandle(_file); _file = new IntPtr(-1); }
        }
    }

    // ------------------------------------------------------------------ P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WinUsbSetupPacket
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, int flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, int memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData,
        int deviceInterfaceDetailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    // 两套后端导出完全同名的 WinUSB 函数，但各自只认自己装的驱动：
    //   winusb.dll（系统）  → winusb.sys，我们的 imagdfu.inf 装的就是它
    //   libusbK.dll         → libusbK.sys，WinRa1n / Zadig 装的旧驱动
    // 系统 winusb.dll 对 libusbK 设备返回 122（ERROR_CALL_NOT_IMPLEMENTED），反过来也一样。
    private const string Wu = "winusb.dll";
    private const string Lk = "libusbK.dll";

    [DllImport(Wu, SetLastError = true)]
    private static extern bool WinUsb_Initialize(IntPtr deviceHandle, out IntPtr interfaceHandle);

    [DllImport(Wu, SetLastError = true)]
    private static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport(Wu, SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId,
        uint policyType, uint valueLength, byte[] value);

    [DllImport(Wu, EntryPoint = "WinUsb_ControlTransfer", SetLastError = true)]
    private static extern bool WinUsb_ControlTransfer(IntPtr interfaceHandle, WinUsbSetupPacket setupPacket,
        byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

    [DllImport(Wu, EntryPoint = "WinUsb_ControlTransfer", SetLastError = true)]
    private static extern bool WinUsb_ControlTransferAsync(IntPtr interfaceHandle, WinUsbSetupPacket setupPacket,
        byte[] buffer, uint bufferLength, out uint lengthTransferred, ref NativeOverlapped overlapped);

    [DllImport(Wu, SetLastError = true)]
    private static extern bool WinUsb_ResetPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport(Lk, EntryPoint = "WinUsb_Initialize", SetLastError = true)]
    private static extern bool LibusbK_Initialize(IntPtr deviceHandle, out IntPtr interfaceHandle);

    [DllImport(Lk, EntryPoint = "WinUsb_Free", SetLastError = true)]
    private static extern bool LibusbK_Free(IntPtr interfaceHandle);

    [DllImport(Lk, EntryPoint = "WinUsb_SetPipePolicy", SetLastError = true)]
    private static extern bool LibusbK_SetPipePolicy(IntPtr interfaceHandle, byte pipeId,
        uint policyType, uint valueLength, byte[] value);

    [DllImport(Lk, EntryPoint = "WinUsb_ControlTransfer", SetLastError = true)]
    private static extern bool LibusbK_ControlTransfer(IntPtr interfaceHandle, WinUsbSetupPacket setupPacket,
        byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

    [DllImport(Lk, EntryPoint = "WinUsb_ControlTransfer", SetLastError = true)]
    private static extern bool LibusbK_ControlTransferAsync(IntPtr interfaceHandle, WinUsbSetupPacket setupPacket,
        byte[] buffer, uint bufferLength, out uint lengthTransferred, ref NativeOverlapped overlapped);

    [DllImport(Lk, EntryPoint = "WinUsb_ResetPipe", SetLastError = true)]
    private static extern bool LibusbK_ResetPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr eventAttributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr file, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(IntPtr file, ref NativeOverlapped overlapped,
        out uint transferred, bool wait);
}
