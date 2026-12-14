using System;
using System.Runtime.InteropServices;
using iMag.MirrorApp;

namespace iMag.Services;

/// <summary>
/// libimobiledevice 非线程安全，所有原生调用必须串行化。
/// 这里是主程序同名类的精简版：投屏程序只用得到「准备原生库 + 一把全局锁」。
/// </summary>
public static class NativeGate
{
    public static readonly object Gate = new();
    private static bool _loaded;

    public static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;

            // 原生库就在 exe 旁边：imobiledevice.dll / plist.dll / usbmuxd.dll 是同名转发壳，
            // 背后是 libimobiledevice-1.0.dll 那一套（native\win-x64，共 9 个文件，
            // 导入表展开后只剩系统库）。托管层按短名 DllImport，应用目录优先命中，不用额外注册。
            //
            // 不能调 NativeLibraries.Load()：它会把 ideviceactivation、irecovery、lighthouse
            // 一起加载（那几个又拖着旧 OpenSSL 1.1 一串），包里缺任何一个就 FileNotFoundException。
            // 我们一个都用不到，跳过它照样跑得起来（已用探针逐个 API 验过）。
            try { SetDllDirectory(AppDomain.CurrentDomain.BaseDirectory); } catch { }

            HostLog.Write("NativeGate: 原生库由应用目录解析（不调用 NativeLibraries.Load）");
            _loaded = true;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);
}

/// <summary>启动参数。由主程序传进来，格式固定：--udid XXXXX。</summary>
internal static class LaunchArgs
{
    public static string Udid { get; private set; } = "";

    public static void Parse(string[] args)
    {
        if (args == null) return;
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--udid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                Udid = (args[i + 1] ?? "").Trim();
                i++;
            }
        }
    }
}
