using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.HouseArrest;
using iMobileDevice.Plist;
using iMobileDevice.iDevice;

namespace iMag.Services;

/// <summary>
/// 批量取图的一请求项：bundleId + 缓存标签（建议传版本号，升级后缓存自动失效）
/// + 应用包绝对路径（instproxy 的 Path；iOS 9 起取图标必须靠它定位包）。
/// </summary>
public readonly record struct IconRequest(string BundleId, string? CacheTag, string? BundlePath = null);

/// <summary>
/// 应用图标：**设备侧**取 PNG（不依赖 App Store 上架信息），解决自签 / 企业签名 / 自己打包 IPA
/// 在 iTunes Lookup API 里查不到图标的问题。
///
/// 两条路，按「代价从低到高」顺序尝试，谁先出图就用谁：
///   ① sbservices（com.apple.springboardservices）的 get_icon_pngdata：
///      只要 bundleId，直接要 60×60 左右的 PNG，不碰文件系统 —— 最省事，也最可能覆盖自签应用；
///      系统版本较新时该接口可能被拒（返回非 0），此时自动走 ②。
///   ② HouseArrest + AFC：VendContainer 把应用容器映射成 AFC 根，`..` 到上层目录找 *.app，
///      再从包内读 AppIcon*.png。容器沙箱收紧时这条路会失败（拿不到 ..），属正常。
///
/// 取到的图落本地缓存（%LOCALAPPDATA%\iMag\icons），缓存名带应用版本号：
/// 应用一升级文件名就变，旧缓存自然失效，不会出现「图标更新了但界面还是老图」。
///
/// 原生调用注意：sbservices 在 libimobiledevice-net 的托管层没有封装（无 ISbservicesApi），
/// 这里是**自写 P/Invoke**。名字能对上是因为我们的转发壳把真实库的 340 个导出全部转发了，
/// NuGet 原版 imobiledevice.dll 同样导出这些符号 —— 两种原生库都能跑。
/// </summary>
public sealed class AppIconService
{
    /// <summary>进程内共享实例（无状态，缓存靠文件；省掉每次 new）。</summary>
    public static AppIconService Shared { get; } = new();

