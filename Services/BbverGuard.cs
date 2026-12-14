using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;

namespace iMag.Services;

/// <summary>一次 bbver 扫描的结论。</summary>
public sealed class BbverState
{
    /// <summary>插件目录里存在生效中的 bbver（扫描时已尝试改名），或终端里能执行 bbver 命令。</summary>
    public bool Found { get; init; }

    /// <summary>只看到 bbver 的 .bak，说明之前已经停用过。</summary>
    public bool AlreadyDisabled { get; init; }

    /// <summary>成功改名（追加 .bak）的数量。</summary>
    public int Renamed { get; init; }

    /// <summary>改名失败的数量（只读文件系统等）。</summary>
    public int Failed { get; init; }

    /// <summary>被本地保护拦下的数量：系统分区、用户数据区、不在插件注入目录内的位置一律不执行。</summary>
    public int Blocked { get; init; }

    /// <summary>命中的文件路径（生效中的那些）。</summary>
    public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();

    /// <summary>扫描走的通道：AFC / SSH / AFC+SSH；空串表示两条都不通。</summary>
    public string Channel { get; init; } = "";

    /// <summary>日志用的补充说明。</summary>
    public string? Detail { get; init; }

    /// <summary>设备终端里能执行 bbver 命令（插件自带的命令行工具还在）。</summary>
    public bool CliDetected { get; init; }

    /// <summary>终端检测的原始输出（只进日志）。</summary>
    public string? CliOutput { get; init; }

    public bool Accessed => Channel.Length > 0;
}

/// <summary>
/// bbver 插件处置：越狱设备连上后，在插件目录里找 bbver 并把后缀改成 .bak。
///
/// 为什么需要它：bbver 会在运行时篡改设备报告的基带版本号，让非原生的机器看起来像原系统。
/// 只要它还在加载，基带检查的结论就不可信；反过来说，我们改完名字也得等重启
/// （插件随 SpringBoard 一起加载，改名不会把已加载的 dylib 卸载）才真正失效。
/// 所以基带检查在命中这台设备时给出提示：存在异常，请重启后再次检查。
///
/// 三条线索，按代价从低到高：
///   ① AFC（越狱后 com.apple.afc 常被提权到 /，afc2 更是直接给根目录）—— 直接列目录 + afc_rename_path；
///   ② OpenSSH（设备上装了 sshd）—— usbmuxd 端口转发 + SSH 执行 mv，顺便补扫服务器下发的路径；
///   ③ 终端检测 —— SSH 里直接跑一次 bbver，报错不是「命令不存在」就说明插件还在。
///
/// 只对 <see cref="JailbreakDetector"/> 判定为已越狱的设备执行；未越狱设备根本不碰。
/// 开关只在开发人员选项里出现（见 <see cref="IsEnabled"/>）：普通账号无法关闭。
/// </summary>
public static class BbverGuard
{
    /// <summary>命中 bbver 时给基带检查的判定文案（产品口径，别改）。</summary>
    public const string WarningText = "存在异常，请重启后再次检查以便获取正确信息";

    /// <summary>插件文件名前缀（bbver、bbver.dylib、bbver.plist 都算）。</summary>
    private const string FileStem = "bbver";

    /// <summary>
    /// 插件目录。前三个是传统越狱，带 /var/jb 的是 rootless 越狱（Dopamine / roothide）。
    /// 多列几个是为了覆盖不同年代的注入方案，目录不存在会被直接跳过。
    /// </summary>
    private static readonly string[] TweakDirs =
    {
        "/Library/MobileSubstrate/DynamicLibraries",
        "/Library/TweakInject",
        "/usr/lib/TweakInject",
        "/var/jb/Library/MobileSubstrate/DynamicLibraries",
        "/var/jb/Library/TweakInject",
        "/var/jb/usr/lib/TweakInject",
    };

    /// <summary>
    /// 本地离线保护：只允许改这些「插件注入目录」里的东西。
    /// 判断不看路径前缀，而看结尾——rootless 越狱在 /var/jb 下，roothide 在
    /// /var/containers/Bundle/tweaksupport 下，目录结构都是这三套之一，前面挂什么由越狱方式决定。
    /// 这是白名单：服务器下发的路径只要不在其中，就地判错、不执行。
    /// </summary>
    private static readonly string[] TweakLocationSuffixes =
    {
        "/Library/MobileSubstrate/DynamicLibraries",
        "/Library/TweakInject",
        "/usr/lib/TweakInject",
    };

