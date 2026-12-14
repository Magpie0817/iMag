using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace iMag.Services.Drivers;

/// <summary>四类 Apple 组件，顺序即界面展示顺序。</summary>
public enum AppleDriverKind
{
    ApplicationSupport32,
    ApplicationSupport64,
    MobileDeviceSupport,
    MobileDeviceService,
}

public enum AppleDriverState
{
    /// <summary>已安装且文件/服务都在。</summary>
    Ok,
    /// <summary>完全没装。</summary>
    Missing,
    /// <summary>登记了但东西不全（文件缺失 / 驱动缺失 / 服务停了）。</summary>
    Broken,
}

/// <summary>单个组件的检测结论。</summary>
public sealed class AppleDriverItem
{
    public AppleDriverKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string Note { get; init; } = "";
    public AppleDriverState State { get; init; }

    /// <summary>Apple 应用程序支持只被 iTunes / 苹果自家 App 需要，连设备并不依赖它。</summary>
    public bool Optional { get; init; }

    public bool NeedsWork => State != AppleDriverState.Ok;

    public string StateText => State switch
    {
        AppleDriverState.Ok => "已安装",
        AppleDriverState.Broken => "需要修复",
        _ => "未安装",
    };
}

/// <summary>一次检测的完整结论。</summary>
public sealed class AppleDriverReport
{
    public IReadOnlyList<AppleDriverItem> Items { get; init; } = Array.Empty<AppleDriverItem>();

    /// <summary>USB 总线上是否存在 iOS 设备（VID 05AC）。驱动没装时这里仍然是 true。</summary>
    public bool AppleUsbPresent { get; init; }
    public int AppleUsbCount { get; init; }

    /// <summary>插着的设备处在恢复模式 / DFU。这种状态下 usbmuxd 本来就看不到它，不能当成「驱动坏了」。</summary>
    public bool AppleUsbInRecovery { get; init; }

    public bool HasRequiredProblem
    {
        get
        {
            foreach (var i in Items)
                if (!i.Optional && i.NeedsWork) return true;
            return false;
        }
    }

    public bool HasAnyProblem
    {
        get
        {
            foreach (var i in Items)
                if (i.NeedsWork) return true;
            return false;
        }
    }

    public string BrokenSummary
    {
        get
        {
            var names = new List<string>();
            foreach (var i in Items)
                if (i.NeedsWork) names.Add(i.Title);
            return names.Count == 0 ? "驱动正常" : string.Join("、", names);
        }
    }
}

/// <summary>
/// Apple 驱动检测。全部只读、不需要管理员权限。
///
/// 判定以**文件实际存在**为准，注册表只用来补版本号和卸载用的 ProductCode：
/// 这台机器上就见过「注册表里还留着 Apple 应用程序支持 (32 位)，目录早被删空」的残留，
/// 只查注册表会得出「已安装」的错误结论。反过来只查文件也不行 —— 有 MSI 登记时
/// 重装需要先卸载，那个 ProductCode 只存在于注册表。
/// </summary>
public static class AppleDriverDetector
{
    public const string AmdsServiceName = "Apple Mobile Device Service";

