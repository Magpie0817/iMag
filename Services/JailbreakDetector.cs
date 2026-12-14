using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Plist;
using iMobileDevice.iDevice;

namespace iMag.Services;

/// <summary>越狱证据的分类。数值即显示优先级：越小越靠前。</summary>
public enum JailbreakEvidenceKind
{
    Store = 0,        // Cydia / Sileo / Zebra / Installer
    TrollStore = 1,   // 永久签名安装器
    Bootstrap = 2,    // roothide Bootstrap / roothide 本体
    Patcher = 3,      // roothide Patcher / arm64e Patcher
    JailbreakApp = 4, // unc0ver / Dopamine / Odyssey / FilzaEscaped …
    FileSystem = 5,   // 只有越狱后才可读的系统路径
}

/// <summary>一条可疑证据：一个越狱相关应用，或一组可读的越狱系统路径。</summary>
public sealed class JailbreakEvidence
{
    public string Name { get; init; } = "";

    public JailbreakEvidenceKind Kind { get; init; }

    /// <summary>应用类证据的 Bundle ID；路径类证据为 null。</summary>
    public string? BundleId { get; init; }

    /// <summary>路径类证据命中的路径列表。</summary>
    public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();

    public int Rank => (int)Kind;

    public string KindText => Kind switch
    {
        JailbreakEvidenceKind.Store => "越狱商店",
        JailbreakEvidenceKind.TrollStore => "永久签名安装器",
        JailbreakEvidenceKind.Bootstrap => "半越狱引导",
        JailbreakEvidenceKind.Patcher => "越狱补丁 / 转换工具",
        JailbreakEvidenceKind.JailbreakApp => "越狱工具",
        _ => "系统痕迹",
    };

    /// <summary>证据出处：Bundle ID，或路径列表。</summary>
    public string Detail => !string.IsNullOrEmpty(BundleId)
        ? BundleId!
        : string.Join("、", Paths);

    /// <summary>「Sileo（org.coolstar.SileoStore）」这种一行式描述（日志用）。</summary>
    public string Line => string.IsNullOrEmpty(Detail) ? Name : $"{Name}（{Detail}）";
}

/// <summary>越狱检测结论。</summary>
public sealed class JailbreakResult
{
    /// <summary>是否命中「强特征」（越狱商店 / 越狱后的根文件系统可读）。</summary>
    public bool Detected { get; init; }

    /// <summary>是否至少有一个检测通道成功执行过（否则结论不可信）。</summary>
    public bool Probed { get; init; }

    /// <summary>全部证据，已按 <see cref="JailbreakEvidenceKind"/> 优先级排好序。</summary>
    public IReadOnlyList<JailbreakEvidence> Items { get; init; } = Array.Empty<JailbreakEvidence>();

    /// <summary>给信息网格用的短句：优先越狱商店与 TrollStore，最多 4 个名字，多出来的用「等」收尾。</summary>
    public string Summary { get; init; } = "";

    /// <summary>完整证据串（诊断日志用）。</summary>
    public string? Evidence { get; init; }

    /// <summary>给 UI 用的一句话结论。</summary>
    public string Text => Detected
        ? L.T("Jailbreak.Yes", "已越狱", "Jailbroken")
        : Probed
            ? L.T("Jailbreak.No", "未越狱", "Not jailbroken")
            : L.T("Jailbreak.Unknown", "无法判断", "Unknown");

    /// <summary>给 UI 用的补充说明（没有就是空串）。</summary>
    public string Detail => string.IsNullOrEmpty(Evidence)
        ? (Probed
            ? L.T("Jailbreak.PartitionFailed", "访问分区失败", "Could not read the partition")
            : L.T("Jailbreak.Unsupported", "该设备不支持检测越狱", "Jailbreak detection is not supported on this device"))
        : Evidence!;

    /// <summary>信息网格里显示的值：命中时带上有序的短名单。</summary>
    public string FieldText => Detected
        ? (string.IsNullOrEmpty(Summary)
            ? L.T("Jailbreak.Yes", "已越狱", "Jailbroken")
            : L.F("Jailbreak.YesWith", "已越狱（{0}）", "Jailbroken ({0})", Summary))
        : Text;
}