    /// <summary>
    /// 系统分区：改这里可能开不了机（白苹果），任何情况下都不碰。
    /// /usr 整体算系统分区，只放行 /usr/lib/TweakInject（判断见 <see cref="IsSystemRegion"/>）。
    /// </summary>
    private static readonly string[] SystemRoots =
    {
        "/System",
        "/private/preboot",          // iOS 15+ 的系统 cryptex 挂载点
        "/bin",
        "/sbin",
        "/usr",
        "/private/etc",
        "/Applications",
        "/Developer",
        "/cores",
        "/AppleInternal",
        "/private/var/staged_system_apps",
        "/dev",
        "/proc",
        "/sys",
    };

    /// <summary>用户数据与设备安全数据：改这里可能丢数据、丢钥匙串、开不了机。</summary>
    private static readonly string[] UserDataRoots =
    {
        "/private/var/mobile",
        "/private/var/root",
        "/private/var/Keychains",
        "/private/var/containers",
        "/private/var/db",
        "/private/var/preferences",
        "/private/var/protected",
        "/private/var/Managed Preferences",
        "/private/var/stash",
        "/private/var/Backups",
    };

    /// <summary>路径判定结论。</summary>
    private enum PathVerdict
    {
        Allowed,
        Invalid,
        System,
        UserData,
        NotTweak,
    }

    /// <summary>
    /// 服务器下发的插件本体位置（后台「版本 / 设备 → 插件拦截位置」维护）。
    /// 可以是目录，也可以是具体文件；目录里按名字含 bbver 匹配，文件则直接改名。
    /// 本地缓存由 RemoteConfig 负责，断网时用上一次的清单。
    ///
    /// 这份清单是不可信输入：入库前先过 <see cref="ClassifyTarget"/>，
    /// 不合规的直接丢掉并记日志，绝不留在待执行列表里。
    /// </summary>
    private static readonly List<string> ServerPaths = new();

    /// <summary>被本地保护拦下的服务器路径（路径 + 原因），只用于日志与排查。</summary>
    private static readonly List<string> Rejected = new();

    private static readonly object PathsSync = new();

    private static readonly BbverState Empty = new();

    private sealed class Entry
    {
        public BbverState State = Empty;
        public DateTime AtUtc;
    }

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();

    /// <summary>同一时刻只允许一次扫描：两条通道都要动原生层，串行最省心。</summary>
    private static readonly object ScanGate = new();

    /// <summary>缓存有效期。设备重启后 USB 会重枚举，页面那边会主动清缓存；这里是兜底。</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 是否执行。这个功能关系到财产安全判断（bbver 会让非原装机器显示成原系统），
    /// 普通账号没有关闭入口：本地残留 false 也一律按开启处理，只有开发者才关得掉。
    /// </summary>
    public static bool IsEnabled
    {
        get
        {
            if (AppSettings.Instance.BbverGuard) return true;
            try { return !Helpers.DeveloperAccess.Allowed; }
            catch { return true; }
        }
    }

