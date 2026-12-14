using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

/// <summary>
/// iMag 的 USB 驱动准备工具（需要管理员）。
///
/// 做三件事：
///   1. 把随包的 imagdfu.cer 装进「受信任的根证书」和「受信任的发布者」，
///      这样自签名的 imagdfu.cat 才会被 Windows 认作有效签名；
///   2. 把 imagdfu.inf 加进驱动库（覆盖 DFU / Recovery 全部 PID）；
///   3. 把当前在线的这些设备强制切到这套 WinUSB 驱动上，并常驻守望 ——
///      设备每次重新枚举（pwn 之后、发完 iBSS 之后）都是新的设备实例，
///      Windows 会重新选驱动，苹果的 usbaapl64 会把 Recovery 抢走，
///      所以必须有人在旁边盯着换回来。
///
/// 用法：
///   DfuHelper.exe install &lt;drv目录&gt;          装证书 + 装驱动 + 切一次
///   DfuHelper.exe watch   &lt;drv目录&gt; [分钟]   装完并常驻守望（默认 20 分钟）
///   DfuHelper.exe switch  &lt;drv目录&gt;          只把在线设备切一次
///   DfuHelper.exe status                      打印在线设备
///
/// 日志：%LOCALAPPDATA%\iMag\dfu-driver.log（App 靠它判断进度）
/// 停止：写入 %LOCALAPPDATA%\iMag\dfu-driver.stop，守望循环看到就退出
/// </summary>
internal static class Program
{
    /// <summary>我们的 inf 里给设备起的名字，用来判断某个实例是不是已经归我们管。</summary>
    private const string OurDesc = "Apple Mobile Device (DFU/Recovery)";

    /// <summary>要接管的 PID：DFU(1227/1222)、Recovery(1280/1281)、WTF(1283)、A5/A7 的 DFU(1338/4141)。</summary>
    private static readonly string[] Pids = { "1227", "1222", "1280", "1281", "1283", "1338", "4141" };

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_ALLCLASSES = 0x04;

    private const uint SPDRP_DEVICEDESC = 0x00;
    private const uint SPDRP_SERVICE = 0x04;

    private const uint INSTALLFLAG_FORCE = 0x01;

    private static string _log = "";

    private static void Log(string s)
    {
        string line = DateTime.Now.ToString("HH:mm:ss") + " " + s;
        try { File.AppendAllText(_log, line + Environment.NewLine, Encoding.UTF8); } catch { }
        try { Console.WriteLine(line); } catch { }
    }

    private static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "install";
        string dir = args.Length > 1 ? args[1] : AppContext.BaseDirectory;

        // 两套驱动：w = WinUSB（checkm8 / 引导链），k = libusbK（limera1n）
        string kind = args.Length > 2 ? args[2].ToLowerInvariant() : "w";
        if (kind != "k") kind = "w";

        string infName = kind == "k" ? "imagdfuk.inf" : "imagdfu.inf";
        string service = kind == "k" ? "libusbK" : "WINUSB";

        int minutes = 20;
        if (args.Length > 3 && int.TryParse(args[3], out int m) && m > 0) minutes = m;

        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag");
        Directory.CreateDirectory(baseDir);
        _log = Path.Combine(baseDir, "dfu-driver.log");
        string stopFile = Path.Combine(baseDir, "dfu-driver.stop");

        try { File.WriteAllText(_log, ""); } catch { }

        Log("mode=" + mode + " kind=" + kind);
        Log("dir=" + dir);

        string inf = Path.Combine(dir, infName);
        string cer = Path.Combine(dir, "imagdfu.cer");

        if (mode == "status")
        {
            foreach (var d in Enumerate()) Log($"dev {d.Hwid} service={d.Service} desc={d.Desc}");
            Log("READY");
            return 0;
        }

        // 端口复位（等价拔插一次数据线）。limera1n 的传输被主机撤掉后 EP0 就废了，
        // 必须靠这个才能继续通信；pwn 成功后也要靠它让设备重新枚举出 PWND 标记。
        if (mode == "reset")
        {
            string id = args.Length > 1 ? args[1] : "";
            bool ok = RestartDevice(id);
            Log(ok ? "READY" : "FAIL 复位失败");
            return ok ? 0 : 5;
        }