/// <summary>
/// 越狱探测：只用已经打开的合法接口，不依赖任何外部运行库。
///
/// 三条独立信号，任意一条命中即判定「疑似已越狱」，并把每条证据都留下面包屑：
///   ① 已安装应用里出现越狱商店 / TrollStore / Bootstrap / Patcher —— instproxy_lookup
///      按已知 Bundle ID 一次问完（代价极小，对 rootless / roothide 越狱同样有效）；
///   ② 应用清单扫描：browse 一次拿回所有应用的 Bundle ID + 显示名，按关键词兜住
///      「Bundle ID 未知、但名字里写着 roothide / arm64e Patcher / Bootstrap」的变体；
///   ③ 媒体区 AFC（com.apple.afc）能读到 /private/var/lib/dpkg、/var/jb 这类系统路径 ——
///      未越狱设备上该服务被 chroot 在 /var/mobile/Media，读绝对路径一律 ObjectNotFound；
///      越狱后 AFC 常被提权到根目录，于是这些路径真的能列出来。
///
/// 结论按 UDID 缓存在进程内：设备信息页每 3 秒轮询一次详情，不能每次都重跑检测。
/// 判定口径：**任一条特征命中就直接报「已越狱」**。这几条信号在真机上都不会误报 ——
/// 未越狱的设备既装不上 Cydia / Sileo，AFC 也被 chroot 在 /var/mobile/Media，
/// 读不到 /private/var/lib/dpkg。
/// </summary>
public static class JailbreakDetector
{
    private static readonly Dictionary<string, JailbreakResult> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();

    /// <summary>强特征：越狱商店 / 越狱工具本体 / 半越狱引导。</summary>
    private static readonly (string BundleId, string Name, JailbreakEvidenceKind Kind)[] KnownApps =
    {
        // —— 越狱商店（优先级最高：用户一眼就知道这台机器能装插件）——
        ("com.saurik.Cydia",              "Cydia",            JailbreakEvidenceKind.Store),
        ("org.coolstar.SileoStore",       "Sileo",            JailbreakEvidenceKind.Store),
        ("org.coolstar.Sileo",            "Sileo",            JailbreakEvidenceKind.Store),
        ("xyz.willy.Zebra",               "Zebra",            JailbreakEvidenceKind.Store),
        ("com.nullriver.Installer",       "Installer",        JailbreakEvidenceKind.Store),

        // —— 永久签名安装器 ——
        ("com.opa334.TrollStore",         "TrollStore",       JailbreakEvidenceKind.TrollStore),
        ("com.opa334.TrollStoreHelper",   "TrollStore",       JailbreakEvidenceKind.TrollStore),
        ("com.opa334.TrollStorePersistenceHelper", "TrollStore", JailbreakEvidenceKind.TrollStore),

        // —— roothide 系列：Bootstrap（半越狱引导）/ 管理器 / Patcher ——
        ("com.roothide.Bootstrap",        "Bootstrap",        JailbreakEvidenceKind.Bootstrap),
        ("com.roothide.bootstrap",        "Bootstrap",        JailbreakEvidenceKind.Bootstrap),
        ("com.roothide.manager",          "roothide",         JailbreakEvidenceKind.Bootstrap),
        ("com.roothide.Patcher",          "roothide Patcher", JailbreakEvidenceKind.Patcher),
        ("com.roothide.patcher",          "roothide Patcher", JailbreakEvidenceKind.Patcher),

        // —— 越狱工具本体 / 越狱后才会出现的文件管理器 ——
        ("com.opa334.Dopamine",           "Dopamine",         JailbreakEvidenceKind.JailbreakApp),
        ("com.unc0ver.unc0ver",           "unc0ver",          JailbreakEvidenceKind.JailbreakApp),
        ("com.odysseyteam.odyssey",       "Odyssey",          JailbreakEvidenceKind.JailbreakApp),
        ("com.tigisoftware.FilzaEscaped",   "FilzaEscaped",   JailbreakEvidenceKind.JailbreakApp),
        ("com.tigisoftware.FilzaEscaped11", "FilzaEscaped",   JailbreakEvidenceKind.JailbreakApp),
        ("com.tigisoftware.FilzaEscaped12", "FilzaEscaped",   JailbreakEvidenceKind.JailbreakApp),
    };