    /// <summary>
    /// 服务器推送的插件位置（合并进扫描目标）。传空集合等于清空。
    /// 这里是本地离线保护的第一道闸：与服务器无关，断网、服务器被改坏都照样生效。
    /// </summary>
    public static void SetServerPaths(IEnumerable<string>? paths)
    {
        lock (PathsSync)
        {
            ServerPaths.Clear();
            Rejected.Clear();
            if (paths == null) return;

            foreach (var raw in paths)
            {
                string? clean = NormalizeDevicePath(raw);
                if (clean == null)
                {
                    // 语法就不合法（相对路径、带通配符或 shell 元字符、路径穿越）
                    Reject(raw, "路径不合法");
                    continue;
                }

                var verdict = ClassifyTarget(clean, out string reason);
                if (verdict != PathVerdict.Allowed)
                {
                    Reject(clean, reason);
                    continue;
                }

                bool exists = false;
                foreach (var known in ServerPaths)
                    if (string.Equals(known, clean, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                if (!exists) ServerPaths.Add(clean);
            }
        }
    }

    /// <summary>记下被拦下的路径：既写诊断日志，也留着给扫描日志汇总。</summary>
    private static void Reject(string? raw, string reason)
    {
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return;
        Rejected.Add(text + "（" + reason + "）");
        DiagTracer.Trace("Bbver", $"已拦截服务器下发的位置：{text}（{reason}）");
    }

    /// <summary>被本地保护拦下的服务器路径（只读副本）。</summary>
    public static IReadOnlyList<string> GetRejected()
    {
        lock (PathsSync) return Rejected.ToArray();
    }

    /// <summary>当前生效的服务器路径（只读副本，日志与扫描用）。</summary>
    public static IReadOnlyList<string> GetServerPaths()
    {
        lock (PathsSync) return ServerPaths.ToArray();
    }

    // ------------------------------------------------------------------ 对外

    public static bool TryGet(string? udid, out BbverState state)
    {
        state = Empty;
        if (string.IsNullOrEmpty(udid)) return false;
        lock (Sync)
        {
            if (!Cache.TryGetValue(udid!, out var entry)) return false;
            if (DateTime.UtcNow - entry.AtUtc > CacheTtl)
            {
                Cache.Remove(udid!);
                return false;
            }
            state = entry.State;
            return true;
        }
    }

    /// <summary>设备断开时清掉结论：重新插上（尤其重启后）必须重新扫一次。</summary>
    public static void Invalidate(string? udid)
    {
        if (string.IsNullOrEmpty(udid)) return;
        lock (Sync) Cache.Remove(udid!);
    }

    /// <summary>扫描一次（有缓存直接返回）。只对已越狱且开启了保护的设备生效。</summary>
    public static BbverState Run(string udid)
    {
        if (string.IsNullOrEmpty(udid)) return Empty;
        if (TryGet(udid, out var cached)) return cached;
        if (!IsEnabled) return Empty;
        if (!JailbreakDetector.TryGetCached(udid, out var jb) || !jb.Detected) return Empty;
        return Scan(udid);
    }

    /// <summary>
    /// 等一次正在进行的扫描（最多 waitMs），拿不到就返回 null。
    /// 基带检查用：结论只取现成的，绝不在比对过程中再拉起一轮 SSH。
    /// </summary>
    public static BbverState? TryGetOrWait(string? udid, int waitMs)
    {
        if (string.IsNullOrEmpty(udid)) return null;
        long deadline = Environment.TickCount64 + Math.Max(0, waitMs);
        while (true)
        {
            if (TryGet(udid, out var state)) return state;

            bool running;
            lock (Sync) running = Running.Contains(udid!);
            if (!running || Environment.TickCount64 >= deadline) return null;
            Thread.Sleep(120);
        }
    }

    /// <summary>给基带结果补一句处置说明（只陈述事实）。</summary>
    public static string? ActionText(BbverState? state)
    {
        if (state is not { Found: true }) return null;
        if (state.Renamed > 0) return "已找到 bbver 插件，文件后缀已改为 .bak。";
        if (state.Failed > 0) return "已找到 bbver 插件，但改名失败，请在设备上手动处理。";
        if (state.CliDetected) return "设备终端里仍能执行 bbver 命令。";
        return "已找到 bbver 插件。";
    }

    // ------------------------------------------------------------------ 扫描

    private static BbverState Scan(string udid)
    {
        lock (ScanGate)
        {
            // 等锁期间可能已经有人扫完了
            if (TryGet(udid, out var cached)) return cached;

            lock (Sync) Running.Add(udid);
            try
            {
                var state = ScanCore(udid);
                lock (Sync) Cache[udid] = new Entry { State = state, AtUtc = DateTime.UtcNow };
                DiagTracer.Trace("Bbver",
                    $"{udid}: 通道={(state.Channel.Length == 0 ? "无" : state.Channel)} " +
                    $"命中={state.Found} 改名={state.Renamed} 失败={state.Failed} " +
                    $"拦截={state.Blocked} 已停用={state.AlreadyDisabled} 终端={state.CliDetected} " +
                    $"路径=[{string.Join("、", state.Paths)}] " +
                    $"服务器路径={GetServerPaths().Count} 被拒={GetRejected().Count} " +
                    $"终端输出=[{state.CliOutput}] {state.Detail}");
                return state;
            }
            finally
            {
                lock (Sync) Running.Remove(udid);
            }
        }
    }

    private static BbverState ScanCore(string udid)
    {
        try
        {
            var custom = GetServerPaths();

            // ① AFC：越狱后这条链路通常已经能读整个文件系统，速度最快
            var byAfc = ScanByAfc(udid, custom);

            // AFC 已经确认命中（改到了文件）：结论已定，不必再花一次 SSH 的时间
            if (byAfc is { Found: true }) return byAfc;

            // ② SSH：补扫服务器下发的路径，并跑一次终端检测
            var bySsh = ScanBySsh(udid, custom);

            if (byAfc == null && bySsh == null)
                return new BbverState { Detail = "AFC 与 SSH 均不可用" };

            return Merge(byAfc, bySsh);
        }
        catch (Exception ex)
        {
            App.Log("bbver 扫描失败（忽略）: " + ex.Message);
            return new BbverState { Detail = ex.GetType().Name + " " + ex.Message };
        }
    }

    // ------------------------------------------------------------------ 通道 ①：AFC

    /// <summary>返回 null 表示这条通道读不到插件目录（交给 SSH），不是「没有 bbver」。</summary>
    private static BbverState? ScanByAfc(string udid, IReadOnlyList<string> custom)
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            iDeviceHandle? device = null;
            AfcClientHandle? client = null;
            LockdownClientHandle? lockdown = null;
            LockdownServiceDescriptorHandle? service = null;
            try
            {
                device = DeviceEnumerator.Open(udid);
                client = OpenAfc(device, out lockdown, out service);
                if (client == null) return null;

                var afc = LibiMobileDevice.Instance.Afc;
                var active = new List<string>();
                var renamed = new List<string>();
                int failed = 0;
                int blocked = 0;
                int already = 0;
                bool readable = false;

                foreach (var dir in TweakDirs)
                {
                    if (afc.afc_read_directory(client, dir, out var names) != AfcError.Success)
                        continue;

                    readable = true;
                    ScanAfcDirectory(afc, client, dir, names, false, active, renamed, ref failed, ref already);
                }

                // 服务器下发的路径：目录按「名字含 bbver」扫，文件直接改名
                foreach (var path in custom)
                {
                    // 第二道闸：即使清单在别处被塞进危险路径，执行前再判一次
                    if (ClassifyTarget(path, out string why) != PathVerdict.Allowed)
                    {
                        blocked++;
                        DiagTracer.Trace("Bbver", $"跳过服务器下发的位置（{why}）：{path}");
                        continue;
                    }

                    if (afc.afc_read_directory(client, path, out var names) == AfcError.Success)
                    {
                        readable = true;
                        ScanAfcDirectory(afc, client, path, names, true, active, renamed, ref failed, ref already);
                        continue;
                    }

                    if (afc.afc_get_file_info(client, path, out _) != AfcError.Success) continue;

                    readable = true;
                    if (IsDisabledName(FileName(path))) { already++; continue; }

                    // 只认插件本体：服务器误填成别的 tweak，也不能顺手给人改名
                    if (!IsPluginFileName(FileName(path)))
                    {
                        blocked++;
                        DiagTracer.Trace("Bbver", $"跳过不是 bbver 的文件：{path}");
                        continue;
                    }

                    active.Add(path);
                    string destination = UniqueBackupPath(afc, client, path);
                    if (afc.afc_rename_path(client, path, destination) == AfcError.Success)
                        renamed.Add(path);
                    else
                        failed++;
                }

                if (!readable) return null;
                return BuildState(active, renamed, failed, blocked, already, "AFC", null, false, null);
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Bbver", "AFC 扫描异常：" + ex.GetType().Name + " " + ex.Message);
                return null;
            }
            finally
            {
                try { client?.Dispose(); } catch { }
                try { service?.Dispose(); } catch { }
                try { lockdown?.Dispose(); } catch { }
                try { device?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>扫一个目录：默认目录只认 bbver 前缀，服务器下发的目录放宽到「名字含 bbver」。</summary>
    private static void ScanAfcDirectory(IAfcApi afc, AfcClientHandle client, string dir,
        IReadOnlyCollection<string> names, bool loose,
        List<string> active, List<string> renamed, ref int failed, ref int already)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in names) if (!string.IsNullOrEmpty(n)) present.Add(n);

        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == "..") continue;
            if (!MatchesPluginName(name, loose)) continue;

            string path = dir + "/" + name;
            if (IsDisabledName(name))
            {
                already++;
                continue;
            }

            // 生效中的 bbver：改名时避开已经存在的 .bak（同名旧备份不能被覆盖）
            active.Add(path);
            string destination = path + ".bak";
            int index = 2;
            while (present.Contains(FileName(destination)) && index <= 9)
            {
                destination = path + ".bak" + index;
                index++;
            }

            if (afc.afc_rename_path(client, path, destination) == AfcError.Success)
                renamed.Add(path);
            else
                failed++;
        }
    }

