using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.MobileImageMounter;
using iMobileDevice.Plist;

namespace iMag.Services.DeviceSupport;

/// <summary>挂载开发者镜像的结果。界面据此决定下一步说什么，别再用一个 -256 打发用户。</summary>
public enum DevImageOutcome
{
    /// <summary>挂上了。</summary>
    Mounted = 0,
    /// <summary>本机根本没有可用的镜像文件，要用户自己放。</summary>
    NoImage,
    /// <summary>有镜像，但版本和设备系统对不上（上传完会被设备拒绝）。</summary>
    Mismatch,
    /// <summary>版本是对的，挂载过程失败：服务没起来、文件损坏、签名不对等。</summary>
    Failed,
}

/// <summary>一次挂载尝试的完整结果。</summary>
public readonly struct DevImageResult
{
    public DevImageOutcome Outcome { get; init; }
    public string Detail { get; init; }          // 给日志看的原文
    public string? DeviceVersion { get; init; }  // 设备系统版本，如 8.3
    public string? ImageVersion { get; init; }   // 镜像文件路径里带的版本，如 14.7.1
    public string? ImageName { get; init; }      // 镜像文件名
    /// <summary>这次是直接吃了本次运行的挂载缓存，没有真的重新挂。</summary>
    public bool FromCache { get; init; }

    public bool Ok => Outcome == DevImageOutcome.Mounted;

    public static DevImageResult Of(DevImageOutcome outcome, string detail = "",
                                    string? deviceVersion = null, string? imageVersion = null,
                                    string? imageName = null, bool fromCache = false)
        => new()
        {
            Outcome = outcome,
            Detail = detail,
            DeviceVersion = deviceVersion,
            ImageVersion = imageVersion,
            ImageName = imageName,
            FromCache = fromCache,
        };
}

/// <summary>
/// 开发者镜像（DeveloperDiskImage）的查找与挂载。
///
/// 设备的截图服务（com.apple.mobile.screenshotr）在 iOS 9 之前是开发者服务：
/// 设备上没有挂载开发者镜像时 lockdownd 直接拒绝启动，报 InvalidService。
/// libimobiledevice 的 service_client_factory_start_service 把这种情况吞成 -256
/// （它只在构造函数返回时才回写错误码），所以界面上只会看到一个没有意义的 -256。
///
/// 镜像与系统版本一一对应：给 iPad 的 iOS 8.3 塞一个 14.7.1 的镜像，上传会成功、
/// 挂载会被设备拒绝，返回 plist 里是 ImageMountFailed。所以在挑选文件时必须先按
/// 设备版本筛一遍，否则每次都要白传几十 MB 再看一个看不懂的失败。
///
/// 镜像文件不随应用分发（Apple 版权，且签名与具体系统版本一一对应）：
/// 用户把 DeveloperDiskImage.dmg 与它的 .signature 放进本目录或自己指定的目录即可。
/// 装过 Xcode 的机器上 DeviceSupport 目录就是标准布局（8.3 (12F69)/DeveloperDiskImage.dmg）。
/// </summary>
public static class DeveloperImage
{
    private const string SettingKey = "DevImageFolder";
    private const string ImageType = "Developer";

    /// <summary>
    /// 上传后设备上的暂存路径。MountImage 的 ImagePath 要的是设备上的路径，
    /// 不是本机的 dmg 路径（libimobiledevice 自己的 ideviceimagemounter 也是这么传的）。
    /// </summary>
    private const string DeviceImagePath = "/private/var/mobile/Media/PublicStaging/staging.dimage";

    /// <summary>
    /// 本次运行里挂过镜像的设备（键是 UDID，值是挂载时间）。镜像挂载一直有效到设备重启，
    /// 但重启我们无从得知，所以给个有效期：过期后再挂一次；有效期内不会反复上传几十 MB。
    /// </summary>
    private static readonly Dictionary<string, DateTime> MountedUdids = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MountedTtl = TimeSpan.FromMinutes(30);
    private static readonly object MountedLock = new();

    /// <summary>自动准备过的「设备 + 版本 + 构建」，值是尝试次数。失败可以再试一次，之后就别再耗流量了。</summary>
    private static readonly Dictionary<string, int> AutoTried = new(StringComparer.OrdinalIgnoreCase);
    private const int AutoTryLimit = 2;

    /// <summary>设备身份缓存：iOS 版本、机型与构建号在一次会话里不会变，别每次都去问设备的 lockdown。</summary>
    private static readonly Dictionary<string, (string? Version, string? Type, string? Build, DateTime At)> IdentityCache
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan IdentityTtl = TimeSpan.FromMinutes(5);
    private static readonly object IdentityLock = new();