    private static string CommonFilesX86 =>
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);
    private static string CommonFilesX64 =>
        Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);

    /// <summary>AAS 的安装目录（32 / 64 位分别落在各自的 Common Files 下）。</summary>
    public static string AppSupportDir(bool x64) => Path.Combine(
        x64 ? CommonFilesX64 : CommonFilesX86, "Apple", "Apple Application Support");

    public static string MobileDeviceSupportDir =>
        Path.Combine(CommonFilesX64, "Apple", "Mobile Device Support");

    public static AppleDriverReport Detect()
    {
        var uninstall = RegistryIndex.Read();

        var items = new List<AppleDriverItem>
        {
            ProbeAppSupport(false, AppleDriverKind.ApplicationSupport32, "Apple 应用程序支持 (32 位)", uninstall),
            ProbeAppSupport(true, AppleDriverKind.ApplicationSupport64, "Apple 应用程序支持 (64 位)", uninstall),
            ProbeMobileDeviceSupport(uninstall),
            ProbeService(),
        };

        var usb = UsbProbe.Read();
        return new AppleDriverReport
        {
            Items = items,
            AppleUsbPresent = usb.Count > 0,
            AppleUsbCount = usb.Count,
            AppleUsbInRecovery = usb.Exists(UsbProbe.IsRecovery),
        };
    }

    private static AppleDriverItem ProbeAppSupport(
        bool x64, AppleDriverKind kind, string title, RegistryIndex uninstall)
    {
        string dir = AppSupportDir(x64);
        string core = Path.Combine(dir, "CoreFoundation.dll");
        bool hasCore = File.Exists(core);

        var entry = uninstall.FindAppSupport(x64);
        string version = hasCore ? FileVersion.Of(core) : "";

        AppleDriverState state;
        string note;

        if (hasCore)
        {
            state = AppleDriverState.Ok;
            note = version.Length > 0 ? $"已安装 {version}" : "已安装";
        }
        else if (entry != null)
        {
            state = AppleDriverState.Broken;
            note = "注册信息残留，文件已丢失";
        }
        else
        {
            state = AppleDriverState.Missing;
            note = "未安装";
        }

        return new AppleDriverItem
        {
            Kind = kind,
            Title = title,
            Note = note,
            State = state,
            Optional = true,   // 只影响 iTunes / 苹果自家 App，不影响连设备
        };
    }

    private static AppleDriverItem ProbeMobileDeviceSupport(RegistryIndex uninstall)
    {
        string exe = Path.Combine(MobileDeviceSupportDir, "AppleMobileDeviceService.exe");
        bool hasExe = File.Exists(exe);
        bool hasDriver = DriverStore.HasUsbAapl();
        var entry = uninstall.FindMobileDeviceSupport();

        AppleDriverState state;
        string note;

        if (hasExe && hasDriver)
        {
            state = AppleDriverState.Ok;
            string version = FileVersion.Of(exe);
            note = version.Length > 0 ? $"已安装 {version}" : "已安装";
        }
        else if (hasExe || hasDriver || entry != null)
        {
            state = AppleDriverState.Broken;
            note = "需要修复";
            if (!hasExe) note += " | 服务程序缺失";
            if (!hasDriver) note += " | usbaapl64 驱动缺失";
        }
        else
        {
            state = AppleDriverState.Missing;
            note = "未安装";
        }

        return new AppleDriverItem
        {
            Kind = AppleDriverKind.MobileDeviceSupport,
            Title = "Apple Mobile Device Support",
            Note = note,
            State = state,
            Optional = false,
        };
    }

    private static AppleDriverItem ProbeService()
    {
        var svc = ServiceQuery.Get(AmdsServiceName);

        if (svc == null)
        {
            return new AppleDriverItem
            {
                Kind = AppleDriverKind.MobileDeviceService,
                Title = L.T("AppleDriverProbe.Title.bac4d272", "Apple Mobile Device 服务"),
                Note = "服务未注册",
                State = AppleDriverState.Missing,
                Optional = false,
            };
        }

        bool running = svc.State == 4; // SERVICE_RUNNING
        return new AppleDriverItem
        {
            Kind = AppleDriverKind.MobileDeviceService,
            Title = L.T("AppleDriverProbe.Title.bac4d272", "Apple Mobile Device 服务"),
            Note = running ? "正在运行" : $"已停止（{svc.StateText}）",
            State = running ? AppleDriverState.Ok : AppleDriverState.Broken,
            Optional = false,
        };
    }
}

/// <summary>
/// 「程序和功能」里的 Apple 条目索引。
/// 只用来补版本号 / 拿卸载用的 ProductCode，检测结论不以它为准。
/// </summary>
public sealed class RegistryIndex
{
    public sealed class Entry
    {
        public string Name { get; init; } = "";
        public string Version { get; init; } = "";
        public string ProductCode { get; init; } = "";
        public string InstallLocation { get; init; } = "";
    }

    private readonly List<Entry> _entries = new();

    public IReadOnlyList<Entry> Entries => _entries;

    public static RegistryIndex Read()
    {
        var index = new RegistryIndex();
        Collect(index, RegistryHive.LocalMachine, RegistryView.Registry64);
        Collect(index, RegistryHive.LocalMachine, RegistryView.Registry32);
        Collect(index, RegistryHive.CurrentUser, RegistryView.Default);
        return index;
    }

