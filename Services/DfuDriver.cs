using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// USB 驱动准备 —— 让 Windows 把苹果 DFU / Recovery 设备交给 WinUSB 驱动。
///
/// 为什么必须做这件事：DFU(1227) 在裸机上根本没有驱动，Recovery(1281) 会被苹果的
/// usbaapl64 抢走，两种情况下我们的控制传输都发不出去。这里随包带一套自签名的
/// WinUSB inf（覆盖 1227 / 1222 / 1280 / 1281 / 1283 / 1338 / 4141），
/// 首次使用时把证书装进受信任根、inf 加进驱动库，之后由一个常驻的
/// <c>DfuHelper.exe watch</c> 在旁边守着 —— 设备每次重新枚举（pwn 之后、
/// 发完 iBSS 之后都是新的设备实例）都会重新选驱动，必须有人立刻换回来。
///
/// 提权只发生一次：用户同意一次 UAC，后面整条链路都不再打扰。
/// </summary>
public static class DfuDriver
{
    public sealed class Result
    {
        public bool Ok { get; init; }
        public bool Canceled { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>随包的驱动包目录：Tools\ramdisk\drv。</summary>
    public static string DrvDir
    {
        get
        {
            try
            {
                string bin = RamdiskMakerService.ToolsDir;
                return Path.GetFullPath(Path.Combine(bin, "..", "drv"));
            }
            catch { return ""; }
        }
    }

    public static string HelperPath => Path.Combine(DrvDir, "DfuHelper.exe");
    public static string InfPath => Path.Combine(DrvDir, "imagdfu.inf");
    public static string CerPath => Path.Combine(DrvDir, "imagdfu.cer");

    private static string StateDir
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static string LogPath => Path.Combine(StateDir, "dfu-driver.log");
    private static string StopPath => Path.Combine(StateDir, "dfu-driver.stop");

    /// <summary>
    /// 让设备做一次端口复位（等价拔插一次数据线）。
    ///
    /// limera1n 那一次 0x800 传输是被主机从总线上撤掉的，EP0 之后就废了，
    /// 不做端口复位后续任何请求都是超时；pwn 成功后也要靠它让设备重新枚举，
    /// 串口里才会出现 PWND 标记。走常驻的守望进程，不再弹 UAC；
    /// 守望没在跑就退回单次提权。
    /// </summary>
    public static bool PortReset(string instanceId, int timeoutMs = 30000)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;

        string req = Path.Combine(StateDir, "dfu-reset.req");
        string done = Path.Combine(StateDir, "dfu-reset.done");

        try
        {
            if (File.Exists(done)) File.Delete(done);
            File.WriteAllText(req, instanceId);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("DfuDriver", "写复位请求失败：" + ex.Message);
            return false;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool launched = false;

        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (File.Exists(done))
            {
                string text = "";
                try { text = File.ReadAllText(done).Trim(); } catch { }
                try { File.Delete(done); } catch { }
                DiagTracer.Trace("DfuDriver", "端口复位 " + text);
                return text == "ok";
            }

            // 守望没那么快响应，给它一秒半；之后自己提权跑一次
            if (!launched && clock.ElapsedMilliseconds > 1500)
            {
                launched = true;
                try { if (File.Exists(req)) File.Delete(req); } catch { }

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = HelperPath,
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden,
                        WorkingDirectory = DrvDir,
                    };
                    psi.ArgumentList.Add("reset");
                    psi.ArgumentList.Add(instanceId);

                    DiagTracer.Trace("DfuDriver", "单次复位：" + instanceId);
                    using var p = Process.Start(psi);
                    p?.WaitForExit(60000);
                    return p != null && p.ExitCode == 0;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    DiagTracer.Trace("DfuDriver", "复位失败：" + ex.Message);
                    return false;
                }
            }

            Thread.Sleep(120);
        }