    // ---- sbservices（自写 P/Invoke：返回值 0 即 SBSERVICES_E_SUCCESS）----
    [DllImport("imobiledevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sbservices_client_start_service(IntPtr device, out IntPtr client, string label);

    [DllImport("imobiledevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sbservices_client_free(IntPtr client);

    /// <summary>char **pngdata + uint64_t *pngsize；成功需要自己 free 掉 pngdata。</summary>
    [DllImport("imobiledevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sbservices_get_icon_pngdata(IntPtr client, string bundleId, out IntPtr pngdata, ref ulong pngsize);

    /// <summary>libimobiledevice-net fork 提供的跨 CRT 释放函数（转发壳里也实现了）。</summary>
    [DllImport("imobiledevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern int pinvoke_free_string(IntPtr p);

    /// <summary>AFC 错误码转文本（只用于诊断日志，绝不上界面）。</summary>
    [DllImport("imobiledevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr afc_strerror(int err);

    private static string AfcErrorText(AfcError err)
    {
        try
        {
            var p = afc_strerror((int)err);
            if (p == IntPtr.Zero) return err.ToString();
            var s = Marshal.PtrToStringAnsi(p);
            return string.IsNullOrEmpty(s) ? err.ToString() : $"{err}/{s}";
        }
        catch { return err.ToString(); }
    }

    private const int MaxIconBytes = 4 * 1024 * 1024;

    // ---- 批量取图的预算 ----
    // 为什么需要这些：75 个应用逐个「打开设备 → 建会话 → 取图 → 关会话」，
    // 每次都要一次 usbmuxd / lockdown 往返；一旦某条链路在当前固件上被拒（iOS 8.3 的
    // VendContainer 就是如此），每次失败还要等一轮超时，75 次叠加就是几十分钟。
    // 现在改成：一次会话批量取 + 失败短路 + 总时间预算，最坏情况几十秒收尾。
    private const int SpringBoardBudgetMs = 20_000;  // sbservices 阶段总预算
    // 一个都没成功、且已经试过这么多个 → 判定这台设备上的 sbservices 给不出图，整条链路放弃。
    // 只在「成功数为 0」时才计数：有任何一个成功，就说明接口是好的，剩下的继续试。
    private const int SpringBoardFailLimit = 8;
    private const int AfcBudgetMs        = 12_000;   // AFC 兜底阶段总预算
    private const int AfcFailLimit       = 3;        // 连续失败这么多次 → 判定该链路不可用

    /// <summary>
    /// 包内图标的常见文件名，按「分辨率从高到低」排。
    /// 后半段是 iOS 9 及更早那批应用的命名（Icon-57 / Icon-72 / Icon-Small 之类），
    /// 只按新命名扫会整批「包目录里没有命中的图标文件名」。
    /// </summary>
    private static readonly string[] BundleIconNames =
    {
        "AppIcon60x60@3x.png", "AppIcon60x60@2x.png", "AppIcon60x60@2x~ipad.png",
        "AppIcon76x76@2x~ipad.png", "AppIcon76x76@2x.png",
        "AppIcon83.5x83.5@2x~ipad.png",
        "Icon-60@3x.png", "Icon-60@2x.png", "Icon-60.png",
        "Icon-76@2x.png", "Icon-76.png",
        "Icon-83.5@2x.png", "Icon-72@2x.png", "Icon-72.png",
        "Icon-40@3x.png", "Icon-40@2x.png", "Icon-40.png",
        "Icon-29@2x.png", "Icon-29.png",
        "Icon-Small@3x.png", "Icon-Small@2x.png", "Icon-Small.png",
        "AppIcon57x57@2x.png", "AppIcon57x57.png",
        "AppIcon@2x.png", "AppIcon.png", "Icon@2x.png",
        "Icon.png", "icon.png",
        // 包根目录的 App Store 封面图：iOS 8 及更早的商店应用普遍有一张 1024×1024，
        // 分辨率比包内任何 AppIcon 都高。名字不带扩展名，靠内容判断格式。
        "iTunesArtwork@3x", "iTunesArtwork@2x", "iTunesArtwork",
    };

    /// <summary>
    /// 取图标字节（PNG）。取不到返回 null —— 调用方负责回退占位图标 / 在线图标。
    /// cacheTag 建议传应用版本号，用于让升级后的缓存自动失效。
    /// </summary>
    public byte[]? GetIcon(string? udid, string? bundleId, string? cacheTag = null)
    {
        if (string.IsNullOrEmpty(udid) || string.IsNullOrEmpty(bundleId)) return null;

        if (TryReadCache(bundleId, cacheTag) is { } cached)
        {
            DiagTracer.Trace("Icon", $"{bundleId}: 命中本地缓存（{cached.Length / 1024.0:0.#} KB）");
            return cached;
        }

        NativeGate.EnsureLoaded();
        byte[]? bytes = null;

        lock (NativeGate.Gate)
        {
            iDeviceHandle? device = null;
            try
            {
                device = DeviceEnumerator.Open(udid);

                // 两条路各自 try：sbservices 在个别固件上会直接抛（符号缺失 / 服务被拒），
                // 不能因为第一条抛了就连 AFC 兜底一起跳过。
                try { bytes = ReadBySpringBoard(device, bundleId); }
                catch (Exception ex) { App.Log($"sbservices 取图标异常（{bundleId}）: {ex.Message}"); }

                if (bytes == null)
                {
                    try { bytes = ReadFromAppBundle(device, bundleId, null, out _); }
                    catch (Exception ex) { App.Log($"AFC 取图标异常（{bundleId}）: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                App.Log($"设备侧取图标失败（{bundleId}，回退在线图标/占位）: {ex.Message}");
            }
            finally
            {
                try { device?.Dispose(); } catch { /* 释放异常忽略 */ }
            }
        }

        if (bytes != null) SaveCache(bundleId, cacheTag, bytes);
        return bytes;
    }

    // ---------------------------------------------------------------- 批量取图

    /// <summary>
    /// 批量取图标（应用管理页专用）：**一次设备会话**把所有应用的图标取完。
    ///
    /// 与逐个调用 <see cref="GetIcon"/> 的区别：
    ///   ① 设备句柄只打开一次（省掉 N 次 usbmuxd 往返）；
    ///   ② sbservices 只建一次会话，之后每个应用只是一次轻量请求；
    ///   ③ 失败短路：某条链路在当前固件上一开始就连续失败（如 iOS 8.3 的 VendContainer），
    ///      立刻放弃整条链路，不再对剩下几十个应用逐个重试、逐个等超时；
    ///   ④ 总时间预算：两个阶段各有上限，最坏情况也不会拖着页面几分钟。
    ///
    /// onIcon 在**后台线程**逐张回调（调用方自己切 UI 线程）。
    /// 返回值是最终没取到图标的 bundleId 列表（调用方可再走在线图标兜底）。
    /// </summary>
    public IReadOnlyList<string> FetchIcons(string? udid,
                                            IReadOnlyList<IconRequest> requests,
                                            Action<string, byte[]> onIcon,
                                            CancellationToken ct = default)
    {
        var missing = new List<string>();
        if (string.IsNullOrEmpty(udid) || requests.Count == 0) return missing;

        // ① 本地缓存先全部过一遍：第二次进页面几乎是即时的
        var pending = new List<IconRequest>(requests.Count);
        foreach (var r in requests)
        {
            if (string.IsNullOrEmpty(r.BundleId)) continue;
            if (TryReadCache(r.BundleId, r.CacheTag) is { } cached)
                onIcon(r.BundleId, cached);
            else
                pending.Add(r);
        }
        if (pending.Count == 0) return missing;

        int cachedCount = requests.Count - pending.Count;
        DiagTracer.Trace("Icon", $"批量取图开始：{requests.Count} 个请求，{cachedCount} 个命中缓存，{pending.Count} 个待取");

        // 本次调用实际取到的 bundleId（区分「本来就没图」和「这次没取到」）
        var fetchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        NativeGate.EnsureLoaded();
        iDeviceHandle? device = null;
        try
        {
            lock (NativeGate.Gate)
            {
                try { device = DeviceEnumerator.Open(udid); }
                catch (Exception ex) { App.Log("批量取图标：打开设备失败: " + ex.Message); }
            }
            if (device == null)
            {
                foreach (var r in pending) missing.Add(r.BundleId);
                return missing;
            }

            // ② sbservices：一次会话取完
            var left = FetchBySpringBoard(device, pending, onIcon, ct, fetchedIds);

            // ③ 剩余走 HouseArrest + AFC（每个应用一个会话，所以有预算和短路）
            if (left.Count > 0 && !ct.IsCancellationRequested)
                FetchFromAppBundles(device, left, onIcon, ct, fetchedIds);
        }
        finally
        {
            lock (NativeGate.Gate)
            {
                try { device?.Dispose(); } catch { /* 释放异常忽略 */ }
            }
            sw.Stop();
            DiagTracer.Trace("Icon", $"批量取图结束：新取 {fetchedIds.Count} 个，缓存 {cachedCount} 个，耗时 {sw.ElapsedMilliseconds} ms");
            // 这句同时进 diag.log：图标取不到时，用户直接发日志就能看出
            // 「是 sbservices 被拒、AFC 出不了容器，还是缓存里本来就没有」。
            App.Log($"图标：批量取图结束，新取 {fetchedIds.Count} 个，缓存 {cachedCount} 个，" +
                    $"仍缺 {Math.Max(0, pending.Count - fetchedIds.Count)} 个，耗时 {sw.ElapsedMilliseconds} ms");
        }

        if (ct.IsCancellationRequested) return missing;

        // 没取到图的（sbservices 拒绝 + 包内也没有）交给在线兜底
        foreach (var r in pending)
            if (!fetchedIds.Contains(r.BundleId)) missing.Add(r.BundleId);

        return missing;
    }

    // ---------------------------------------------------------------- ① sbservices

    private static byte[]? ReadBySpringBoard(iDeviceHandle device, string bundleId)
    {
        IntPtr raw;
        try { raw = device.DangerousGetHandle(); }
        catch { return null; }

        int rc = sbservices_client_start_service(raw, out IntPtr client, "iMag");
        if (rc != 0 || client == IntPtr.Zero)
        {
            DiagTracer.Trace("Icon", $"{bundleId}: springboardservices 连接失败（{rc}），改用 AFC");
            return null;
        }

        try
        {
            return ReadIconFromSpringBoard(client, bundleId, out _);
        }
        catch (Exception ex)
        {
            App.Log($"sbservices 取图标异常（{bundleId}）: {ex.Message}");
            return null;
        }
        finally
        {
            try { sbservices_client_free(client); } catch { /* 释放异常忽略 */ }
        }
    }

    /// <summary>
    /// 已建好 sbservices 会话时取一张图。
    ///
    /// ★★ 关键：任意一次失败都会**打死整条连接**。
    ///   真机实测（iPhone SE / iOS 9.3）：先取一个不存在的 bundle 得到 rc=-256，
    ///   紧接着取真实存在的应用全部变成 rc=-3（连接已断），必须重开会话才恢复。
    ///   历史上「8 个应用一张都取不到」正是这个原因 —— 旧代码一上来就拿一个必然
    ///   不存在的 bundleId 去探「占位图指纹」，第一枪就把连接打断了，之后 8 个全部 -3。
    ///
    ///   同时实测推翻旧结论：未安装的 bundle 并不会返回「通用占位图」，而是直接报错
    ///   （rc=-256），所以占位图指纹那套过滤完全没有必要。
    /// </summary>
    private static byte[]? ReadIconFromSpringBoard(IntPtr client, string bundleId, out int rc)
    {
        ulong size = 0;
        rc = sbservices_get_icon_pngdata(client, bundleId, out IntPtr png, ref size);
        if (rc != 0 || png == IntPtr.Zero)
        {
            // 把返回码写进日志 —— 0 成功 / -1 参数 / -2 应答不是 plist / -3 连接断了 / -256 其它。
            // 只有看了码才知道是「这个应用没图」还是「会话被打断了」。
            DiagTracer.Trace("Icon", $"{bundleId}: get_icon_pngdata 失败 rc={DescribeSpringBoard(rc)} png={png}");
            return null;
        }

        try
        {
            // 少数构建不回填 pngsize（返回 0），按 PNG 分块结构把长度走一遍算出来。
            if (size == 0) size = PngLengthByChunks(png);
            if (size == 0 || size > MaxIconBytes)
            {
                DiagTracer.Trace("Icon", $"{bundleId}: get_icon_pngdata 长度无效（{size} 字节），丢弃");
                return null;
            }
            var buf = new byte[(int)size];
            Marshal.Copy(png, buf, 0, buf.Length);
            if (!LooksLikeImage(buf))
            {
                DiagTracer.Trace("Icon", $"{bundleId}: get_icon_pngdata 返回的不是 PNG（{buf.Length} 字节），丢弃");
                return null;
            }
            return buf;
        }
        finally
        {
            try { pinvoke_free_string(png); } catch { /* 释放异常忽略 */ }
        }
    }

    /// <summary>
    /// 按 PNG 的「长度 + 类型 + 数据 + CRC」分块结构把整张图走一遍，得到准确字节数。
    ///
    /// 只在库没有回填 pngsize 时才用（真机上见过 pngsize 恒为 0 的构建）。
    /// 先验签名再走块：不是 PNG 就立刻放弃，绝不在未知缓冲上盲扫 —— 那会读到分配区之外。
    /// </summary>
    private static ulong PngLengthByChunks(IntPtr png)
    {
        try
        {
            ReadOnlySpan<byte> sig = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            for (int i = 0; i < sig.Length; i++)
                if (Marshal.ReadByte(png, i) != sig[i]) return 0;

            long pos = 8;
            for (int guard = 0; guard < 2048; guard++)
            {
                if (pos + 8 > MaxIconBytes) return 0;
                long len = (Marshal.ReadByte(png, (int)pos) << 24)
                         | (Marshal.ReadByte(png, (int)pos + 1) << 16)
                         | (Marshal.ReadByte(png, (int)pos + 2) << 8)
                         | Marshal.ReadByte(png, (int)pos + 3);
                if (len < 0 || len > MaxIconBytes) return 0;

                bool iend = Marshal.ReadByte(png, (int)pos + 4) == 'I'
                         && Marshal.ReadByte(png, (int)pos + 5) == 'E'
                         && Marshal.ReadByte(png, (int)pos + 6) == 'N'
                         && Marshal.ReadByte(png, (int)pos + 7) == 'D';

                pos += 12 + len;   // 4 长度 + 4 类型 + 数据 + 4 CRC
                if (iend) return (ulong)pos;
            }
        }
        catch { }
        return 0;
    }

    /// <summary>
    /// 批量取图。返回「这一阶段没取到」的请求（交给 AFC 兜底）。
    ///
    /// 会话策略：<b>成功就一直复用，失败就立刻重开</b>。
    /// 因为 sbservices 上任意一次失败都会把连接打断（见 <see cref="ReadIconFromSpringBoard"/>），
    /// 继续拿断掉的会话去试下一个应用只会一路 -3，全部失败。
    /// </summary>
    private List<IconRequest> FetchBySpringBoard(iDeviceHandle device, List<IconRequest> pending,
                                                 Action<string, byte[]> onIcon, CancellationToken ct,
                                                 HashSet<string> fetchedIds)
    {
        IntPtr client = IntPtr.Zero;

        bool Restart()
        {
            lock (NativeGate.Gate)
            {
                if (client != IntPtr.Zero)
                {
                    try { sbservices_client_free(client); } catch { /* 释放异常忽略 */ }
                    client = IntPtr.Zero;
                }

                IntPtr raw;
                try { raw = device.DangerousGetHandle(); }
                catch { return false; }

                int rc = sbservices_client_start_service(raw, out client, "iMag");
                if (rc != 0 || client == IntPtr.Zero)
                {
                    client = IntPtr.Zero;
                    DiagTracer.Trace("Icon", $"springboardservices 建会话失败（rc={DescribeSpringBoard(rc)}）");
                    return false;
                }
                return true;
            }
        }

        var left = new List<IconRequest>();
        long deadline = Environment.TickCount64 + SpringBoardBudgetMs;
        var sw = Stopwatch.StartNew();
        int ok = 0, noIcon = 0, restarts = 0;

        if (!Restart())
        {
            DiagTracer.Trace("Icon", "springboardservices 整批跳过（会话建不起来）");
            return pending;
        }

        try
        {
            for (int i = 0; i < pending.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    left.AddRange(pending.Skip(i));
                    break;
                }
                if (Environment.TickCount64 > deadline)
                {
                    DiagTracer.Trace("Icon", $"sbservices 阶段超预算（{SpringBoardBudgetMs} ms），剩余 {pending.Count - i} 个转 AFC");
                    left.AddRange(pending.Skip(i));
                    break;
                }

                var req = pending[i];
                byte[]? bytes;
                int rc;
                lock (NativeGate.Gate)
                {
                    bytes = ReadIconFromSpringBoard(client, req.BundleId, out rc);
                }

                if (bytes != null)
                {
                    ok++;
                    // 回调放在锁外：写缓存 + 通知 UI 都不该占着原生锁
                    SaveCache(req.BundleId, req.CacheTag, bytes);
                    fetchedIds.Add(req.BundleId);
                    try { onIcon(req.BundleId, bytes); } catch { /* 回调异常不影响后续 */ }
                    continue;
                }

                noIcon++;
                left.Add(req);

                // 一个都没成功、前面若干个也都没图 → 这台设备上 sbservices 给不出图，别耗时间了
                if (ok == 0 && noIcon >= SpringBoardFailLimit)
                {
                    DiagTracer.Trace("Icon", $"sbservices 全部失败（已试 {noIcon} 个），判定不可用，剩余 {pending.Count - i - 1} 个转 AFC");
                    left.AddRange(pending.Skip(i + 1));
                    break;
                }

                // 已经是最后一个：后面没人要用这条连接了，不必为了收尾再重开一次
                if (i >= pending.Count - 1) break;

                // 失败会打断连接：先重开，再继续下一个
                restarts++;
                if (!Restart())
                {
                    DiagTracer.Trace("Icon", $"sbservices 重建会话失败，剩余 {pending.Count - i - 1} 个转 AFC");
                    left.AddRange(pending.Skip(i + 1));
                    break;
                }
            }
        }
        finally
        {
            lock (NativeGate.Gate)
            {
                if (client != IntPtr.Zero)
                {
                    try { sbservices_client_free(client); } catch { /* 释放异常忽略 */ }
                    client = IntPtr.Zero;
                }
            }

            // 一条日志说清 sbservices 到底出了什么：成功几个、重开过几次会话、剩下多少转 AFC。
            DiagTracer.Trace("Icon", $"sbservices 结束：成功 {ok} 个，无图 {noIcon} 个，" +
                                     $"重开会话 {restarts} 次，转 AFC {left.Count} 个，{sw.ElapsedMilliseconds} ms");
        }

        return left;
    }

    /// <summary>
    /// HouseArrest + AFC 兜底。协议决定每个应用都要单独建会话，无法批量，
    /// 所以这里只做「连续失败就整体放弃 + 总时间预算」，防止在某台设备上逐个等超时。
    /// </summary>
    private void FetchFromAppBundles(iDeviceHandle device, List<IconRequest> pending,
                                     Action<string, byte[]> onIcon, CancellationToken ct, HashSet<string> fetchedIds)
    {
        long deadline = Environment.TickCount64 + AfcBudgetMs;
        int consecutiveFail = 0;

        for (int i = 0; i < pending.Count; i++)
        {
            if (ct.IsCancellationRequested) return;
            if (Environment.TickCount64 > deadline)
            {
                DiagTracer.Trace("Icon", $"AFC 阶段超预算（{AfcBudgetMs} ms），剩余 {pending.Count - i} 个放弃");
                return;
            }

            var req = pending[i];
            byte[]? bytes = null;
            bool sessionOk = true;
            lock (NativeGate.Gate)
            {
                try { bytes = ReadFromAppBundle(device, req.BundleId, req.BundlePath, out sessionOk); }
                catch (Exception ex) { App.Log($"AFC 取图标异常（{req.BundleId}）: {ex.Message}"); }
            }

            if (bytes != null)
            {
                consecutiveFail = 0;
                SaveCache(req.BundleId, req.CacheTag, bytes);
                fetchedIds.Add(req.BundleId);
                try { onIcon(req.BundleId, bytes); } catch { /* 回调异常不影响后续 */ }
            }
            else if (sessionOk)
            {
                // ★ 会话建起来了、只是这个应用没找到图：这是**单个应用**的问题
                //   （商店应用只放开 Documents、包内图标名不认识…），链路本身是好的。
                //   以前把这种情况也计入短路，一台设备上碰巧前三个应用没图就整批放弃，
                //   表现就是「AFC 还是查不到」。
                consecutiveFail = 0;
            }
            else if (++consecutiveFail >= AfcFailLimit)
            {
                // 连 house_arrest 会话都建不起来（服务被拒 / 设备不支持），
                // 继续试剩下几十个只会一次次等同样的失败。
                DiagTracer.Trace("Icon", $"AFC 连续 {consecutiveFail} 个应用建不起会话，判定该链路不可用，剩余 {pending.Count - i - 1} 个放弃");
                return;
            }
        }
    }

    // ------------------------------------------------------- ② HouseArrest + AFC

    /// <summary>AFC 通道自检只打一次日志（每台设备第一条会话足够说明问题）。</summary>
    private static bool _afcInfoLogged;

    private static byte[]? ReadFromAppBundle(iDeviceHandle device, string bundleId, string? bundlePath,
                                             out bool sessionOk)
    {
        sessionOk = true;
        var ha = LibiMobileDevice.Instance.HouseArrest;
        var afc = LibiMobileDevice.Instance.Afc;

        HouseArrestClientHandle? haClient = null;
        AfcClientHandle? afcClient = null;
        PlistHandle? vendResult = null;
        try
        {
            if (ha.house_arrest_client_start_service(device, out HouseArrestClientHandle hc, "iMag") != HouseArrestError.Success)
            {
                sessionOk = false;   // 服务都起不来 → 这条链路在这台设备上不可用
                DiagTracer.Trace("Icon", $"{bundleId}: house_arrest 连接失败");
                return null;
            }
            haClient = hc;

            if (ha.house_arrest_send_command(hc, "VendContainer", bundleId) != HouseArrestError.Success)
            {
                DiagTracer.Trace("Icon", $"{bundleId}: VendContainer 命令发送失败（应用可能不允许共享容器）");
                return null;
            }

            // 结果字典必须取出来看一眼：VendContainer 被系统拒绝时，错误在字典的 Error 字段里，
            // 而函数返回值仍可能是 Success —— 这是这条链路最容易误判的地方。
            var getResult = ha.house_arrest_get_result(hc, out PlistHandle vr);
            vendResult = vr;
            if (getResult != HouseArrestError.Success)
            {
                DiagTracer.Trace("Icon", $"{bundleId}: VendContainer 被拒（{DescribeHouseArrestResult(vr)}）");
                return null;
            }

            // ★ 函数返回 Success 不等于容器真的给出来了：真正的拒绝写在结果字典的 Error 字段里。
            //   不判这一条，后面就会拿着一条「服务端已经关掉」的 AFC 通道做事 —— 每一次读都失败，
            //   日志里表现为「连 / 都列不出来」，很容易被误读成沙箱限制。
            if (VendErrorOf(vr) is { Length: > 0 } vendError)
            {
                sessionOk = false;
                DiagTracer.Trace("Icon", $"{bundleId}: VendContainer 未生效（{vendError}）");
                return null;
            }

            LogVendResultOnce(bundleId, vr);

            if (ha.afc_client_new_from_house_arrest_client(hc, out AfcClientHandle ac) != AfcError.Success)
            {
                sessionOk = false;   // 会话建立了但派生不出 AFC，属于链路问题
                DiagTracer.Trace("Icon", $"{bundleId}: 从 house_arrest 派生 AFC 客户端失败");
                return null;
            }
            afcClient = ac;

            // ⓪ 老布局（iOS 8/9，/var/mobile/Applications/<uuid>/Foo.app）：
            //    instproxy 的 Path 末段就是包目录名，且包就在容器根下，
            //    直接试比「列目录再找」少一次往返，也避开老固件上列目录被拒的情况。
            if (!string.IsNullOrWhiteSpace(bundlePath))
            {
                var p = bundlePath!.Replace('\\', '/').TrimEnd('/');
                if (!p.Contains("/Containers/", StringComparison.OrdinalIgnoreCase)
                    && p.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    int at = p.LastIndexOf('/');
                    var leaf = at >= 0 ? p.Substring(at + 1) : p;
                    if (leaf.Length > 0)
                    {
                        var direct = ReadIconFromBundleDir(afc, ac, "./" + leaf, bundleId);
                        if (direct != null) return direct;
                    }
                }
            }

            // ① iOS 8.3 起数据容器与包容器分开放：
            //    数据容器 /var/mobile/Containers/Data/Application/<uuid>
            //    应用包   /var/mobile/Containers/Bundle/Application/<uuid>/X.app
            //    候选路径见 ContainerRelativeBundlePaths；先列一次目录试探 ——
            //    路径在设备上不存在时，接下来 29 个文件名会一个个失败，白白多几十次往返。
            foreach (var basePath in ContainerRelativeBundlePaths(bundlePath))
            {
                var readErr = afc.afc_read_directory(ac, basePath, out ReadOnlyCollection<string> probe);
                if (readErr != AfcError.Success || probe.Count == 0)
                {
                    DiagTracer.Trace("Icon", $"{bundleId}: 包路径 {basePath} 列不出目录（{AfcErrorText(readErr)}，{(probe == null ? 0 : probe.Count)} 项），换下一个候选");
                    continue;
                }

                var fromPath = ReadIconFromBundleDir(afc, ac, basePath, bundleId);
                if (fromPath != null) return fromPath;
            }

            // ② 容器根自身 → 上一级，找 *.app
            //
            //    根路径的写法**不是**到处都一样：house_arrest 给出的 AFC 通道上，
            //    有的固件认 `/`，有的只认空串或 `.`（真机日志里 `/` 与 `/..` 双双失败，
            //    而通道本身是好的）。三个都试一遍，谁先能列出东西就用谁。
            //
            //    ★ 必须带 afc_get_device_info 的返回：它失败说明通道根本没建起来，
            //      和「路径不对」是两件事，否则日志里永远是同一句「列不出目录」。
            if (!_afcInfoLogged)
            {
                _afcInfoLogged = true;
                try
                {
                    var infoRc = afc.afc_get_device_info(ac, out ReadOnlyCollection<string> info);
                    DiagTracer.Trace("Icon", $"AFC 通道自检：get_device_info rc={AfcErrorText(infoRc)}，" +
                                             $"{(info == null ? 0 : info.Count)} 项");
                }
                catch (Exception ex) { DiagTracer.Trace("Icon", "AFC 通道自检异常：" + ex.Message); }
            }

            //    空串不试：部分固件对空路径会走进「取末字符」的分支，有越界风险，
            //    收益远小于一次进程崩溃。
            foreach (var dir in new[] { "/", ".", "/.." })
            {
                var readErr = afc.afc_read_directory(ac, dir, out ReadOnlyCollection<string> entries);
                if (readErr != AfcError.Success || entries == null || entries.Count == 0)
                {
                    DiagTracer.Trace("Icon", $"{bundleId}: 列不出目录 [{dir}]（{AfcErrorText(readErr)}，" +
                                             $"{(entries == null ? 0 : entries.Count)} 项）");
                    continue;
                }

                // 目录项在部分固件上带结尾斜杠（"Demo.app/"），不去掉就永远匹配不上 ".app"
                var appDir = entries
                    .Select(n => n.TrimEnd('/', '\\'))
                    .FirstOrDefault(n => n.EndsWith(".app", StringComparison.OrdinalIgnoreCase));
                if (appDir == null)
                {
                    if (dir == "/..") LogParentLayoutOnce(bundleId, entries);
                    DiagTracer.Trace("Icon", $"{bundleId}: 容器根 [{dir}] 可读但里面没有 *.app（{entries.Count} 项）");
                    continue;
                }

                // 空串 / "." 当根处理（AFC 的根就是容器本身），别拼出 "//X.app"
                var rootPrefix = dir.TrimEnd('/');
                if (rootPrefix == ".") rootPrefix = "";
                var bundlePath2 = rootPrefix + "/" + appDir;
                var fromBundle = ReadIconFromBundleDir(afc, ac, bundlePath2, bundleId);
                if (fromBundle != null) return fromBundle;
            }

            DiagTracer.Trace("Icon", $"{bundleId}: 容器里没找到 *.app（AFC 出不了容器）");
            return null;
        }
        catch (Exception ex)
        {
            App.Log($"AFC 取图标异常（{bundleId}）: {ex.Message}");
            return null;
        }
        finally
        {
            try { afcClient?.Dispose(); } catch { }
            try { vendResult?.Dispose(); } catch { }
            try { haClient?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 把 instproxy 给的包绝对路径换算成「从应用容器出发」的相对路径。
    ///
    /// 布局（iOS 8.3 起统一）：
    ///   数据容器 /var/mobile/Containers/Data/Application/&lt;uuid&gt;
    ///   应用包   /var/mobile/Containers/Bundle/Application/&lt;uuid&gt;/Demo.app
    /// 两者在同一个 Containers 下、只差 Data↔Bundle。
    ///
    /// ★ 层数不能靠猜：house_arrest 的 VendContainer 在不同固件上给的根不一样 ——
    ///   有的直接是 Bundle 容器（根下就有 X.app），有的是数据容器（根下只有
    ///   Documents / Library / tmp）。从数据容器往上是 **三级** 才到 Containers：
    ///     /..        → Containers/Data/Application
    ///     /../..     → Containers/Data          ← 旧写法停在这里，路径根本不存在
    ///     /../../..  → Containers               ← 正确
    ///   所以这里一次给出多个候选，由调用方用「能列出目录且非空」挑出真正可用的那条。
    ///
    /// 路径一律用 `/` 开头的绝对形式：AFC 服务端不保证解析相对路径
    /// （实测 `.` / `..` 直接返回失败，改成 `/` / `/..` 才列得出来）。
    /// </summary>
    private static IEnumerable<string> ContainerRelativeBundlePaths(string? bundlePath)
    {
        if (string.IsNullOrWhiteSpace(bundlePath)) return Array.Empty<string>();

        var path = bundlePath!.Replace('\\', '/');
        // 老布局（/private/var/mobile/Applications/…）没有 Containers 这一层，走 `..` 扫目录即可
        if (path.IndexOf("/mobile/Containers/", StringComparison.OrdinalIgnoreCase) < 0)
            return Array.Empty<string>();

        const string bundleSeg = "Bundle/Application/";
        int at = path.IndexOf(bundleSeg, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return Array.Empty<string>();

        var rest = path.Substring(at + bundleSeg.Length).Trim('/');   // <uuid>/X.app
        if (rest.Length == 0) return Array.Empty<string>();

        return new[]
        {
            "/../../../Bundle/Application/" + rest,   // 数据容器 → Containers（标准层级）
            "/../../Bundle/Application/" + rest,      // 少数固件容器根在 Data 层
            "/../Bundle/Application/" + rest,         // 容器根在 Application 层
        };
    }

    /// <summary>在给定的包目录里按「固定清单 → Info.plist 声明」找一张能用的 PNG。</summary>
    private static byte[]? ReadIconFromBundleDir(IAfcApi afc, AfcClientHandle ac, string basePath,
                                                 string? bundleId = null)
    {
        foreach (var name in BundleIconNames)
        {
            var bytes = TryReadAfcFile(afc, ac, basePath + "/" + name);
            if (bytes != null && LooksLikeImage(bytes))
            {
                DiagTracer.Trace("Icon", $"{bundleId}: AFC 读到包内图标 {name}（{bytes.Length} 字节）");
                return bytes;
            }
        }

        // 固定清单扫不到就问包自己的 Info.plist：老应用（iOS 9 及更早）的图标名常常是
        // 自定义的（Icon-57.png 之类），只按清单扫会全部落空。
        foreach (var name in ReadIconNamesFromInfoPlist(afc, ac, basePath))
        {
            var bytes = TryReadAfcFile(afc, ac, basePath + "/" + name);
            if (bytes != null && LooksLikeImage(bytes))
            {
                DiagTracer.Trace("Icon", $"{bundleId}: AFC 按 Info.plist 读到图标 {name}（{bytes.Length} 字节）");
                return bytes;
            }
        }

        // 最后一道：把这个目录里所有「名字像图标」的图按体积从大到小试一遍。
        // iOS 8 那批应用的命名五花八门（Icon.png / Icon-72@2x.png / iTunesArtwork），
        // 清单和 Info.plist 都可能对不上，扫目录是笨但不会漏的办法。
        foreach (var name in ListIconCandidates(afc, ac, basePath))
        {
            var bytes = TryReadAfcFile(afc, ac, basePath + "/" + name);
            if (bytes != null && LooksLikeImage(bytes))
            {
                DiagTracer.Trace("Icon", $"{bundleId}: AFC 扫目录读到图标 {name}（{bytes.Length} 字节）");
                return bytes;
            }
        }

        if (!string.IsNullOrEmpty(bundleId))
            DiagTracer.Trace("Icon", $"{bundleId}: 包目录 {basePath} 里没有命中的图标文件名");
        return null;
    }

    /// <summary>
    /// 列包目录里所有「像图标」的图片（名字含 icon / artwork），按**声明体积从大到小**排。
    /// 体积只查 file_info，不读内容，几十个条目也就几次往返。
    /// </summary>
    private static IEnumerable<string> ListIconCandidates(IAfcApi afc, AfcClientHandle client, string basePath)
    {
        if (afc.afc_read_directory(client, basePath, out ReadOnlyCollection<string> entries) != AfcError.Success)
            return Array.Empty<string>();

        var list = new List<(string Name, long Size)>();
        foreach (var raw in entries)
        {
            var name = raw.TrimEnd('/', '\\');
            if (name.Length == 0 || name.Contains('/')) continue;

            var low = name.ToLowerInvariant();
            bool imageExt = low.EndsWith(".png") || low.EndsWith(".jpg") || low.EndsWith(".jpeg");
            bool artwork = low == "itunesartwork" || low == "itunesartwork@2x" || low == "itunesartwork@3x";
            if (!imageExt && !artwork) continue;
            if (!low.Contains("icon") && !artwork) continue;

            list.Add((name, AfcFileSize(afc, client, basePath + "/" + name)));
        }

        return list.OrderByDescending(x => x.Size).Select(x => x.Name).Take(12).ToArray();
    }

    /// <summary>只查声明体积（不读内容）。取不到返回 0。</summary>
    private static long AfcFileSize(IAfcApi afc, AfcClientHandle client, string path)
    {
        try
        {
            if (afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> info) != AfcError.Success)
                return 0;
            for (int i = 0; i + 1 < info.Count; i += 2)
                if (info[i] == "st_size" && long.TryParse(info[i + 1], out var size)) return size;
        }
        catch { }
        return 0;
    }

    /// <summary>
    /// 从包内 <c>Info.plist</c> 取出这个包真正声明的图标文件名（带 .png 后缀，已去重）。
    ///
    /// 为什么需要：固定文件名清单只覆盖「按 Apple 默认命名打包」的应用。iOS 9 及更早那批
    /// 应用的图标名经常是自定义的（Icon-57.png、Icon-114.png 之类），清单扫一遍全落空，
    /// 就会表现成「AFC 明明进得去包目录，却一个图标都拿不到」。
    /// 支持 CFBundleIcons / CFBundleIcons~ipad 的 CFBundlePrimaryIcon.CFBundleIconFiles，
    /// 以及更老的 CFBundleIconFiles / CFBundleIconFile。
    /// </summary>
    private static IEnumerable<string> ReadIconNamesFromInfoPlist(IAfcApi afc, AfcClientHandle client, string basePath)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var n = raw.Trim();
            // 只接受裸文件名：带路径的条目拼到 basePath 后面也读不到
            if (n.Contains('/') || n.Contains('\\')) return;
            // 声明里通常不带后缀，@2x/@3x 变体是同名不同文件，一起试
            foreach (var candidate in new[] { n, n + ".png", n + "@2x.png", n + "@3x.png" })
                if (seen.Add(candidate)) names.Add(candidate);
        }

        void AddList(object? node)
        {
            if (node is string s) { Add(s); return; }
            if (node is IEnumerable<object?> list)
                foreach (var item in list)
                    if (item is string str) Add(str);
        }

        try
        {
            var bytes = TryReadAfcFile(afc, client, basePath + "/Info.plist");
            if (bytes == null) return names;

            var root = BinaryPlist.LooksBinary(bytes)
                ? BinaryPlist.Parse(bytes)
                : PlistXml.ParseRoot(System.Text.Encoding.UTF8.GetString(bytes));
            if (root is not Dictionary<string, object?> dict) return names;

            foreach (var key in new[] { "CFBundleIcons", "CFBundleIcons~ipad" })
                if (dict.TryGetValue(key, out var icons)
                    && icons is Dictionary<string, object?> iconDict
                    && iconDict.TryGetValue("CFBundlePrimaryIcon", out var primary)
                    && primary is Dictionary<string, object?> primaryDict
                    && primaryDict.TryGetValue("CFBundleIconFiles", out var files))
                    AddList(files);

            if (dict.TryGetValue("CFBundleIconFiles", out var legacy)) AddList(legacy);
            if (dict.TryGetValue("CFBundleIconFile", out var single)) AddList(single);
        }
        catch (Exception ex)
        {
            App.Log($"读取 Info.plist 图标声明失败（忽略）: {ex.Message}");
        }

        return names;
    }

    private static bool _parentLayoutLogged;

    /// <summary>
    /// 第一次「上级目录里没有 *.app」时把条目样例写进诊断日志。
    /// iOS 9 起应用包与数据容器分开存放，AFC 这条链路上本来就看不到 .app ——
    /// 留个现场，下次有设备日志就能直接判断是沙箱收紧还是布局不同。
    /// </summary>
    private static void LogParentLayoutOnce(string bundleId, ReadOnlyCollection<string> entries)
    {
        lock (typeof(AppIconService))
        {
            if (_parentLayoutLogged) return;
            _parentLayoutLogged = true;
        }
        try
        {
            var sample = string.Join(", ", entries.Take(6));
            DiagTracer.Trace("Icon",
                $"{bundleId}: 上级目录 {entries.Count} 个条目，样例 [{sample}] —— 应用包不在这一层，走 SpringBoard 取图");
        }
        catch { }
    }

    private static bool _vendResultLogged;

    /// <summary>
    /// 第一次拿到 VendContainer 的返回字典时，把它原样写进诊断日志（截断 300 字）。
    ///
    /// 这条日志是判断「服务到底给没给容器」的唯一现场：函数返回 Success 但也可能没给，
    /// Error / Path / 其它键都在这个字典里。只记一次，不会把日志刷爆。
    /// </summary>
    private static void LogVendResultOnce(string bundleId, PlistHandle? result)
    {
        if (_vendResultLogged || result == null) return;
        lock (typeof(AppIconService))
        {
            if (_vendResultLogged) return;
            _vendResultLogged = true;
        }

        try
        {
            uint len = 0;
            LibiMobileDevice.Instance.Plist.plist_to_xml(result, out string xml, ref len);
            var one = (xml ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (one.Length > 300) one = one.Substring(0, 300) + "…";
            DiagTracer.Trace("Icon", $"{bundleId}: VendContainer 返回 {one}");
        }
        catch { }
    }

    /// <summary>VendContainer 结果字典里的 Error 字段；没有（说明容器真给出来了）返回空串。</summary>
    private static string VendErrorOf(PlistHandle? result)
    {
        if (result == null) return "";
        try
        {
            uint len = 0;
            LibiMobileDevice.Instance.Plist.plist_to_xml(result, out string xml, ref len);
            var dict = PlistXml.ParseDict(xml);
            if (dict == null) return "";
            return dict.S("Error") ?? dict.S("error") ?? "";
        }
        catch { return ""; }
    }

    /// <summary>把 VendContainer 的返回字典转成一句可读的错误说明（用于诊断日志）。</summary>
    private static string DescribeHouseArrestResult(PlistHandle? result)
    {
        if (result == null) return "无返回";
        var error = VendErrorOf(result);
        return error.Length > 0 ? error : "返回里没有 Error 字段";
    }

    /// <summary>经 AFC 读一个文件为字节数组；失败 / 空文件 / 超大文件返回 null。</summary>
    private static byte[]? TryReadAfcFile(IAfcApi afc, AfcClientHandle client, string path)
    {
        ulong handle = 0;
        if (afc.afc_file_open(client, path, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
            return null;
        try
        {
            long size = 0;
            if (afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> info) == AfcError.Success)
                for (int i = 0; i + 1 < info.Count; i += 2)
                    if (info[i] == "st_size" && long.TryParse(info[i + 1], out var s)) size = s;
            if (size <= 0 || size > MaxIconBytes) return null;

            var buf = new byte[size];
            int offset = 0;
            while (offset < size)
            {
                uint toRead = (uint)Math.Min(1 << 16, size - offset);
                uint read = 0;
                if (afc.afc_file_read(client, handle, buf, toRead, ref read) != AfcError.Success || read == 0) break;
                offset += (int)read;
            }
            if (offset <= 0) return null;
            var outBuf = new byte[offset];
            Array.Copy(buf, outBuf, offset);
            return outBuf;
        }
        catch { return null; }
        finally { try { afc.afc_file_close(client, handle); } catch { } }
    }

    // ---------------------------------------------------------------- 本地缓存

    /// <summary>PNG 或 JPEG 都算（iTunesArtwork 常常是 JPEG）。</summary>
    private static bool LooksLikeImage(byte[] bytes)
        => (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        || (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF);

    /// <summary>sbservices 返回码翻成可读文本（日志里只写数字看不出问题性质）。</summary>
    private static string DescribeSpringBoard(int rc) => rc switch
    {
        0 => "0 成功",
        -1 => "-1 参数错误",
        -2 => "-2 应答不是 plist",
        -3 => "-3 连接已断",
        -256 => "-256 该应用没有图标缓存",
        _ => rc.ToString(),
    };

    /// <summary>
    /// 图标缓存目录。
    /// 目录名带 <c>v2</c>：早期版本会把 sbservices 的**通用占位图**当成真图标缓存下来
    /// （那段代码没有占位图指纹过滤），界面表现为纯空白。换目录让旧缓存自动失效，
    /// 用户不需要手动清缓存。
    /// </summary>
    private static string CacheDir
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "iMag", "icons", "v2");

    private static string CachePath(string bundleId, string? tag)
    {
        var safeBundle = string.Join("_", bundleId.Split(Path.GetInvalidFileNameChars()));
        var safeTag = string.IsNullOrEmpty(tag) ? "" : "@" + string.Join("_", tag!.Split(Path.GetInvalidFileNameChars()));
        return Path.Combine(CacheDir, safeBundle + safeTag + ".png");
    }

    private static byte[]? TryReadCache(string bundleId, string? tag)
    {
        try
        {
            var path = CachePath(bundleId, tag);
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            return LooksLikeImage(bytes) ? bytes : null;
        }
        catch { return null; }
    }

    private static void SaveCache(string bundleId, string? tag, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllBytes(CachePath(bundleId, tag), bytes);
        }
        catch (Exception ex)
        {
            App.Log($"写图标缓存失败（忽略）: {ex.Message}");
        }
    }

    /// <summary>清空图标缓存（设置页「清理缓存」用；返回删除的文件数）。</summary>
    public static int ClearCache()
    {
        try
        {
            // 连同旧版本目录（icons 下所有子目录）一起清掉，避免升级后残留占位图缓存
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                    "iMag", "icons");
            if (!Directory.Exists(root)) return 0;
            var files = Directory.GetFiles(root, "*.png", SearchOption.AllDirectories);
            foreach (var f in files)
            {
                try { File.Delete(f); } catch { /* 单个失败忽略 */ }
            }
            return files.Length;
        }
        catch { return 0; }
    }
}
