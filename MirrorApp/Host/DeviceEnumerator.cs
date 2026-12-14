using System;
using iMag.MirrorApp;
using System.Collections.Generic;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.Usbmuxd;

namespace iMag.Services;

/// <summary>连接方式。目前只用于显示，以及决定 VNC 走 USB 还是 Wi-Fi。</summary>
public enum DeviceConnectionKind
{
    Usb,
    Network,
}

public sealed class DeviceEntry
{
    public string Udid { get; set; } = "";
    public DeviceConnectionKind Kind { get; set; }
}

/// <summary>
/// 设备枚举。投屏程序只需要「列出设备」和「按 UDID 打开」两件事，
/// 所以这里是主程序 DeviceEnumerator 的裁剪版；打开逻辑与主程序一致
/// （同时允许 USB 与网络，libusbmuxd 在两者都在时优先 USB）。
/// </summary>
public static class DeviceEnumerator
{
    private static readonly Dictionary<string, DeviceConnectionKind> Kinds =
        new(StringComparer.OrdinalIgnoreCase);

    public static DeviceConnectionKind KindOf(string? udid)
    {
        if (string.IsNullOrEmpty(udid)) return DeviceConnectionKind.Usb;
        lock (Kinds)
            return Kinds.TryGetValue(udid, out var kind) ? kind : DeviceConnectionKind.Usb;
    }

    /// <summary>枚举当前可用的设备（USB + Wi-Fi），同一台设备只出现一次。</summary>
    public static List<DeviceEntry> ListAll()
    {
        NativeGate.EnsureLoaded();

        var usb = new List<DeviceEntry>();
        var net = new List<DeviceEntry>();

        lock (NativeGate.Gate)
        {
            var mux = LibiMobileDevice.Instance.Usbmuxd;
            IntPtr raw = IntPtr.Zero;
            try
            {
                int count = mux.usbmuxd_get_device_list(ref raw);
                if (count > 0 && raw != IntPtr.Zero)
                {
                    int stride = System.Runtime.InteropServices.Marshal.SizeOf<UsbmuxdDeviceInfo>();
                    var seenUsb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var seenNet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i <= count + 1; i++)
                    {
                        var info = System.Runtime.InteropServices.Marshal.PtrToStructure<UsbmuxdDeviceInfo>(
                            IntPtr.Add(raw, i * stride));
                        if (info.handle == 0) break;

                        var udid = info.udid?.Trim();
                        if (string.IsNullOrEmpty(udid)) continue;

                        if (info.conn_type == UsbmuxConnectionType.TypeNetwork)
                        {
                            if (seenNet.Add(udid!))
                                net.Add(new DeviceEntry { Udid = udid!, Kind = DeviceConnectionKind.Network });
                        }
                        else if (seenUsb.Add(udid!))
                        {
                            usb.Add(new DeviceEntry { Udid = udid!, Kind = DeviceConnectionKind.Usb });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                HostLog.Write("枚举设备失败: " + ex.Message);
            }
            finally
            {
                FreeMuxList(mux, raw);
            }
        }

        var usbUdids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in usb) usbUdids.Add(e.Udid);

        var all = new List<DeviceEntry>(usb.Count + net.Count);
        all.AddRange(usb);
        foreach (var e in net)
            if (!usbUdids.Contains(e.Udid)) all.Add(e);

        lock (Kinds)
        {
            Kinds.Clear();
            foreach (var e in all) Kinds[e.Udid] = e.Kind;
        }
        return all;
    }

    /// <summary>
    /// 按 UDID 打开设备句柄。USB 与网络都允许。
    /// 调用方必须已持有 <see cref="NativeGate.Gate"/>。
    /// </summary>
    public static iDeviceHandle Open(string udid)
    {
        NativeGate.EnsureLoaded();
        var api = LibiMobileDevice.Instance.iDevice;
        const int both = (int)iDeviceOptions.LookupUsbmux | (int)iDeviceOptions.LookupNetwork;

        var ret = api.idevice_new_with_options(out iDeviceHandle handle, udid, both);
        if (ret == iDeviceError.Success) return handle;

        // 老版本原生库不认识网络选项时退回仅 USB 的路径
        api.idevice_new(out handle, udid).ThrowOnError();
        return handle;
    }

    /// <summary>
    /// 释放 usbmuxd 设备数组。
    /// C 侧签名是 usbmuxd_device_list_free(usbmuxd_device_info_t **list)，实现是 free(*list)，
    /// 要的是「指针的地址」。直接把数组指针传进去，C 侧会把数组第一项当指针 free，堆立刻坏。
    /// </summary>
    private static void FreeMuxList(IUsbmuxdApi mux, IntPtr raw)
    {
        if (raw == IntPtr.Zero) return;
        IntPtr cell = IntPtr.Zero;
        try
        {
            cell = System.Runtime.InteropServices.Marshal.AllocHGlobal(IntPtr.Size);
            System.Runtime.InteropServices.Marshal.WriteIntPtr(cell, raw);
            mux.usbmuxd_device_list_free(cell);
        }
        catch (Exception ex)
        {
            HostLog.Write("释放设备列表失败（忽略）: " + ex.Message);
        }
        finally
        {
            if (cell != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(cell);
        }
    }
}