        DiagTracer.Trace("DfuDriver", "复位请求超时");
        return false;
    }

    // ------------------------------------------------------------------ 总线复位

    [System.Runtime.InteropServices.DllImport("libusb-1.0.dll")]
    private static extern int libusb_init(out IntPtr ctx);

    [System.Runtime.InteropServices.DllImport("libusb-1.0.dll")]
    private static extern IntPtr libusb_open_device_with_vid_pid(IntPtr ctx, ushort vid, ushort pid);

    [System.Runtime.InteropServices.DllImport("libusb-1.0.dll")]
    private static extern int libusb_reset_device(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("libusb-1.0.dll")]
    private static extern void libusb_close(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("libusb-1.0.dll")]
    private static extern void libusb_exit(IntPtr ctx);

    /// <summary>
    /// 真正的 USB 总线复位。
    ///
    /// <see cref="PortReset"/> 走的是 DICS_PROPCHANGE，只重启驱动节点，
    /// 设备侧收不到 USB reset；IOCTL_USB_HUB_CYCLE_PORT 在 USB 3.0 根集线器上
    /// 直接返回 ERROR_NOT_SUPPORTED（win32=50）。libusb 的 libusb_reset_device
    /// 是 ipwndfu 里 device.reset() 的同一条路，实测可用。
    /// </summary>
    public static bool UsbReset(ushort pid = 0x1227)
    {
        try
        {
            if (libusb_init(out var ctx) != 0) return false;
            try
            {
                var handle = libusb_open_device_with_vid_pid(ctx, 0x05AC, pid);
                if (handle == IntPtr.Zero) return false;
                try { return libusb_reset_device(handle) == 0; }
                finally { libusb_close(handle); }
            }
            finally { libusb_exit(ctx); }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("DfuDriver", "总线复位失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>驱动组件是否齐全。</summary>
    public static bool HasBundle =>
        File.Exists(HelperPath) && File.Exists(InfPath) && File.Exists(CerPath);

    /// <summary>
    /// 设备现在能不能被我们打开 —— 这是判断「驱动就绪」的唯一标准，
    /// 比查服务名可靠：服务名对了但设备正在重枚举同样打不开。
    /// </summary>
    internal static bool CanOpen(WinUsbDfu.Device dev, out string error)
    {
        using var session = WinUsbDfu.Session.Open(dev, out error);
        return session != null;
    }

    /// <summary>
    /// 按芯片决定装哪套驱动：
    ///   A4（8920 / 8922 / 8930，limera1n）→ libusbK。
    ///   A6 及以上（checkm8）→ WinUSB。ipwndfu 用的官方 libusb 只认 WinUSB 设备。
    /// </summary>
    public static string KindFor(string cpid) =>
        cpid is "8920" or "8922" or "8930" ? "k" : "w";

    /// <summary>
    /// 提权启动守望（会弹一次 UAC）。返回时驱动已经装好并且至少切过一次设备。
    /// <paramref name="kind"/> 为 "k"（libusbK）或 "w"（WinUSB）；
    /// <paramref name="minutes"/> 是守望总时长，到期自动退出。
    /// </summary>
    public static async Task<Result> StartWatchAsync(string kind, int minutes, CancellationToken ct)
    {
        if (!HasBundle)
            return new Result { Message = "缺少驱动组件（Tools\\ramdisk\\drv）" };

        string infName = kind == "k" ? "imagdfuk.inf" : "imagdfu.inf";
        if (!File.Exists(Path.Combine(DrvDir, infName)))
            return new Result { Message = "缺少驱动包 " + infName };

        try { if (File.Exists(StopPath)) File.Delete(StopPath); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = HelperPath,
            Arguments = $"watch \"{DrvDir}\" {kind} {minutes}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = DrvDir,
        };

        try
        {
            DiagTracer.Trace("DfuDriver", $"启动守望 kind={kind}：{HelperPath}");
            Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new Result { Canceled = true, Message = "已取消：没有同意管理员权限请求" };
        }
        catch (Exception ex)
        {
            App.Log("启动驱动守望失败: " + ex.Message);
            return new Result { Message = "无法启动驱动组件：" + ex.Message };
        }

        // helper 启动后会重写日志，等它打出 READY
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < deadline)
        {
            if (ct.IsCancellationRequested) return new Result { Message = "已取消" };

            string log = ReadLog();
            if (log.Contains("READY", StringComparison.Ordinal))
                return new Result { Ok = true, Message = "驱动已就绪" };
            if (log.Contains("FAIL", StringComparison.Ordinal))
                return new Result { Message = "驱动准备失败：" + LastLine(log) };

            try { await Task.Delay(300, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return new Result { Message = "已取消" }; }
        }

        return new Result { Message = "驱动准备超时，请检查是否允许了管理员权限" };
    }

    /// <summary>让守望进程退出（写停止标记，helper 下一轮循环看到就收工）。</summary>
    public static void StopWatch()
    {
        try { File.WriteAllText(StopPath, "1"); } catch { }
    }

    /// <summary>只把在线设备切一次（不装证书、不守望），用于「设备已经在 DFU 但打不开」的补救。</summary>
    public static Result SwitchOnce(string kind)
    {
        if (!HasBundle) return new Result { Message = "缺少驱动组件" };

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = HelperPath,
                Arguments = $"switch \"{DrvDir}\" {kind}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = DrvDir,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(60000);
            return new Result { Ok = true, Message = "已切换" };
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new Result { Canceled = true, Message = "已取消：没有同意管理员权限请求" };
        }
        catch (Exception ex)
        {
            return new Result { Message = "切换失败：" + ex.Message };
        }
    }

    private static string ReadLog()
    {
        try
        {
            if (!File.Exists(LogPath)) return "";
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }
        catch { return ""; }
    }

    private static string LastLine(string text)
    {
        var lines = text.TrimEnd().Split('\n');
        return lines.Length == 0 ? "" : lines[^1].Trim();
    }
}
