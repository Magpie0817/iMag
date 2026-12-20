using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace iMag.Services;

/// <summary>一次 SHSH 请求的结果。</summary>
public sealed class ShshRequestResult
{
    public bool Ok { get; set; }
    public bool Cancelled { get; set; }
    public string Message { get; set; } = "";
    public string Model { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public int CydiaSaved { get; set; }
    public int I4Saved { get; set; }
    public int SkippedByCydia { get; set; }
    public int SkippedIos10Plus { get; set; }
    /// <summary>64 位机型：只保存爱思原始 SHSH，不做本地补全。</summary>
    public bool RawOnly { get; set; }
    /// <summary>64 位机型：因不含 generator 被排除的记录数。</summary>
    public int SkippedNoGenerator { get; set; }
    public int Failures { get; set; }
    public List<string> Files { get; } = new();
}

/// <summary>
/// 按 Cydia 优先、i4tools 兜底的顺序请求 32 位设备的 SHSH，并本地补全；
/// 对 A7~A11 的 64 位设备只获取 i4tools 原始 SHSH（不修补，仅保留含 generator 的记录）；
/// 支持传入当前设备的 ProductType，也支持只给 ECID 时自动从 Cydia / i4tools 识别型号。
/// </summary>
public static class ShshRequestService
{
    private const string CydiaServerVersion = "2.0.0";
    private const string CydiaUserAgent = "savethemblobs/2.1";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    // 爱思助手网页端使用的 3DES 口令。CryptoJS 收到 32 字节口令时只取前 24 字节。
    private const string I4KeyMaterial = "2015aisi1234sj7890smartflashi4pc";
    private const string ManifestsResourceMarker = ".Manifests.";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex IosWithBuildRegex =
        new(@"^\s*(?<version>[^()]+?)\s*\((?<build>[^()]+)\)\s*$", RegexOptions.Compiled);

    public static IReadOnlyList<ShshDeviceProfile> SupportedDevices => ShshDeviceProfiles.All;

    public static IReadOnlyList<ShshModelChoice> ModelChoices => ShshDeviceProfiles.AllModelChoices;

    /// <summary>
    /// 明确说明“为什么不支持”的机型：
    /// iPhone1,1 / iPod1,1 没有 SHSH 验证机制；iPhone1,2 / iPod2,1 无需 SHSH 即可刷机；
    /// 64 位设备最高支持 A11，A12 及以上不开放。
    /// 返回 null 表示不是这些特殊限制，或该型号本身在支持范围内。
    /// </summary>
    public static string? UnsupportedModelReason(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        string value = model.Trim();
        string lower = value.ToLowerInvariant();
        if (lower is "iphone1,1" or "ipod1,1")
            return "该设备没有 SHSH 验证机制，不开放此功能";
        if (lower is "iphone1,2" or "ipod2,1")
            return "该设备不需要 SHSH 即可任意刷机，不开放此功能";

        if (ShshDeviceProfiles.TryGet(value, out _) ||
            ShshDeviceProfiles.IsSupportedArm64(value))
        {
            return null;
        }

        if (!DeviceModelMap.IsLegacy32Bit(value))
        {
            string cpu = DeviceModelMap.Resolve(value).Cpu;
            if (!string.IsNullOrWhiteSpace(cpu) && !string.Equals(cpu, "—", StringComparison.Ordinal))
                return "该设备为 A12 或更新芯片，本功能最高支持 A11，不开放";
        }

        return null;
    }

    public static bool TryParseEcid(string? value, out long ecid)
    {
        ecid = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            ecid = ParseEcid(value);
            return ecid > 0;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return false;
        }
    }

