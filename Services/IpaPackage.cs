using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 一个待安装的 IPA：从包里读出来的元数据 + 安装前的静态兼容性判定。
/// 全部字段都允许为空 —— 解析失败时 <see cref="Error"/> 非空，其余字段没有意义。
/// </summary>
public sealed class IpaPackage
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }

    public string? BundleId { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }          // CFBundleShortVersionString（商店里显示的版本）
    public string? BuildVersion { get; set; }     // CFBundleVersion
    public string? MinimumOSVersion { get; set; }
    public string? Executable { get; set; }

    /// <summary>包内存在 _CodeSignature / embedded.mobileprovision / SC_Info —— 视为已签名。</summary>
    public bool IsSigned { get; set; }

    /// <summary>可执行文件里只有 32 位 ARM（没有 arm64）。iOS 11 起无法安装。</summary>
    public bool Is32BitOnly { get; set; }

    public int[] DeviceFamilies { get; set; } = Array.Empty<int>();

    /// <summary>包内最大的图标 PNG（用于弹窗列表展示；可能为 null）。</summary>
    public byte[]? Icon { get; set; }

    /// <summary>
    /// App Store 包里的 SC_Info/&lt;可执行文件&gt;.sinf。
    /// 安装 App Store 下载的（加密）IPA 时，installd 需要它来做签名校验；自签包一般没有。
    /// </summary>
    public byte[]? Sinf { get; set; }

    /// <summary>包根的 iTunesMetadata.plist（原始二进制数据），安装 App Store 包时一并发给设备。</summary>
    public byte[]? ITunesMetadata { get; set; }

    /// <summary>非空 = 解析阶段就失败，直接展示给用户。</summary>
    public string? Error { get; set; }

    public bool IsValid => Error == null;

    /// <summary>弹窗里的一行副标题：「com.xx.yy · 1.2.3 · 42.6 MB」。</summary>
    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(BundleId)) parts.Add(BundleId!);
            if (!string.IsNullOrEmpty(Version)) parts.Add("v" + Version);
            if (FileSize > 0) parts.Add(AppInfo.FormatSize(FileSize));
            return string.Join(" | ", parts);
        }
    }

    public string FamilyText
    {
        get
        {
            if (DeviceFamilies.Length == 0) return "";
            var names = DeviceFamilies.Select(f => f switch
            {
                1 => "iPhone",
                2 => "iPad",
                3 => "Apple TV",
                4 => "Apple Watch",
                _ => "设备" + f
            }).Distinct();
            return string.Join(" / ", names);
        }
    }

    // 弹窗列表里的三行文字：正常显示「bundleId · 版本 · 大小」，解析失败时只显示红色原因。
    // 这些值在加入列表前就定好了，用 x:Bind 默认的一次性绑定即可，不需要 INPC。
    public Microsoft.UI.Xaml.Visibility SubtitleVisibility
        => IsValid ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility ErrorVisibility
        => IsValid ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public string ErrorText => Error ?? "";

    /// <summary>选中后挂在弹窗列表上的图标（BitmapImage 必须在 UI 线程创建，故由调用方填）。</summary>
    public Microsoft.UI.Xaml.Media.ImageSource? IconSource { get; set; }

    public Microsoft.UI.Xaml.Visibility IconVisibility
        => IconSource != null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility FallbackVisibility
        => IconSource != null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
}

/// <summary>
/// IPA 静态分析：解 zip、读 Info.plist（二进制/XML 都支持）、查签名、查 CPU 架构、抠图标。
///
/// 之所以在**安装前**把这些都判一遍：iOS 的安装错误码（ApplicationVerificationFailed /
/// DeviceOSVersionTooLow / APIInternalError …）对普通用户完全不可读，而且一次安装失败往往要等
/// 十几秒才返回。能在本地判掉的（没签名、32 位、最低系统版本、设备类型不匹配）就先判掉，
/// 用户点完立刻就能看到原因。
///
/// 注意：这是纯托管实现（System.IO.Compression + 自写二进制 plist 解析），
/// 不走原生库，也不占 NativeGate 锁 —— 解析一个几百 MB 的 IPA 时不会把设备轮询卡住。
/// </summary>
public static class IpaAnalyzer
{
    private const long MaxInfoPlistBytes = 4 * 1024 * 1024;
    private const long MaxIconBytes = 4 * 1024 * 1024;
    private const long MaxAuxBytes = 8 * 1024 * 1024;   // SINF / iTunesMetadata 上限

