using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.HouseArrest;
using iMobileDevice.iDevice;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Plist;

namespace iMag.Services;

/// <summary>
/// 基于 imobiledevice-net 的应用管理服务（instproxy）。
/// 注意：与设备读取一样，所有原生调用统一走 NativeGate 锁。
///
/// 关键修复（应用管理页闪退）：
/// 过去对每个应用逐节点调用 plist_get_string_val，而 StaticDiskUsage 下的
/// ApplicationSize 是「整数节点」——用 string getter 读整数节点会把 union 里的
/// 数值当指针解引用，直接写坏原生堆（0xC0000374 / AccessViolation）。
/// 现在与设备服务一致：instproxy_browse 返回的整棵 plist 一次性导出 XML，
/// 全部字段在托管代码里解析 —— 彻底规避「getter 类型不匹配」这一整类崩溃。
/// </summary>
public class LibiMobileAppService : IAppService
{
    /// <summary>
    /// instproxy_browse 的 ClientOptions。
    ///
    /// 关键：**必须显式列出 ReturnAttributes**，否则设备只回默认字段
    /// （CFBundleIdentifier / CFBundleVersion / CFBundleDisplayName …），
    /// 完全不带 StaticDiskUsage / DynamicDiskUsage —— 这就是「占用空间一直显示 -」的根因。
    /// 真机实测（iPhone + iOS 18）：同一台设备，空 options 返回 773KB XML 且不含这两个键；
    /// 带上 ReturnAttributes 后 13 个用户应用全部拿到体积，合计 7.77GB。
    ///
    /// 用 plist_from_xml 整段构造，而不是 plist_new_dict + plist_dict_set_item 逐个塞节点，
    /// 避免子节点所有权（谁负责 plist_free）在托管侧出现双重释放。
    /// </summary>
    private const string BrowseOptionsXml =
        "<plist version=\"1.0\"><dict>" +
          "<key>ReturnAttributes</key><array>" +
            "<string>CFBundleIdentifier</string>" +
            "<string>CFBundleDisplayName</string>" +
            "<string>CFBundleName</string>" +
            "<string>CFBundleVersion</string>" +
            "<string>ApplicationType</string>" +
            "<string>StaticDiskUsage</string>" +
            "<string>DynamicDiskUsage</string>" +
            // Path：应用包的绝对路径。取图标要用它换算出容器内相对路径 ——
            // iOS 9 起数据容器与包容器分开放，AFC 从数据容器 `..` 里根本看不到 *.app。
            "<string>Path</string>" +
          "</array>" +
        "</dict></plist>";

