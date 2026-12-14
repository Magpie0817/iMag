using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AdiProbe;

/// <summary>
/// 32 位探针：直接用某台机器上现成的 Apple objc 运行时 + AOSKit，
/// 验证「不经过任何服务器，在本机取到 anisette 头」这条路是否可行。
///
/// 做法与 AltServer-Windows 的 AnisetteDataManager 一致：
///   SetDllDirectory(运行时目录) → LoadLibrary(objc / Foundation / AOSKit)
///   → objc_getClass("AOSUtilities") → objc_msgSend(..., "retrieveOTPHeadersForDSID:", "-2")
///
/// 运行时目录可用三种方式指定（优先级从高到低）：
///   1. 命令行第一个参数
///   2. 环境变量 IMAG_ADI_DIR
///   3. 内置候选列表（爱思 iCloudDll / iTunes Apple Application Support）
/// </summary>
internal static class Program
{
    private static readonly string[] Candidates =
    {
        @"C:\Program Files (x86)\i4Tools7\iCloudDll",
        @"C:\Program Files (x86)\Common Files\Apple\Apple Application Support",
        @"C:\Program Files\Common Files\Apple\Apple Application Support",
    };

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetCurrentDirectoryW(string lpPathName);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate IntPtr GetClassFn(string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate IntPtr RegisterNameFn(string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MsgSend0(IntPtr self, IntPtr sel);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MsgSend1(IntPtr self, IntPtr sel, IntPtr arg1);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr MsgSendUInt(IntPtr self, IntPtr sel, nuint arg1);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate IntPtr MsgSendStr(IntPtr self, IntPtr sel, string arg1);

    private static GetClassFn? _getClass;
    private static RegisterNameFn? _sel;
    private static MsgSend0? _msg0;
    private static MsgSend1? _msg1;
    private static MsgSendUInt? _msgUInt;
    private static MsgSendStr? _msgStr;

    private static IntPtr _nsString;

    private static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== Apple ADI 本机探针 ===");
        Console.WriteLine($"进程位数 : {(Environment.Is64BitProcess ? "x64" : "x86")}");
        Console.WriteLine($"OS       : {RuntimeInformation.OSDescription}");
        Console.WriteLine();

        if (Environment.Is64BitProcess)
        {
            Console.WriteLine("[FAIL] 当前是 64 位进程，无法加载 32 位 Apple 库");
            Environment.ExitCode = 2;
            return;
        }

        string? dir = ResolveDir(args);
        if (dir == null)
        {
            Console.WriteLine("[FAIL] 没有找到可用的 Apple 运行时目录");
            Environment.ExitCode = 2;
            return;
        }

        Console.WriteLine($"[1/5] 运行时目录\n      {dir}");
        Console.WriteLine();

        SetCurrentDirectoryW(dir);
        SetDllDirectoryW(dir);
        Environment.SetEnvironmentVariable("PATH", dir + ";" + Environment.GetEnvironmentVariable("PATH"));

        IntPtr hObjc = LoadW("objc.dll", dir);
        IntPtr hFoundation = LoadW("Foundation.dll", dir);
        IntPtr hCoreFoundation = LoadW("CoreFoundation.dll", dir);
        IntPtr hAosKit = LoadW("AOSKit.dll", dir);

        Console.WriteLine();
        if (hObjc == IntPtr.Zero || hAosKit == IntPtr.Zero)
        {
            Console.WriteLine("[FAIL] 关键库加载失败，后续无法继续");
            if (hAosKit == IntPtr.Zero && hObjc != IntPtr.Zero)
            {
                Console.WriteLine("       hint: objc.dll 可能太旧，缺 AOSKit 需要的导出");
                CheckExports(hObjc, "_Block_object_dispose", "_Block_object_assign",
                    "_NSConcreteStackBlock", "_NSConcreteGlobalBlock", "_objc_empty_cache");
            }

            Environment.ExitCode = 2;
            return;
        }

        Console.WriteLine("[2/5] 绑定 Objective-C 运行时函数");
        _getClass = Bind<GetClassFn>(hObjc, "objc_getClass");
        _sel = Bind<RegisterNameFn>(hObjc, "sel_registerName");
        _msg0 = Bind<MsgSend0>(hObjc, "objc_msgSend");
        _msg1 = Bind<MsgSend1>(hObjc, "objc_msgSend");
        _msgUInt = Bind<MsgSendUInt>(hObjc, "objc_msgSend");
        _msgStr = Bind<MsgSendStr>(hObjc, "objc_msgSend");

        if (_getClass == null || _sel == null || _msg0 == null || _msg1 == null || _msgStr == null || _msgUInt == null)
        {
            Console.WriteLine("[FAIL] objc 运行时函数绑定失败");
            Environment.ExitCode = 2;
            return;
        }

        _nsString = _getClass("NSString");
        Console.WriteLine();

        Console.WriteLine("[3/5] 查找 AOSUtilities 类");
        IntPtr cls = _getClass("AOSUtilities");
        Console.WriteLine($"      AOSUtilities = {(cls == IntPtr.Zero ? "未找到" : "0x" + cls.ToString("X"))}");
        if (cls == IntPtr.Zero)
        {
            Console.WriteLine("[FAIL] AOSKit 没有注册 AOSUtilities，可能是版本过旧");
            Environment.ExitCode = 3;
            return;
        }

        IntPtr selOtpHeaders = _sel("retrieveOTPHeadersForDSID:");
        Console.WriteLine($"      retrieveOTPHeadersForDSID: = {(selOtpHeaders == IntPtr.Zero ? "未注册" : "OK")}");

        Console.WriteLine();
        Console.WriteLine("[4/5] 调用 retrieveOTPHeadersForDSID:(\"-2\")");
        Console.WriteLine("      首次调用会向 Apple 申请设备凭证，可能需要几秒…");

        IntPtr dsid = Str("-2");
        IntPtr headers = _msg1(cls, selOtpHeaders, dsid);

        if (headers == IntPtr.Zero)
        {
            Console.WriteLine("[FAIL] 返回 nil —— Apple 没有给出 OTP 头");
            TryFallbacks(cls);
            Environment.ExitCode = 3;
            return;
        }

        Console.WriteLine($"      返回对象: {Truncate(Describe(headers), 200)}");
        Console.WriteLine();

        Console.WriteLine("[5/5] 导出全部字段");
        var pairs = DumpDictionary(headers);
        if (pairs.Count == 0)
        {
            Console.WriteLine("      （字典为空，或不是 NSDictionary）");
            Environment.ExitCode = 4;
            return;
        }

        foreach (var kv in pairs)
        {
            string shown = kv.Value.Length <= 32 ? kv.Value : kv.Value.Substring(0, 20) + "…" + kv.Value.Substring(kv.Value.Length - 8);
            Console.WriteLine($"      {kv.Key,-24} = {shown}   (长度 {kv.Value.Length})");
        }

        Console.WriteLine();
        bool hasMd = pairs.Exists(p => p.Key == "X-Apple-I-MD");
        bool hasMachine = pairs.Exists(p => p.Key == "X-Apple-I-MD-M");
        bool hasDevice = pairs.Exists(p => p.Key == "X-Mme-Device-Id");
        Console.WriteLine(hasMd && hasMachine
            ? $"[PASS] 本机成功生成 anisette 头（Device-Id {(hasDevice ? "有" : "无")}）—— 不需要任何服务器"
            : "[FAIL] 缺少 X-Apple-I-MD / X-Apple-I-MD-M");

        Environment.ExitCode = hasMd && hasMachine ? 0 : 4;
    }

    private static string? ResolveDir(string[] args)
    {
        var tries = new List<string>();
        if (args.Length > 0) tries.Add(args[0]);
        string? env = Environment.GetEnvironmentVariable("IMAG_ADI_DIR");
        if (!string.IsNullOrWhiteSpace(env)) tries.Add(env);
        tries.AddRange(Candidates);

        foreach (string d in tries)
        {
            bool ok = File.Exists(Path.Combine(d, "objc.dll")) && File.Exists(Path.Combine(d, "AOSKit.dll"));
            Console.WriteLine($"      探测 {d}  →  {(ok ? "可用" : "跳过")}");
            if (ok) return d;
        }

        return null;
    }

    private static void TryFallbacks(IntPtr cls)
    {
        Console.WriteLine("      尝试其它入口…");
        foreach (string name in new[] { "retrieveOTPHeadersForDSID:", "retrieveOTPHeadersForDSID" })
        {
            IntPtr s = _sel!(name);
            if (s != IntPtr.Zero)
            {
                Console.WriteLine($"      选择器 {name} 存在");
            }
        }

        // 有的版本要先建 AOSAccount / 调 currentDevice
        foreach (string clsName in new[] { "AOSAccount", "AOSDevice", "AOSUtilities" })
        {
            IntPtr c = _getClass!(clsName);
            Console.WriteLine($"      类 {clsName,-14} {(c == IntPtr.Zero ? "无" : "有")}");
            if (c == IntPtr.Zero) continue;

            foreach (string selName in new[] { "currentDevice", "sharedInstance", "defaultStore" })
            {
                IntPtr s = _sel!(selName);
                if (s == IntPtr.Zero) continue;
                IntPtr r = _msg0!(c, s);
                Console.WriteLine($"        +[{clsName} {selName}] → {(r == IntPtr.Zero ? "nil" : Describe(r))}");
            }
        }
    }

    private static void CheckExports(IntPtr h, params string[] names)
    {
        Console.WriteLine("      检查 objc.dll 导出：");
        foreach (string n in names)
        {
            IntPtr p = GetProcAddress(h, n);
            Console.WriteLine($"        {n,-26} {(p == IntPtr.Zero ? "缺失" : "OK")}");
        }
    }

    private static IntPtr LoadW(string name, string dir)
    {
        string full = Path.Combine(dir, name);
        if (!File.Exists(full))
        {
            Console.WriteLine($"      {name,-20} 不存在");
            return IntPtr.Zero;
        }

        IntPtr h = LoadLibraryW(full);
        if (h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            Console.WriteLine($"      {name,-20} 加载失败 (Win32 {err})");
        }
        else
        {
            Console.WriteLine($"      {name,-20} OK");
        }

        return h;
    }

    private static T? Bind<T>(IntPtr module, string proc) where T : Delegate
    {
        IntPtr p = GetProcAddress(module, proc);
        if (p == IntPtr.Zero)
        {
            Console.WriteLine($"      {proc,-20} 未导出");
            return null;
        }

        return (T)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
    }

    private static IntPtr Str(string s) => _msgStr!(_nsString, _sel!("stringWithUTF8String:"), s);

    private static List<KeyValuePair<string, string>> DumpDictionary(IntPtr dict)
    {
        var list = new List<KeyValuePair<string, string>>();
        try
        {
            IntPtr allKeys = _msg0!(dict, _sel!("allKeys"));
            if (allKeys == IntPtr.Zero) return list;

            nuint count = (nuint)_msgUInt!(allKeys, _sel!("count"), 0);
            Console.WriteLine($"      字段数: {count}");

            for (nuint i = 0; i < count; i++)
            {
                IntPtr key = _msg1!(allKeys, _sel!("objectAtIndex:"), (IntPtr)i);
                string k = ToUtf8(key);
                IntPtr v = _msg1!(dict, _sel!("objectForKey:"), key);
                string val = ToUtf8(v);
                if (k.Length > 0) list.Add(new KeyValuePair<string, string>(k, val));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"      遍历异常: {ex.Message}");
        }

        return list;
    }

    private static string ToUtf8(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return "";
        try
        {
            IntPtr c = _msg0!(obj, _sel!("UTF8String"));
            return c == IntPtr.Zero ? Describe(obj) : (Marshal.PtrToStringAnsi(c) ?? "");
        }
        catch
        {
            return "";
        }
    }

    private static string Describe(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return "(nil)";
        try
        {
            IntPtr d = _msg0!(obj, _sel!("description"));
            if (d == IntPtr.Zero) return "(nil)";
            IntPtr c = _msg0!(d, _sel!("UTF8String"));
            return c == IntPtr.Zero ? "(nil)" : (Marshal.PtrToStringAnsi(c) ?? "");
        }
        catch (Exception ex)
        {
            return "(读取失败: " + ex.Message + ")";
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
}
