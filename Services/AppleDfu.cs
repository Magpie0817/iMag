using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 苹果的 DFU / Recovery 传输协议，直接走 <see cref="WinUsbDfu"/>。
///
/// 为什么不用 irecovery：它在 Windows 上是静态链接 libusb 的，只认 libusb 自己能枚举的
/// 驱动（libusbK 下直接崩，WinUSB 下也报 Unable to connect），实测两条路都打不开。
/// 这里把 libirecovery 里真正用到的那几个控制传输照搬过来：
///
///   发文件（DFU 模式）：
///     每 0x800 字节一块，DFU_DNLOAD(0x21,0x01,wValue=块号) 发出去，
///     然后 DFU_GETSTATUS(0xA1,0x03) 等设备从 dfuDNBUSY(4) 回到 dfuDNLOAD-IDLE(5)。
///     需要「通知结束」时最后补一个零长度 DNLOAD。
///
///   执行命令（Recovery 模式）：
///     0x40,0x00 把字符串（含结尾 \0）直接送进设备的串口，例如 "bootx"。
/// </summary>
internal static class AppleDfu
{
    /// <summary>苹果 DFU 的块大小。</summary>
    private const int BlockSize = 0x800;

    private const byte DfuDnLoad = 0x01;
    private const byte DfuGetStatus = 0x03;

    private const byte StateDfuDnBusy = 4;
    private const byte StateDfuError = 10;

    /// <summary>找当前在 DFU 模式的设备（优先已 pwn 的）。</summary>
    public static WinUsbDfu.Device? FindDfu()
    {
        var list = WinUsbDfu.Enumerate().Where(d => d.Mode == "DFU").ToList();
        return list.FirstOrDefault(d => d.Pwned) ?? list.FirstOrDefault();
    }

    /// <summary>找当前在 Recovery 模式的设备。</summary>
    public static WinUsbDfu.Device? FindRecovery()
        => WinUsbDfu.Enumerate().FirstOrDefault(d => d.Mode == "Recovery");

    /// <summary>
    /// 发一个文件。零长度 DNLOAD（<paramref name="notifyFinished"/>）是「发完了」的信号，
    /// 不发设备就停在 state=5 不动，iBSS / iBEC 也要发。
    /// </summary>
    /// <param name="resetExpected">
    /// 这个镜像发完后要由**主机复位**才会执行（iBSS / iBEC 就是这种）。
    /// DFU 会在 state=7 停下来等复位，永远不会自己断开、也不会走到 8，
    /// 所以必须见到 7 就返回，让调用方立刻复位 —— 等 8 或等断开都会超时。
    /// </param>
    public static async Task<(bool Ok, string Message)> SendFileAsync(
        string path, bool notifyFinished, IProgress<double>? progress, CancellationToken ct,
        bool resetExpected = false)
    {
        return await Task.Run(() => SendFileCore(path, notifyFinished, progress, ct, resetExpected), ct)
            .ConfigureAwait(false);
    }

    private static (bool Ok, string Message) SendFileCore(
        string path, bool notifyFinished, IProgress<double>? progress, CancellationToken ct,
        bool resetExpected = false)
    {
        if (!File.Exists(path)) return (false, "文件不存在：" + Path.GetFileName(path));

        var dev = FindDfu();
        if (dev == null) return (false, "没有检测到 DFU 模式的设备");

        using var session = WinUsbDfu.Session.Open(dev, out string error);
        if (session == null) return (false, error);

        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception ex) { return (false, "读取失败：" + ex.Message); }

        int blocks = (data.Length + BlockSize - 1) / BlockSize;
        DiagTracer.Trace("Dfu", $"发送 {Path.GetFileName(path)}：{data.Length} 字节 / {blocks} 块");

        var chunk = new byte[BlockSize];

        for (int i = 0; i < blocks; i++)
        {
            ct.ThrowIfCancellationRequested();

            int len = Math.Min(BlockSize, data.Length - i * BlockSize);
            Buffer.BlockCopy(data, i * BlockSize, chunk, 0, len);

            int rc = session.Control(0x21, DfuDnLoad, (ushort)i, 0, chunk, (ushort)len, out int win32);

            // 刚复位过的端口第一块经常超时（win32=121）：EP0 还没醒。
            // 先问一次状态把它叫起来，再重试同一块，否则整个文件就白发。
            if (rc < 0)
            {
                var wake = new byte[6];
                session.Control(0xA1, DfuGetStatus, 0, 0, wake, 6, out _);
                Thread.Sleep(120);
                rc = session.Control(0x21, DfuDnLoad, (ushort)i, 0, chunk, (ushort)len, out win32);
            }

            if (rc < 0)
                return (false, $"第 {i + 1}/{blocks} 块发送失败（win32={win32}）");

            if (!WaitIdle(session, ct, out string detail))
                return (false, $"第 {i + 1}/{blocks} 块之后设备没回到空闲：{detail}");

            if (progress != null && (i % 16 == 0 || i == blocks - 1))
                progress.Report((double)(i + 1) / blocks);
        }