        // 单独把节点从「已禁用」拉回来（DICS_PROPCHANGE 之后常见，Code 22）
        if (mode == "enable")
        {
            string id = args.Length > 1 ? args[1] : "";
            bool ok = EnableByInstanceId(id);
            Log(ok ? "READY" : "FAIL 启用失败");
            return ok ? 0 : 5;
        }

        if (!File.Exists(inf)) { Log("FAIL 缺少 " + infName); return 2; }

        if (mode == "switch")
        {
            SwitchAll(inf, service);
            Log("READY");
            return 0;
        }

        if (mode != "install" && mode != "watch") { Log("FAIL 未知模式"); return 1; }

        if (!InstallCert(cer)) { Log("FAIL 证书"); return 3; }
        if (!AddDriver(inf)) { Log("FAIL 驱动入库"); return 4; }

        SwitchAll(inf, service);
        Log("READY");

        if (mode == "watch")
        {
            return Watch(inf, service, stopFile, minutes);
        }

        return 0;
    }

    // ------------------------------------------------------------------ 证书

    private static bool InstallCert(string cerPath)
    {
        if (!File.Exists(cerPath)) { Log("FAIL 缺少 imagdfu.cer"); return false; }

        foreach (var name in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            try
            {
                using var store = new X509Store(name, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                using var cert = new X509Certificate2(cerPath);
                if (!store.Certificates.Contains(cert)) store.Add(cert);
                store.Close();
                Log("cert " + name + " ok");
            }
            catch (Exception ex)
            {
                Log("cert " + name + " fail " + ex.Message);
                return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ 驱动入库

    private static bool AddDriver(string inf)
    {
        try
        {
            var psi = new ProcessStartInfo("pnputil.exe", "/add-driver \"" + inf + "\" /install")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) { Log("add-driver 启动失败"); return false; }
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(120000);
            Log("add-driver rc=" + p.ExitCode);
            // 已经装过时 pnputil 会返回非 0（0x80070103 之类），但驱动在库里，继续往下走
            return true;
        }
        catch (Exception ex)
        {
            Log("add-driver 异常 " + ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------------ 设备枚举

    private readonly struct Dev
    {
        public Dev(string hwid, string desc, string service)
        {
            Hwid = hwid; Desc = desc; Service = service;
        }
        public string Hwid { get; }
        public string Desc { get; }
        public string Service { get; }
    }

    /// <summary>列出所有在线的苹果 DFU / Recovery 设备实例。</summary>
    private static List<Dev> Enumerate()
    {
        var list = new List<Dev>();
        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == new IntPtr(-1)) return list;

        try
        {
            var did = new SpDevInfoData();
            did.cbSize = Marshal.SizeOf<SpDevInfoData>();

            for (int i = 0; ; i++)
            {
                if (!SetupDiEnumDeviceInfo(set, i, ref did)) break;

                var id = new StringBuilder(512);
                if (!SetupDiGetDeviceInstanceIdW(set, ref did, id, id.Capacity, out _)) continue;
                string instance = id.ToString();
                if (!instance.StartsWith("USB\\VID_05AC&PID_", StringComparison.OrdinalIgnoreCase)) continue;

                string pid = instance.Substring(17, 4);
                bool watched = false;
                foreach (var p in Pids)
                    if (string.Equals(pid, p, StringComparison.OrdinalIgnoreCase)) { watched = true; break; }
                if (!watched) continue;

                list.Add(new Dev(
                    "USB\\VID_05AC&PID_" + pid.ToUpperInvariant(),
                    ReadString(set, ref did, SPDRP_DEVICEDESC),
                    ReadString(set, ref did, SPDRP_SERVICE)));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        return list;
    }

    private static string ReadString(IntPtr set, ref SpDevInfoData did, uint property)
    {
        var buf = new byte[1024];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref did, property, out _, buf, buf.Length, out int need))
            return "";
        int len = Math.Min(need, buf.Length);
        return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
    }

    // ------------------------------------------------------------------ 强切

    private static void SwitchAll(string inf, string service)
    {
        var switched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dev in Enumerate())
        {
            // 已经归我们管（服务与设备名都对得上）就不用再折腾，切一次设备会重启
            if (string.Equals(dev.Service, service, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(dev.Desc, OurDesc, StringComparison.Ordinal) &&
                !switched.Contains(dev.Hwid))
                continue;

            if (!switched.Add(dev.Hwid)) continue;
            SwitchOne(dev.Hwid, inf, "switch");
        }
    }

    /// <summary>
    /// 切一个硬件 ID。用后台线程 + 超时：设备正跑着同源驱动时
    /// （例如从 WinRa1n 的 libusbK 换到我们的 libusbK），SetupAPI 会先停服务，
    /// 偶发卡住不返回，卡死整条流程比切换失败更糟。
    /// </summary>
    private static bool SwitchOne(string hwid, string inf, string tag)
    {
        bool ok = false;
        bool reboot = false;
        int err = 0;

        var task = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                ok = UpdateDriverForPlugAndPlayDevicesW(
                    IntPtr.Zero, hwid, inf, INSTALLFLAG_FORCE, out reboot);
                if (!ok) err = Marshal.GetLastWin32Error();
            }
            catch (Exception ex) { err = -1; Log(tag + " 异常 " + ex.Message); }
        });

        if (!task.Wait(15000))
        {
            Log($"{tag} {hwid} 超时（15 秒）");
            return false;
        }

        Log($"{tag} {hwid} ok={ok} reboot={reboot} err={err}");
        return ok;
    }

    // ------------------------------------------------------------------ 守望

    private static int Watch(string inf, string service, string stopFile, int minutes)
    {
        Log("watch start " + minutes + "min");

        var deadline = DateTime.UtcNow.AddMinutes(minutes);
        var lastTry = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        string baseDir = Path.GetDirectoryName(stopFile) ?? ".";
        string reqFile = Path.Combine(baseDir, "dfu-reset.req");
        string doneFile = Path.Combine(baseDir, "dfu-reset.done");

        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(stopFile))
            {
                try { File.Delete(stopFile); } catch { }
                Log("watch stop by app");
                break;
            }

            // App 需要端口复位时放一个请求文件，这里代它做（就为了不再弹 UAC）
            if (File.Exists(reqFile))
            {
                string id = "";
                try { id = File.ReadAllText(reqFile).Trim(); } catch { }
                try { File.Delete(reqFile); } catch { }
                bool ok = id.Length > 0 && RestartDevice(id);
                try { File.WriteAllText(doneFile, ok ? "ok" : "fail"); } catch { }
                Log("reset on request " + id + " ok=" + ok);
            }

            var need = new List<Dev>();
            foreach (var dev in Enumerate())
            {
                if (string.Equals(dev.Service, service, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(dev.Desc, OurDesc, StringComparison.Ordinal))
                    continue;
                need.Add(dev);
            }

            foreach (var dev in need)
            {
                // 同一个型号 8 秒内不重复切：设备重枚举需要时间，切太勤会打断枚举
                if (lastTry.TryGetValue(dev.Hwid, out var t) && (DateTime.UtcNow - t).TotalSeconds < 8) continue;
                lastTry[dev.Hwid] = DateTime.UtcNow;

                SwitchOne(dev.Hwid, inf, "watch switch");
                Thread.Sleep(700);
            }

            Thread.Sleep(400);
        }

        Log("watch end");
        return 0;
    }

    // ------------------------------------------------------------------ 端口复位

    /// <summary>
    /// 让指定实例做一次设备重启（DICS_PROPCHANGE）。对 USB 设备就是一次端口复位：
    /// 设备重新走复位、重新枚举，等价于拔插一次数据线，但不用人动手。
    /// </summary>
    private static bool RestartDevice(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) { Log("reset 缺少实例 ID"); return false; }

        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == new IntPtr(-1)) { Log("reset 枚举失败 " + Marshal.GetLastWin32Error()); return false; }

        try
        {
            var did = new SpDevInfoData { cbSize = Marshal.SizeOf<SpDevInfoData>() };
            var sb = new StringBuilder(600);

            for (int i = 0; SetupDiEnumDeviceInfo(set, i, ref did); i++)
            {
                if (!SetupDiGetDeviceInstanceIdW(set, ref did, sb, sb.Capacity, out _)) continue;
                if (!string.Equals(sb.ToString(), instanceId, StringComparison.OrdinalIgnoreCase)) continue;

                var p = new SpPropChangeParams
                {
                    ClassInstallHeader = new SpClassInstallHeader
                    {
                        cbSize = Marshal.SizeOf<SpClassInstallHeader>(),
                        InstallFunction = DIF_PROPERTYCHANGE,
                    },
                    StateChange = DICS_PROPCHANGE,
                    Scope = DICS_FLAG_GLOBAL,
                    HwProfile = 0,
                };

                // 上一次复位有可能把节点留成「已禁用」（CM_PROB_DISABLED = 22）。
                // 对已禁用的节点直接 PROPCHANGE 会**返回成功但什么也不做**，
                // 于是调用方以为复位完成，设备其实根本没枚举回来。先启用一次。
                bool pre = Enable(set, ref did);
                if (pre) Log("reset pre-enable " + instanceId);

                if (!SetupDiSetClassInstallParamsW(set, ref did, ref p, Marshal.SizeOf<SpPropChangeParams>()))
                {
                    Log("reset SetClassInstallParams 失败 " + Marshal.GetLastWin32Error());
                    return false;
                }

                bool ok = SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref did);
                Log("reset " + instanceId + " ok=" + ok + " err=" + (ok ? 0 : Marshal.GetLastWin32Error()));

                // 节点被人手动禁过（或上一次复位把它留成禁用）时，PROPCHANGE 会失败，
                // 这时直接启用一次再试
                if (!ok)
                {
                    bool enabled = Enable(set, ref did);
                    Log("reset enable " + instanceId + " ok=" + enabled);
                    if (enabled) ok = SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref did);
                }

                // PROPCHANGE 的常见副作用：节点被留在禁用态（CM_PROB_DISABLED = 22）。
                // 表现就是「复位完设备就消失了」，而 PROPCHANGE 本身还返回成功。
                // 用一次新的枚举把它拉回来；设备真的重枚举了的话这里会失败，无害。
                bool revived = EnableByInstanceId(instanceId);
                Log("reset post-enable " + instanceId + " ok=" + revived);

                return ok;
            }

            Log("reset 找不到实例 " + instanceId);
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    /// <summary>重新枚举一次，按实例 ID 找到节点并启用它。</summary>
    private static bool EnableByInstanceId(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;

        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == new IntPtr(-1)) return false;

        try
        {
            var did = new SpDevInfoData { cbSize = Marshal.SizeOf<SpDevInfoData>() };
            var sb = new StringBuilder(600);
            for (int i = 0; SetupDiEnumDeviceInfo(set, i, ref did); i++)
            {
                if (!SetupDiGetDeviceInstanceIdW(set, ref did, sb, sb.Capacity, out _)) continue;
                if (!string.Equals(sb.ToString(), instanceId, StringComparison.OrdinalIgnoreCase)) continue;
                return Enable(set, ref did);
            }
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool Enable(IntPtr set, ref SpDevInfoData did)
    {
        var p = new SpPropChangeParams
        {
            ClassInstallHeader = new SpClassInstallHeader
            {
                cbSize = Marshal.SizeOf<SpClassInstallHeader>(),
                InstallFunction = DIF_PROPERTYCHANGE,
            },
            StateChange = DICS_ENABLE,
            Scope = DICS_FLAG_GLOBAL,
            HwProfile = 0,
        };

        if (!SetupDiSetClassInstallParamsW(set, ref did, ref p, Marshal.SizeOf<SpPropChangeParams>()))
            return false;
        return SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref did);
    }

    // ------------------------------------------------------------------ P/Invoke


    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpClassInstallHeader
    {
        public int cbSize;
        public int InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpPropChangeParams
    {
        public SpClassInstallHeader ClassInstallHeader;
        public int StateChange;
        public int Scope;
        public int HwProfile;
    }

    private const int DIF_PROPERTYCHANGE = 0x00000012;
    private const int DICS_PROPCHANGE = 0x00000002;
    private const int DICS_ENABLE = 0x00000001;
    private const int DICS_FLAG_GLOBAL = 0x00000001;

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetClassInstallParamsW(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
        ref SpPropChangeParams classInstallParams, int classInstallParamsSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(int installFunction, IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, int memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
        StringBuilder deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
        uint property, out uint propertyRegDataType, byte[] propertyBuffer, int propertyBufferSize, out int requiredSize);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwndParent, string hardwareId,
        string fullInfPath, uint installFlags, out bool rebootRequired);
}
