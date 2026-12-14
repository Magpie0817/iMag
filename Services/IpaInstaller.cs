using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.InstallationProxy;
using iMobileDevice.Plist;

namespace iMag.Services;

/// <summary>安装失败（Message 已经是可以直接展示给用户的中文原因）。</summary>
public sealed class IpaInstallException : Exception
{
    public IpaInstallException(string message) : base(message) { }
}

/// <summary>
/// 把 IPA 装到设备上。分两步：
///   ① 用 AFC 把 .ipa 上传到设备的 <c>/PublicStaging</c>（这正是 ideviceinstaller 的做法：
///      <c>instproxy_install</c> 的 pkg_path 参数是**设备上的路径**，不是本机路径）；
///   ② 发 Install 命令，从状态回调里读 PercentComplete / Status / Error。
///
/// 几个必须注意的点：
///   ① 传了 status_cb 时 libimobiledevice 走**异步**模式：instproxy_install 建好接收线程就返回，
///      完成/失败只能从回调里得知。因此这里用事件等终态，**等到终态之后才 Dispose client**
///      （instproxy_client_free 内部会 join 接收线程；提前释放会在原生线程还在读时把客户端拆掉）。
///   ② 整段都在 <see cref="NativeGate.Gate"/> 里：libimobiledevice 不是线程安全的，
///      安装期间设备轮询会一起等这把锁 —— 这是可接受的代价。
///   ③ 进度来自回调里的 plist。托管层没有暴露 PlistHandle 的构造函数，没法把回调给的
///      IntPtr 包成句柄，所以这里直接 P/Invoke 转发壳导出的 plist_to_xml，
///      拿 XML 交给 <see cref="PlistXml"/> 解析（与工程里其它 plist 处理同一套）。
///   ④ 安装路径含中文时先拷到纯 ASCII 临时目录：原生接口对非 ASCII 路径的处理依赖 CRT 区域设置。
/// </summary>
public static class IpaInstaller
{
    // plist.dll 是我们自己的转发壳（也存在于 NuGet 原生包里），导出与 libplist 一致。
    // 这里只用到两个纯函数，参数都是裸指针，不涉及句柄所有权。
    [DllImport("plist", CallingConvention = CallingConvention.Cdecl)]
    private static extern void plist_to_xml(IntPtr plist, out IntPtr xml, ref uint length);

    [DllImport("plist", CallingConvention = CallingConvention.Cdecl)]
    private static extern void plist_to_xml_free(IntPtr xml);

    /// <summary>设备上的暂存目录（installd 只接受这个位置的安装包）。</summary>
    private const string StagingDir = "PublicStaging";

    /// <summary>
    /// 状态回调的「保活」引用。
    ///
    /// 传了 status_cb 之后，libimobiledevice 会起一个**原生线程**，在 install 返回之后
    /// 继续回调好几分钟。这个函数指针指向托管委托的 thunk —— 一旦委托被 GC 回收，
    /// 原生线程再调用就是野指针（进程直接崩）。局部变量在 JIT 看来「最后一次使用之后」
    /// 就可以回收，所以必须用一个静态字段把它按到安装真正结束为止。
    /// </summary>
    private static volatile InstallationProxyStatusCallBack? _statusCallbackKeepAlive;

    /// <summary>上传占整条进度的前 60%，剩下的 40% 交给 Install 命令自己的 PercentComplete。</summary>
    private const int UploadWeight = 60;