    /// <summary>
    /// 越狱后才存在的系统路径（未越狱时 AFC 被 chroot，一律读不到）。
    /// 后面几条覆盖 rootless / roothide：它们的根不在 /var/lib/dpkg，而是挂在 /var/jb。
    /// </summary>
    private static readonly string[] RootPaths =
    {
        "/private/var/lib/dpkg",
        "/private/var/lib/apt",
        "/private/etc/apt",
        "/var/jb",
        "/private/var/jb",
        "/var/jb/var/lib/dpkg",
        "/private/var/jb/var/lib/dpkg",
        "/var/jb/Library",
    };

    /// <summary>browse 只要三样字段，别把体积那些大块头也拉回来。</summary>
    private const string ScanOptionsXml =
        "<plist version=\"1.0\"><dict>" +
          "<key>ReturnAttributes</key><array>" +
            "<string>CFBundleIdentifier</string>" +
            "<string>CFBundleDisplayName</string>" +
            "<string>CFBundleName</string>" +
            "<string>ApplicationType</string>" +
          "</array>" +
        "</dict></plist>";

    public static bool TryGetCached(string? udid, out JailbreakResult result)
    {
        result = null!;
        if (string.IsNullOrEmpty(udid)) return false;
        lock (Sync) return Cache.TryGetValue(udid!, out result!);
    }

    /// <summary>占领一次检测权；已经有结果或已有线程在跑时返回 false。</summary>
    public static bool TryBegin(string? udid)
    {
        if (string.IsNullOrEmpty(udid)) return false;
        lock (Sync)
        {
            if (Cache.ContainsKey(udid!)) return false;
            return Running.Add(udid!);
        }
    }

    /// <summary>执行检测并写入缓存（应在后台线程调用）。</summary>
    public static JailbreakResult Detect(string udid)
    {
        var found = new List<JailbreakEvidence>();
        bool probed = false;

        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                iDeviceHandle? device = null;
                try
                {
                    device = DeviceEnumerator.Open(udid);

                    // ① 已知 Bundle ID：一次 lookup 就能问完，最省事也最准
                    var apps = ProbeJailbreakApps(device);
                    if (apps != null)
                    {
                        probed = true;
                        found.AddRange(apps);
                        DiagTracer.Trace("Jailbreak",
                            $"已知应用清单：命中 {apps.Count} 个" +
                            (apps.Count > 0 ? " → " + string.Join("、", apps.Select(a => a.Line)) : ""));
                    }

                    // ② 全量扫一遍名字：兜住 Bundle ID 对不上的 roothide / Bootstrap / arm64e Patcher
                    var scanned = ProbeJailbreakAppsByScan(device);
                    if (scanned != null)
                    {
                        probed = true;
                        found.AddRange(scanned);
                        DiagTracer.Trace("Jailbreak",
                            $"应用清单扫描：命中 {scanned.Count} 个" +
                            (scanned.Count > 0 ? " → " + string.Join("、", scanned.Select(a => a.Line)) : ""));
                    }

                    // ③ 系统路径可读 = AFC 越出了媒体域
                    var paths = ProbeRootFileSystem(device);
                    if (paths != null)
                    {
                        probed = true;
                        if (paths.Count > 0)
                        {
                            found.Add(new JailbreakEvidence
                            {
                                Name = "系统分区可读",
                                Kind = JailbreakEvidenceKind.FileSystem,
                                Paths = paths,
                            });
                        }
                        DiagTracer.Trace("Jailbreak",
                            paths.Count > 0
                                ? "系统路径：可读 " + string.Join("、", paths)
                                : "系统路径：越狱路径均不可读");
                    }
                }
                finally
                {
                    try { device?.Dispose(); } catch { /* 释放异常忽略 */ }
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("越狱检测失败（按未命中处理）: " + ex.Message);
        }

        // 同一个工具可能被两条通道各命中一次（Sileo 两个 Bundle ID、lookup + 扫描）：
        // 按显示名去重，保留优先级更高的那条，最后按「商店 → TrollStore → 引导 → 补丁 → 其它 → 路径」排序。
        var items = found
            .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(i => i.Rank).First())
            .OrderBy(i => i.Rank)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new JailbreakResult
        {
            Detected = items.Count > 0,
            Probed = probed,
            Items = items,
            Summary = BuildSummary(items),
            Evidence = items.Count > 0 ? string.Join("；", items.Select(i => i.Line)) : null,
        };