    private static void Collect(RegistryIndex index, RegistryHive hive, RegistryView view)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall == null) return;

            foreach (var sub in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var key = uninstall.OpenSubKey(sub);
                    if (key == null) continue;

                    string name = key.GetValue("DisplayName") as string ?? "";
                    if (name.Length == 0) continue;
                    if (name.IndexOf("Apple", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    index._entries.Add(new Entry
                    {
                        Name = name,
                        Version = key.GetValue("DisplayVersion") as string ?? "",
                        ProductCode = sub,
                        InstallLocation = key.GetValue("InstallLocation") as string ?? "",
                    });
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool IsAppSupport(string name) =>
        name.Contains("Apple Application Support", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Apple 应用程序支持", StringComparison.OrdinalIgnoreCase);

    private static bool LooksX86(string entryName, string installLocation) =>
        entryName.Contains("32", StringComparison.Ordinal) ||
        installLocation.Contains("Program Files (x86)", StringComparison.OrdinalIgnoreCase) ||
        installLocation.Contains("Program Files（x86）", StringComparison.OrdinalIgnoreCase);

    public Entry? FindAppSupport(bool x64)
    {
        foreach (var e in _entries)
        {
            if (!IsAppSupport(e.Name)) continue;
            bool x86 = LooksX86(e.Name, e.InstallLocation);
            if (x64 ? !x86 : x86) return e;
        }
        return null;
    }

    public Entry? FindMobileDeviceSupport()
    {
        foreach (var e in _entries)
        {
            bool isSupport =
                e.Name.Contains("Apple Mobile Device Support", StringComparison.OrdinalIgnoreCase) ||
                e.Name.Contains("Apple 移动设备支持", StringComparison.OrdinalIgnoreCase);
            if (!isSupport) continue;

            // 「Apple Mobile Device 服务 / Service」是另一个条目，别混进来
            if (e.Name.Contains("服务", StringComparison.Ordinal) ||
                e.Name.Contains("Service", StringComparison.OrdinalIgnoreCase))
                continue;

            return e;
        }
        return null;
    }
}

/// <summary>从文件里读版本号，比问 MSI 可靠（残留登记也能问出个空值）。</summary>
internal static class FileVersion
{
    public static string Of(string path)
    {
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            string v = info.FileVersion ?? "";
            if (v.Length == 0) v = info.ProductVersion ?? "";
            return v.Split(' ')[0].Trim();
        }
        catch { return ""; }
    }
}

/// <summary>服务查询（只读）。</summary>
internal static class ServiceQuery
{
    public sealed class Info
    {
        public uint State { get; init; }
        public string StateText => State switch
        {
            1 => "已停止",
            2 => "正在启动",
            3 => "正在停止",
            4 => "运行中",
            5 => "正在继续",
            6 => "正在暂停",
            7 => "已暂停",
            _ => $"状态 {State}",
        };
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public static Info? Get(string name)
    {
        IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManager(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero) return null;

            svc = OpenService(scm, name, ServiceQueryStatus);
            if (svc == IntPtr.Zero) return null;

            var st = new SERVICE_STATUS();
            if (!QueryServiceStatus(svc, ref st)) return null;
            return new Info { State = st.dwCurrentState };
        }
        catch { return null; }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }
}

/// <summary>判断 usbaapl64 驱动是否已经在 DriverStore 里（无需管理员权限就能读目录）。</summary>
internal static class DriverStore
{
    public static bool HasUsbAapl()
    {
        try
        {
            string repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "DriverStore", "FileRepository");
            if (!Directory.Exists(repo)) return false;

            foreach (var dir in Directory.EnumerateDirectories(repo, "usbaapl*.inf_*"))
            {
                if (File.Exists(Path.Combine(dir, "usbaapl64.sys")) ||
                    File.Exists(Path.Combine(dir, "usbaapl.sys")))
                    return true;
            }
        }
        catch { }
        return false;
    }
}

/// <summary>
/// USB 层面探测 iOS 设备：cfgmgr32 的设备实例 ID 里带 VID_05AC + 已知 iOS PID 就说明「线插着、设备在」。
/// 驱动没装时这里依然是 true —— 正好用来区分「没插设备」和「插了但驱动/服务有问题」。
///
/// 只认 iPhone/iPad 的 PID，并且跳过复合设备的子接口（&amp;MI_xx）：
/// 键盘鼠标也是 VID_05AC，不筛会把它们当成手机。
/// </summary>
internal static class UsbProbe
{
    // FILTER_ENUMERATOR=0x1（限定 USB 枚举器）+ FILTER_PRESENT=0x100（只要当前插着的）
    private const uint CmGetIdListFilter = 0x00000101;

    private static readonly HashSet<string> IosPids = new(StringComparer.OrdinalIgnoreCase)
    {
        "1227", // DFU
        "1281", // 恢复模式
        "1290", "1291", "1292", "1293", "1297", "129A", "129E",
        "12A0", "12A8", "12AA", "12AB", "12AC", "12AD",
    };

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_Size(out uint length, string? filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List(string? filter, [Out] char[] buffer, uint length, uint flags);

    public static List<string> Read()
    {
        var result = new List<string>();
        try
        {
            if (CM_Get_Device_ID_List_Size(out uint size, "USB", CmGetIdListFilter) != 0)
                return result;
            if (size == 0 || size > 64 * 1024) return result;

            var buf = new char[size];
            if (CM_Get_Device_ID_List("USB", buf, size, CmGetIdListFilter) != 0)
                return result;

            var sb = new StringBuilder((int)size);
            foreach (char ch in buf)
            {
                if (ch != '\0')
                {
                    sb.Append(ch);
                    continue;
                }

                if (sb.Length == 0) continue;
                string id = sb.ToString();
                sb.Clear();

                if (!IsIosDevice(id)) continue;
                result.Add(id);
            }
        }
        catch { }
        return result;
    }

    /// <summary>恢复模式(1281) / DFU(1227)：这两种状态下 usbmuxd 不会列出设备，属于正常现象。</summary>
    public static bool IsRecovery(string id)
    {
        int pidAt = id.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
        if (pidAt < 0 || pidAt + 8 > id.Length) return false;
        string pid = id.Substring(pidAt + 4, 4);
        return pid.Equals("1281", StringComparison.OrdinalIgnoreCase) ||
               pid.Equals("1227", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIosDevice(string id)
    {
        if (id.IndexOf("VID_05AC", StringComparison.OrdinalIgnoreCase) < 0) return false;
        // 复合设备的子接口：一个设备会拆成 5~6 条，去重只留父设备
        if (id.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0) return false;

        int pidAt = id.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
        if (pidAt < 0 || pidAt + 8 > id.Length) return false;

        string pid = id.Substring(pidAt + 4, 4);
        return IosPids.Contains(pid);
    }
}