    private static bool MatchesPluginName(string name, bool loose)
        => loose
            ? name.IndexOf(FileStem, StringComparison.OrdinalIgnoreCase) >= 0
            : name.StartsWith(FileStem, StringComparison.OrdinalIgnoreCase);

    /// <summary>服务器下发的文件路径改名时，先找一个没被占用的 .bak 名字。</summary>
    private static string UniqueBackupPath(IAfcApi afc, AfcClientHandle client, string path)
    {
        string destination = path + ".bak";
        int index = 2;
        while (afc.afc_get_file_info(client, destination, out _) == AfcError.Success && index <= 9)
        {
            destination = path + ".bak" + index;
            index++;
        }
        return destination;
    }

    /// <summary>
    /// 优先用 com.apple.afc（越狱后多半已提权）；读不到再试 afc2add 提供的 com.apple.afc2。
    /// 两者都要靠 lockdown 起服务，afc2 需要先拿服务描述符。
    /// </summary>
    private static AfcClientHandle? OpenAfc(iDeviceHandle device,
        out LockdownClientHandle? lockdown, out LockdownServiceDescriptorHandle? service)
    {
        lockdown = null;
        service = null;

        var afc = LibiMobileDevice.Instance.Afc;
        if (afc.afc_client_start_service(device, out AfcClientHandle direct, "iMag") == AfcError.Success)
            return direct;

        var ld = LibiMobileDevice.Instance.Lockdown;
        if (ld.lockdownd_client_new_with_handshake(device, out LockdownClientHandle client, "iMag") != LockdownError.Success)
            return null;
        lockdown = client;

        if (ld.lockdownd_start_service(client, "com.apple.afc2", out LockdownServiceDescriptorHandle descriptor) != LockdownError.Success)
            return null;
        service = descriptor;

        return afc.afc_client_new(device, descriptor, out AfcClientHandle afc2) == AfcError.Success ? afc2 : null;
    }