        lock (Sync)
        {
            Cache[udid] = result;
            Running.Remove(udid);
        }
        DiagTracer.Trace("Jailbreak", $"{udid}: {result.Text}（{result.Detail}）");
        return result;
    }

    /// <summary>清掉某台设备的缓存（重新插拔后允许再测一次）。</summary>
    public static void Invalidate(string? udid)
    {
        if (string.IsNullOrEmpty(udid)) return;
        lock (Sync) Cache.Remove(udid!);
    }

    /// <summary>信息网格里显示的短名单：最多 4 个名字，更多时补「等」。</summary>
    private const int SummaryNames = 4;

    private static string BuildSummary(IReadOnlyList<JailbreakEvidence> items)
    {
        if (items.Count == 0) return "";
        var names = items.Take(SummaryNames).Select(i => i.Name).ToList();
        string text = string.Join("、", names);
        if (items.Count > SummaryNames) text += " 等";
        return text;
    }

    // ------------------------------------------------------------------ 信号 ①

    /// <summary>返回命中的越狱应用；接口不可用时返回 null（区别于「查了但没有」）。</summary>
    private static List<JailbreakEvidence>? ProbeJailbreakApps(iDeviceHandle device)
    {
        var instproxy = LibiMobileDevice.Instance.InstallationProxy;
        var plist = LibiMobileDevice.Instance.Plist;
        InstallationProxyClientHandle? client = null;
        PlistHandle? options = null;
        PlistHandle? result = null;
        try
        {
            if (instproxy.instproxy_client_start_service(device, out InstallationProxyClientHandle c, "iMag")
                    != InstallationProxyError.Success)
                return null;
            client = c;

            options = plist.plist_new_dict();
            var ids = new ReadOnlyCollection<string>(KnownApps.Select(k => k.BundleId).Distinct().ToList());
            if (instproxy.instproxy_lookup(client, ids, options, out PlistHandle r) != InstallationProxyError.Success)
                return null;
            result = r;

            uint len = 0;
            plist.plist_to_xml(result, out string xml, ref len);
            var dict = PlistXml.ParseDict(xml);
            if (dict == null) return null;

            var hits = new List<JailbreakEvidence>();
            foreach (var (bundleId, name, kind) in KnownApps)
            {
                if (!dict.ContainsKey(bundleId)) continue;
                if (hits.Any(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                hits.Add(new JailbreakEvidence { Name = name, Kind = kind, BundleId = bundleId });
            }
            return hits;
        }
        catch (Exception ex)
        {
            App.Log("越狱检测（应用列表）失败（忽略）: " + ex.Message);
            return null;
        }
        finally
        {
            try { result?.Dispose(); } catch { }
            try { options?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------ 信号 ②

    /// <summary>
    /// 全量浏览应用清单，按 Bundle ID / 显示名里的关键词兜底。
    /// 只为「Bundle ID 对不上已知列表」的变体服务（roothide 的分支版本、arm64e Patcher 的不同打包）。
    /// </summary>
    private static List<JailbreakEvidence>? ProbeJailbreakAppsByScan(iDeviceHandle device)
    {
        var instproxy = LibiMobileDevice.Instance.InstallationProxy;
        var plist = LibiMobileDevice.Instance.Plist;
        InstallationProxyClientHandle? client = null;
        PlistHandle? options = null;
        PlistHandle? result = null;
        try
        {
            if (instproxy.instproxy_client_start_service(device, out InstallationProxyClientHandle c, "iMag")
                    != InstallationProxyError.Success)
                return null;
            client = c;

            plist.plist_from_xml(ScanOptionsXml, (uint)System.Text.Encoding.UTF8.GetByteCount(ScanOptionsXml),
                out PlistHandle opts);
            options = opts ?? plist.plist_new_dict();

            if (instproxy.instproxy_browse(client, options, out PlistHandle r) != InstallationProxyError.Success)
                return null;
            result = r;

            uint len = 0;
            plist.plist_to_xml(result, out string xml, ref len);
            var root = PlistXml.ParseRoot(xml);
            if (root is not List<object?> array) return null;

            var hits = new List<JailbreakEvidence>();
            foreach (var item in array)
            {
                if (item is not Dictionary<string, object?> app) continue;

                var bundleId = app.S("CFBundleIdentifier") ?? "";
                var display = app.S("CFBundleDisplayName") ?? app.S("CFBundleName") ?? "";
                var hit = Classify(bundleId, display);
                if (hit == null) continue;
                if (hits.Any(h => string.Equals(h.Name, hit.Name, StringComparison.OrdinalIgnoreCase))) continue;
                hits.Add(hit);
            }
            return hits;
        }
        catch (Exception ex)
        {
            App.Log("越狱检测（应用名扫描）失败（忽略）: " + ex.Message);
            return null;
        }
        finally
        {
            try { result?.Dispose(); } catch { }
            try { options?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
        }
    }

    /// <summary>按 Bundle ID / 显示名归类；不是越狱相关应用时返回 null。</summary>
    private static JailbreakEvidence? Classify(string bundleId, string displayName)
    {
        string id = (bundleId ?? "").ToLowerInvariant();
        string name = (displayName ?? "").ToLowerInvariant();
        if (id.Length == 0 && name.Length == 0) return null;

        static JailbreakEvidence Make(string label, JailbreakEvidenceKind kind, string bundleId) =>
            new() { Name = label, Kind = kind, BundleId = bundleId };

        // roothide 系列先判，避免「Bootstrap」被笼统归成 roothide
        if (id.Contains("roothide") && (id.Contains("bootstrap") || name.Contains("bootstrap")))
            return Make("Bootstrap", JailbreakEvidenceKind.Bootstrap, bundleId);

        // roothide Patcher / arm64e Patcher：名字里同时出现 arm64e 与 patch 的基本只有它
        bool arm64e = name.Contains("arm64e") || id.Contains("arm64e");
        bool patch = name.Contains("patch") || id.Contains("patch");
        if (arm64e && patch)
            return Make("arm64e Patcher", JailbreakEvidenceKind.Patcher, bundleId);
        if (id.Contains("roothide") && patch)
            return Make("roothide Patcher", JailbreakEvidenceKind.Patcher, bundleId);

        if (id.Contains("roothide") || name.Contains("roothide"))
            return Make("roothide", JailbreakEvidenceKind.Bootstrap, bundleId);

        if (id.Contains("trollstore") || name.Contains("trollstore"))
            return Make("TrollStore", JailbreakEvidenceKind.TrollStore, bundleId);

        // 越狱商店（Cydia / Sileo / Zebra）**不在这里按名字猜**：
        // 「zebra」是 Zebra Technologies 的厂商前缀，企业设备上可能装着正常应用，
        // 按子串匹配会误报「已越狱」。商店只在上面按精确 Bundle ID 判定。
        return null;
    }

    // ------------------------------------------------------------------ 信号 ③

    /// <summary>返回可读的越狱路径；接口不可用时返回 null（区别于「查了但没有」）。</summary>
    private static List<string>? ProbeRootFileSystem(iDeviceHandle device)
    {
        var afc = LibiMobileDevice.Instance.Afc;
        AfcClientHandle? client = null;
        try
        {
            if (afc.afc_client_start_service(device, out AfcClientHandle c, "iMag") != AfcError.Success)
                return null;
            client = c;

            // 先确认媒体区本身可读：读不到说明 AFC 这条链路有问题，结论不可信
            if (afc.afc_read_directory(client, "/", out _) != AfcError.Success) return null;

            var hits = new List<string>();
            foreach (var path in RootPaths)
            {
                if (afc.afc_read_directory(client, path, out ReadOnlyCollection<string> names) == AfcError.Success)
                    hits.Add(path);
            }
            return hits;
        }
        catch (Exception ex)
        {
            App.Log("越狱检测（文件系统）失败（忽略）: " + ex.Message);
            return null;
        }
        finally
        {
            try { client?.Dispose(); } catch { }
        }
    }
}
