using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace iMag.Services;

/// <summary>
/// libimobiledevice 非线程安全，所有原生调用必须串行化。
/// 这里用一个全局锁 + 一次性加载原生 DLL 来保证安全。
/// </summary>
public static class NativeGate
{
    public static readonly object Gate = new();
    private static bool _loaded;

    /// <summary>是否已经把「真实加载的模块路径」记过一次。</summary>
    private static bool _reportedLoaded;

    public static void EnsureLoaded()
    {
        if (_loaded) { ReportLoadedOnce(); return; }
        lock (Gate)
        {
            if (_loaded) return;
            // 只靠应用目录解析同一个 exe 旁的转发壳（imobiledevice.dll / plist.dll /
            // usbmuxd.dll），不再调用 NativeLibraries.Load()：后者会把未使用的
            // ideviceactivation.dll 和 lighthouse 等一并加载，连带着拖进旧版
            // libxml2 / OpenSSL 依赖。托管层 DllImport 走默认搜索路径，应用目录
            // 就是第一站；投屏子程序已经用同一做法验证过。
            try { SetDllDirectory(AppDomain.CurrentDomain.BaseDirectory); } catch { }
            App.Log("NativeGate: 原生库由应用目录解析（不调用 NativeLibraries.Load）");

            // 把「实际加载的是哪个文件」记下来：换成自编译版本后，这是唯一可靠的验证依据
            LogNativeLibraryInfo();

            _loaded = true;
        }

        ReportLoadedOnce();
    }

    /// <summary>
    /// 首次原生调用之后补一条「真的进内存了」的日志。
    ///
    /// 为什么要这一条：.NET 的原生库是懒加载的，<see cref="NativeLibraries.Load"/> 返回时
    /// imobiledevice.dll 往往还没进内存，此时 GetModuleHandle 拿到的是 0，
    /// 光看启动那条日志分不清「没替换成功」和「还没轮到加载」。
    /// 这里等 imobiledevice.dll 真的被装进来之后，再补一次实际路径 + 大小。
    /// </summary>
    private static void ReportLoadedOnce()
    {
        if (_reportedLoaded) return;
        if (GetModuleHandle("imobiledevice.dll") == IntPtr.Zero) return;
        _reportedLoaded = true;

        foreach (var name in new[] { "imobiledevice.dll", "plist.dll", "usbmuxd.dll" })
        {
            var module = GetModuleHandle(name);
            string line;
            if (module == IntPtr.Zero)
            {
                line = $"{name} 至今未加载（本机这几条链路没用到它）";
            }
            else
            {
                var buffer = new StringBuilder(1024);
                GetModuleFileName(module, buffer, (uint)buffer.Capacity);
                line = $"{name} 实际加载：{buffer}";
                try
                {
                    var info = new FileInfo(buffer.ToString());
                    if (info.Exists) line += $"（{info.Length:N0} 字节）";
                }
                catch { /* 补充信息，取不到就算了 */ }
            }

            DiagTracer.Trace("原生", line);
            App.Log("[原生] " + line);
        }
    }

    /// <summary>
    /// 托管层按基名 DllImport（imobiledevice / plist / usbmuxd），所以这里按文件名查已加载的模块，
    /// 打出完整路径 + 大小 + 修改时间。在「开发者选项 → 查看原始诊断输出」里可见。
    /// </summary>
    private static void LogNativeLibraryInfo()
    {
        foreach (var name in new[] { "imobiledevice.dll", "plist.dll", "usbmuxd.dll" })
        {
            string line;
            try
            {
                var module = GetModuleHandle(name);
                if (module != IntPtr.Zero)
                {
                    var buffer = new StringBuilder(1024);
                    GetModuleFileName(module, buffer, (uint)buffer.Capacity);
                    var path = buffer.ToString();
                    line = $"{name} 已加载：{path}";
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Exists)
                            line += $"（{info.Length:N0} 字节，{info.LastWriteTime:yyyy-MM-dd HH:mm}）";
                    }
                    catch { /* 只是补充信息，取不到就算了 */ }
                }
                else
                {
                    // 还没被首次调用触发加载（.NET 的原生库是懒加载的，Load() 之后也不一定进内存）。
                    // 这不代表有问题 —— 这里改成打「将来会被加载的那个文件」的实际信息。
                    var path = Path.Combine(AppContext.BaseDirectory, name);
                    line = File.Exists(path)
                        ? $"{name} 待首次调用时加载，将使用：{path}（{new FileInfo(path).Length:N0} 字节，{File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}）"
                        : $"{name} 尚未加载，且应用目录里没有这个文件：{path}";
                }
            }
            catch (Exception ex)
            {
                line = $"{name} 状态读取失败：{ex.Message}";
            }

            DiagTracer.Trace("原生", line);
            App.Log("[原生] " + line);
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileName(IntPtr hModule, StringBuilder lpFilename, uint nSize);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);
}