    public static IpaPackage Analyze(string path)
    {
        var pkg = new IpaPackage
        {
            FilePath = path,
            FileName = Path.GetFileName(path)
        };

        try
        {
            var info = new FileInfo(path);
            if (info.Exists) pkg.FileSize = info.Length;
        }
        catch { /* 取不到大小不影响后续 */ }

        ZipArchive? zip = null;
        try
        {
            zip = ZipFile.OpenRead(path);
        }
        catch (Exception ex)
        {
            pkg.Error = "IPA 解析失败（不是有效的 .ipa / zip 文件）";
            App.Log($"IPA 解析失败（{pkg.FileName}）：{ex.Message}");
            return pkg;
        }

        using (zip)
        {
            // Payload/<App>.app/Info.plist —— 只认这一层，Frameworks / PlugIns 里的不算
            var infoEntry = zip.Entries.FirstOrDefault(e => IsTopLevelAppFile(e.FullName, "Info.plist"));
            if (infoEntry == null)
            {
                pkg.Error = "IPA 解析失败（缺少 Payload/*.app/Info.plist，不是标准的 iOS 安装包）";
                return pkg;
            }
            if (infoEntry.Length > MaxInfoPlistBytes)
            {
                pkg.Error = "IPA 解析失败（Info.plist 异常大）";
                return pkg;
            }

            byte[] plistBytes;
            try
            {
                using var s = infoEntry.Open();
                using var ms = new MemoryStream((int)infoEntry.Length);
                s.CopyTo(ms);
                plistBytes = ms.ToArray();
            }
            catch (Exception ex)
            {
                pkg.Error = "IPA 解析失败（Info.plist 读取失败）";
                App.Log($"IPA 读取 Info.plist 失败（{pkg.FileName}）：{ex.Message}");
                return pkg;
            }

            var root = ParsePlist(plistBytes);
            if (root == null)
            {
                pkg.Error = "IPA 解析失败（Info.plist 格式无法识别）";
                return pkg;
            }

            pkg.BundleId = root.S("CFBundleIdentifier")?.Trim();
            pkg.Version = root.S("CFBundleShortVersionString")?.Trim();
            pkg.BuildVersion = root.S("CFBundleVersion")?.Trim();
            pkg.MinimumOSVersion = root.S("MinimumOSVersion")?.Trim();
            pkg.Executable = root.S("CFBundleExecutable")?.Trim();

            pkg.Name = FirstNonEmpty(root.S("CFBundleDisplayName"),
                                     root.S("CFBundleName"),
                                     pkg.BundleId?.Split('.').LastOrDefault())
                        ?? pkg.FileName;

            if (string.IsNullOrEmpty(pkg.BundleId))
            {
                pkg.Error = "IPA 解析失败（Info.plist 里没有 CFBundleIdentifier）";
                return pkg;
            }

            // ---- 签名 ----
            // 三种都算已签名：App Store 包（_CodeSignature/CodeResources）、
            // 开发/企业包（embedded.mobileprovision）、FairPlay 加密包（SC_Info/*.sinf）。
            // 三者都没有 = 直接改了包内容又没重签，installd 会以 ApplicationVerificationFailed 拒绝。
            var prefix = AppPrefix(infoEntry.FullName);
            pkg.IsSigned = zip.Entries.Any(e =>
                e.FullName.StartsWith(prefix + "_CodeSignature/", StringComparison.OrdinalIgnoreCase)
                || e.FullName.Equals(prefix + "embedded.mobileprovision", StringComparison.OrdinalIgnoreCase)
                || e.FullName.StartsWith(prefix + "SC_Info/", StringComparison.OrdinalIgnoreCase));

            // ---- 设备类型（UIDeviceFamily：1 = iPhone/iPod，2 = iPad） ----
            if (root.TryGetValue("UIDeviceFamily", out var fam) && fam is List<object?> famList)
            {
                pkg.DeviceFamilies = famList
                    .Select(v => v switch { long l => (int)l, int i => i, _ => 0 })
                    .Where(v => v > 0)
                    .Distinct()
                    .ToArray();
            }

            // ---- CPU 架构：只有 32 位 ARM 的包在 iOS 11+ 上装不了 ----
            if (!string.IsNullOrEmpty(pkg.Executable))
            {
                var exeEntry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.Equals(prefix + pkg.Executable, StringComparison.OrdinalIgnoreCase));
                if (exeEntry != null)
                {
                    try
                    {
                        var head = ReadHead(exeEntry, 8192);
                        if (head != null)
                        {
                            var (arm32, arm64) = ReadArchitectures(head);
                            pkg.Is32BitOnly = arm32 && !arm64;
                        }
                    }
                    catch { /* 架构读不出来就不做这项判定 */ }
                }
            }

            // ---- 包内图标（挑最大的 AppIcon*.png） ----
            try
            {
                ZipArchiveEntry? best = null;
                foreach (var e in zip.Entries)
                {
                    if (!e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var name = e.FullName[prefix.Length..];
                    if (name.Contains('/')) continue;              // 只看 .app 根目录
                    if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!name.StartsWith("AppIcon", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith("Icon", StringComparison.OrdinalIgnoreCase)) continue;
                    if (e.Length <= 0 || e.Length > MaxIconBytes) continue;
                    if (best == null || e.Length > best.Length) best = e;
                }
                if (best != null)
                {
                    using var s = best.Open();
                    using var ms = new MemoryStream((int)best.Length);
                    s.CopyTo(ms);
                    pkg.Icon = ms.ToArray();
                }
            }
            catch { /* 图标只是锦上添花 */ }

            // ---- App Store 包专用的 SINF / iTunesMetadata（没有就是自签包，属正常） ----
            try
            {
                if (!string.IsNullOrEmpty(pkg.Executable))
                {
                    var sinfName = prefix + "SC_Info/" + pkg.Executable + ".sinf";
                    var sinfEntry = zip.Entries.FirstOrDefault(e =>
                        e.FullName.Equals(sinfName, StringComparison.OrdinalIgnoreCase));
                    if (sinfEntry != null && sinfEntry.Length is > 0 and <= MaxAuxBytes)
                        pkg.Sinf = ReadEntry(sinfEntry);
                }

                var metaEntry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.Equals("iTunesMetadata.plist", StringComparison.OrdinalIgnoreCase));
                if (metaEntry != null && metaEntry.Length is > 0 and <= MaxAuxBytes)
                    pkg.ITunesMetadata = ReadEntry(metaEntry);
            }
            catch { /* 辅助信息读不到不影响安装 */ }
        }

