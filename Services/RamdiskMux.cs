using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// RD（ramdisk）里的 SSH 通道：用随包的 iproxy 把设备 22 端口映到本地。
///
/// **为什么单独一套**：这个功能必须用旧版 libimobiledevice 那套（A5UI 里那份），
/// 新版反而连不上；而 app 读 AFC 用的是新版，两者不能混。所以按目录隔离：
///   Tools\ramdisk\mux\   ← iproxy + usbmuxd + 旧版 DLL，只给 RD 用
///   其它地方            ← 新版，给 AFC / 正常设备用
///
/// 不自己实现 usbmux 协议：那套协议版本差异大，直接用官方 iproxy 最稳。
/// </summary>
public static class RamdiskMux
{
    public static string IproxyPath
        => Path.GetFullPath(Path.Combine(RamdiskMakerService.ToolsDir, "..", "mux", "iproxy.exe"));

    public sealed class Tunnel : IDisposable
    {
        public int LocalPort { get; init; }
        private Process? _proc;

        internal void Attach(Process p) => _proc = p;

        public void Dispose()
        {
            try
            {
                if (_proc is { HasExited: false }) _proc.Kill(true);
                _proc?.Dispose();
            }
            catch { }
            _proc = null;
        }
    }

    /// <summary>
    /// 起一个 iproxy 子进程，等本地端口能吐出 SSH banner 再返回。
    /// 失败返回 null，并给出原因。
    /// </summary>
    public static async Task<Tunnel?> OpenAsync(
        int localPort, string? udid, CancellationToken ct, Action<string>? log = null)
    {
        if (!File.Exists(IproxyPath))
        {
            log?.Invoke("缺少 iproxy");
            return null;
        }

        var args = new System.Collections.Generic.List<string> { localPort.ToString(), "22" };
        if (!string.IsNullOrWhiteSpace(udid)) { args.Add("-u"); args.Add(udid!); }

        var psi = new ProcessStartInfo(IproxyPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,

            // 必须显式指定：iproxy 的 getopt.dll / usbmuxd.dll 是延迟加载的，
            // 工作目录不对就会报"找不到 DLL"。定位到 mux 目录后与它同级的 DLL 全部可见。
            WorkingDirectory = Path.GetDirectoryName(IproxyPath) ?? ".",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Exception ex)
        {
            log?.Invoke("iproxy 启动失败");
            DiagTracer.Trace("Mux", "iproxy 启动异常: " + ex.Message);
            return null;
        }
        if (proc == null) return null;

        // 最多等 12 秒，看端口能不能吐出 SSH banner
        for (int i = 0; i < 40; i++)   // 最多 20 秒：restored 挂载需要时间
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct).ConfigureAwait(false);

            if (proc.HasExited) break;          // iproxy 自己退了，说明没拿到设备
            if (await ProbeAsync(localPort, ct).ConfigureAwait(false))
            {
                var t = new Tunnel { LocalPort = localPort };
                t.Attach(proc);
                return t;
            }
        }

        try { if (!proc.HasExited) proc.Kill(true); } catch { }
        log?.Invoke("通道没起来");
        return null;
    }

    /// <summary>连一下本地端口，能读到 SSH 开头就算通。</summary>
    private static async Task<bool> ProbeAsync(int port, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", port, ct).ConfigureAwait(false);
            using var ns = client.GetStream();
            ns.ReadTimeout = 1500;

            var buf = new byte[32];
            int n = await ns.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            return n >= 4 && buf[0] == (byte)'S' && buf[1] == (byte)'S' && buf[2] == (byte)'H';
        }
        catch { return false; }
    }
}