    // ------------------------------------------------------------------ 通道 ②：SSH

    /// <summary>返回 null 表示 SSH 连不上（没装 OpenSSH / 改了密码）。</summary>
    private static BbverState? ScanBySsh(string udid, IReadOnlyList<string> custom)
    {
        string script = BuildScript(custom);
        if (!DeviceSsh.TryRun(udid, script, out string stdout, out string stderr, out string detail))
        {
            DiagTracer.Trace("Bbver", "SSH 不可用：" + detail);
            return null;
        }

        var active = new List<string>();
        var renamed = new List<string>();
        int failed = 0;
        int blocked = 0;
        int already = 0;
        bool completed = false;
        bool cliDetected = false;
        string? cliOutput = null;

        foreach (var raw in stdout.Split('\n'))
        {
            string line = raw.Trim('\r', ' ', '\t');
            if (line.Length == 0) continue;
            if (line == "END") { completed = true; continue; }

            // 行格式是 "R|路径"，标记只有一个字符，所以分隔符必然在下标 1
            int bar = line.IndexOf('|');
            if (bar < 1) continue;
            string tag = line.Substring(0, bar);
            string rest = line.Substring(bar + 1);

            switch (tag)
            {
                case "R":
                    active.Add(rest);
                    renamed.Add(rest);
                    break;
                case "F":
                    active.Add(rest);
                    failed++;
                    break;
                case "B":
                    already++;
                    break;
                case "X":
                    // 设备侧保护拦下的路径（系统分区 / 不在插件目录 / 不是 bbver）
                    blocked++;
                    DiagTracer.Trace("Bbver", "设备侧拦截：" + rest);
                    break;
                case "C":
                    // "C|退出码|终端输出"
                    int bar2 = rest.IndexOf('|');
                    string rcText = bar2 < 0 ? rest : rest.Substring(0, bar2);
                    string text = bar2 < 0 ? "" : rest.Substring(bar2 + 1).Trim();
                    int rc = int.TryParse(rcText, out var parsed) ? parsed : -1;
                    cliOutput = "rc=" + rc + (text.Length == 0 ? "" : " " + text);
                    if (!LooksLikeCommandMissing(rc, text)) cliDetected = true;
                    break;
            }
        }

        if (!completed)
            detail += "（脚本未跑完）" + (string.IsNullOrWhiteSpace(stderr) ? "" : " " + stderr.Trim());

        return BuildState(active, renamed, failed, blocked, already, "SSH", detail, cliDetected, cliOutput);
    }