    public static async Task<ShshRequestResult> RequestAsync(
        string? model,
        long ecid,
        string outputDirectory,
        bool useHttp,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        ShshRequestResult result = new() { OutputDirectory = outputDirectory };

        if (ecid <= 0)
        {
            result.Message = "ECID 必须大于 0";
            return result;
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            result.Message = "请选择下载位置";
            return result;
        }

        if (string.Equals(model, "auto", StringComparison.OrdinalIgnoreCase) || model == "-")
        {
            model = null;
        }

        if (!string.IsNullOrWhiteSpace(model) &&
            !ShshDeviceProfiles.TryGet(model, out _) &&
            !ShshDeviceProfiles.IsSupportedArm64(model))
        {
            result.Message = UnsupportedModelReason(model)
                ?? "该型号不在支持范围（32 位仅支持 iPhone2,1~iPhone5,4、iPad1,1~iPad3,6、iPod3,1~iPod5,1；64 位最高支持 A11）";
            return result;
        }

        try
        {
            using HttpClient http = CreateHttpClient();
            int failures = 0;
            void Report(string message) => progress?.Report(message);

            Report($"ECID：{ecid}（0x{ecid:X}）");

            if (!string.IsNullOrWhiteSpace(model) && ShshDeviceProfiles.IsSupportedArm64(model))
            {
                return await RequestArm64Async(
                    http, ecid, model!.Trim(), outputDirectory, useHttp, progress, null, ct);
            }

            Report("正在查询 Cydia SHSH 列表…");

            List<CydiaBlob> cydiaRecords = new();
            try
            {
                cydiaRecords = await GetCydiaBlobListAsync(http, ecid, useHttp, ct);
                Report($"Cydia：{cydiaRecords.Count} 条记录");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures++;
                Report("Cydia 查询失败：" + ex.Message);
            }

            IReadOnlyList<I4Blob>? cachedI4 = null;

            if (string.IsNullOrWhiteSpace(model))
            {
                string[] models = cydiaRecords
                    .Select(record => record.Model)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (models.Length == 1)
                {
                    model = models[0];
                    Report("Cydia 识别到型号：" + model);
                }
                else
                {
                    Report("Cydia 没有唯一型号，正在用 i4tools 识别…");
                    (string? detectedModel, IReadOnlyList<I4Blob>? detectedBlobs) =
                        await DetectModelWithI4Async(http, ecid, useHttp, ct);
                    if (detectedModel is null)
                    {
                        result.Failures = failures;
                        result.Message = "无法识别设备型号，请手动选择支持的型号";
                        return result;
                    }

                    model = detectedModel;
                    cachedI4 = detectedBlobs;
                    Report("i4tools 识别到型号：" + model);
                }
            }

            if (!string.IsNullOrWhiteSpace(model) && ShshDeviceProfiles.IsSupportedArm64(model))
            {
                return await RequestArm64Async(
                    http, ecid, model!.Trim(), outputDirectory, useHttp, progress, cachedI4, ct);
            }

            if (!ShshDeviceProfiles.TryGet(model, out ShshDeviceProfile profile))
            {
                result.Failures = failures;
                result.Message = UnsupportedModelReason(model)
                    ?? "该型号不在支持范围（32 位仅支持 iPhone2,1~iPhone5,4、iPad1,1~iPad3,6、iPod3,1~iPod5,1；64 位最高支持 A11）";
                return result;
            }

            result.Model = profile.Model;
            Report(
                $"设备：{profile.Model}  board={profile.Board}  platform={profile.Platform}  " +
                $"cpid={profile.ChipId}  bdid={profile.BoardId}");
            if (profile.SkipIos10Plus)
            {
                Report("该型号按配置不请求 iOS 10 及以上版本");
            }

            byte[] certificateTail;
            Dictionary<string, ShshFullManifest> manifests;
            try
            {
                certificateTail = LoadCertificateTail(profile);
                manifests = LoadManifests();
            }
            catch (Exception ex)
            {
                result.Failures = failures + 1;
                result.Message = "加载内置资源失败：" + ex.Message;
                return result;
            }

            Report($"资源：证书尾 {certificateTail.Length} 字节，BuildManifest {manifests.Count} 个");

            HashSet<string> cydiaCoveredBuilds = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, ShshFullManifest> cydiaManifestCache =
                new(StringComparer.OrdinalIgnoreCase);

            IReadOnlyList<CydiaBlob> cydiaForModel = cydiaRecords
                .Where(record => string.Equals(record.Model, profile.Model, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            foreach (CydiaBlob record in cydiaForModel)
            {
                ct.ThrowIfCancellationRequested();
                string fileName = BuildFileName(ecid, profile.Model, record.Firmware, record.Build);
                string path = Path.Combine(outputDirectory, "cydia", fileName);

                try
                {
                    string shsh = await FetchCydiaBlobAsync(
                        http,
                        ecid,
                        record,
                        profile,
                        manifests,
                        cydiaManifestCache,
                        useHttp,
                        ct);
                    await SaveTextAsync(path, shsh);
                    result.Files.Add(path);
                    cydiaCoveredBuilds.Add(record.Build);
                    result.CydiaSaved++;
                    Report($"[Cydia] {record.Firmware} ({record.Build}) 已保存");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures++;
                    Report($"[Cydia] {record.Firmware} ({record.Build}) 失败：{ex.Message}");
                }
            }

            try
            {
                IReadOnlyList<I4Blob> i4Blobs =
                    cachedI4 ?? await GetI4BlobListAsync(http, ecid, profile.Model, useHttp, ct);
                Report($"i4tools：备份列表中有 {i4Blobs.Count} 条记录");

                foreach (I4Blob blob in i4Blobs)
                {
                    ct.ThrowIfCancellationRequested();

                    string version = blob.IosOrder;
                    string? originalBuild = blob.Build;
                    string completedVersion = version;
                    string completedBuild = originalBuild ?? "unknown";

                    if (TryCorrectI4Version(
                            profile.Model,
                            version,
                            originalBuild,
                            out string correctedVersion,
                            out string correctedBuild))
                    {
                        completedVersion = correctedVersion;
                        completedBuild = correctedBuild;
                        Report(
                            $"i4tools 纠正标识：{version}({originalBuild}) -> " +
                            $"{completedVersion}({completedBuild})");
                    }

                    int majorVersion = GetMajorVersion(completedVersion);

                    if (profile.SkipIos10Plus && majorVersion >= 10)
                    {
                        result.SkippedIos10Plus++;
                        Report($"跳过 {completedVersion} ({completedBuild})：该型号不请求 iOS 10+");
                        continue;
                    }

                    if (originalBuild is not null && cydiaCoveredBuilds.Contains(completedBuild))
                    {
                        result.SkippedByCydia++;
                        Report($"{completedVersion} ({completedBuild})：Cydia 已有，采用 Cydia");
                        continue;
                    }

                    if (originalBuild is null)
                    {
                        Report($"{completedVersion}：无法从列表中解析 build，跳过");
                        continue;
                    }

                    string fileName = BuildFileName(ecid, profile.Model, completedVersion, completedBuild);
                    string rawPath = Path.Combine(outputDirectory, "i4tools_raw", fileName);
                    string completedPath = Path.Combine(outputDirectory, "i4tools", fileName);

                    try
                    {
                        string rawShsh = await FetchI4BlobAsync(
                            http,
                            ecid,
                            profile.Model,
                            blob.Ios,
                            useHttp,
                            ct);
                        await SaveTextAsync(rawPath, rawShsh);

                        ShshFullManifest? manifest = null;
                        if (majorVersion <= 6)
                        {
                            manifest = await GetFallbackManifestAsync(
                                http,
                                profile,
                                completedBuild,
                                majorVersion,
                                manifests,
                                cydiaManifestCache,
                                useHttp,
                                progress,
                                ct);
                        }

                        string completedShsh = CompleteI4Shsh(
                            rawShsh,
                            majorVersion,
                            manifest,
                            certificateTail);
                        await SaveTextAsync(completedPath, completedShsh);
                        result.Files.Add(rawPath);
                        result.Files.Add(completedPath);
                        result.I4Saved++;

                        Report($"i4tools {completedVersion} ({completedBuild}) 已补全");

                        if (majorVersion <= 6 && manifest is not null)
                        {
                            List<string> presentKeys = GetComponentKeys(completedShsh);
                            string[] missingKeys = manifest.Components.Keys
                                .Except(presentKeys, StringComparer.Ordinal)
                                .OrderBy(key => key, StringComparer.Ordinal)
                                .ToArray();
                            if (missingKeys.Length > 0)
                            {
                                Report("未补缺失字段：" + string.Join(", ", missingKeys));
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        Report($"i4tools {completedVersion} ({completedBuild}) 失败：{ex.Message}");
                    }

                    await Task.Delay(200, ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures++;
                Report("i4tools 查询或下载失败：" + ex.Message);
            }

            result.Failures = failures;
            result.Ok = failures == 0;
            result.Message =
                $"完成：Cydia 保存 {result.CydiaSaved} 个；i4tools 补全 {result.I4Saved} 个；" +
                $"Cydia 已有而跳过 {result.SkippedByCydia} 个；" +
                $"iOS 10+ 跳过 {result.SkippedIos10Plus} 个；失败 {failures} 次";
            Report(result.Message);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            result.Message = "已取消";
            return result;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Failures++;
            result.Message = "请求失败：" + ex.Message;
            DiagTracer.Trace("ShshRequest", ex.ToString());
            return result;
        }
    }

    private static async Task<(string? Model, IReadOnlyList<I4Blob>? Blobs)> DetectModelWithI4Async(
        HttpClient http,
        long ecid,
        bool useHttp,
        CancellationToken ct)
    {
        // 爱思接口在 model 为空时可按 ECID 返回列表。若完全没有记录，
        // 就不必再对几十个型号逐一探测。
        try
        {
            IReadOnlyList<I4Blob> any =
                await GetI4BlobListAsync(http, ecid, string.Empty, useHttp, ct);
            if (any.Count == 0) return (null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 空型号查询失败时继续走型号探测；单个型号的查询错误仍会单独吞掉。
        }

        IEnumerable<string> candidates = ShshDeviceProfiles.All
            .Select(profile => profile.Model)
            .Concat(ShshDeviceProfiles.Arm64ModelChoices.Select(choice => choice.Model));

        foreach (string candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                IReadOnlyList<I4Blob> blobs =
                    await GetI4BlobListAsync(http, ecid, candidate, useHttp, ct);
                if (blobs.Count > 0)
                {
                    return (candidate, blobs);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 单个型号查询失败不算最终结果，继续尝试下一个型号。
            }
        }

        return (null, null);
    }

    /// <summary>
    /// A7~A11 的 64 位设备：只从爱思获取原始 SHSH，不修补、不补全。
    /// 只保留顶层含 generator 的记录（generator 是 futurerestore 需要的随机数）。
    /// </summary>
    private static async Task<ShshRequestResult> RequestArm64Async(
        HttpClient http,
        long ecid,
        string model,
        string outputDirectory,
        bool useHttp,
        IProgress<string>? progress,
        IReadOnlyList<I4Blob>? cachedBlobs,
        CancellationToken ct)
    {
        ShshRequestResult result = new()
        {
            Model = model,
            OutputDirectory = outputDirectory,
            RawOnly = true,
        };
        int failures = 0;
        void Report(string message) => progress?.Report(message);

        try
        {
            Report("64 位设备：只获取爱思原始 SHSH，不修补，仅保留含 generator 的记录");
            IReadOnlyList<I4Blob> blobs =
                cachedBlobs ?? await GetI4BlobListAsync(http, ecid, model, useHttp, ct);
            Report($"i4tools：备份列表中有 {blobs.Count} 条记录");

            foreach (I4Blob blob in blobs)
            {
                ct.ThrowIfCancellationRequested();
                string version = blob.IosOrder;
                string? build = blob.Build;
                if (string.IsNullOrWhiteSpace(build))
                {
                    Report($"{version}：无法解析 build，跳过");
                    continue;
                }

                try
                {
                    string raw = await FetchI4BlobAsync(
                        http, ecid, model, blob.Ios, useHttp, ct);

                    if (!HasGenerator(raw))
                    {
                        result.SkippedNoGenerator++;
                        Report($"{version} ({build})：不含 generator，跳过");
                        continue;
                    }

                    string fileName = BuildFileName(ecid, model, version, build);
                    string path = Path.Combine(outputDirectory, "i4tools", fileName);
                    await SaveTextAsync(path, raw);
                    result.Files.Add(path);
                    result.I4Saved++;
                    Report($"i4tools {version} ({build}) 已保存（原始，含 generator）");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures++;
                    Report($"{version} ({build}) 失败：{ex.Message}");
                }

                await Task.Delay(200, ct);
            }
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            result.Failures = failures;
            result.Message = "已取消";
            return result;
        }
        catch (Exception ex)
        {
            failures++;
            Report("i4tools 查询或下载失败：" + ex.Message);
        }

        result.Failures = failures;
        result.Ok = failures == 0;
        result.Message =
            $"完成：爱思原始 SHSH 保存 {result.I4Saved} 个（仅含 generator）；" +
            $"不含 generator 跳过 {result.SkippedNoGenerator} 个；失败 {failures} 次";
        Report(result.Message);
        return result;
    }

    private static bool HasGenerator(string shsh)
    {
        XElement root = ShshRequestPlist.RootDict(shsh);
        foreach ((string key, XElement value) in ShshRequestPlist.DictEntries(root))
        {
            if (!string.Equals(key, "generator", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return value.Name.LocalName == "string" &&
                   !string.IsNullOrWhiteSpace(value.Value);
        }

        return false;
    }

    private static string SchemeFor(bool useHttp) => useHttp ? "http" : "https";

    private static string CydiaBaseUrl(bool useHttp) => $"{SchemeFor(useHttp)}://cydia.saurik.com";

    private static string I4ListUrl(bool useHttp) =>
        $"{SchemeFor(useHttp)}://i4tool2.i4.cn/requestBackupSHSHList.xhtml";

    private static string I4DownloadUrl(bool useHttp) =>
        $"{SchemeFor(useHttp)}://i4tool2.i4.cn/downloadConvertSHSH.xhtml";

    private static HttpClient CreateHttpClient()
    {
        SocketsHttpHandler handler = new()
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(120),
        };
    }

    private static long ParseEcid(string value)
    {
        value = value.Trim();
        bool isHex = false;
        string digits = value;

        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            isHex = true;
            digits = value[2..];
        }
        else if (value.StartsWith('#'))
        {
            isHex = true;
            digits = value[1..];
        }
        else if (value.Any(character => Uri.IsHexDigit(character) && !char.IsDigit(character)))
        {
            // 兼容不带 0x 的十六进制写法（必须包含 A-F）。
            isHex = true;
        }

        if (digits.Length == 0)
        {
            throw new FormatException("ECID 为空");
        }

        long ecid = isHex
            ? Convert.ToInt64(digits, 16)
            : long.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

        if (ecid < 0)
        {
            throw new FormatException("ECID 不能为负数");
        }

        return ecid;
    }

    private static string BuildFileName(long ecid, string model, string firmware, string build)
    {
        string name = $"{ecid}_{model}_{firmware}-{build}.shsh";
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        return name;
    }

    private static async Task SaveTextAsync(string path, string content)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(path, content, Utf8NoBom);
    }

    private static int GetMajorVersion(string version)
    {
        int end = 0;
        while (end < version.Length && char.IsDigit(version[end]))
        {
            end++;
        }

        return end > 0 &&
               int.TryParse(version[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            ? major
            : 0;
    }

    private static bool TryCorrectI4Version(
        string model,
        string version,
        string? build,
        out string correctedVersion,
        out string correctedBuild)
    {
        correctedVersion = version;
        correctedBuild = build ?? "unknown";

        // 只有 iPhone 3GS (iPhone2,1) 的 4.2.1 是 8C148a；iPhone 4 (iPhone3,1/3,2/3,3)、
        // iPad 1,1、iPod 3,1、iPod 4,1 的 4.2.1 仍然是 8C148。
        // i4tools 把 iPhone2,1 的 4.2.1 标成 8C148，但实际数据是 8C148a。
        if (string.Equals(model, "iPhone2,1", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(version, "4.2.1", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(build, "8C148", StringComparison.OrdinalIgnoreCase))
        {
            correctedVersion = "4.2.1r1";
            correctedBuild = "8C148a";
            return true;
        }

        return false;
    }

    // ---------------------------------------------------------- iFaith 资源

    private sealed record ShshComponentManifest(byte[] PartialDigest, string? Path);

    private sealed class ShshFullManifest
    {
        public ShshFullManifest(string build, string xml, Dictionary<string, ShshComponentManifest> components)
        {
            Build = build;
            Xml = xml;
            Components = components;
        }

        public string Build { get; }

        public string Xml { get; }

        public IReadOnlyDictionary<string, ShshComponentManifest> Components { get; }

        public string ForEcid(long ecid)
        {
            return Xml
                .Replace(
                    "<integer>$ECID$</integer>",
                    $"<integer>{ecid}</integer>",
                    StringComparison.Ordinal)
                .Replace(
                    "<string>$ecid</string>",
                    $"<integer>{ecid}</integer>",
                    StringComparison.Ordinal)
                .Replace(
                    "<string>$ECID$</string>",
                    $"<integer>{ecid}</integer>",
                    StringComparison.Ordinal);
        }
    }

    private static byte[] LoadCertificateTail(ShshDeviceProfile profile)
    {
        byte[] tail = LoadEmbeddedBytes(profile.CertificateTailResource);
        if (tail.Length < 1024 ||
            tail[0] != (byte)'T' ||
            tail[1] != (byte)'R' ||
            tail[2] != (byte)'E' ||
            tail[3] != (byte)'C')
        {
            throw new InvalidDataException("证书尾资源格式错误：" + profile.CertificateTailResource);
        }

        return tail;
    }

    private static byte[] LoadEmbeddedBytes(string fileNameSuffix)
    {
        Assembly assembly = typeof(ShshRequestService).Assembly;
        string resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(fileNameSuffix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("找不到嵌入资源：" + fileNameSuffix);

        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("无法打开嵌入资源：" + resourceName);
        using MemoryStream memory = new();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static Dictionary<string, ShshFullManifest> LoadManifests()
    {
        Assembly assembly = typeof(ShshRequestService).Assembly;
        Dictionary<string, ShshFullManifest> manifests = new(StringComparer.OrdinalIgnoreCase);

        foreach (string resourceName in assembly.GetManifestResourceNames()
                     .Where(name => name.Contains(ManifestsResourceMarker, StringComparison.Ordinal) &&
                                    name.EndsWith(".plist", StringComparison.Ordinal)))
        {
            using Stream stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException("无法打开 manifest 资源：" + resourceName);
            using StreamReader reader = new(stream, Encoding.UTF8);
            string xml = reader.ReadToEnd();

            int marker = resourceName.IndexOf(ManifestsResourceMarker, StringComparison.Ordinal);
            string relative = resourceName[(marker + ManifestsResourceMarker.Length)..^".plist".Length];
            int boardSeparator = relative.IndexOf('.');
            if (boardSeparator <= 0)
            {
                continue;
            }

            string board = relative[..boardSeparator];
            string fileName = relative[(boardSeparator + 1)..];
            int underscore = fileName.LastIndexOf('_');
            if (underscore < 0)
            {
                continue;
            }

            string build = fileName[(underscore + 1)..];
            manifests[ManifestKey(board, build)] =
                new ShshFullManifest(build, xml, ParseManifestComponents(xml));
        }

        if (manifests.Count == 0)
        {
            throw new InvalidOperationException("没有找到任何内嵌的 BuildManifest");
        }

        return manifests;
    }

    private static Dictionary<string, ShshComponentManifest> ParseManifestComponents(string xml)
    {
        XDocument document = XDocument.Parse(xml);
        XElement root = document.Root?.Element("dict")
            ?? throw new InvalidDataException("BuildManifest 中没有顶层 dict");

        Dictionary<string, ShshComponentManifest> components = new(StringComparer.Ordinal);
        foreach ((string key, XElement value) in ShshRequestPlist.DictEntries(root))
        {
            if (value.Name.LocalName != "dict")
            {
                continue;
            }

            XElement? partialDigestElement = ShshRequestPlist.Find(value, "PartialDigest");
            if (partialDigestElement?.Name.LocalName != "data")
            {
                continue;
            }

            byte[] partialDigest = ShshRequestPlist.ReadData(partialDigestElement);
            string? path = null;
            XElement? info = ShshRequestPlist.Find(value, "Info");
            if (info?.Name.LocalName == "dict")
            {
                path = ShshRequestPlist.ReadString(ShshRequestPlist.Find(info, "Path"));
            }

            components[key] = new ShshComponentManifest(partialDigest, path);
        }

        return components;
    }

    private static string ManifestKey(string board, string build)
    {
        return board + "|" + build;
    }

    private static bool ContainsEcidPlaceholder(string xml)
    {
        return xml.Contains("$ECID$", StringComparison.Ordinal) ||
               xml.Contains("$ecid", StringComparison.Ordinal);
    }

    // ---------------------------------------------------------- 补全 i4 文件

    private static byte[] CompleteDiceBlob(byte[] blob, byte[] certificateTail)
    {
        if (!IsDiceBlob(blob))
        {
            throw new InvalidDataException("不是 DICE 数据");
        }

        if (blob.Length == 204)
        {
            byte[] completed = new byte[blob.Length + certificateTail.Length];
            Buffer.BlockCopy(blob, 0, completed, 0, blob.Length);
            Buffer.BlockCopy(certificateTail, 0, completed, blob.Length, certificateTail.Length);
            return completed;
        }

        if (blob.Length >= certificateTail.Length &&
            blob.AsSpan(blob.Length - certificateTail.Length).SequenceEqual(certificateTail))
        {
            return blob;
        }

        if (blob.Length == 208 &&
            blob[204] == (byte)'T' &&
            blob[205] == (byte)'R' &&
            blob[206] == (byte)'E' &&
            blob[207] == (byte)'C')
        {
            byte[] completed = new byte[blob.Length + certificateTail.Length - 4];
            Buffer.BlockCopy(blob, 0, completed, 0, blob.Length);
            Buffer.BlockCopy(certificateTail, 4, completed, blob.Length, certificateTail.Length - 4);
            return completed;
        }

        throw new InvalidDataException(
            $"未知的 SHSH 组件长度：{blob.Length}（期望 204 或已补全）");
    }

    private static bool IsDiceBlob(byte[] blob)
    {
        return blob.Length >= 4 &&
               blob[0] == (byte)'D' &&
               blob[1] == (byte)'I' &&
               blob[2] == (byte)'C' &&
               blob[3] == (byte)'E';
    }

    private static XElement BuildComponentDict(
        byte[] blob,
        byte[]? partialDigest,
        string? path)
    {
        List<(string Key, XElement Value)> entries = new()
        {
            ("Blob", ShshRequestPlist.NewData(blob)),
        };

        if (partialDigest is not null)
        {
            entries.Add(("PartialDigest", ShshRequestPlist.NewData(partialDigest)));
        }

        if (!string.IsNullOrEmpty(path))
        {
            entries.Add(("Path", ShshRequestPlist.NewString(path)));
        }

        return ShshRequestPlist.NewDict(entries.ToArray());
    }

    private static string CompleteI4Shsh(
        string rawXml,
        int majorVersion,
        ShshFullManifest? manifest,
        byte[] certificateTail)
    {
        return majorVersion >= 7
            ? CompleteIos7OrNewer(rawXml, certificateTail)
            : CompleteIos6OrOlder(rawXml, manifest, certificateTail);
    }

    private static string CompleteIos7OrNewer(string rawXml, byte[] certificateTail)
    {
        XDocument document = XDocument.Parse(rawXml, LoadOptions.PreserveWhitespace);
        XElement root = document.Root?.Element("dict")
            ?? throw new InvalidDataException("i4tools SHSH 中没有顶层 dict");

        XElement apTicket = ShshRequestPlist.Find(root, "APTicket")
            ?? throw new InvalidDataException("i4tools SHSH 中没有 APTicket");
        XElement llb = ShshRequestPlist.Find(root, "LLB")
            ?? throw new InvalidDataException("i4tools SHSH 中没有 LLB");

        XElement completedLlb;
        if (llb.Name.LocalName == "dict")
        {
            XElement? blobElement = ShshRequestPlist.Find(llb, "Blob");
            if (blobElement?.Name.LocalName != "data")
            {
                throw new InvalidDataException("LLB 中没有 Blob");
            }

            byte[] blob = CompleteDiceBlob(ShshRequestPlist.ReadData(blobElement), certificateTail);
            byte[]? partialDigest = null;
            XElement? partialDigestElement = ShshRequestPlist.Find(llb, "PartialDigest");
            if (partialDigestElement?.Name.LocalName == "data")
            {
                partialDigest = ShshRequestPlist.ReadData(partialDigestElement);
            }

            completedLlb = BuildComponentDict(blob, partialDigest, null);
        }
        else if (llb.Name.LocalName == "data")
        {
            byte[] blob = CompleteDiceBlob(ShshRequestPlist.ReadData(llb), certificateTail);
            completedLlb = ShshRequestPlist.NewData(blob);
        }
        else
        {
            throw new InvalidDataException("无法识别 LLB 的值类型");
        }

        // iOS 7+ 只需要 APTicket 与 LLB。这里只输出这两个字段。
        XElement newRoot = new("dict");
        newRoot.Add(new XElement("key", "APTicket"));
        newRoot.Add(new XElement(apTicket));
        newRoot.Add(new XElement("key", "LLB"));
        newRoot.Add(completedLlb);

        XElement plist = new(
            "plist",
            new XAttribute("version", "1.0"),
            newRoot);
        return ShshRequestPlist.ToCydiaXml(plist, trailingNewline: true);
    }

    private static string CompleteIos6OrOlder(
        string rawXml,
        ShshFullManifest? manifest,
        byte[] certificateTail)
    {
        XDocument document = XDocument.Parse(rawXml, LoadOptions.PreserveWhitespace);
        XElement root = document.Root?.Element("dict")
            ?? throw new InvalidDataException("i4tools SHSH 中没有顶层 dict");

        XElement? serverVersion = ShshRequestPlist.Find(root, "@ServerVersion");
        if (serverVersion is not null)
        {
            if (serverVersion.Name.LocalName == "string")
            {
                serverVersion.Value = CydiaServerVersion;
            }
            else
            {
                serverVersion.ReplaceWith(ShshRequestPlist.NewString(CydiaServerVersion));
            }
        }

        List<(string Key, XElement Value)> entries = ShshRequestPlist.DictEntries(root).ToList();
        foreach ((string key, XElement value) in entries)
        {
            if (key is "@ServerVersion" or "APTicket")
            {
                continue;
            }

            if (value.Name.LocalName == "data")
            {
                byte[] blob = ShshRequestPlist.ReadData(value);
                if (!IsDiceBlob(blob))
                {
                    continue;
                }

                byte[] completedBlob = CompleteDiceBlob(blob, certificateTail);
                if (manifest is not null &&
                    manifest.Components.TryGetValue(key, out ShshComponentManifest? component))
                {
                    value.ReplaceWith(
                        BuildComponentDict(completedBlob, component.PartialDigest, component.Path));
                }
                else
                {
                    value.Value = Convert.ToBase64String(completedBlob);
                }
            }
            else if (value.Name.LocalName == "dict")
            {
                XElement? blobElement = ShshRequestPlist.Find(value, "Blob");
                if (blobElement?.Name.LocalName != "data")
                {
                    continue;
                }

                byte[] blob = ShshRequestPlist.ReadData(blobElement);
                if (!IsDiceBlob(blob))
                {
                    continue;
                }

                byte[] completedBlob = CompleteDiceBlob(blob, certificateTail);
                byte[]? partialDigest = null;
                XElement? partialDigestElement = ShshRequestPlist.Find(value, "PartialDigest");
                if (partialDigestElement?.Name.LocalName == "data")
                {
                    partialDigest = ShshRequestPlist.ReadData(partialDigestElement);
                }

                string? path = ShshRequestPlist.ReadString(ShshRequestPlist.Find(value, "Path"));
                if (manifest is not null &&
                    manifest.Components.TryGetValue(key, out ShshComponentManifest? component))
                {
                    partialDigest = component.PartialDigest;
                    path = component.Path ?? path;
                }

                value.ReplaceWith(BuildComponentDict(completedBlob, partialDigest, path));
            }
        }

        return SerializePlist(document);
    }

    private static string SerializePlist(XDocument document)
    {
        if (document.Root is null)
        {
            throw new InvalidDataException("plist 文档没有根节点");
        }

        return ShshRequestPlist.ToCydiaXml(document.Root);
    }

    private static List<string> GetComponentKeys(string xml)
    {
        XElement root = ShshRequestPlist.RootDict(xml);
        return ShshRequestPlist.DictEntries(root)
            .Where(entry => entry.Key is not "@ServerVersion" and not "APTicket")
            .Select(entry => entry.Key)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    // ---------------------------------------------------------------- Cydia

    private sealed record CydiaBlob(string Model, string Firmware, string Build, int Chip, int Board);

    private static async Task<List<CydiaBlob>> GetCydiaBlobListAsync(
        HttpClient http,
        long ecid,
        bool useHttp,
        CancellationToken ct)
    {
        string url = $"{CydiaBaseUrl(useHttp)}/tss@home/api/check/{ecid}";
        string json = await SendStringAsync(http, HttpMethod.Get, url, CydiaUserAgent, null, ct);

        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Cydia 返回的不是数组：" + Shorten(json));
        }

        List<CydiaBlob> result = new();
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? model = GetString(item, "model");
            string? firmware = GetString(item, "firmware");
            string? build = GetString(item, "build");
            if (string.IsNullOrWhiteSpace(model) ||
                string.IsNullOrWhiteSpace(firmware) ||
                string.IsNullOrWhiteSpace(build))
            {
                continue;
            }

            int chip = GetInt32(item, "chip");
            int board = GetInt32(item, "board");
            result.Add(new CydiaBlob(model, firmware, build, chip, board));
        }

        return result;
    }

    private static async Task<ShshFullManifest> GetCydiaLimitedManifestAsync(
        HttpClient http,
        int chip,
        int board,
        string build,
        Dictionary<string, ShshFullManifest> cache,
        bool useHttp,
        CancellationToken ct)
    {
        string key = chip + "|" + board + "|" + build;
        if (cache.TryGetValue(key, out ShshFullManifest? cached))
        {
            return cached;
        }

        string url =
            $"{CydiaBaseUrl(useHttp)}/tss@home/api/manifest.xml/" +
            $"{Uri.EscapeDataString(build)}/{chip}/{board}";
        string xml = await SendStringAsync(http, HttpMethod.Get, url, CydiaUserAgent, null, ct);
        if (!xml.Contains("<plist", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Cydia manifest 接口返回的不是 plist");
        }

        ShshFullManifest manifest = new(build, xml, ParseManifestComponents(xml));
        cache[key] = manifest;
        return manifest;
    }

    private static async Task<string> FetchCydiaBlobAsync(
        HttpClient http,
        long ecid,
        CydiaBlob record,
        ShshDeviceProfile profile,
        IReadOnlyDictionary<string, ShshFullManifest> manifests,
        Dictionary<string, ShshFullManifest> limitedCache,
        bool useHttp,
        CancellationToken ct)
    {
        int majorVersion = GetMajorVersion(record.Firmware);
        ShshFullManifest? manifest = null;

        // iOS 4 的 Cydia 精简 manifest 缺少 LLB/iBSS/iBEC，需使用 iFaith 完整模板。
        if (majorVersion <= 4 &&
            manifests.TryGetValue(ManifestKey(profile.Board, record.Build), out ShshFullManifest? full))
        {
            manifest = full;
        }

        if (manifest is null)
        {
            manifest = await GetCydiaLimitedManifestAsync(
                http,
                record.Chip,
                record.Board,
                record.Build,
                limitedCache,
                useHttp,
                ct);
        }

        string manifestXml = manifest.ForEcid(ecid);
        if (ContainsEcidPlaceholder(manifestXml))
        {
            throw new InvalidDataException("Cydia manifest 中仍有未替换的 ECID 占位符");
        }

        string response = await SendStringAsync(
            http,
            HttpMethod.Post,
            $"{CydiaBaseUrl(useHttp)}/TSS/controller?action=2",
            CydiaUserAgent,
            manifestXml,
            ct);

        return ExtractTssShsh(response, "Cydia");
    }

    private static async Task<ShshFullManifest?> GetFallbackManifestAsync(
        HttpClient http,
        ShshDeviceProfile profile,
        string build,
        int majorVersion,
        IReadOnlyDictionary<string, ShshFullManifest> manifests,
        Dictionary<string, ShshFullManifest> limitedCache,
        bool useHttp,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (majorVersion <= 4)
        {
            if (manifests.TryGetValue(ManifestKey(profile.Board, build), out ShshFullManifest? full))
            {
                return full;
            }

            progress?.Report($"没有 {profile.Board}/{build} 的完整 manifest，只使用 Cydia 精简 manifest");
            return await GetCydiaLimitedManifestAsync(
                http,
                profile.ChipId,
                profile.BoardId,
                build,
                limitedCache,
                useHttp,
                ct);
        }

        if (majorVersion <= 6)
        {
            try
            {
                return await GetCydiaLimitedManifestAsync(
                    http,
                    profile.ChipId,
                    profile.BoardId,
                    build,
                    limitedCache,
                    useHttp,
                    ct);
            }
            catch (Exception ex)
                when (manifests.TryGetValue(ManifestKey(profile.Board, build), out ShshFullManifest? full))
            {
                progress?.Report("Cydia manifest 获取失败，改用内置 manifest：" + ex.Message);
                return full;
            }
        }

        return null;
    }

    private static string ExtractTssShsh(string response, string source)
    {
        string? status = GetTssField(response, "STATUS");
        string? message = GetTssField(response, "MESSAGE");
        if (status != "0" || !string.Equals(message, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{source} TSS 返回失败：STATUS={status ?? "?"}, " +
                $"MESSAGE={message ?? Shorten(response)}");
        }

        const string marker = "REQUEST_STRING=";
        int index = response.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            throw new InvalidDataException(source + " TSS 返回中没有 REQUEST_STRING");
        }

        string shsh = response[(index + marker.Length)..];
        if (!shsh.Contains("<plist", StringComparison.Ordinal))
        {
            shsh = WebUtility.UrlDecode(shsh);
        }

        if (!shsh.Contains("<plist", StringComparison.Ordinal))
        {
            throw new InvalidDataException(source + " 返回的 REQUEST_STRING 不是有效的 plist/SHSH");
        }

        return shsh.TrimEnd('\r', '\n');
    }

    private static string? GetTssField(string response, string fieldName)
    {
        string needle = fieldName + "=";
        int position = 0;
        while ((position = response.IndexOf(needle, position, StringComparison.Ordinal)) >= 0)
        {
            if (position == 0 || response[position - 1] == '&')
            {
                int start = position + needle.Length;
                int end = response.IndexOf('&', start);
                if (end < 0)
                {
                    end = response.Length;
                }

                return response[start..end];
            }

            position += needle.Length;
        }

        return null;
    }

    // ---------------------------------------------------------------- i4tools

    private sealed record I4Blob(string Ios, string IosOrder, string? Build);

    private static async Task<IReadOnlyList<I4Blob>> GetI4BlobListAsync(
        HttpClient http,
        long ecid,
        string model,
        bool useHttp,
        CancellationToken ct)
    {
        string encrypted = EncryptI4Payload(new
        {
            ecid,
            model,
            time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });

        string url = I4ListUrl(useHttp) + "?param=" + Uri.EscapeDataString(encrypted);
        string json = await SendStringAsync(http, HttpMethod.Get, url, BrowserUserAgent, null, ct);

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !IsSuccess(root))
        {
            throw new InvalidOperationException("i4tools 查询失败：" + Shorten(json));
        }

        if (!root.TryGetProperty("list", out JsonElement list) ||
            list.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<I4Blob>();
        }

        List<I4Blob> result = new();
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? ios = GetString(item, "ios");
            if (string.IsNullOrWhiteSpace(ios))
            {
                continue;
            }

            string iosOrder = GetString(item, "ios_order") ?? ios;
            Match match = IosWithBuildRegex.Match(ios);
            string? build = match.Success ? match.Groups["build"].Value.Trim() : null;
            if (match.Success)
            {
                iosOrder = match.Groups["version"].Value.Trim();
            }

            result.Add(new I4Blob(ios, iosOrder, build));
        }

        return result;
    }

    private static async Task<string> FetchI4BlobAsync(
        HttpClient http,
        long ecid,
        string model,
        string ios,
        bool useHttp,
        CancellationToken ct)
    {
        string encrypted = EncryptI4Payload(new
        {
            ecid,
            model,
            time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ios,
        });

        string url = I4DownloadUrl(useHttp) + "?param=" + Uri.EscapeDataString(encrypted);
        string json = await SendStringAsync(http, HttpMethod.Get, url, BrowserUserAgent, null, ct);

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !IsSuccess(root))
        {
            throw new InvalidOperationException("i4tools 下载失败：" + Shorten(json));
        }

        string? shsh = GetString(root, "shsh");
        if (string.IsNullOrWhiteSpace(shsh) || !shsh.Contains("<plist", StringComparison.Ordinal))
        {
            throw new InvalidDataException("i4tools 返回的 shsh 字段不是有效的 plist/SHSH");
        }

        return shsh;
    }

    private static string EncryptI4Payload(object payload)
    {
        string json = JsonSerializer.Serialize(payload);
        byte[] key = Encoding.UTF8.GetBytes(I4KeyMaterial)[..24];

        using TripleDES tdes = TripleDES.Create();
        tdes.Key = key;
        tdes.Mode = CipherMode.ECB;
        tdes.Padding = PaddingMode.PKCS7;

        using ICryptoTransform encryptor = tdes.CreateEncryptor();
        byte[] plain = Encoding.UTF8.GetBytes(json);
        byte[] cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);
        return Convert.ToBase64String(cipher);
    }

    private static bool IsSuccess(JsonElement root)
    {
        if (!root.TryGetProperty("success", out JsonElement success))
        {
            return false;
        }

        return success.ValueKind == JsonValueKind.True ||
               (success.ValueKind == JsonValueKind.Number && success.TryGetInt32(out int number) && number == 1) ||
               (success.ValueKind == JsonValueKind.String &&
                string.Equals(success.GetString(), "true", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- HTTP / JSON helpers

    private static async Task<string> SendStringAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        string userAgent,
        string? body,
        CancellationToken ct)
    {
        using HttpRequestMessage request = new(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "text/xml");
        }

        using HttpResponseMessage response = await http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            ct);
        string text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"{(int)response.StatusCode} {response.ReasonPhrase}: {Shorten(text)}");
        }

        return text;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int GetInt32(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String &&
               int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;
    }

    private static string Shorten(string value, int maxLength = 400)
    {
        value = value.Replace('\r', ' ').Replace('\n', ' ');
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }
}
