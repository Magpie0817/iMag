using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.Usbmuxd;

namespace iMag.Services;

/// <summary>设备的物理连接方式。</summary>
public enum DeviceConnectionKind
{
    /// <summary>USB 线连接。</summary>
    Usb,
    /// <summary>Wi-Fi / 网络连接（数据线拔掉后仍能访问）。</summary>
    Network,
}

/// <summary>枚举结果里的一项：UDID + 实际可用的连接方式。</summary>
public sealed class DeviceEntry
{
    public string Udid { get; init; } = "";
    public DeviceConnectionKind Kind { get; init; }
}

/// <summary>
/// 设备枚举与句柄打开的唯一入口。
///
/// 为什么必须集中在这里：
/// 1) <c>idevice_get_device_list()</c> 在现版本的 libimobiledevice 里**只返回 USB 设备**
///    （源码里显式过滤 <c>conn_type == CONNECTION_TYPE_USB</c>），
///    所以 Wi-Fi 连接的设备在应用里根本看不见 —— 而 <c>ideviceinfo -n</c> 却能看到，
///    这正是「应用处理不了 ideviceinfo 的 Wi-Fi 连接」的根因。
///    要同时拿到网络设备，只能走 <c>usbmuxd_get_device_list()</c>，
///    它返回的 <c>usbmuxd_device_info_t</c> 带 <c>conn_type</c> 字段。
/// 2) <c>idevice_new()</c> 等价于 <c>idevice_new_with_options(..., 0)</c>，
///    而 options=0 在 libusbmuxd 里等于 <c>DEVICE_LOOKUP_USBMUX</c>（仅 USB）。
///    同一台设备同时插着线又开着 Wi-Fi 时，顺手打开的那条链路可能是网络链路，
///    于是界面上的「这台 USB 设备」实际读的是 Wi-Fi 通道的数据 —— 数据串台就是这么来的。
///    统一改用 <c>LookupUsbmux | LookupNetwork</c>：两种都允许，
///    且 libusbmuxd 明确规定「两者都在时优先 USB」，同一台设备的数据不会再混。
///
/// 线程约定：本类所有原生调用都在 <see cref="NativeGate.Gate"/> 内，与其它原生调用互斥。
/// </summary>
public static class DeviceEnumerator
{
    private static readonly Dictionary<string, DeviceConnectionKind> _kinds =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>最近一次枚举到的连接方式（未枚举过的按 USB 处理）。</summary>
    public static DeviceConnectionKind KindOf(string? udid)
    {
        if (string.IsNullOrEmpty(udid)) return DeviceConnectionKind.Usb;
        lock (_kinds)
            return _kinds.TryGetValue(udid, out var kind) ? kind : DeviceConnectionKind.Usb;
    }

    /// <summary>
    /// 枚举当前可用的设备（USB + Wi-Fi），同一台设备只出现一次。
    ///
    /// 去重规则：同一 UDID 既有 USB 又有网络记录时**只保留 USB**。
    /// 否则下拉框里会出现两项同 UDID 的「设备」，用户在上面切来切去，
    /// 界面就会在两台（其实是同一台的两条链路）之间反复横跳。
    /// </summary>
    public static List<DeviceEntry> ListAll()
    {
        NativeGate.EnsureLoaded();

        var usb = new List<DeviceEntry>();
        var net = new List<DeviceEntry>();
        bool fromMux = false;

        lock (NativeGate.Gate)
        {
            var mux = LibiMobileDevice.Instance.Usbmuxd;
            IntPtr raw = IntPtr.Zero;
            try
            {
                int count = mux.usbmuxd_get_device_list(ref raw);
                if (count >= 0)
                {
                    fromMux = true;
                    if (raw != IntPtr.Zero)
                        ReadMuxList(raw, count, usb, net);
                }
            }
            catch (Exception ex)
            {
                App.Log("usbmuxd 设备枚举失败（退回 idevice 列表）: " + ex.Message);
            }
            finally
            {
                FreeMuxList(mux, raw);
            }

            if (!fromMux)
                usb.AddRange(LegacyList());
        }

        // USB 排在前面，并且把「同时存在 USB / 网络」的 UDID 从网络列表里剔掉
        var usbUdids = new HashSet<string>(usb.Select(e => e.Udid), StringComparer.OrdinalIgnoreCase);
        var all = new List<DeviceEntry>(usb.Count + net.Count);
        all.AddRange(usb);
        all.AddRange(net.Where(e => !usbUdids.Contains(e.Udid)));

        // 枚举失败/瞬间为空时保留上一次的连接方式，避免详情页把 Wi-Fi 设备标成 USB
        if (all.Count > 0)
        {
            lock (_kinds)
            {
                _kinds.Clear();
                foreach (var e in all) _kinds[e.Udid] = e.Kind;
            }
        }

        if (all.Count > 0)
        {
            int wifi = all.Count(e => e.Kind == DeviceConnectionKind.Network);
            DiagTracer.Trace("Device",
                $"枚举到 {all.Count} 台设备（USB {all.Count - wifi} 台 / Wi-Fi {wifi} 台）");
        }
        return all;
    }