        if (notifyFinished)
        {
            // 零长度 DNLOAD：告诉设备传输结束
            session.Control(0x21, DfuDnLoad, (ushort)blocks, 0, null, 0, out int win32);
            DiagTracer.Trace("Dfu", $"通知结束 win32={win32}");
        }

        // 收完最后一块后设备会停在 dfuMANIFEST（6/7/8），必须由主机继续问状态它才往下走：
        // 6 → 7 → 8 → 复位执行固件。不推就一直卡在 6，表现就是「发完了设备毫无反应」。
        // 设备开始执行固件时会断开 USB，这时 GETSTATUS 直接失败，正好当作成功退出。
        for (int i = 0; i < 400; i++)
        {
            ct.ThrowIfCancellationRequested();

            var status = new byte[6];
            int rc = session.Control(0xA1, DfuGetStatus, 0, 0, status, 6, out int statusErr);
            if (rc < 0)
            {
                DiagTracer.Trace("Dfu", $"设备已断开（win32={statusErr}），固件开始执行");
                break;
            }

            byte state = status[4];
            if (state == 0 || state == 2) break;     // 回到 idle：没有走 manifest

            // state=7 = dfuMANIFEST-WAIT-RESET：设备在这里等主机复位，不会自己往下走。
            // 之前这里一直等到超时（400×30ms），复位就太晚了，iBSS 永远起不来。
            if (resetExpected && state >= 7)
            {
                DiagTracer.Trace("Dfu", $"到 state={state}，交给上层复位");
                break;
            }

            if (i == 0) DiagTracer.Trace("Dfu", $"manifest 阶段 state={state}");

            Thread.Sleep(30);
        }

        return (true, "");
    }

    /// <summary>轮询 DFU_GETSTATUS，直到设备不再是 dfuDNBUSY。</summary>
    private static bool WaitIdle(WinUsbDfu.Session session, CancellationToken ct, out string detail)
    {
        detail = "";
        var status = new byte[6];

        for (int tries = 0; tries < 200; tries++)
        {
            ct.ThrowIfCancellationRequested();

            int rc = session.Control(0xA1, DfuGetStatus, 0, 0, status, 6, out int win32);
            if (rc < 0) { detail = "GETSTATUS 失败 win32=" + win32; return false; }

            byte state = status[4];
            int poll = status[1] | (status[2] << 8) | (status[3] << 16);

            if (state == StateDfuError) { detail = "设备报错（dfuERROR）"; return false; }
            if (state != StateDfuDnBusy) return true;

            // 设备自己说还要多久，按它的节奏等；不给就按 10 毫秒轮询
            Thread.Sleep(Math.Max(poll, 10));
        }

        detail = "等待超时";
        return false;
    }

    /// <summary>
    /// 在 Recovery 模式下执行一条命令（如 bootx）。走 0x40,0x00 的厂商请求，
    /// 字符串连同结尾的 \0 一起发过去。
    /// </summary>
    public static async Task<(bool Ok, string Message)> SendCommandAsync(
        string command, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var dev = FindRecovery();
            if (dev == null) return (false, "没有检测到 Recovery 模式的设备");

            using var session = WinUsbDfu.Session.Open(dev, out string error);
            if (session == null) return (false, error);

            var bytes = System.Text.Encoding.ASCII.GetBytes(command + "\0");
            int rc = session.Control(0x40, 0x00, 0, 0, bytes, (ushort)bytes.Length, out int win32);
            if (rc < 0) return (false, $"命令发送失败（win32={win32}）");

            DiagTracer.Trace("Dfu", "命令 " + command + " 已发送");
            return (true, "");
        }, ct).ConfigureAwait(false);
    }

    /// <summary>发完 iBSS/iBEC 后设备要重新枚举，这里等它出现在指定模式。</summary>
    public static async Task<bool> WaitModeAsync(string mode, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var dev = WinUsbDfu.Enumerate().FirstOrDefault(d => d.Mode == mode);
            if (dev != null)
            {
                // 能打开才算真的就绪：重枚举的瞬间设备节点在，但驱动还没挂上
                using var probe = WinUsbDfu.Session.Open(dev, out _);
                if (probe != null) return true;
            }
            try { await Task.Delay(300, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }
}
