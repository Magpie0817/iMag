using iMag.Services.DeviceSupport;
using System;
using iMobileDevice;
using iMobileDevice.Usbmuxd;

namespace iMag.Services.Mirror;

/// <summary>
/// USB 端口转发：通过 usbmuxd 直接连到设备上的某个 TCP 端口。
///
/// 用途：越狱插件（TrollVNC / CatVNC）在设备上起了一个 VNC 服务，默认监听 5900。
/// 走 Wi-Fi 要用户填 IP、还得同一个网段；走 usbmuxd 的 Connect 就能把这条 TCP
/// 连接塞进 USB 线里，插着线就能用，和截图服务一样不需要网络。
///
/// 线程约定：只有 <see cref="Open"/> 取端口那一步在 <see cref="NativeGate.Gate"/> 内；
/// 之后的收发是普通 socket 读写（<c>usbmuxd_send</c> / <c>usbmuxd_recv_timeout</c>），
/// 不碰 libimobiledevice 的全局状态，因此不能也不需要拿全局锁 —— 拿了会把这个
/// 长时间阻塞的连接变成全应用的原生调用瓶颈。
/// </summary>
public sealed class UsbTunnel : IDisposable
{
    private readonly IUsbmuxdApi _mux;
    private readonly int _sfd;
    private bool _closed;

    private UsbTunnel(IUsbmuxdApi mux, int sfd)
    {
        _mux = mux;
        _sfd = sfd;
    }

    /// <summary>在设备上打开一个 TCP 端口。失败返回 null，detail 只进日志。</summary>
    public static UsbTunnel? Open(string udid, ushort port, out string detail)
    {
        detail = "";
        NativeGate.EnsureLoaded();
        var mux = LibiMobileDevice.Instance.Usbmuxd;
        int sfd;

        lock (NativeGate.Gate)
        {
            try
            {
                // 绑定里这个参数是 ref 不是 out（C 侧是 usbmuxd_device_info_t *device）
                var dev = new UsbmuxdDeviceInfo();
                int found = mux.usbmuxd_get_device_by_udid(udid, ref dev);
                if (found != 1)
                {
                    detail = $"设备查找返回 {found}";
                    return null;
                }

                sfd = mux.usbmuxd_connect(dev.handle, port);
                if (sfd < 0)
                {
                    // 最常见的原因：设备上没有程序监听这个端口（插件没装 / 没启动 / 端口改了）
                    detail = $"端口 {port} 连接失败（{sfd}）";
                    return null;
                }
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        SupportLog.Trace("VNC", $"USB 端口转发已建立，设备端口 {port}");
        return new UsbTunnel(mux, sfd);
    }

    /// <summary>读一段数据。返回读到的字节数；小于 0 表示连接出错或超时。</summary>
    public int Read(byte[] buffer, int count, uint timeoutMs = 8000)
    {
        if (_closed || count <= 0) return -1;
        try
        {
            uint got = 0;
            int rc = _mux.usbmuxd_recv_timeout(_sfd, buffer, (uint)count, ref got, timeoutMs);
            return rc < 0 ? -1 : (int)got;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>把整块数据写完（底层可能分几次发送）。</summary>
    public bool Write(byte[] data)
    {
        if (_closed || data.Length == 0) return true;

        int offset = 0;
        while (offset < data.Length)
        {
            byte[] slice = offset == 0 ? data : Slice(data, offset);
            try
            {
                uint sent = 0;
                int rc = _mux.usbmuxd_send(_sfd, slice, (uint)slice.Length, ref sent);
                if (rc < 0 || sent == 0) return false;
                offset += (int)sent;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try { _mux.usbmuxd_disconnect(_sfd); } catch { }
    }

    /// <summary>
    /// 从 offset 起截一段。
    /// 不用 data[offset..]：原生侧只接受「从数组头部开始」的缓冲，这里本来就要拷一份，
    /// 而区间语法在 .NET Framework 上编不过（投屏程序用的是 4.8）。
    /// </summary>
    private static byte[] Slice(byte[] data, int offset)
    {
        var slice = new byte[data.Length - offset];
        Buffer.BlockCopy(data, offset, slice, 0, slice.Length);
        return slice;
    }
}