    /// <summary>
    /// 安装一个 IPA。onProgress 在**后台线程**上调用（调用方自己切 UI 线程）。
    /// 失败抛 <see cref="IpaInstallException"/>，Message 为可读原因。
    /// </summary>
    public static void Install(string udid, IpaPackage pkg, Action<int, string?> onProgress)
    {
        if (string.IsNullOrEmpty(udid)) throw new IpaInstallException("未连接设备");
        if (!File.Exists(pkg.FilePath)) throw new IpaInstallException("安装包已不存在（可能被移动或删除）");

        NativeGate.EnsureLoaded();

        string stagedPath = StagePackage(pkg.FilePath);
        try
        {
            InstallCore(udid, stagedPath, pkg, onProgress);
        }
        finally
        {
            // 走到这里原生接收线程已经结束（client.Dispose 内部 join），可以放掉保活引用了
            _statusCallbackKeepAlive = null;

            if (!string.Equals(stagedPath, pkg.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(stagedPath); } catch { /* 临时文件删不掉不影响结果 */ }
            }
        }
    }

    private static void InstallCore(string udid, string localPackagePath, IpaPackage pkg,
                                    Action<int, string?> onProgress)
    {
        var instproxy = LibiMobileDevice.Instance.InstallationProxy;
        var plist = LibiMobileDevice.Instance.Plist;
        var afc = LibiMobileDevice.Instance.Afc;

        lock (NativeGate.Gate)
        {
            var device = DeviceEnumerator.Open(udid);
            try
            {
                // ---- ① 上传到 /PublicStaging ----
                string devicePackagePath = "";
                AfcClientHandle afcClient;
                afc.afc_client_start_service(device, out afcClient, "iMag").ThrowOnError();
                try
                {
                    devicePackagePath = UploadPackage(afc, afcClient, localPackagePath, pkg, onProgress);

                    // ---- ② 发 Install 命令 ----
                    try
                    {
                        instproxy.instproxy_client_start_service(device, out InstallationProxyClientHandle client, "iMag")
                            .ThrowOnError();
                        try
                        {
                            InstallOnDevice(instproxy, plist, client, pkg, devicePackagePath, udid, onProgress);
                        }
                        finally
                        {
                            // 这一步会 join 接收线程：只有已经收到 Complete / Error 才会走到这里
                            try { client.Dispose(); } catch { }
                        }
                    }
                    finally
                    {
                        // 设备端暂存包用完就删，避免占着几百 MB 空间
                        if (devicePackagePath.Length > 0)
                        {
                            try { afc.afc_remove_path(afcClient, devicePackagePath); } catch { }
                        }
                    }
                }
                finally
                {
                    try { afcClient.Dispose(); } catch { }
                }
            }
            finally
            {
                try { device.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 把本地 .ipa 写成设备 /PublicStaging 下的文件，返回设备侧路径。
    ///
    /// 命名跟 ideviceinstaller 保持一致：<c>PublicStaging/&lt;CFBundleIdentifier&gt;</c>（无扩展名）。
    /// 这不是随手起的名字 —— installd 就是按这个约定去暂存目录取包的。
    /// </summary>
    private static string UploadPackage(IAfcApi afc, AfcClientHandle client, string localPath,
                                        IpaPackage pkg, Action<int, string?> onProgress)
    {
        // 已存在返回错误，属正常情况
        try { afc.afc_make_directory(client, StagingDir); } catch { }

        // 文件名固定 ASCII：原生接口按 ANSI/UTF-8 传路径，中文名在某些系统上会「文件不存在」
        string leaf = string.IsNullOrWhiteSpace(pkg.BundleId)
            ? "imag_" + Guid.NewGuid().ToString("N")
            : pkg.BundleId!;
        string remotePath = $"{StagingDir}/{leaf}";

        ulong handle = 0;
        afc.afc_file_open(client, remotePath, AfcFileMode.FopenWronly, ref handle).ThrowOnError();

        long total = new FileInfo(localPath).Length;
        long sent = 0;
        try
        {
            using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            var buffer = new byte[1 << 20];

            onProgress(0, "Uploading");
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                uint written = 0;
                afc.afc_file_write(client, handle, buffer, (uint)read, ref written).ThrowOnError();
                sent += read;

                int percent = total > 0 ? (int)(sent * UploadWeight / total) : 0;
                onProgress(Math.Clamp(percent, 0, UploadWeight), "Uploading");
            }
        }
        finally
        {
            try { afc.afc_file_close(client, handle); } catch { }
        }

        DiagTracer.Trace("安装", $"安装包已上传到设备 {remotePath}（{AppInfo.FormatSize(sent)}）");
        return remotePath;
    }

    private static void InstallOnDevice(IInstallationProxyApi instproxy,
                                        IPlistApi plist,
                                        InstallationProxyClientHandle client,
                                        IpaPackage pkg,
                                        string devicePackagePath,
                                        string udid,
                                        Action<int, string?> onProgress)
    {
        PlistHandle options = BuildInstallOptions(plist, pkg);
        try
        {
            string? lastError = null;
            int lastPercent = -1;
            bool sawComplete = false;

            // 传了 status_cb 就是异步模式：等终态再返回（详见类注释①）
            using var finished = new ManualResetEventSlim(false);

            InstallationProxyStatusCallBack callback = (_, status, _) =>
            {
                try
                {
                    var dict = StatusToDict(status);
                    if (dict == null) return;

                    var error = ExtractError(dict);
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        lastError = error;
                        finished.Set();
                    }

                    var stage = dict.S("Status");

                    int? devicePercent = null;
                    if (dict.L("PercentComplete") is { } p)
                        devicePercent = (int)Math.Clamp(p, 0, 100);

                    if (devicePercent.HasValue && devicePercent.Value != lastPercent)
                    {
                        lastPercent = devicePercent.Value;
                        // 安装阶段的进度接在上传的 60% 之后
                        int overall = UploadWeight + devicePercent.Value * (100 - UploadWeight) / 100;
                        onProgress(Math.Min(overall, 99), stage);
                    }
                    else if (!devicePercent.HasValue && !string.IsNullOrEmpty(stage))
                    {
                        int overall = lastPercent < 0 ? UploadWeight : UploadWeight + lastPercent * (100 - UploadWeight) / 100;
                        onProgress(Math.Min(overall, 99), stage);
                    }

                    if (string.Equals(stage, "Complete", StringComparison.OrdinalIgnoreCase))
                    {
                        sawComplete = true;
                        finished.Set();
                    }
                }
                catch (Exception ex)
                {
                    // 回调里绝不能抛：异常穿过原生栈会直接终止进程
                    App.Log("安装进度回调异常（忽略）: " + ex.Message);
                }
            };

            _statusCallbackKeepAlive = callback;

            var rc = instproxy.instproxy_install(client, devicePackagePath, options, callback, IntPtr.Zero);

            // rc 只代表「接收线程起来了没有」，真正的结果看回调
            if (rc != InstallationProxyError.Success)
                throw new IpaInstallException(DescribeError(lastError, rc));

            // 大包（几百 MB）在 USB 2.0 上可能装十几分钟，给足余量；
            // 但**拔线**时原生接收线程不会回调任何终态，这里靠「设备还在不在」提前退出，
            // 否则会一直占着 NativeGate 锁等满 20 分钟。
            bool gotTerminal;
            var deadline = DateTime.UtcNow.AddMinutes(20);
            var nextDeviceCheck = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                gotTerminal = finished.Wait(1000);
                if (gotTerminal) break;
                if (DateTime.UtcNow > deadline) break;

                if (DateTime.UtcNow >= nextDeviceCheck)
                {
                    nextDeviceCheck = DateTime.UtcNow.AddSeconds(5);
                    if (!DeviceStillPresent(udid))
                        throw new IpaInstallException("安装中断：设备已断开连接");
                }
            }

            if (!gotTerminal)
                throw new IpaInstallException("安装超时：设备长时间没有返回进度，请重新连接后重试");

            if (!string.IsNullOrWhiteSpace(lastError))
                throw new IpaInstallException(DescribeError(lastError, rc));

            if (!sawComplete)
                throw new IpaInstallException("安装未完成（与设备的连接可能已中断）");

            onProgress(100, "Complete");
        }
        finally
        {
            try { options.Dispose(); } catch { }
        }
    }

    /// <summary>设备是否还在（安装期间拔线的检测手段）。探测本身失败时按「还在」处理。</summary>
    private static bool DeviceStillPresent(string udid)
    {
        try
        {
            return DeviceEnumerator.ListAll()
                .Any(d => string.Equals(d.Udid, udid, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 构造 Install 命令的 ClientOptions。
    ///
    /// 这三项对应 ideviceinstaller 的做法：
    ///   CFBundleIdentifier —— 让 installd 明确知道装的是哪个应用；
    ///   ApplicationSINF    —— App Store 下载的加密包必须带，否则签名校验过不了；
    ///   iTunesMetadata     —— 同一批 App Store 包的元数据，缺了会装成「未知来源」。
    /// 自签 IPA 通常后两项为空，只发 CFBundleIdentifier 即可。
    /// </summary>
    private static PlistHandle BuildInstallOptions(IPlistApi plist, IpaPackage pkg)
    {
        var sb = new StringBuilder("<plist version=\"1.0\"><dict>");

        if (!string.IsNullOrWhiteSpace(pkg.BundleId))
        {
            sb.Append("<key>CFBundleIdentifier</key><string>")
              .Append(System.Security.SecurityElement.Escape(pkg.BundleId))
              .Append("</string>");
        }
        if (pkg.Sinf is { Length: > 0 } sinf)
        {
            sb.Append("<key>ApplicationSINF</key><data>")
              .Append(Convert.ToBase64String(sinf))
              .Append("</data>");
        }
        if (pkg.ITunesMetadata is { Length: > 0 } meta)
        {
            sb.Append("<key>iTunesMetadata</key><data>")
              .Append(Convert.ToBase64String(meta))
              .Append("</data>");
        }

        sb.Append("</dict></plist>");
        var xml = sb.ToString();

        plist.plist_from_xml(xml, (uint)Encoding.UTF8.GetByteCount(xml), out PlistHandle options);

        // 解析失败就退回空 dict：行为等同旧版（能装的自签包照样能装），绝不因为空句柄崩掉
        return options ?? plist.plist_new_dict();
    }

    /// <summary>把安装状态 plist（原生指针）转成托管字典。</summary>
    private static Dictionary<string, object?>? StatusToDict(IntPtr status)
    {
        if (status == IntPtr.Zero) return null;
        try
        {
            uint length = 0;
            plist_to_xml(status, out IntPtr xml, ref length);
            if (xml == IntPtr.Zero) return null;
            try
            {
                string text = length > 0
                    ? (Marshal.PtrToStringUTF8(xml, (int)length) ?? "")
                    : (Marshal.PtrToStringUTF8(xml) ?? "");
                return PlistXml.ParseDict(text);
            }
            finally
            {
                try { plist_to_xml_free(xml); } catch { }
            }
        }
        catch (Exception ex)
        {
            App.Log("解析安装状态失败（忽略）: " + ex.Message);
            return null;
        }
    }

    /// <summary>从状态字典里抠错误：Error 可能是字符串，也可能是 {Code, Desc} 字典。</summary>
    private static string? ExtractError(Dictionary<string, object?> dict)
    {
        var desc = dict.S("ErrorDescription") ?? dict.S("ErrorReason");
        if (!string.IsNullOrWhiteSpace(desc)) return desc;

        if (!dict.TryGetValue("Error", out var err) || err == null) return null;
        if (err is string s) return string.IsNullOrWhiteSpace(s) ? null : s;
        if (err is Dictionary<string, object?> d)
        {
            var inner = d.S("Desc") ?? d.S("Description") ?? d.S("LocalizedDescription");
            var code = d.S("Code") ?? d.L("Code")?.ToString();
            if (!string.IsNullOrWhiteSpace(inner)) return inner;
            if (!string.IsNullOrWhiteSpace(code)) return "Error " + code;
            return "安装失败（设备未给出具体原因）";
        }
        return null;
    }

    /// <summary>把设备返回的原始错误翻成用户能看懂的一句话。</summary>
    private static string DescribeError(string? raw, InstallationProxyError rc)
    {
        // ① 先按 install_proxy 的错误码翻（这一层最准，且有中文语境）
        switch (rc)
        {
            case InstallationProxyError.ApplicationVerificationFailed:
                return "IPA 未签名或签名已失效，iOS 拒绝安装";
            case InstallationProxyError.DeviceOsVersionTooLow:
                return "iOS 版本过低，无法安装此应用";
            case InstallationProxyError.DeviceFamilyNotSupported:
                return "不适用于此设备（应用不支持当前设备类型）";
            case InstallationProxyError.IncorrectArchitecture:
                return "IPA 架构不匹配（缺少 arm64，iOS 11 起不再支持 32 位应用）";
            case InstallationProxyError.ApplicationAlreadyInstalled:
                return "设备上已安装该应用（版本相同），无需重复安装";
            case InstallationProxyError.InstallProhibited:
                return "设备已禁止安装应用（请检查屏幕使用时间 / 描述文件限制）";
            case InstallationProxyError.NotEntitled:
                return "签名权限不足，无法安装该应用";
            case InstallationProxyError.ApiInternalError:
                return "设备内部错误（APIInternalError），可重启设备后重试";
            case InstallationProxyError.ConnFailed:
                return "与 install_proxy 服务的连接已断开，请重新插拔数据线";
            case InstallationProxyError.ReceiveTimeout:
                return "设备响应超时（安装包较大时耗时较长，可重试一次）";
            case InstallationProxyError.PackageExtractionFailed:
            case InstallationProxyError.PackageInspectionFailed:
                return "IPA 解析失败（包结构异常，可能是损坏或非标准打包）";
            case InstallationProxyError.StageCreationFailed:
                return "设备端创建暂存目录失败（常见于存储空间不足）";
            case InstallationProxyError.InvalidArg:
                return "安装失败：参数无效";
        }

        // ② 再按设备返回的原始文案翻（不同 iOS 版本的错误字符串不完全一致）
        string text = (raw ?? "").Trim();
        if (text.Length > 0)
        {
            if (text.Contains("space", StringComparison.OrdinalIgnoreCase)
                || text.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no space left", StringComparison.OrdinalIgnoreCase))
                return "设备存储空间不足";
            if (text.Contains("MismatchedApplicationIdentifierEntitlement", StringComparison.OrdinalIgnoreCase))
                return "签名里的 App ID 与安装包不匹配";
            if (text.Contains("verification", StringComparison.OrdinalIgnoreCase)
                || text.Contains("signature", StringComparison.OrdinalIgnoreCase)
                || text.Contains("profile", StringComparison.OrdinalIgnoreCase))
                return "IPA 未签名或签名无效：" + text;
            if (text.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
                || text.Contains("FairPlay", StringComparison.OrdinalIgnoreCase))
                return "安装包被加密（FairPlay），需要先解密才能安装";
            return "安装失败：" + text;
        }

        return "安装失败（设备未给出具体原因）";
    }

    /// <summary>路径含非 ASCII 字符时拷到临时目录，返回实际交给原生的路径。</summary>
    private static string StagePackage(string path)
    {
        // ASCII 路径直接用，省掉一次大文件拷贝
        if (path.All(c => c <= 0x7F)) return path;

        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "iMag", "install");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".ipa");
            File.Copy(path, target, true);
            DiagTracer.Trace("安装", $"路径含非 ASCII 字符，已暂存到 {target}");
            return target;
        }
        catch (Exception ex)
        {
            // 拷贝失败就直接用原路径试一次：总比直接报「暂存失败」更有机会装上
            App.Log("暂存安装包失败（改为直接使用原路径）: " + ex.Message);
            return path;
        }
    }
}
