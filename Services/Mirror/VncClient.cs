using iMag.Services.DeviceSupport;
using System;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace iMag.Services.Mirror;

/// <summary>VNC 协议层的异常。消息只进日志，界面显示统一文案。</summary>
public sealed class VncException : Exception
{
    public VncException(string message) : base(message) { }
}

/// <summary>
/// 标准 RFB 3.3 / 3.8 客户端，用来对接越狱设备上的 VNC 服务（TrollVNC / CatVNC 等）。
///
/// 为什么要走 VNC：截图服务每一帧都要设备端编码一张 PNG，上限就在 6 到 12 fps，
/// 而且只能看不能点。VNC 服务是设备上一段常驻程序，直接把帧缓冲按变化区域推过来，
/// 同时接收鼠标 / 键盘事件，所以既能上到 30 fps，也能反向操作。
///
/// 编码只实现 Raw / CopyRect / DesktopSize 三种：Raw 是 RFB 规范里服务端必须支持的，
/// 其余压缩编码（Tight / ZRLE）都要维护一条跨消息的 zlib 流，收益不如把设备端的
/// 缩放调小来得直接。
/// </summary>
public sealed class VncClient : IDisposable
{
    private const int EncRaw = 0;
    private const int EncCopyRect = 1;
    private const int EncDesktopSize = -223;

    private readonly ILink _link;
    private readonly object _writeLock = new();

    /// <summary>读缓冲：所有底层读取都先落这里，再按需拷到目标位置。</summary>
    private readonly byte[] _scratch = new byte[256 * 1024];

    private readonly byte[] _num = new byte[4];

    private byte[] _rect = new byte[1024 * 1024];
    private int _width;
    private int _height;
    private bool _needFull = true;
    private volatile bool _closed;
    private long _bytesIn;

    private VncClient(ILink link) => _link = link;

    public int Width => _width;
    public int Height => _height;
    public string ServerName { get; private set; } = "";

    /// <summary>BGRA8 帧缓冲，宽高见 <see cref="Width"/> / <see cref="Height"/>。</summary>
    public byte[] FrameBuffer { get; private set; } = Array.Empty<byte>();

    public long BytesReceived => Interlocked.Read(ref _bytesIn);

    /// <summary>一帧完整的更新已经写进 <see cref="FrameBuffer"/>。</summary>
    public event Action? Updated;

    // ---- 连接 ----