    /// <summary>
    /// 终端里跑一次 bbver。只有「命令根本不存在」才算正常，其余（有输出、或报的是别的错）都算异常。
    /// 不同年代的系统报错措辞不一样（not found / unknown command / command not found），
    /// 统一按关键词认，避免把没装插件的普通越狱机误判。
    /// </summary>
    private static bool LooksLikeCommandMissing(int exitCode, string output)
    {
        if (exitCode == 127 || exitCode == 32512) return true;

        string text = (output ?? "").ToLowerInvariant();
        if (text.Length == 0) return false;

        // 动态库没加载成功（dyld: Library not loaded ... Referenced from: /usr/bin/bbver）
        // 说明命令本身是存在的，插件只是坏了：这属于异常，不能当成「没装」。
        if (text.IndexOf("dyld", StringComparison.Ordinal) >= 0 ||
            text.IndexOf("library not loaded", StringComparison.Ordinal) >= 0 ||
            text.IndexOf("referenced from", StringComparison.Ordinal) >= 0)
            return false;

        string[] markers =
        {
            "not found", "unknown command", "command not found",
            "not recognized", "not recognised", "unknown", "找不到",
        };
        foreach (var m in markers)
            if (text.IndexOf(m, StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    /// <summary>
    /// 一段 sh 脚本干完所有事：逐个目录找 bbver*，把没有 .bak 的改名，并按 R/F/B 回报；
    /// 再补扫服务器下发的路径（目录或单个文件）；最后跑一次终端检测按 C|退出码|输出 回报。
    /// 用 case 而不是后缀判断，是为了让 bbver.dylib.bak 这种已处理的文件不再动第二遍。
    ///
    /// 脚本里带一道设备侧的闸（__ok）：只放行插件注入目录，系统分区与别处一律回 X| 不执行。
    /// 客户端虽然已经过滤过，但这是最后一道防线，宁可多拦。
    /// </summary>
    private static string BuildScript(IReadOnlyList<string> custom)
    {
        var sb = new StringBuilder();

        // 非登录 shell 的 PATH 往往很干净，先把越狱常见的几个 bin 目录补上
        sb.Append("PATH=/usr/bin:/bin:/usr/sbin:/sbin:/usr/local/bin:/var/jb/usr/bin:$PATH; ");

        // 只认插件注入目录；系统分区、用户数据区一律拒绝
        sb.Append("__ok() { case \"$1\" in ")
          .Append("/System|/System/*|/private/preboot|/private/preboot/*|/private/etc|/private/etc/*")
          .Append("|/etc|/etc/*|/bin|/bin/*|/sbin|/sbin/*|/Applications|/Applications/*")
          .Append("|/dev|/dev/*|/proc|/proc/*|/sys|/sys/*) return 1;; ")
          .Append("/usr/*) case \"$1\" in /usr/lib/TweakInject|/usr/lib/TweakInject/*) return 0;; *) return 1;; esac;; ")
          .Append("/private/var/mobile/*|/var/mobile/*|/private/var/root/*|/var/root/*")
          .Append("|/private/var/Keychains/*|/var/Keychains/*|/private/var/db/*|/var/db/*")
          .Append("|/private/var/preferences/*|/var/preferences/*")
          .Append("|/private/var/protected/*|/private/var/stash/*|/var/stash/*) return 1;; ")
          // roothide 的插件目录在容器区，是唯一放行的容器路径（/var 与 /private/var 两种写法都认）
          .Append("/private/var/containers/Bundle/tweaksupport/Library/MobileSubstrate/DynamicLibraries*")
          .Append("|/private/var/containers/Bundle/tweaksupport/Library/TweakInject*")
          .Append("|/private/var/containers/Bundle/tweaksupport/usr/lib/TweakInject*")
          .Append("|/var/containers/Bundle/tweaksupport/Library/MobileSubstrate/DynamicLibraries*")
          .Append("|/var/containers/Bundle/tweaksupport/Library/TweakInject*")
          .Append("|/var/containers/Bundle/tweaksupport/usr/lib/TweakInject*) return 0;; ")
          .Append("/private/var/containers/*|/var/containers/*) return 1;; ")
          .Append("*/Library/MobileSubstrate/DynamicLibraries|*/Library/MobileSubstrate/DynamicLibraries/*")
          .Append("|*/Library/TweakInject|*/Library/TweakInject/*")
          .Append("|*/usr/lib/TweakInject|*/usr/lib/TweakInject/*) return 0;; ")
          .Append("*) return 1;; esac; }; ");

        var dirs = new StringBuilder();
        foreach (var dir in TweakDirs)
        {
            if (dirs.Length > 0) dirs.Append(' ');
            dirs.Append('"').Append(dir).Append('"');
        }

        sb.Append("for d in ").Append(dirs).Append("; do ")
          .Append("[ -d \"$d\" ] || continue; ")
          .Append("for f in \"$d\"/").Append(FileStem).Append(" \"$d\"/").Append(FileStem).Append(".*; do ")
          .Append("[ -e \"$f\" ] || continue; ")
          .Append(RenameOrReport("$f"))
          .Append("done; done; ");

        if (custom.Count > 0)
        {
            var list = new StringBuilder();
            foreach (var p in custom)
            {
                if (list.Length > 0) list.Append(' ');
                list.Append('"').Append(p).Append('"');
            }

            sb.Append("for p in ").Append(list).Append("; do ")
              .Append("[ -e \"$p\" ] || continue; ")
              .Append("if [ -d \"$p\" ]; then ")
              .Append("for f in \"$p\"/*").Append(FileStem).Append("*; do ")
              .Append("[ -e \"$f\" ] || continue; ")
              .Append(RenameOrReport("$f"))
              .Append("done; ")
              .Append("else ")
              // 具体文件：名字里没有 bbver 就不是插件本体，直接回 X 不动它
              .Append("case \"${p##*/}\" in *").Append(FileStem).Append("*) ;; *) echo \"X|$p\"; continue;; esac; ")
              .Append(RenameOrReport("$p"))
              .Append("fi; done; ");
        }

        // 终端检测：bbver 要是不存在，sh 会报 not found / unknown command
        sb.Append("__o=$(bbver 2>&1); __rc=$?; ")
          .Append("printf 'C|%s|%s\\n' \"$__rc\" \"$(printf '%s' \"$__o\" | tr '\\n' ' ' | cut -c1-200)\"; ")
          .Append("echo END");

        return sb.ToString();
    }

    /// <summary>
    /// 单个文件点的处置：已停用记 B；否则先过 __ok 闸，通过才改名（R / F），不通过记 X。
    /// </summary>
    private static string RenameOrReport(string variable)
        => "case \"" + variable + "\" in *.bak|*.bak[0-9]) echo \"B|" + variable + "\";; "
         + "*) if __ok \"" + variable + "\"; then "
         + "if mv -f \"" + variable + "\" \"" + variable + ".bak\" 2>/dev/null; then echo \"R|" + variable + "\"; "
         + "else echo \"F|" + variable + "\"; fi; "
         + "else echo \"X|" + variable + "\"; fi;; esac; ";

    /// <summary>bbver.dylib.bak / bbver.dylib.bak2 这类都是我们自己加的停用后缀。</summary>
    private static bool IsDisabledName(string name)
    {
        int dot = name.LastIndexOf(".bak", StringComparison.OrdinalIgnoreCase);
        if (dot < 0) return false;

        string tail = name.Substring(dot + 4);
        if (tail.Length == 0) return true;
        foreach (char c in tail)
            if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>设备路径取文件名（设备侧一律用 /，不走 Windows 的路径规则）。</summary>
    private static string FileName(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? path : path.Substring(slash + 1);
    }

    /// <summary>
    /// 服务器下发的路径是不可信输入：必须是绝对路径，且不能带引号 / $ / 反引号 / 反斜杠 /
    /// 通配符 / 命令分隔符 / 换行，免得拼进 shell 脚本后变成别的命令（一个 * 就能让整目录被改名）。
    /// </summary>
    private static string? NormalizeDevicePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string path = raw.Trim().Replace('\\', '/');
        while (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal))
            path = path.Substring(0, path.Length - 1);

        if (path.Length == 0 || path.Length > 400) return null;
        if (path[0] != '/') return null;
        if (path.IndexOfAny(ShellUnsafeChars) >= 0) return null;

        // 路径穿越：/Library/MobileSubstrate/../../System 这种一律不认
        foreach (var seg in path.Split('/'))
            if (seg == ".." || seg == ".") return null;

        return path;
    }

    /// <summary>拼进 shell 脚本会出事、或者能拿来做通配的字符。</summary>
    private static readonly char[] ShellUnsafeChars =
        { '"', '\'', '$', '`', '\\', '\n', '\r', '\t', '*', '?', '[', ']', '{', '}', '(', ')', '<', '>', ';', '|', '&', '!', '#' };

    /// <summary>
    /// roothide 的插件目录藏在容器区（/var/containers/Bundle/tweaksupport），
    /// 是唯一允许出现在用户数据区里的注入目录。
    /// </summary>
    private static readonly string[] TweakHostRoots =
    {
        "/private/var/containers/Bundle/tweaksupport",
    };

    /// <summary>
    /// 判定一个设备路径能不能动：只看路径本身，不看服务器怎么说。
    /// 只有「插件注入目录」放行；系统分区、用户数据区、以及一切别的位置都算错误指令。
    /// </summary>
    private static PathVerdict ClassifyTarget(string path, out string reason)
    {
        reason = "";
        if (path.Length == 0 || path.Length > 400 || path[0] != '/')
        {
            reason = "路径不合法";
            return PathVerdict.Invalid;
        }

        string canon = CanonicalDevicePath(path);

        if (IsSystemRegion(canon)) { reason = "位于系统分区"; return PathVerdict.System; }

        if (IsUnderAny(canon, UserDataRoots) && !IsUnderAny(canon, TweakHostRoots))
        {
            reason = "位于用户数据区";
            return PathVerdict.UserData;
        }

        if (!IsTweakLocation(canon))
        {
            reason = "不在插件注入目录内";
            return PathVerdict.NotTweak;
        }

        return PathVerdict.Allowed;
    }

    /// <summary>/usr 整个算系统分区，只有 /usr/lib/TweakInject 是插件注入目录。</summary>
    private static bool IsSystemRegion(string canon)
    {
        const string usrTweak = "/usr/lib/TweakInject";
        if (canon.Equals(usrTweak, StringComparison.OrdinalIgnoreCase) ||
            canon.StartsWith(usrTweak + "/", StringComparison.OrdinalIgnoreCase))
            return false;

        return IsUnderAny(canon, SystemRoots);
    }

    /// <summary>路径结尾是不是插件注入目录（rootless / roothide 的前缀各不相同，只看结尾）。</summary>
    private static bool IsTweakLocation(string canon)
    {
        foreach (var suffix in TweakLocationSuffixes)
        {
            if (canon.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
            if (canon.IndexOf(suffix + "/", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    private static bool IsUnderAny(string path, string[] roots)
    {
        foreach (var root in roots)
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// iOS 上 /var、/etc、/tmp 都是指向 /private/... 的符号链接，
    /// 两种写法先统一成 /private 形式再比较，免得绕过去。
    /// </summary>
    private static string CanonicalDevicePath(string path)
    {
        if (path.Equals("/var", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/var/", StringComparison.OrdinalIgnoreCase))
            return "/private" + path;
        if (path.Equals("/etc", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/etc/", StringComparison.OrdinalIgnoreCase))
            return "/private" + path;
        if (path.Equals("/tmp", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
            return "/private/var" + path;
        return path;
    }

    /// <summary>文件名里得真有 bbver，才算插件本体（服务器误填别的 tweak 也不能动）。</summary>
    private static bool IsPluginFileName(string name)
        => name.IndexOf(FileStem, StringComparison.OrdinalIgnoreCase) >= 0;

    // ------------------------------------------------------------------

    private static BbverState BuildState(List<string> active, List<string> renamed,
        int failed, int blocked, int already, string channel, string? detail, bool cliDetected, string? cliOutput)
        => new()
        {
            Found = active.Count > 0 || cliDetected,
            AlreadyDisabled = active.Count == 0 && !cliDetected && already > 0,
            Renamed = renamed.Count,
            Failed = failed,
            Blocked = blocked,
            Paths = active,
            Channel = channel,
            Detail = detail,
            CliDetected = cliDetected,
            CliOutput = cliOutput,
        };

    /// <summary>两条通道的结论合并：路径取并集，计数相加，终端检测取或。</summary>
    private static BbverState Merge(BbverState? a, BbverState? b)
    {
        if (a == null) return b ?? Empty;
        if (b == null) return a;

        var paths = new List<string>(a.Paths);
        var seen = new HashSet<string>(a.Paths, StringComparer.OrdinalIgnoreCase);
        foreach (var p in b.Paths)
            if (seen.Add(p)) paths.Add(p);

        bool cli = a.CliDetected || b.CliDetected;
        bool found = paths.Count > 0 || cli;

        string channel = a.Channel;
        if (b.Channel.Length > 0)
            channel = channel.Length == 0 ? b.Channel : channel + "+" + b.Channel;

        string? detail = null;
        if (!string.IsNullOrWhiteSpace(a.Detail) && !string.IsNullOrWhiteSpace(b.Detail))
            detail = a.Detail + "；" + b.Detail;
        else if (!string.IsNullOrWhiteSpace(a.Detail)) detail = a.Detail;
        else if (!string.IsNullOrWhiteSpace(b.Detail)) detail = b.Detail;

        return new BbverState
        {
            Found = found,
            AlreadyDisabled = !found && (a.AlreadyDisabled || b.AlreadyDisabled),
            Renamed = a.Renamed + b.Renamed,
            Failed = a.Failed + b.Failed,
            Blocked = a.Blocked + b.Blocked,
            Paths = paths,
            Channel = channel,
            Detail = detail,
            CliDetected = cli,
            CliOutput = a.CliOutput ?? b.CliOutput,
        };
    }
}