    public IReadOnlyList<AppInfo> GetApps(string udid)
    {
        NativeGate.EnsureLoaded();
        var list = new List<AppInfo>();
        bool dev = AppSettings.Instance.DeveloperMode;

        try
        {
            lock (NativeGate.Gate)
            {
                var instproxy = iMobileDevice.LibiMobileDevice.Instance.InstallationProxy;
                var plist     = iMobileDevice.LibiMobileDevice.Instance.Plist;

                var deviceHandle = DeviceEnumerator.Open(udid);
                try
                {
                    instproxy.instproxy_client_start_service(deviceHandle, out InstallationProxyClientHandle client, "iMag")
                        .ThrowOnError();
                    try
                    {
                        if (dev) DiagTracer.Trace("应用", "browse options = " + BrowseOptionsXml);

                        PlistHandle options = BuildBrowseOptions(plist);
                        try
                        {
                            instproxy.instproxy_browse(client, options, out PlistHandle result).ThrowOnError();
                            try
                            {
                                // 整棵树一次性导出为 XML，之后全部在托管侧解析
                                uint len = 0;
                                plist.plist_to_xml(result, out string xml, ref len);
                                var root = PlistXml.ParseRoot(xml);

                                int appCount = 0, keyHit = 0, withSize = 0, devLogged = 0;
                                long totalBytes = 0;
                                string? sampleKeys = null;

                                if (root is List<object?> array)
                                {
                                    foreach (var item in array)
                                    {
                                        if (item is not Dictionary<string, object?> app) continue;
                                        appCount++;

                                        var info = new AppInfo
                                        {
                                            BundleId    = app.S("CFBundleIdentifier"),
                                            DisplayName = PickDisplayName(app.S("CFBundleDisplayName"),
                                                                          app.S("CFBundleName"),
                                                                          app.S("CFBundleIdentifier")),
                                            Version     = app.S("CFBundleVersion"),
                                            AppType     = app.S("ApplicationType"),
                                            BundlePath  = app.S("Path")
                                        };

                                        // 体积 = StaticDiskUsage（应用本体）+ DynamicDiskUsage（用户数据），单位字节，
                                        // 对应 iOS「设置 → 通用 → iPhone 储存空间」里的占用。
                                        // 这两个键是 browse 时用 ReturnAttributes 点名要回来的。
                                        // 兼容两种形状：直接是整数，或包在子字典的 ApplicationSize 里。
                                        long? staticBytes =
                                            PlistXml.FindDict(app, "StaticDiskUsage")?.L("ApplicationSize")
                                            ?? app.L("StaticDiskUsage");
                                        long? dynamicBytes =
                                            PlistXml.FindDict(app, "DynamicDiskUsage")?.L("ApplicationSize")
                                            ?? app.L("DynamicDiskUsage");
                                        long total = (staticBytes ?? 0) + (dynamicBytes ?? 0);
                                        info.DiskUsage = total > 0 ? total : null;

                                        if (app.ContainsKey("StaticDiskUsage") || app.ContainsKey("DynamicDiskUsage"))
                                            keyHit++;

                                        if (info.DiskUsage is > 0)
                                        {
                                            withSize++;
                                            totalBytes += info.DiskUsage.Value;

                                            // 逐条明细只在开发者模式下打，避免普通用户刷满环形缓冲
                                            if (dev && devLogged < 10)
                                            {
                                                devLogged++;
                                                DiagTracer.Trace("应用",
                                                    $"{info.BundleId} [{info.AppType}] " +
                                                    $"static={AppInfo.FormatSize(staticBytes)} " +
                                                    $"dynamic={AppInfo.FormatSize(dynamicBytes)} " +
                                                    $"合计={info.SizeText}");
                                            }
                                        }

                                        if (sampleKeys == null && app.Count > 0)
                                            sampleKeys = string.Join(",", app.Keys);

                                        if (!string.IsNullOrEmpty(info.BundleId)) list.Add(info);
                                    }
                                }

                                string summary =
                                    $"browse 完成：{appCount} 个应用，{withSize} 个带体积，" +
                                    $"合计 {AppInfo.FormatSize(totalBytes)}" +
                                    $"（XML {xml.Length} 字节，含体积字段 {keyHit} 个）";
                                DiagTracer.Trace("应用", summary);

                                if (withSize == 0)
                                {
                                    // 一个都没取到：把首个应用真实返回的键打出来，
                                    // 一眼就能看出设备到底给了什么（多半是 ReturnAttributes 没生效）
                                    string warn = "⚠ 没有任何应用返回 StaticDiskUsage / DynamicDiskUsage，首个应用的字段：" +
                                                  (sampleKeys ?? "(空)");
                                    DiagTracer.Trace("应用", warn);
                                    App.Log("[应用体积] " + warn);
                                }
                                else if (dev)
                                {
                                    App.Log("[应用体积] " + summary);
                                }
                            }
                            finally
                            {
                                result.Dispose();
                            }
                        }
                        finally
                        {
                            options.Dispose();
                        }
                    }
                    finally
                    {
                        client.Dispose();
                    }
                }
                finally
                {
                    deviceHandle.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            // 读应用列表本身失败：先落到开发者模式的原始输出与文件日志，再抛给 UI 显示
            DiagTracer.Trace("应用", "读取应用列表失败：" + ex);
            App.Log("[应用] 读取应用列表失败: " + ex);
            throw;
        }

        return list;
    }

    /// <summary>
    /// 挑一个能直接显示的名字。
    ///
    /// iOS 在本地化文案查不到时，会把 CFBundleDisplayName 原样回成 "LOOKUPFAILED" /
    /// "InstallationLookupFailed"（系统应用、被改坏的 InfoPlist.strings、越狱插件都可能出现）。
    /// 这种字符串直接铺在应用列表里非常刺眼，而且完全不可读，这里一律当作「没有名字」，
    /// 继续用 CFBundleName，最后退回 bundle id 的最后一段。
    /// </summary>
    private static string? PickDisplayName(string? display, string? name, string? bundleId)
    {
        foreach (var candidate in new[] { display, name })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var v = candidate.Trim();
            if (v.Equals("LOOKUPFAILED", StringComparison.OrdinalIgnoreCase)) continue;
            if (v.Equals("InstallationLookupFailed", StringComparison.OrdinalIgnoreCase)) continue;
            return v;
        }

        if (string.IsNullOrEmpty(bundleId)) return null;
        var last = bundleId.Split('.').LastOrDefault();
        return string.IsNullOrEmpty(last) ? bundleId : last;
    }

    /// <summary>构造 browse 的 ClientOptions（只声明要哪些字段）。必须在 NativeGate 锁内调用。</summary>
    private static PlistHandle BuildBrowseOptions(IPlistApi plist)
    {
        plist.plist_from_xml(
            BrowseOptionsXml,
            (uint)Encoding.UTF8.GetByteCount(BrowseOptionsXml),
            out PlistHandle options);

        // 万一 XML 没解析出来（options 为空），退回空 dict：
        // 行为等同旧版（只是拿不到体积），但绝不会因为空句柄让整页崩掉。
        return options ?? plist.plist_new_dict();
    }

    public void Uninstall(string udid, string bundleId)
    {
        NativeGate.EnsureLoaded();

        lock (NativeGate.Gate)
        {
            var instproxy = iMobileDevice.LibiMobileDevice.Instance.InstallationProxy;
            var plist     = iMobileDevice.LibiMobileDevice.Instance.Plist;

            var deviceHandle = DeviceEnumerator.Open(udid);
            try
            {
                instproxy.instproxy_client_start_service(deviceHandle, out InstallationProxyClientHandle client, "iMag")
                    .ThrowOnError();
                try
                {
                    PlistHandle options = plist.plist_new_dict();
                    try
                    {
                        // 回调与 userData 传 null / Zero 即可
                        instproxy.instproxy_uninstall(client, bundleId, options, null, System.IntPtr.Zero)
                            .ThrowOnError();
                    }
                    finally
                    {
                        options.Dispose();
                    }
                }
                finally
                {
                    client.Dispose();
                }
            }
            finally
            {
                deviceHandle.Dispose();
            }
        }
    }

    /// <summary>
    /// 设备侧图标兜底：委托给 <see cref="AppIconService"/>。
    ///
    /// 顺序是 sbservices（只要 bundleId，最快，自签 / 未上架应用同样能出图）→
    /// HouseArrest + AFC 读包内 AppIcon*.png。这里原来只有 AFC 一条路，且全程 ThrowOnError：
    /// 应用不允许共享容器时每个应用都会抛一次异常，几十个应用就是几十次异常，既慢又难排查。
    /// 现在统一改成「取不到就返回 null」的软失败，调用方回退占位图标。
    /// </summary>
    public byte[]? GetIconFromDevice(string? udid, string? bundleId, string? cacheTag = null)
        => AppIconService.Shared.GetIcon(udid, bundleId, cacheTag);

    /// <summary>
    /// 批量取图标：委托给 <see cref="AppIconService.FetchIcons"/>。
    ///
    /// 应用管理页有 70+ 个应用，逐个 <see cref="GetIconFromDevice"/> 会变成 70+ 次
    /// 「打开设备 → 建会话 → 取图 → 关会话」，再加上失败链路的超时，实测要十几分钟。
    /// 这里一次会话取完，并对不可用的链路做短路。
    /// </summary>
    public IReadOnlyList<string> FetchIcons(string? udid,
                                            IReadOnlyList<IconRequest> requests,
                                            Action<string, byte[]> onIcon,
                                            CancellationToken ct = default)
        => AppIconService.Shared.FetchIcons(udid, requests, onIcon, ct);
}