    /// <summary>
    /// 按 UDID 打开设备句柄。USB 与网络都允许，由 libusbmuxd 在两者都在时优先 USB。
    /// 调用方必须已持有 <see cref="NativeGate.Gate"/>。
    /// </summary>
    public static iDeviceHandle Open(string udid)
    {
        NativeGate.EnsureLoaded();
        var api = LibiMobileDevice.Instance.iDevice;
        const int both = (int)iDeviceOptions.LookupUsbmux | (int)iDeviceOptions.LookupNetwork;

        var ret = api.idevice_new_with_options(out iDeviceHandle handle, udid, both);
        if (ret == iDeviceError.Success) return handle;

        // 老版本原生库 / 老 usbmuxd 不认识网络选项时退回原来的路径（仅 USB）
        api.idevice_new(out handle, udid).ThrowOnError();
        return handle;
    }

    /// <summary>
    /// 非抛异常版本的 <see cref="Open"/>：设备在拔线瞬间返回 NoDevice 时只返回 false。
    /// 供后台刷新（例如 SHSH 工具在设备拔掉时仍在读取详情）使用，避免预期的断开变成未处理异常。
    /// </summary>
    public static bool TryOpen(string udid, out iDeviceHandle handle, out iDeviceError error)
    {
        NativeGate.EnsureLoaded();
        var api = LibiMobileDevice.Instance.iDevice;
        const int both = (int)iDeviceOptions.LookupUsbmux | (int)iDeviceOptions.LookupNetwork;

        error = api.idevice_new_with_options(out handle, udid, both);
        if (error == iDeviceError.Success) return true;

        // 老版本原生库不认识网络选项时仍走旧路径；但这里不用 ThrowOnError：
        // 设备刚拔掉返回 NoDevice 是正常竞态，交给调用方按“设备不在线”处理。
        var fallback = api.idevice_new(out handle, udid);
        if (fallback == iDeviceError.Success)
        {
            error = iDeviceError.Success;
            return true;
        }

        if (error != iDeviceError.NoDevice) error = fallback;
        return false;
    }

    // ------------------------------------------------------------------

    private static void ReadMuxList(IntPtr raw, int count, List<DeviceEntry> usb, List<DeviceEntry> net)
    {
        int stride = Marshal.SizeOf<UsbmuxdDeviceInfo>();
        var seenUsb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 返回数组以一条「所有字段为 0」的记录结尾；count 正常时直接用，异常时靠哨兵兜底。
        for (int i = 0; i <= Math.Max(count, 0) + 1; i++)
        {
            var info = Marshal.PtrToStructure<UsbmuxdDeviceInfo>(IntPtr.Add(raw, i * stride));
            if (info.handle == 0) break;

            var udid = info.udid?.Trim();
            if (string.IsNullOrEmpty(udid)) continue;

            if (info.conn_type == UsbmuxConnectionType.TypeNetwork)
            {
                if (seenNet.Add(udid!)) net.Add(new DeviceEntry { Udid = udid!, Kind = DeviceConnectionKind.Network });
            }
            else
            {
                if (seenUsb.Add(udid!)) usb.Add(new DeviceEntry { Udid = udid!, Kind = DeviceConnectionKind.Usb });
            }
        }
    }

    /// <summary>
    /// 释放 usbmuxd 设备数组。
    ///
    /// ★ 坑：C 侧签名是 <c>usbmuxd_device_list_free(usbmuxd_device_info_t **list)</c>，
    /// 实现是 <c>free(*list)</c> —— 它要的是「指针的地址」。托管封装把参数声明成 IntPtr，
    /// 若直接把数组指针传进去，C 侧会把数组第一项当成指针去 free，立刻堆损坏。
    /// 这里先在堆上放一格指针，再把这一格的地址传进去。
    /// </summary>
    private static void FreeMuxList(IUsbmuxdApi mux, IntPtr raw)
    {
        if (raw == IntPtr.Zero) return;
        IntPtr cell = IntPtr.Zero;
        try
        {
            cell = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(cell, raw);
            mux.usbmuxd_device_list_free(cell);
        }
        catch (Exception ex)
        {
            App.Log("释放 usbmuxd 设备列表失败（忽略）: " + ex.Message);
        }
        finally
        {
            if (cell != IntPtr.Zero) Marshal.FreeHGlobal(cell);
        }
    }

    /// <summary>旧原生库不支持 usbmuxd 列表时的兜底：原路径（只含 USB）。</summary>
    private static List<DeviceEntry> LegacyList()
    {
        var list = new List<DeviceEntry>();
        try
        {
            var api = LibiMobileDevice.Instance.iDevice;
            int count = 0;
            var ret = api.idevice_get_device_list(out ReadOnlyCollection<string> udids, ref count);
            if (ret == iDeviceError.Success && udids != null)
                foreach (var udid in udids)
                    if (!string.IsNullOrWhiteSpace(udid))
                        list.Add(new DeviceEntry { Udid = udid, Kind = DeviceConnectionKind.Usb });
        }
        catch (Exception ex)
        {
            App.Log("idevice 设备枚举兜底失败: " + ex.Message);
        }
        return list;
    }
}