    /// <summary>
    /// 连接设备上的 VNC 服务。<paramref name="host"/> 为空表示走 USB（usbmuxd 端口转发），
    /// 填了 IP 就直接连 Wi-Fi。
    /// </summary>
    public static VncClient? Connect(string udid, string host, int port, string password, out string detail)
    {
        detail = "";
        if (port <= 0 || port > 65535) { detail = "端口不合法"; return null; }

        ILink? link = null;
        try
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                var tunnel = UsbTunnel.Open(udid, (ushort)port, out var tunnelDetail);
                if (tunnel == null) { detail = "USB 通道：" + tunnelDetail; return null; }
                link = new TunnelLink(tunnel);
            }
            else
            {
                var tcp = new TcpClient();
                try
                {
                    var task = tcp.ConnectAsync(host.Trim(), port);
                    if (!task.Wait(5000))
                    {
                        detail = "Wi-Fi 连接超时";
                        tcp.Dispose();
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    detail = "Wi-Fi 连接失败：" + ex.GetBaseException().Message;
                    try { tcp.Dispose(); } catch { }
                    return null;
                }

                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 8000;
                link = new TcpLink(tcp);
            }

            var client = new VncClient(link);
            client.Handshake(password);
            SupportLog.Trace("VNC",
                $"已连接 {client._width}×{client._height}，服务名 {client.ServerName}，通道 {(string.IsNullOrWhiteSpace(host) ? "USB" : host)}");
            return client;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            try { link?.Dispose(); } catch { }
            return null;
        }
    }

    // ---- 握手 ----

    private void Handshake(string password)
    {
        var ver = new byte[12];
        ReadExact(ver, 0, 12);
        string banner = Encoding.ASCII.GetString(ver);
        if (!banner.StartsWith("RFB ", StringComparison.Ordinal))
            throw new VncException("对方不是 VNC 服务");

        int serverMajor = 3, serverMinor = 3;
        if (banner.Length >= 12 &&
            int.TryParse(banner.Substring(4, 3), out int ma) &&
            int.TryParse(banner.Substring(8, 3), out int mi))
        {
            serverMajor = ma;
            serverMinor = mi;
        }
        if (serverMajor != 3) throw new VncException("不支持的协议版本 " + banner.Trim());

        int useMinor = serverMinor >= 8 ? 8 : serverMinor >= 7 ? 7 : 3;
        Send(Encoding.ASCII.GetBytes($"RFB 003.00{useMinor}\n"));

        int security;
        if (useMinor >= 7)
        {
            int count = ReadByte();
            if (count == 0)
            {
                int reasonLen = (int)Math.Min(ReadU32(), 4096u);
                var reason = new byte[reasonLen];
                ReadExact(reason, 0, reasonLen);
                throw new VncException("服务端拒绝：" + Encoding.UTF8.GetString(reason));
            }

            var types = new byte[count];
            ReadExact(types, 0, count);
            security = PickSecurity(types, password);
            Send(new[] { (byte)security });
        }
        else
        {
            int type = (int)ReadU32();
            if (type == 0)
            {
                int reasonLen = (int)Math.Min(ReadU32(), 4096u);
                var reason = new byte[reasonLen];
                ReadExact(reason, 0, reasonLen);
                throw new VncException("服务端拒绝：" + Encoding.UTF8.GetString(reason));
            }
            security = type;
        }

        if (security == 2)
        {
            var challenge = new byte[16];
            ReadExact(challenge, 0, 16);
            Send(EncryptChallenge(password, challenge));
        }
        else if (security != 1)
        {
            throw new VncException("不支持的安全类型 " + security);
        }

        // 3.3 只有 VNC 认证回这一个结果；3.7 以后无论哪种认证都有
        if (useMinor >= 7 || security == 2)
        {
            uint result = ReadU32();
            if (result != 0)
            {
                string extra = "";
                if (useMinor >= 8)
                {
                    int len = (int)Math.Min(ReadU32(), 4096u);
                    if (len > 0)
                    {
                        var reason = new byte[len];
                        ReadExact(reason, 0, len);
                        extra = Encoding.UTF8.GetString(reason);
                    }
                }
                throw new VncException(result == 1
                    ? "认证失败" + (extra.Length > 0 ? "：" + extra : "（密码错误）")
                    : "认证被拒绝 " + result);
            }
        }

        Send(new byte[] { 1 });   // ClientInit：允许其它客户端同时连接

        _width = ReadU16();
        _height = ReadU16();
        var pixelFormat = new byte[16];
        ReadExact(pixelFormat, 0, 16);

        int nameLen = (int)ReadU32();
        if (nameLen > 0 && nameLen <= 65535)
        {
            var name = new byte[nameLen];
            ReadExact(name, 0, nameLen);
            ServerName = Encoding.UTF8.GetString(name);
        }
        else if (nameLen > 65535)
        {
            throw new VncException("服务名长度异常 " + nameLen);
        }

        if (_width <= 0 || _height <= 0 || _width > 8192 || _height > 8192)
            throw new VncException($"画面尺寸异常 {_width}×{_height}");

        FrameBuffer = new byte[_width * _height * 4];
        SendPixelFormat();
        SendEncodings();
    }

    private static int PickSecurity(byte[] offered, string password)
    {
        bool hasNone = false, hasVnc = false;
        foreach (var t in offered)
        {
            if (t == 1) hasNone = true;
            else if (t == 2) hasVnc = true;
        }

        // 设了密码就优先走 VNC 认证；没设密码时随便哪种都行
        if (hasVnc && !string.IsNullOrEmpty(password)) return 2;
        if (hasNone) return 1;
        if (hasVnc) return 2;

        var list = string.Join(",", offered);
        throw new VncException("没有可用的安全类型（服务端提供：" + list + "）");
    }

    /// <summary>
    /// VNC 认证：把密码截断 / 补零到 8 字节，每个字节按位反序，用它作 DES 密钥
    /// 加密 16 字节挑战。位反序是协议规定的，漏了这一步服务端只会回「密码错误」。
    /// </summary>
    private static byte[] EncryptChallenge(string password, byte[] challenge)
    {
        var key = new byte[8];
        var pwd = Encoding.GetEncoding(28591).GetBytes(password ?? "");
        for (int i = 0; i < 8; i++)
            key[i] = ReverseBits(i < pwd.Length ? pwd[i] : (byte)0);

        using var des = DES.Create();
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.None;
        using var enc = des.CreateEncryptor(key, null);
        return enc.TransformFinalBlock(challenge, 0, 16);
    }

    private static byte ReverseBits(byte b)
    {
        b = (byte)(((b & 0xF0) >> 4) | ((b & 0x0F) << 4));
        b = (byte)(((b & 0xCC) >> 2) | ((b & 0x33) << 2));
        b = (byte)(((b & 0xAA) >> 1) | ((b & 0x55) << 1));
        return b;
    }

    private void SendPixelFormat()
    {
        // 32 bpp / 24 深度 / 小端 / 真彩色，位移 16-8-0：
        // 收到的内存字节序正好是 B,G,R,X，可以直接当 BGRA8 用。
        var m = new byte[20];
        m[0] = 0;
        m[4] = 32;
        m[5] = 24;
        m[6] = 0;
        m[7] = 1;
        m[8] = 0; m[9] = 255;
        m[10] = 0; m[11] = 255;
        m[12] = 0; m[13] = 255;
        m[14] = 16;
        m[15] = 8;
        m[16] = 0;
        Send(m);
    }

    private void SendEncodings()
    {
        var m = new byte[16];
        m[0] = 2;
        m[2] = 0; m[3] = 3;
        WriteI32(m, 4, EncRaw);
        WriteI32(m, 8, EncCopyRect);
        WriteI32(m, 12, EncDesktopSize);
        Send(m);
    }

    // ---- 收帧 ----

    /// <summary>阻塞式收帧循环，必须放在后台线程。取消或出错时返回。</summary>
    public void RunLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_closed)
        {
            SendUpdateRequest();

            while (true)
            {
                int type = ReadByte();
                if (type == 0) { ReadFramebufferUpdate(); break; }
                if (type == 1) { SkipColourMap(); continue; }
                if (type == 2) { continue; }              // Bell
                if (type == 3) { SkipServerCutText(); continue; }
                throw new VncException("未知消息类型 " + type);
            }

            Updated?.Invoke();
        }
    }

    /// <summary>让下一次请求要一张完整的画面（尺寸变化后需要）。</summary>
    public void RequestFullRefresh() => _needFull = true;

    private void SendUpdateRequest()
    {
        var m = new byte[10];
        m[0] = 3;
        m[1] = (byte)(_needFull ? 0 : 1);   // 0 = 要全量，1 = 只要变化
        _needFull = false;
        ushort w = (ushort)MirrorMath.Clamp(_width, 0, 65535);
        ushort h = (ushort)MirrorMath.Clamp(_height, 0, 65535);
        m[6] = (byte)(w >> 8); m[7] = (byte)w;
        m[8] = (byte)(h >> 8); m[9] = (byte)h;
        Send(m);
    }

    private void ReadFramebufferUpdate()
    {
        _ = ReadByte();                 // padding
        int rects = ReadU16();
        for (int i = 0; i < rects; i++)
        {
            int x = ReadU16();
            int y = ReadU16();
            int w = ReadU16();
            int h = ReadU16();
            int encoding = ReadI32();

            switch (encoding)
            {
                case EncRaw:
                    ApplyRaw(x, y, w, h);
                    break;
                case EncCopyRect:
                    {
                        int sx = ReadU16();
                        int sy = ReadU16();
                        ApplyCopyRect(sx, sy, x, y, w, h);
                        break;
                    }
                case EncDesktopSize:
                    Resize(w, h);
                    break;
                default:
                    throw new VncException("服务端用了不支持的编码 " + encoding);
            }
        }
    }

    private void ApplyRaw(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        if (x < 0 || y < 0 || x + w > _width || y + h > _height)
            throw new VncException($"画面矩形越界 {x},{y} {w}×{h}");

        int rowBytes = w * 4;
        long total = (long)rowBytes * h;
        if (total <= 0 || total > 512L * 1024 * 1024)
            throw new VncException("画面矩形太大 " + total);

        if (_rect.Length < total) _rect = new byte[total];
        ReadExact(_rect, 0, (int)total);

        var fb = FrameBuffer;
        for (int row = 0; row < h; row++)
            Buffer.BlockCopy(_rect, row * rowBytes, fb, ((y + row) * _width + x) * 4, rowBytes);
    }

    private void ApplyCopyRect(int sx, int sy, int dx, int dy, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        if (sx < 0 || sy < 0 || dx < 0 || dy < 0) return;
        if (sx + w > _width || dx + w > _width || sy + h > _height || dy + h > _height) return;

        var fb = FrameBuffer;
        int rowBytes = w * 4;

        // 源与目标在同一块缓冲里，纵向重叠时要反向搬，否则会把自己覆盖掉
        bool bottomUp = dy > sy;
        for (int i = 0; i < h; i++)
        {
            int row = bottomUp ? h - 1 - i : i;
            Buffer.BlockCopy(fb, ((sy + row) * _width + sx) * 4,
                             fb, ((dy + row) * _width + dx) * 4, rowBytes);
        }
    }

    private void Resize(int w, int h)
    {
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return;
        if (w == _width && h == _height) return;

        _width = w;
        _height = h;
        FrameBuffer = new byte[w * h * 4];
        _needFull = true;
        SupportLog.Trace("VNC", $"服务端画面尺寸变为 {w}×{h}");
    }

    private void SkipColourMap()
    {
        _ = ReadByte();                 // padding
        ReadU16();                      // first
        int count = ReadU16();
        if (count > 0) ReadExact(_scratch, 0, Math.Min(count * 6, _scratch.Length));
    }

    private void SkipServerCutText()
    {
        _ = ReadByte();
        _ = ReadByte();
        _ = ReadByte();
        int len = (int)Math.Min(ReadU32(), 1024u * 1024u);
        while (len > 0)
        {
            int step = Math.Min(len, _scratch.Length);
            ReadExact(_scratch, 0, step);
            len -= step;
        }
    }

    // ---- 反向操作 ----

    /// <summary>鼠标 / 触摸：mask 的第 0 位是左键。坐标是画面像素。</summary>
    public void SendPointer(byte mask, int x, int y)
    {
        if (_closed) return;
        var m = new byte[6];
        m[0] = 5;
        m[1] = mask;
        m[2] = (byte)(x >> 8); m[3] = (byte)x;
        m[4] = (byte)(y >> 8); m[5] = (byte)y;
        TrySend(m);
    }

    /// <summary>滚轮：RFB 用第 4 / 5 号键表示上下滚动。</summary>
    public void SendWheel(int x, int y, bool up)
    {
        byte mask = (byte)(up ? 8 : 16);
        SendPointer(mask, x, y);
        SendPointer(0, x, y);
    }

    public void SendKey(bool down, uint keysym)
    {
        if (_closed) return;
        var m = new byte[8];
        m[0] = 4;
        m[1] = (byte)(down ? 1 : 0);
        m[4] = (byte)(keysym >> 24);
        m[5] = (byte)(keysym >> 16);
        m[6] = (byte)(keysym >> 8);
        m[7] = (byte)keysym;
        TrySend(m);
    }

    private void TrySend(byte[] data)
    {
        try { Send(data); } catch { }
    }

    // ---- 底层读写 ----

    private void Send(byte[] data)
    {
        if (_closed) throw new VncException("连接已关闭");
        lock (_writeLock)
        {
            _link.Write(data);
        }
    }

    private void ReadExact(byte[] dest, int offset, int count)
    {
        while (count > 0)
        {
            int want = Math.Min(count, _scratch.Length);
            int n = _link.Read(_scratch, want);
            if (n <= 0) throw new VncException("连接已断开");
            Buffer.BlockCopy(_scratch, 0, dest, offset, n);
            Interlocked.Add(ref _bytesIn, n);
            offset += n;
            count -= n;
        }
    }

    private int ReadByte()
    {
        ReadExact(_num, 0, 1);
        return _num[0];
    }

    private int ReadU16()
    {
        ReadExact(_num, 0, 2);
        return (_num[0] << 8) | _num[1];
    }

    private uint ReadU32()
    {
        ReadExact(_num, 0, 4);
        return ((uint)_num[0] << 24) | ((uint)_num[1] << 16) | ((uint)_num[2] << 8) | _num[3];
    }

    private int ReadI32() => (int)ReadU32();

    private static void WriteI32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)(value >> 24);
        buf[offset + 1] = (byte)(value >> 16);
        buf[offset + 2] = (byte)(value >> 8);
        buf[offset + 3] = (byte)value;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try { _link.Dispose(); } catch { }
        SupportLog.Trace("VNC", "连接已关闭");
    }

    // ---- 传输通道 ----

    private interface ILink : IDisposable
    {
        int Read(byte[] buffer, int count);
        void Write(byte[] data);
    }

    private sealed class TunnelLink : ILink
    {
        private readonly UsbTunnel _tunnel;
        public TunnelLink(UsbTunnel tunnel) => _tunnel = tunnel;
        public int Read(byte[] buffer, int count) => _tunnel.Read(buffer, count);
        public void Write(byte[] data)
        {
            if (!_tunnel.Write(data)) throw new VncException("USB 发送失败");
        }
        public void Dispose() => _tunnel.Dispose();
    }

    private sealed class TcpLink : ILink
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;

        public TcpLink(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
        }

        public int Read(byte[] buffer, int count)
        {
            try { return _stream.Read(buffer, 0, count); }
            catch { return -1; }
        }

        public void Write(byte[] data)
        {
            try
            {
                _stream.Write(data, 0, data.Length);
                _stream.Flush();
            }
            catch
            {
                throw new VncException("网络发送失败");
            }
        }

        public void Dispose()
        {
            try { _stream.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }
    }
}