    /// <summary>默认放镜像的位置。</summary>
    public static string Folder
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "iMag", "DeveloperImages");

    /// <summary>
    /// 用户手动选过的目录（没用过就是空）。
    /// 存成一个文本文件而不是 MSIX 的 LocalSettings：这套代码主程序和独立的投屏程序都在用，
    /// 后者是裸 exe，没有 ApplicationData 可用。
    /// </summary>
    public static string? SavedFolder
    {
        get
        {
            try
            {
                string file = SettingFile;
                if (!File.Exists(file)) return null;
                string text = File.ReadAllText(file).Trim();
                return text.Length > 0 ? text : null;
            }
            catch { return null; }
        }
    }

    public static void SaveFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingFile)!);
            File.WriteAllText(SettingFile, path ?? "");
        }
        catch (Exception ex) { SupportLog.Write("实时屏幕：保存镜像目录失败（忽略）: " + ex.Message); }
    }

    private static string SettingFile
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "iMag", "developer-image-folder.txt");

    /// <summary>把默认目录建出来，方便用户往里面放文件。</summary>
    public static string EnsureFolder()
    {
        try { Directory.CreateDirectory(Folder); }
        catch (Exception ex) { SupportLog.Write("实时屏幕：创建镜像目录失败（忽略）: " + ex.Message); }
        return Folder;
    }

    /// <summary>在资源管理器里打开镜像目录，用户不用自己去找路径。</summary>
    public static void OpenFolder()
    {
        EnsureFolder();
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + Folder + "\"") { UseShellExecute = true });
        }
        catch (Exception ex) { SupportLog.Write("实时屏幕：打开镜像目录失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 读设备系统版本、机型与构建号。没握手也能读到（这三个键属于基础信息），锁屏也不影响。
    /// 读不到就返回空，调用方按「版本未知」处理，不会因此卡住。
    ///
    /// 构建号（BuildVersion，形如 17C54）不能省：iOS 13.3 有 17C50 与 17C54 两个构建，
    /// 后者随 iPhone 11 系列补发，两者的开发者镜像不是同一个文件，签名也只认自己的构建。
    /// </summary>
    public static (string? Version, string? Type, string? Build) DeviceIdentity(string udid, bool fresh = false)
    {
        if (!fresh)
        {
            lock (IdentityLock)
            {
                if (IdentityCache.TryGetValue(udid, out var hit) && DateTime.UtcNow - hit.At < IdentityTtl)
                    return (hit.Version, hit.Type, hit.Build);
            }
        }

        string? version = null;
        string? type = null;
        string? build = null;
        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                var device = DeviceEnumerator.Open(udid);
                try
                {
                    var ld = LibiMobileDevice.Instance.Lockdown;
                    // 不握手：未点「信任此电脑」时握手会挂起等弹窗，而这三个键不握手也能读
                    if (ld.lockdownd_client_new(device, out LockdownClientHandle client, "iMag") == LockdownError.Success)
                    {
                        using (client)
                        {
                            version = ReadString(client, "ProductVersion");
                            type = ReadString(client, "ProductType") ?? ReadString(client, "HardwareModel");
                            build = ReadString(client, "BuildVersion");
                        }
                    }
                }
                finally { device?.Dispose(); }
            }
        }
        catch (Exception ex)
        {
            SupportLog.Write("实时屏幕：读取设备系统版本失败（忽略）: " + ex.Message);
        }

        lock (IdentityLock) IdentityCache[udid] = (version, type, build, DateTime.UtcNow);
        return (version, type, build);
    }

    private static string? ReadString(LockdownClientHandle client, string key)
    {
        try
        {
            var ld = LibiMobileDevice.Instance.Lockdown;
            if (ld.lockdownd_get_value(client, null, key, out PlistHandle value) != LockdownError.Success
                || value == null)
                return null;
            using (value)
            {
                uint len = 0;
                LibiMobileDevice.Instance.Plist.plist_to_xml(value, out string xml, ref len);
                return PlistXml.ParseString(xml);
            }
        }
        catch { return null; }
    }

    /// <summary>
    /// 确保设备上已挂载开发者镜像。force 为 true 时忽略本次运行的挂载缓存
    /// （设备重启后镜像会掉，而会话还活着时会一直报服务不存在，这时需要重挂一次）。
    ///
    /// deviceVersion / deviceBuild 由调用方给出时不再去问设备的 lockdown，
    /// 设备刚连上时外面已经读过一遍，没必要再开一个会话。
    /// </summary>
    public static DevImageResult EnsureMounted(string udid, bool force = false,
                                               string? deviceVersion = null, string? deviceBuild = null)
    {
        string? version = deviceVersion;
        string? build = deviceBuild;
        if (version == null)
        {
            var identity = DeviceIdentity(udid);
            version = identity.Version;
            build ??= identity.Build;
        }

        var device = ResolveVersion(version, build);

        if (!force && IsMountedRecently(udid))
        {
            return DevImageResult.Of(DevImageOutcome.Mounted, "本次运行已挂载过开发者镜像",
                                     device?.Display, fromCache: true);
        }

        var candidate = FindImage(device);
        if (candidate == null)
        {
            return DevImageResult.Of(DevImageOutcome.NoImage,
                "本机没有找到开发者镜像文件（查找 " + DescribeRoots() + "）", device?.Display);
        }

        // 路径里能看出是别的系统版本的镜像：传上去也只会换来 ImageMountFailed，
        // 不如直接把版本差异说清楚，省掉几十 MB 的无用上传。
        if (candidate.Score < 0)
        {
            return DevImageResult.Of(DevImageOutcome.Mismatch,
                $"镜像版本 {candidate.Version?.Display} 与设备 {device?.Display} 不符（{Path.GetFileName(candidate.Dmg)}）",
                device?.Display, candidate.Version?.Display, Path.GetFileName(candidate.Dmg));
        }

        var result = Upload(udid, candidate, device);
        if (result.Outcome == DevImageOutcome.Mounted)
            lock (MountedLock) MountedUdids[udid] = DateTime.UtcNow;
        return result;
    }

    private static bool IsMountedRecently(string udid)
    {
        lock (MountedLock)
            return MountedUdids.TryGetValue(udid, out var at) && DateTime.UtcNow - at < MountedTtl;
    }

    /// <summary>
    /// 设备连上后自动准备开发者镜像：本地有就直接挂，没有就从服务器取一份再挂。
    ///
    /// 放在连接阶段做，是因为开发者镜像不只投屏要用 —— 安装应用、取性能数据、截图
    /// 走的都是开发者服务。每次都要等「第一次用到才现挂」，每个功能都得多等几十秒。
    /// 整个过程在后台线程静默进行：失败只写日志，不弹窗，也不影响设备信息的展示。
    ///
    /// 同一台设备的同一个构建最多试两次，失败就不再耗流量；设备重启后镜像会掉，
    /// 但那时程序多半也重启了，缓存跟着清空。
    /// </summary>
    public static void AutoPrepare(string udid, string? deviceVersion, string? deviceBuild)
    {
        if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(deviceVersion)) return;

        // iOS 17 起开发者镜像是按设备个性化签名的 dmg + trustcache，
        // 服务器上那套老的 DeveloperDiskImage.dmg 用不上，别白传几十 MB。
        var parts = ParseImageVersion(deviceVersion);
        if (parts == null || parts.Major >= 17) return;

        string key = udid + "|" + deviceVersion!.Trim() + "|" + (deviceBuild ?? "").Trim();
        lock (MountedLock)
        {
            AutoTried.TryGetValue(key, out int tried);
            if (tried >= AutoTryLimit) return;
            AutoTried[key] = tried + 1;
        }

        Task.Run(async () =>
        {
            try
            {
                // 让连接与信息读取先走完：这两步都在抢 NativeGate 那把锁，
                // 一插上就同时上来只会让设备页多等几秒。
                await Task.Delay(2500).ConfigureAwait(false);

                if (IsMountedRecently(udid)) return;

                var device = ResolveVersion(deviceVersion, deviceBuild);
                var local = FindImage(device);
                if (local == null || local.Score < 1)
                {
                    var (ok, message) = await FetchFromServerAsync(deviceVersion, deviceBuild).ConfigureAwait(false);
                    SupportLog.Write("实时屏幕：连接时准备镜像，" + message);
                    if (!ok) return;
                }

                var result = EnsureMounted(udid, deviceVersion: deviceVersion, deviceBuild: deviceBuild);
                SupportLog.Write($"实时屏幕：连接时自动挂载镜像，{result.Outcome}，{result.Detail}");
            }
            catch (Exception ex)
            {
                SupportLog.Write("实时屏幕：连接时自动准备镜像失败（忽略）: " + ex.Message);
            }
        });
    }

    /// <summary>上传 + 挂载。会阻塞，调用方要保证不在 UI 线程上直接跑。</summary>
    private static DevImageResult Upload(string udid, ImageCandidate pair, ImageVersion? deviceVersion)
    {
        string imageName = Path.GetFileName(pair.Dmg);
        string? deviceText = deviceVersion?.Display;
        string? imageText = pair.Version?.Display;

        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            iDeviceHandle? device = null;
            MobileImageMounterClientHandle? client = null;
            FileStream? fs = null;
            try
            {
                device = DeviceEnumerator.Open(udid);
                var api = LibiMobileDevice.Instance.MobileImageMounter;

                var err = api.mobile_image_mounter_start_service(device, out client, "iMag");
                if (err != MobileImageMounterError.Success || client == null)
                {
                    return DevImageResult.Of(DevImageOutcome.Failed,
                        $"镜像服务返回 {(int)err}", deviceText, imageText, imageName);
                }

                fs = File.OpenRead(pair.Dmg);
                long total = fs.Length;
                if (total <= 0 || total > uint.MaxValue)
                {
                    return DevImageResult.Of(DevImageOutcome.Failed,
                        $"镜像文件大小异常（{total} 字节）", deviceText, imageText, imageName);
                }

                var signature = File.ReadAllBytes(pair.Signature);
                if (signature.Length == 0 || signature.Length > ushort.MaxValue)
                {
                    return DevImageResult.Of(DevImageOutcome.Failed,
                        $"签名文件大小异常（{signature.Length} 字节）", deviceText, imageText, imageName);
                }

                // 上传回调由原生侧调用：每块 64 KB，要求把 buffer 填满 length 个字节并返回实际写入量。
                // 这里直接在回调里从文件读，避免把上百 MB 的镜像整体塞进内存。
                // 返回 0 会让原生侧的死循环卡住（它只在 r < 0 时退出），读到文件尾必须给 -1。
                var source = fs;
                byte[]? chunk = null;
                MobileImageMounterUploadCallBack upload = (buffer, length, _) =>
                {
                    try
                    {
                        int want = (int)length;
                        if (chunk == null || chunk.Length < want) chunk = new byte[want];
                        int got = 0;
                        while (got < want)
                        {
                            int n = source.Read(chunk, got, want - got);
                            if (n <= 0) break;
                            got += n;
                        }
                        if (got <= 0) return -1;
                        Marshal.Copy(chunk, 0, buffer, got);
                        return got;
                    }
                    catch (Exception ex)
                    {
                        SupportLog.Write("实时屏幕：上传镜像读文件失败 " + ex.Message);
                        return -1;
                    }
                };

                var up = api.mobile_image_mounter_upload_image(
                    client, ImageType, (uint)total, signature, (ushort)signature.Length, upload, IntPtr.Zero);
                GC.KeepAlive(upload);
                if (up != MobileImageMounterError.Success)
                {
                    return DevImageResult.Of(DevImageOutcome.Failed,
                        $"上传镜像返回 {(int)up}（{imageName}）", deviceText, imageText, imageName);
                }

                var mounted = api.mobile_image_mounter_mount_image(
                    client, DeviceImagePath, signature, (ushort)signature.Length, ImageType, out var plist);

                string resultXml = PlistText(plist);
                try { plist?.Dispose(); } catch { }

                if (mounted != MobileImageMounterError.Success)
                {
                    return DevImageResult.Of(DevImageOutcome.Failed,
                        $"挂载镜像返回 {(int)mounted}（{imageName}）{Brief(resultXml)}", deviceText, imageText, imageName);
                }

                // 这个接口即使设备拒绝挂载也可能返回成功，真正的结果在返回的 plist 里：
                // 成功一定是 Status=Complete，失败会带 Error 键（版本不符就是 ImageMountFailed）。
                bool failed = resultXml.IndexOf("<key>Error</key>", StringComparison.Ordinal) >= 0;
                bool complete = resultXml.IndexOf("Complete", StringComparison.Ordinal) >= 0;
                if (failed || !complete)
                {
                    // 版本能对上却还是被拒：签名损坏 / 镜像被替换 / 设备状态异常，都归到 Failed
                    bool mismatch = resultXml.IndexOf("ImageMountFailed", StringComparison.Ordinal) >= 0
                                    && ScoreOf(pair.Version, deviceVersion) < 3;
                    return DevImageResult.Of(
                        mismatch ? DevImageOutcome.Mismatch : DevImageOutcome.Failed,
                        $"设备拒绝了镜像（{imageName}）{Brief(resultXml)}", deviceText, imageText, imageName);
                }

                SupportLog.Write("实时屏幕：开发者镜像已挂载 → " + pair.Dmg);
                SupportLog.Trace("投屏", "开发者镜像已挂载：" + pair.Dmg);
                return DevImageResult.Of(DevImageOutcome.Mounted,
                    "已挂载 " + imageName, deviceText, imageText, imageName);
            }
            catch (Exception ex)
            {
                return DevImageResult.Of(DevImageOutcome.Failed,
                    ex.GetType().Name + ": " + ex.Message, deviceText, imageText, imageName);
            }
            finally
            {
                try { fs?.Dispose(); } catch { }
                try { if (client != null) LibiMobileDevice.Instance.MobileImageMounter.mobile_image_mounter_hangup(client); } catch { }
                try { client?.Dispose(); } catch { }
                try { device?.Dispose(); } catch { }
            }
        }
    }

    // ---- 诊断 ----

    private static string PlistText(iMobileDevice.Plist.PlistHandle? plist)
    {
        if (plist == null) return "";
        try
        {
            uint length = 0;
            LibiMobileDevice.Instance.Plist.plist_to_xml(plist, out string xml, ref length);
            return xml ?? "";
        }
        catch { return ""; }
    }

    private static string Brief(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return "（" + (text.Length <= 300 ? text : text.Substring(0, 300) + "…") + "）";
    }

    // ---- 找文件 ----

    private sealed class ImageCandidate
    {
        public ImageCandidate(string dmg, string signature, ImageVersion? version, int score)
        {
            Dmg = dmg;
            Signature = signature;
            Version = version;
            Score = score;
        }

        public string Dmg { get; }
        public string Signature { get; }
        public ImageVersion? Version { get; }
        public int Score { get; }
    }

    /// <summary>
    /// 一个镜像的版本标识：13.3 或 13.3(17C54)。
    ///
    /// 构建号不是装饰：iOS 13.3 有 17C50 与 17C54 两个构建（后者随 iPhone 11 系列补发），
    /// 两者的开发者镜像不是同一个文件，签名也只认自己那个构建。
    /// 这类版本只能靠构建号区分，光看 13.3 会把两份镜像混成一个。
    /// </summary>
    private sealed class ImageVersion
    {
        public ImageVersion(int[] parts, string? build)
        {
            Parts = parts;
            Build = build;

            string text = parts[0] + "." + parts[1];
            if (parts[2] > 0) text += "." + parts[2];
            Display = build == null ? text : text + "(" + build + ")";
        }

        public int[] Parts { get; }
        public string? Build { get; }

        /// <summary>给界面和日志看的写法：13.3 / 13.3(17C54)。</summary>
        public string Display { get; }

        public int Major => Parts[0];
        public int Minor => Parts[1];
    }

    /// <summary>
    /// 路径里像系统版本的片段。紧跟字母的（12F69 这类构建号）不算版本：
    /// 老版本的正则没排除这个，单看 "12F69" 会认成 iOS 12。
    /// </summary>
    private static readonly Regex VersionToken =
        new(@"(?<![\d.])(\d{1,2}(?:\.\d{1,2}){0,2})(?![\d.])(?![A-Za-z])", RegexOptions.Compiled);

    /// <summary>构建号的形态：17C54 / 12F69 / 19A346 / 20B101。</summary>
    private static readonly Regex BuildToken =
        new(@"(?<![0-9A-Za-z])(\d{1,2}[A-Z]\d{1,4}[a-z]?)(?![0-9A-Za-z])", RegexOptions.Compiled);

    private static readonly Regex BuildExact = new(@"^\d{1,2}[A-Z]\d{1,4}[a-z]?$", RegexOptions.Compiled);

    /// <summary>
    /// 从路径片段里认版本："8.3 (12F69)"、"13.3(17C54)"、"iOS8"、"8.3"。
    /// 版本号取片段里第一个像系统版本的数字段，构建号取片段里第一个像构建号的串。
    /// </summary>
    private static ImageVersion? ParseImageVersion(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return null;

        var parts = PrimaryVersionParts(segment!);
        if (parts == null) return null;

        var build = BuildToken.Match(segment!);
        return new ImageVersion(parts, build.Success ? build.Groups[1].Value : null);
    }

    private static int[]? PrimaryVersionParts(string segment)
    {
        foreach (Match m in VersionToken.Matches(segment))
        {
            var parts = ParseVersion(m.Groups[1].Value);
            // 5..30 这个范围是为了滤掉 "iPhone8,1" 里的 8 之外的东西，也挡住 69 这种构建号尾巴
            if (parts != null && parts[0] >= 5 && parts[0] <= 30) return parts;
        }
        return null;
    }

    /// <summary>
    /// 把设备报的 ProductVersion 与 BuildVersion 合成一个版本标识。
    /// version 可能是纯版本号（设备的 ProductVersion），也可能已经带上构建号
    /// （上层把 13.3 与 17C54 拼成 13.3(17C54) 传来），两种都认。
    /// </summary>
    private static ImageVersion? ResolveVersion(string? version, string? build)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;

        var parsed = ParseImageVersion(version);
        if (parsed == null) return null;

        string? normalized = parsed.Build;
        if (!string.IsNullOrWhiteSpace(build))
        {
            string text = build!.Trim();
            if (BuildExact.IsMatch(text)) normalized = text;
        }

        return new ImageVersion(parsed.Parts, normalized);
    }

    private static bool SameParts(int[] a, int[] b)
        => a[0] == b[0] && a[1] == b[1] && a[2] == b[2];

    private static bool SameBuild(string? a, string? b)
        => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
           && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 打分：路径里写着设备版本就是满分；只写了大版本（iOS8）算弱匹配；
    /// 明显是另一代系统（14.7.1 给 8.3 用）直接判负，连传都不传。
    /// 路径里完全没有版本号的镜像（用户随手丢进一个文件夹）仍然会试一次。
    ///
    /// 构建号这一层是硬约束：候选与设备都写了构建号却对不上，说明是另一个构建的镜像，
    /// 传上去只会被设备拒绝，直接判负。候选没写构建号按通用包处理，能试但排在后面。
    /// </summary>
    private static int ScoreOf(ImageVersion? candidate, ImageVersion? device)
    {
        if (candidate == null || device == null) return 0;

        int baseScore;
        if (SameParts(candidate.Parts, device.Parts)) baseScore = 3;
        else if (candidate.Major != device.Major) return -1;      // 另一代系统
        else if (candidate.Minor == device.Minor) baseScore = 2;  // 同一小版本、补丁号不同
        else baseScore = 1;                                       // 同一大版本的其他小版本

        if (!string.IsNullOrEmpty(candidate.Build) && !string.IsNullOrEmpty(device.Build))
            return SameBuild(candidate.Build, device.Build) ? baseScore + 4 : -1;

        return baseScore;
    }

    private static ImageCandidate? FindImage(ImageVersion? device)
    {
        ImageCandidate? best = null;

        foreach (var root in SearchRoots())
        {
            foreach (var dmg in EnumerateImages(root))
            {
                var sig = SignatureFor(dmg);
                if (sig == null) continue;

                string dir = Path.GetDirectoryName(dmg) ?? "";
                // 先看所在目录（Xcode 布局里版本就在目录名上），再看文件名
                var version = ParseImageVersion(Path.GetFileName(dir)) ?? ParseImageVersion(Path.GetFileName(dmg));
                int score = ScoreOf(version, device);

                if (best == null || score > best.Score ||
                    (score == best.Score && dmg.Count(c => c == Path.DirectorySeparatorChar) <
                                             best.Dmg.Count(c => c == Path.DirectorySeparatorChar)))
                {
                    best = new ImageCandidate(dmg, sig, version, score);
                }
            }
        }

        return best;
    }

    private static IEnumerable<string> EnumerateImages(string root)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.dmg", SearchOption.AllDirectories)
                             .Take(64)
                             .OrderByDescending(p => p.IndexOf("DeveloperDiskImage", StringComparison.OrdinalIgnoreCase) >= 0)
                             .ThenBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
                             .ToList();
        }
        catch (Exception ex)
        {
            SupportLog.Write("实时屏幕：扫描开发者镜像失败（忽略）: " + ex.Message);
            return Array.Empty<string>();
        }
        return files;
    }

    private static IEnumerable<string> SearchRoots()
    {
        var saved = SavedFolder;
        if (!string.IsNullOrWhiteSpace(saved) && Directory.Exists(saved)) yield return saved!;
        if (Directory.Exists(Folder)) yield return Folder;
    }

    private static string DescribeRoots()
    {
        var roots = SearchRoots().ToList();
        return roots.Count == 0 ? "默认目录 " + Folder : string.Join("、", roots);
    }

    private static string? SignatureFor(string dmg)
    {
        string dir = Path.GetDirectoryName(dmg) ?? "";
        var candidates = new[]
        {
            dmg + ".signature",                                     // DeveloperDiskImage.dmg.signature
            Path.ChangeExtension(dmg, ".signature"),                // 16.5.signature
            Path.Combine(dir, "DeveloperDiskImage.dmg.signature"),
            Path.Combine(dir, "DeveloperDiskImage.signature"),
        };
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    // ---- 从服务器补镜像 ----
    //
    // 镜像按系统大版本分目录存放，每个小版本一个压缩包：
    //     /dl/devimages/index.json
    //     /dl/devimages/iOS8/8.0.zip   内含 8.0/DeveloperDiskImage.dmg（+ .signature）
    //     /dl/devimages/iOS8/8.3.zip
    //     /dl/devimages/iOS14/14.6.zip
    // index.json 由后台扫描目录自动生成，也能手动纠正版本号：
    //     {"images":[{"version":"8.3","file":"iOS8/8.3.zip","size":12345678}]}
    //
    // 设备版本在服务器上没有时取同一大版本里最近的更低版本（14.7 → 14.6），
    // 向上取没有意义：旧系统的设备挂不上新系统的镜像。

    private const string ImageServer = "http://154.12.39.49:8090/dl/devimages";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>服务器上的一份镜像。</summary>
    private readonly struct RemoteImage
    {
        public RemoteImage(string version, string file, long size)
        {
            Version = version;
            File = file;
            Size = size;
        }

        public string Version { get; }
        public string File { get; }      // 相对 /dl/devimages 的路径，如 iOS8/8.3.zip
        public long Size { get; }        // 服务器给的字节数，0 表示没写
    }

    /// <summary>
    /// 按设备的系统版本从服务器取一份开发者镜像：下载压缩包 → 缓存 → 解压到镜像目录。
    /// 取不到就返回 false，调用方照常提示用户手动指定目录 —— 这条路径只是省事，不是必需品。
    ///
    /// deviceBuild 用来区分同一版本的不同构建（13.3 的 17C50 与 17C54）：
    /// 服务器上有对得上的构建就用它，没有才退到同版本的通用包。
    /// </summary>
    public static async Task<(bool Ok, string Message)> FetchFromServerAsync(string? deviceVersion, string? deviceBuild = null)
    {
        var device = ResolveVersion(deviceVersion, deviceBuild);
        if (device == null)
            return (false, "读不到设备的系统版本");

        string version = device.Display;

        // 本地已经有对得上的镜像（含用户手动指定的目录）就别再下一遍：
        // 一次下载几十 MB，没必要每次开投屏都问服务端。
        // 只有版本对得上（含构建号）才算「本地已有」：拿 14.6 去顶 14.7 只是空传几十 MB，
        // 服务器上有更合适的就下更合适的。
        var local = FindImage(device);
        if (local != null && local.Score >= 3)
        {
            SupportLog.Write($"实时屏幕：本地已有 iOS {version} 可用的开发者镜像（{local.Dmg}）");
            return (true, "本地已有可用的开发者镜像");
        }

        try
        {
            var list = await FetchIndexAsync().ConfigureAwait(false);
            var remote = PickRemoteVersion(list, device);
            if (remote == null)
                return (false, $"服务器上没有 iOS {version} 或更早版本的镜像");

            string dir = Path.Combine(Folder, SafeDirName(remote.Value.Version));
            if (Directory.Exists(dir))
            {
                var ready = FindImageIn(dir);
                if (ready != null) return (true, $"本地已有 iOS {remote.Value.Version} 的开发者镜像");
                // 上次解压了一半：删干净重来，别拿残缺目录去挂载
                try { Directory.Delete(dir, true); } catch { }
            }

            string zip = Path.Combine(Folder, "_cache", SafeDirName(remote.Value.Version) + ".zip");
            bool cached = false;
            try
            {
                var fi = new FileInfo(zip);
                cached = fi.Exists && fi.Length > 0 && (remote.Value.Size <= 0 || fi.Length == remote.Value.Size);
            }
            catch { }

            if (!cached)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
                string url = ImageServer + "/" + JoinUrlPath(remote.Value.File);
                SupportLog.Write($"实时屏幕：开始下载 iOS {remote.Value.Version} 的开发者镜像（{remote.Value.File}）");
                await DownloadAsync(url, zip).ConfigureAwait(false);
            }
            else
            {
                SupportLog.Write($"实时屏幕：复用已缓存的压缩包 {zip}");
            }

            Directory.CreateDirectory(dir);
            ExtractZip(zip, dir);

            var found = FindImageIn(dir);
            if (found == null)
            {
                // 包里没有 dmg + 签名，留着只会在下次误判成「已有」
                try { Directory.Delete(dir, true); } catch { }
                return (false, "下载的压缩包里没有找到 DeveloperDiskImage.dmg 与签名文件");
            }

            SupportLog.Write($"实时屏幕：已从服务器取到 iOS {remote.Value.Version} 的开发者镜像（{found}）");
            return (true, $"已下载 iOS {remote.Value.Version} 的开发者镜像");
        }
        catch (Exception ex)
        {
            SupportLog.Write("实时屏幕：从服务器取镜像失败 " + ex.Message);
            return (false, "下载镜像失败：" + ex.Message);
        }
    }

    /// <summary>取 index.json 并解析成列表。解析用正则：客户端不引用 JSON 库，格式由后台固定输出。</summary>
    private static async Task<List<RemoteImage>> FetchIndexAsync()
    {
        string index;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (var response = await Http.GetAsync(ImageServer + "/index.json", cts.Token).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            index = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        var list = new List<RemoteImage>();
        foreach (Match block in Regex.Matches(index, "\\{[^{}]*\\}"))
        {
            string? ver = JsonString(block.Value, "version");
            string? file = JsonString(block.Value, "file");
            if (string.IsNullOrWhiteSpace(ver) || string.IsNullOrWhiteSpace(file)) continue;

            long size = 0;
            var sm = Regex.Match(block.Value, "\"size\"\\s*:\\s*([0-9]+)");
            if (sm.Success) long.TryParse(sm.Groups[1].Value, out size);

            list.Add(new RemoteImage(ver!.Trim(), file!.Trim(), size));
        }

        // 同一个版本被写了两遍时留第一条，后台手动纠正的值排在前面
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return list.Where(x => seen.Add(x.Version)).ToList();
    }

    private static string? JsonString(string block, string key)
    {
        var m = Regex.Match(block, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// 从服务器列表里挑一个能用的。
    ///
    /// 顺序：同版本同构建 → 同版本通用包 → 同一小版本（补丁号最接近）→ 同大版本里更低的最近版本。
    /// 带构建号的候选只在构建对得上时才选：13.3(17C54) 的镜像挂不到 13.3(17C50) 的设备上，
    /// 选错了就是白传几十 MB 再吃一个 ImageMountFailed。
    /// </summary>
    private static RemoteImage? PickRemoteVersion(List<RemoteImage> list, ImageVersion want)
    {
        if (list.Count == 0) return null;

        var parsed = new List<KeyValuePair<RemoteImage, ImageVersion>>();
        foreach (var item in list)
        {
            var v = ParseImageVersion(item.Version);
            if (v != null) parsed.Add(new KeyValuePair<RemoteImage, ImageVersion>(item, v));
        }

        // 1. 版本完全相同：构建号对得上的优先，其次是没写构建号的通用包
        RemoteImage? generic = null;
        foreach (var pair in parsed)
        {
            if (!SameParts(pair.Value.Parts, want.Parts)) continue;

            if (!string.IsNullOrEmpty(pair.Value.Build))
            {
                if (SameBuild(pair.Value.Build, want.Build)) return pair.Key;
                // 设备的构建号读不到时，任何一个同版本构建都比降版本强，先留着
                if (string.IsNullOrEmpty(want.Build))
                {
                    if (generic == null) generic = pair.Key;
                }
                continue;                     // 同版本但另一个构建：不选，也不当回退
            }
            if (generic == null) generic = pair.Key;
        }
        if (generic != null) return generic;

        // 2. 同一小版本、补丁号不同（设备 8.3.1 用 8.3 的镜像）
        RemoteImage? sameMinor = null;
        int bestPatchDiff = int.MaxValue;
        foreach (var pair in parsed)
        {
            var v = pair.Value;
            if (v.Major != want.Major || v.Minor != want.Minor) continue;
            if (!BuildAllows(v, want)) continue;

            // 补丁号差值最小的优先；差值一样时取不超过设备补丁号的那个
            int diff = Math.Abs(v.Parts[2] - want.Parts[2]);
            bool better = sameMinor == null
                          || diff < bestPatchDiff
                          || (diff == bestPatchDiff && v.Parts[2] <= want.Parts[2]);
            if (better) { sameMinor = pair.Key; bestPatchDiff = diff; }
        }
        if (sameMinor != null) return sameMinor;

        // 3. 同一大版本里更低的最近版本（14.7 → 14.6）
        //    不同小版本的构建号必然不同，这一步只看版本号，别让构建号把回退也堵死。
        RemoteImage? lower = null;
        int lowerMinor = -1, lowerPatch = -1;
        foreach (var pair in parsed)
        {
            var v = pair.Value;
            if (v.Major != want.Major || v.Minor >= want.Minor) continue;
            if (lower == null || v.Minor > lowerMinor || (v.Minor == lowerMinor && v.Parts[2] > lowerPatch))
            {
                lower = pair.Key;
                lowerMinor = v.Minor;
                lowerPatch = v.Parts[2];
            }
        }
        return lower;
    }

    /// <summary>候选带构建号时，必须与设备构建号一致；候选没写构建号、或设备构建号读不到时放行。</summary>
    private static bool BuildAllows(ImageVersion candidate, ImageVersion device)
        => string.IsNullOrEmpty(candidate.Build)
           || string.IsNullOrEmpty(device.Build)
           || SameBuild(candidate.Build, device.Build);

    /// <summary>版本串要当目录名用：清掉 Windows 不接受的那几个字符，别让一个手滑的清单把解压写飞。</summary>
    private static string SafeDirName(string version)
    {
        var chars = version.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] is ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\\' or '/')
                chars[i] = '_';
        string text = new string(chars).Trim().TrimEnd('.');
        return text.Length == 0 ? "image" : text;
    }

    /// <summary>把 "8.3" / "14.7.1" 拆成三段；认不出返回 null（"8" 按 8.0.0 处理）。</summary>
    private static int[]? ParseVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;

        var parts = version!.Trim().Split('.');
        if (parts.Length == 0 || parts.Length > 3) return null;

        var result = new int[3];
        for (int i = 0; i < 3; i++)
        {
            if (i >= parts.Length) { result[i] = 0; continue; }
            if (!int.TryParse(parts[i], out int value) || value < 0) return null;
            result[i] = value;
        }
        return result;
    }

    /// <summary>把相对路径按段编码后拼到地址上（目录名都是 ASCII，只是防手滑输入空格）。</summary>
    private static string JoinUrlPath(string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        return string.Join("/", parts.Select(p => Uri.EscapeDataString(p)));
    }

    /// <summary>解压到目标目录。逐条校验落点，避免压缩包里的 ../ 把文件写到目录外面。</summary>
    private static void ExtractZip(string zip, string dest)
    {
        string root = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using (var archive = ZipFile.OpenRead(zip))
        {
            // 包里如果统一装在一个顶层目录下（8.3/DeveloperDiskImage.dmg），把这一层剥掉：
            // 落盘就是 DeveloperImages\8.3\DeveloperDiskImage.dmg，和用户手动放的结构一致。
            // 有文件直接躺在根上时不剥，免得把不同目录里的同名文件压到一起。
            string? common = null;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;

                string name = entry.FullName.Replace('\\', '/');
                int slash = name.IndexOf('/');
                if (slash <= 0) { common = null; break; }

                string first = name.Substring(0, slash);
                if (common == null) common = first;
                else if (!string.Equals(common, first, StringComparison.OrdinalIgnoreCase)) { common = null; break; }
            }

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目

                string name = entry.FullName.Replace('\\', '/');
                if (common != null && name.Length > common.Length + 1)
                    name = name.Substring(common.Length + 1);

                string target = Path.GetFullPath(Path.Combine(dest, name));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("压缩包里有非法路径：" + entry.FullName);

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }
        }
    }

    /// <summary>在一个目录里找成对的 dmg 与签名文件，找不到返回 null。</summary>
    private static string? FindImageIn(string dir)
    {
        foreach (var dmg in EnumerateImages(dir))
            if (SignatureFor(dmg) != null) return dmg;
        return null;
    }

    private static async Task DownloadAsync(string url, string path)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        string temp = path + ".part";
        using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
        using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            await source.CopyToAsync(target).ConfigureAwait(false);
        }

        // 先写临时文件再改名：下到一半断网不会留下一个看起来正常的半截压缩包
        if (File.Exists(path)) File.Delete(path);
        File.Move(temp, path);
    }
}