        return pkg;
    }

    /// <summary>Payload/xxx.app 的前缀（含结尾斜杠）。</summary>
    private static string AppPrefix(string infoPlistPath)
    {
        int idx = infoPlistPath.LastIndexOf('/');
        return idx > 0 ? infoPlistPath[..(idx + 1)] : "Payload/";
    }

    /// <summary>是否「Payload/xxx.app/文件名」这一层的文件。</summary>
    private static bool IsTopLevelAppFile(string fullName, string fileName)
    {
        var parts = fullName.Split('/');
        return parts.Length == 3
               && parts[0].Equals("Payload", StringComparison.OrdinalIgnoreCase)
               && parts[1].EndsWith(".app", StringComparison.OrdinalIgnoreCase)
               && parts[2].Equals(fileName, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object?>? ParsePlist(byte[] bytes)
    {
        if (BinaryPlist.LooksBinary(bytes))
            return BinaryPlist.Parse(bytes) as Dictionary<string, object?>;

        // XML plist：按 UTF-8 解文本再交给现有的 XML 解析器
        try
        {
            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', '\u0000');
            return PlistXml.ParseRoot(text) as Dictionary<string, object?>;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读一个 zip 条目的全部字节；失败返回 null。</summary>
    private static byte[]? ReadEntry(ZipArchiveEntry entry)
    {
        try
        {
            using var s = entry.Open();
            using var ms = new MemoryStream((int)entry.Length);
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadHead(ZipArchiveEntry entry, int max)
    {
        using var s = entry.Open();
        var buf = new byte[(int)Math.Min(max, Math.Max(64, entry.Length))];
        int read = 0;
        while (read < buf.Length)
        {
            int n = s.Read(buf, read, buf.Length - read);
            if (n <= 0) break;
            read += n;
        }
        if (read <= 0) return null;
        if (read < buf.Length) Array.Resize(ref buf, read);
        return buf;
    }

    /// <summary>
    /// 判断 Mach-O 里包含哪些 CPU 类型。支持瘦包与 fat 包（含 fat_arch_64）。
    /// </summary>
    private static (bool Arm32, bool Arm64) ReadArchitectures(byte[] head)
    {
        if (head.Length < 8) return (false, false);

        uint beMagic = ReadBE32(head, 0);
        const uint FatMagic = 0xCAFEBABE;
        const uint FatMagic64 = 0xCAFEBABF;

        bool arm32 = false, arm64 = false;

        if (beMagic == FatMagic || beMagic == FatMagic64)
        {
            bool is64 = beMagic == FatMagic64;
            int count = (int)ReadBE32(head, 4);
            int stride = is64 ? 32 : 20;
            if (count < 0 || count > 64) return (false, false);
            for (int i = 0; i < count; i++)
            {
                int off = 8 + i * stride;
                if (off + 4 > head.Length) break;
                ClassifyCpu((int)ReadBE32(head, off), ref arm32, ref arm64);
            }
            return (arm32, arm64);
        }

        // 瘦包：按字节序判断
        uint leMagic = ReadLE32(head, 0);
        int cpu;
        if (leMagic is 0xFEEDFACE or 0xFEEDFACF) cpu = (int)ReadLE32(head, 4);
        else if (leMagic is 0xCEFAEDFE or 0xCFFAEDFE) cpu = (int)ReadBE32(head, 4);
        else return (false, false);

        ClassifyCpu(cpu, ref arm32, ref arm64);
        return (arm32, arm64);
    }

    private static void ClassifyCpu(int cpuType, ref bool arm32, ref bool arm64)
    {
        const int CpuArm = 12;
        const int CpuArm64 = 0x0100000C;
        const int CpuArm64_32 = 0x0200000C;

        if (cpuType == CpuArm) arm32 = true;
        else if (cpuType == CpuArm64) arm64 = true;          // 有 arm64 切片就能装
        else if (cpuType == CpuArm64_32) arm64 = true;       // watchOS 的 arm64_32 同样算 64 位
    }

    private static uint ReadBE32(byte[] b, int o)
        => (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);

    private static uint ReadLE32(byte[] b, int o)
        => (uint)((b[o + 3] << 24) | (b[o + 2] << 16) | (b[o + 1] << 8) | b[o]);

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    /// <summary>
    /// 判断这台设备能不能装这个包。返回 null 表示通过，否则返回给用户看的原因。
    /// 设备信息可能为 null（读取失败）：那就只做与设备无关的判定。
    /// </summary>
    public static string? CheckCompatibility(IpaPackage pkg, DeviceDetails? device)
    {
        if (!pkg.IsValid) return pkg.Error;

        if (!pkg.IsSigned)
            return "IPA 未签名，iOS 会拒绝安装（ApplicationVerificationFailed）";

        if (device == null) return null;

        // 设备类型（UIDeviceFamily：1 = iPhone/iPod touch，2 = iPad）
        // 注意 iPad 能装 iPhone 专用应用（系统按兼容模式缩放运行），反过来不行：
        // 所以 iPad 只需排除「连 iPhone 版都没有」的包（tvOS / watchOS 专用）。
        if (pkg.DeviceFamilies.Length > 0)
        {
            bool isPad = device.DeviceClass?.Contains("iPad", StringComparison.OrdinalIgnoreCase) == true;
            bool ok = isPad
                ? pkg.DeviceFamilies.Contains(1) || pkg.DeviceFamilies.Contains(2)
                : pkg.DeviceFamilies.Contains(1);

            if (!ok)
            {
                var supported = pkg.FamilyText;
                return string.IsNullOrEmpty(supported)
                    ? "不适用于此设备"
                    : $"不适用于此设备（应用仅支持 {supported}）";
            }
        }

        var current = ParseVersion(device.ProductVersion);
        var minimum = ParseVersion(pkg.MinimumOSVersion);

        if (current != null && minimum != null && current < minimum)
            return $"iOS 版本过低（应用需要 iOS {pkg.MinimumOSVersion} 或更高，设备为 {device.ProductVersion}）";

        // 只有 32 位 ARM 的包：iOS 11 起系统不再支持 32 位应用
        if (pkg.Is32BitOnly && current != null && current.Major >= 11)
            return $"iOS 版本过高（应用只支持 32 位，iOS {device.ProductVersion} 已不再兼容）";

        return null;
    }

    private static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        // "17.2" / "9.3.5" 都是标准格式；带后缀的（"17.2 (21C62)"）先截断
        int space = t.IndexOf(' ');
        if (space > 0) t = t[..space];
        return Version.TryParse(t, out var v) ? v : null;
    }
}
