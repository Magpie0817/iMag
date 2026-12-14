using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using iMobileDevice;
using iMobileDevice.Usbmuxd;

namespace iMag.Services;

/// <summary>
/// 设备 TCP 端口转发，等价于 iproxy。
///
/// 做法：先让内核在本机回环地址上分配一个空闲端口（<c>new TcpListener(Loopback, 0)</c>），
/// 再用 usbmuxd 直接连到设备上的目标端口。之后任何连到本机这个端口的程序，
/// 收发的字节都会经 USB 线送进设备 —— 和 iproxy 的 <c>22 22</c> 是同一件事。
///
/// 端口用 0 让系统挑：每次都不一样，也不可能和别的程序抢端口。
///
/// 线程约定：只有建立 usbmuxd 连接那一步在 <see cref="NativeGate.Gate"/> 内；
/// 之后的收发走普通 socket 读写（<c>usbmuxd_send</c> / <c>usbmuxd_recv_timeout</c>）。
/// SSH 会话可以持续十几秒，绝不能一直占着全局锁。
/// </summary>
public sealed class UsbPortForward : IDisposable
{
    private const int BufferSize = 16 * 1024;
    private const uint RecvTimeoutMs = 300;

    private readonly IUsbmuxdApi _mux;
    private readonly TcpListener _listener;
    private readonly int _sfd;
    private TcpClient? _client;
    private volatile bool _closed;
    private int _disposed;

    /// <summary>本机监听端口（每次由系统随机分配）。</summary>
    public int LocalPort { get; }

    private UsbPortForward(IUsbmuxdApi mux, TcpListener listener, int sfd, int localPort)
    {
        _mux = mux;
        _listener = listener;
        _sfd = sfd;
        LocalPort = localPort;
    }

    /// <summary>
    /// 先占一个本地端口，再确认设备端口真的有人监听；两步都成功才返回实例。
    /// 失败返回 null，detail 只进日志（界面不显示原生错误原文）。
    /// </summary>
    public static UsbPortForward? Open(string udid, ushort devicePort, out string detail)
    {
        detail = "";
        if (string.IsNullOrWhiteSpace(udid))
        {
            detail = "UDID 为空";
            return null;
        }

        NativeGate.EnsureLoaded();
        var mux = LibiMobileDevice.Instance.Usbmuxd;

        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
        }
        catch (Exception ex)
        {
            try { listener?.Stop(); } catch { }
            detail = "本地端口监听失败：" + ex.Message;
            return null;
        }

        int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        int sfd;

        lock (NativeGate.Gate)
        {
            try
            {
                // 绑定里这个参数是 ref 不是 out（C 侧是 usbmuxd_device_info_t *device）
                var dev = new UsbmuxdDeviceInfo();
                if (mux.usbmuxd_get_device_by_udid(udid, ref dev) != 1)
                {
                    detail = "设备查找失败";
                    try { listener.Stop(); } catch { }
                    return null;
                }

                sfd = mux.usbmuxd_connect(dev.handle, devicePort);
                if (sfd < 0)
                {
                    // 最常见：设备上没跑 sshd（没装 OpenSSH / 没启动 / 改了端口）
                    detail = $"设备端口 {devicePort} 未监听（{sfd}）";
                    try { listener.Stop(); } catch { }
                    return null;
                }
            }
            catch (Exception ex)
            {
                detail = "usbmuxd 连接异常：" + ex.GetType().Name + " " + ex.Message;
                try { listener.Stop(); } catch { }
                return null;
            }
        }

        var forward = new UsbPortForward(mux, listener, sfd, localPort);
        forward.StartBridge();
        return forward;
    }

    private void StartBridge() => _ = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        try
        {
            // SSH 客户端紧跟着就会连上来；给 30 秒窗口足够覆盖握手排队
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _client = await _listener.AcceptTcpClientAsync(cts.Token);
            _client.NoDelay = true;

            var stream = _client.GetStream();
            var up = Task.Run(() => PumpToDevice(stream));
            var down = Task.Run(() => PumpFromDevice(stream));
            await Task.WhenAny(up, down);
        }
        catch
        {
            // 超时 / 被 Dispose：都不是错误，静默收尾
        }
        finally
        {
            Dispose();
        }
    }

    /// <summary>本机 → 设备。</summary>
    private void PumpToDevice(NetworkStream stream)
    {
        var buffer = new byte[BufferSize];
        try
        {
            while (!_closed)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                if (!SendAll(buffer, read)) break;
            }
        }
        catch { }
        _closed = true;
    }

    /// <summary>设备 → 本机。</summary>
    private void PumpFromDevice(NetworkStream stream)
    {
        var buffer = new byte[BufferSize];
        try
        {
            while (!_closed)
            {
                uint got = 0;
                int rc = _mux.usbmuxd_recv_timeout(_sfd, buffer, (uint)buffer.Length, ref got, RecvTimeoutMs);
                if (rc < 0) break;
                if (got == 0) continue;   // 这一轮没有数据，继续等
                stream.Write(buffer, 0, (int)got);
                stream.Flush();
            }
        }
        catch { }
        _closed = true;
    }

    /// <summary>把整块数据写完（底层可能分几次发送）。</summary>
    private bool SendAll(byte[] data, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            byte[] slice;
            if (offset == 0)
            {
                slice = data;
                if (count != data.Length)
                {
                    slice = new byte[count];
                    Buffer.BlockCopy(data, 0, slice, 0, count);
                }
            }
            else
            {
                slice = new byte[count - offset];
                Buffer.BlockCopy(data, offset, slice, 0, slice.Length);
            }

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
        // 转发线程收尾和调用方释放会同时走到这里，只放行第一个
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closed = true;

        try { _listener.Stop(); } catch { }
        try { _client?.Close(); } catch { }

        // 接收线程可能正卡在 usbmuxd_recv_timeout 里（最长 RecvTimeoutMs）。
        // 等它自己退出来再关 socket，避免关掉一个正在被使用的 fd。
        try { Thread.Sleep((int)RecvTimeoutMs + 80); } catch { }
        try { _mux.usbmuxd_disconnect(_sfd); } catch { }
    }
}
