using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace iMag.Services.Signing;

public sealed class SignOutcome
{
    public bool Ok { get; init; }
    public string? OutputPath { get; init; }

    /// <summary>可以直接展示给用户的一句话（成功摘要 / 失败原因）。</summary>
    public string Message { get; init; } = "";

    /// <summary>技术细节，只写日志。</summary>
    public string? Detail { get; init; }

    public static SignOutcome Fail(string message, string? detail = null)
        => new() { Ok = false, Message = message, Detail = detail };
}

/// <summary>
/// IPA 重签的完整流程。
///
///   解包 → 清掉旧的签名残留（_CodeSignature / SC_Info / 插件）→ 改 Info.plist
///   → 写入 embedded.mobileprovision → 逐个重签包内所有 Mach-O
///   → 重建 CodeResources → 重签主可执行文件 → 重新打包
///
/// 顺序不能变：CodeResources 的哈希与 Info.plist 的哈希都要写进主程序的 CodeDirectory，
/// 所以主程序必须**最后**签；插件 / 框架先签，它们的哈希才会被资源清单算对。
/// </summary>
public static class IpaSigner
{
    /// <summary>签名过程中回调（phase 为中文阶段名，percent 0-100）。</summary>
    public delegate void ProgressHandler(string phase, int percent);

    public static SignOutcome Sign(
        string ipaPath,
        SigningCert cert,
        string outputDir,
        string? bundleIdOverride,
        bool removePlugins,
        string? deviceUdid,
        ProgressHandler? onProgress,
        CancellationToken ct = default)
    {
        string? tempDir = null;
        try
        {
            // ---- 前置校验 ----
            if (!File.Exists(ipaPath))
                return SignOutcome.Fail("IPA 文件不存在（可能已被移动或删除）");
            if (cert.LeafCertificate == null)
                return SignOutcome.Fail("证书不可用，请重新导入 p12（密码可能已变更）");

            if (cert.CertExpired)
                return SignOutcome.Fail($"证书已于 {cert.CertNotAfter:yyyy-MM-dd} 过期，无法签名（请更换证书）");
            if (cert.Revocation == RevocationState.Revoked)
                return SignOutcome.Fail("证书已被 Apple 吊销，无法签名（请更换证书）");
            if (string.IsNullOrEmpty(cert.ProvisionPath) || !File.Exists(cert.ProvisionPath))
                return SignOutcome.Fail("缺少描述文件（.mobileprovision）。仅凭 p12 无法签名，请一并导入描述文件");

            var profile = MobileProvision.TryParse(File.ReadAllBytes(cert.ProvisionPath));
            if (profile == null)
                return SignOutcome.Fail("描述文件解析失败（文件损坏或不是 .mobileprovision）");
            if (profile.IsExpired)
                return SignOutcome.Fail($"描述文件已于 {profile.Expiration:yyyy-MM-dd} 过期，请重新申请");

            if (!string.IsNullOrEmpty(deviceUdid) && profile.Devices.Count > 0 && !profile.ContainsDevice(deviceUdid))
                return SignOutcome.Fail("描述文件不包含当前设备的 UDID（免费 Apple ID 证书只有 7 天，且必须绑定这台设备），请重新申请证书");

            string? certTeam = cert.TeamId;
            if (!string.IsNullOrEmpty(certTeam) && !string.IsNullOrEmpty(profile.TeamId)
                && !string.Equals(certTeam, profile.TeamId, StringComparison.OrdinalIgnoreCase))
                return SignOutcome.Fail($"证书与描述文件不属于同一个 Team（证书 {certTeam} / 描述文件 {profile.TeamId}），不能搭配使用");

            Directory.CreateDirectory(outputDir);

            // ---- 解包 ----
            Report(onProgress, "正在解压 IPA…", 3);
            tempDir = Path.Combine(Path.GetTempPath(), "iMagSign", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            using (var zip = ZipFile.OpenRead(ipaPath))
            {
                int total = Math.Max(1, zip.Entries.Count);
                int done = 0;
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var dest = SafeJoin(tempDir, entry.FullName);
                    if (dest == null) continue;

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(dest);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        entry.ExtractToFile(dest, true);
                    }

                    done++;
                    if (done % 8 == 0) Report(onProgress, "正在解压 IPA…", 3 + done * 20 / total);
                }
            }

            // ---- 定位 .app ----
            var payload = Path.Combine(tempDir, "Payload");
            if (!Directory.Exists(payload))
                return SignOutcome.Fail("不是标准的 iOS 安装包（缺少 Payload 目录）");

            var appDir = Directory.GetDirectories(payload, "*.app").FirstOrDefault();
            if (appDir == null)
                return SignOutcome.Fail("不是标准的 iOS 安装包（Payload 里没有 .app）");

            Report(onProgress, "正在读取 Info.plist…", 26);
            var infoPath = Path.Combine(appDir, "Info.plist");
            if (!File.Exists(infoPath)) return SignOutcome.Fail("应用缺少 Info.plist，包已损坏");

            var info = ParsePlist(File.ReadAllBytes(infoPath));
            if (info == null) return SignOutcome.Fail("Info.plist 解析失败");

            var bundleId = PlistXml.S(info, "CFBundleIdentifier")?.Trim();
            var executable = PlistXml.S(info, "CFBundleExecutable")?.Trim();
            if (string.IsNullOrEmpty(bundleId)) return SignOutcome.Fail("Info.plist 缺少 CFBundleIdentifier");
            if (string.IsNullOrEmpty(executable)) return SignOutcome.Fail("Info.plist 缺少 CFBundleExecutable");

            // ---- 清理旧签名残留 ----
            ct.ThrowIfCancellationRequested();
            SafeDeleteDir(Path.Combine(appDir, "_CodeSignature"));
            SafeDeleteDir(Path.Combine(appDir, "SC_Info"));
            SafeDeleteDir(Path.Combine(tempDir, "SC_Info"));

            if (removePlugins)
            {
                SafeDeleteDir(Path.Combine(appDir, "PlugIns"));
                SafeDeleteDir(Path.Combine(appDir, "Watch"));
                SafeDeleteDir(Path.Combine(appDir, "com.apple.WatchPlaceholder"));
            }

            // ---- Bundle ID ----
            var targetBundleId = string.IsNullOrWhiteSpace(bundleIdOverride) ? bundleId : bundleIdOverride.Trim();
            if (!string.Equals(targetBundleId, bundleId, StringComparison.Ordinal))
            {
                if (!profile.AllowsBundleId(targetBundleId))
                    return SignOutcome.Fail(
                        $"描述文件只允许 {profile.BundleIdPattern}，不能签成 {targetBundleId}。" +
                        (profile.IsWildcard ? "" : "请换一个以该前缀开头的 Bundle ID。"));
                info["CFBundleIdentifier"] = targetBundleId;
                File.WriteAllBytes(infoPath, PlistWriter.ToXml(info));
            }
            else if (!profile.AllowsBundleId(bundleId))
            {
                // 描述文件不匹配原包：给出可直接填的建议值
                var suggestion = MobileProvision.SuggestBundleId(profile.BundleIdPattern, bundleId, cert.TeamId);
                return SignOutcome.Fail(
                    $"描述文件只允许 {profile.BundleIdPattern}，与包的 {bundleId} 不一致。" +
                    $"请在 Bundle ID 里填写 {suggestion} 后重试。");
            }

            var finalInfoBytes = File.ReadAllBytes(infoPath);

            // ---- 写入描述文件 ----
            Report(onProgress, "正在写入描述文件…", 30);
            File.WriteAllBytes(Path.Combine(appDir, "embedded.mobileprovision"), File.ReadAllBytes(cert.ProvisionPath));

            // ---- 主可执行文件体检（加密包直接拒绝，不要白跑一遍）----
            var exePath = Path.Combine(appDir, executable);
            if (!File.Exists(exePath)) return SignOutcome.Fail($"找不到主可执行文件 {executable}");

            var exeInfo = MachO.Inspect(File.ReadAllBytes(exePath));
            if (!exeInfo.IsMachO) return SignOutcome.Fail("主可执行文件不是 Mach-O（包可能已损坏）");
            if (exeInfo.IsEncrypted)
                return SignOutcome.Fail("这是 App Store 加密包（FairPlay），必须先解密才能签名");

            // ---- 逐个重签包内所有 Mach-O ----
            var teamId = cert.TeamId ?? profile.TeamId;
            var entitlements = profile.BuildEntitlementsBlob(targetBundleId, teamId);

            var binaries = Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}_CodeSignature{Path.DirectorySeparatorChar}"))
                .Where(p => !string.Equals(p, exePath, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // 目录深的先签（框架里的 dylib → framework 本体 → 外层），避免外层先签完又被内层改动
            binaries.Sort((a, b) => b.Count(c => c == Path.DirectorySeparatorChar)
                                     .CompareTo(a.Count(c => c == Path.DirectorySeparatorChar)));

            int index = 0;
            int signed = 0;
            foreach (var path in binaries)
            {
                ct.ThrowIfCancellationRequested();
                index++;

                byte[] head;
                var fi = new FileInfo(path);
                if (fi.Length < 32 || fi.Length > 512L * 1024 * 1024) continue;

                using (var fs = File.OpenRead(path))
                {
                    head = new byte[8];
                    if (fs.Read(head, 0, 8) < 8) continue;
                }
                if (!MachO.LooksLikeMachO(head)) continue;

                var bytes = File.ReadAllBytes(path);
                var spec = new MachOSignSpec
                {
                    Identifier = BinaryIdentifier(appDir, path, targetBundleId),
                    TeamId = teamId,
                    Entitlements = entitlements,
                    Signer = cert.LeafCertificate,
                    Chain = cert.Chain
                };

                byte[] resigned;
                try
                {
                    resigned = MachO.Sign(bytes, spec);
                }
                catch (SignException ex)
                {
                    return SignOutcome.Fail($"{Path.GetFileName(path)} 重签失败：{ex.Message}");
                }

                File.WriteAllBytes(path, resigned);
                signed++;

                Report(onProgress, $"正在签名 {Path.GetFileName(path)}…", 32 + index * 40 / Math.Max(1, binaries.Count));
            }

            if (signed == 0) return SignOutcome.Fail("包内没有找到可签名的可执行文件（包结构异常）");
            App.Log($"IPA 签名：已重签 {signed} 个 Mach-O");

            // ---- 重建 CodeResources ----
            ct.ThrowIfCancellationRequested();
            Report(onProgress, "正在重建资源清单…", 76);
            var codeResources = BuildCodeResources(appDir, executable);
            var sigDir = Path.Combine(appDir, "_CodeSignature");
            Directory.CreateDirectory(sigDir);
            File.WriteAllBytes(Path.Combine(sigDir, "CodeResources"), codeResources);

            // ---- 主可执行文件（最后签：Info.plist 与 CodeResources 都要进哈希）----
            Report(onProgress, "正在签名主程序…", 84);
            var mainSpec = new MachOSignSpec
            {
                Identifier = targetBundleId,
                TeamId = teamId,
                Entitlements = entitlements,
                InfoPlist = finalInfoBytes,
                CodeResources = codeResources,
                Signer = cert.LeafCertificate,
                Chain = cert.Chain
            };
            try
            {
                File.WriteAllBytes(exePath, MachO.Sign(File.ReadAllBytes(exePath), mainSpec));
            }
            catch (SignException ex)
            {
                return SignOutcome.Fail("主程序签名失败：" + ex.Message);
            }

            // ---- 打包 ----
            ct.ThrowIfCancellationRequested();
            Report(onProgress, "正在打包…", 90);

            var appName = PlistXml.S(info, "CFBundleDisplayName") ?? PlistXml.S(info, "CFBundleName") ?? "App";
            var safeName = Sanitize(appName);
            var outputPath = UniquePath(outputDir,
                $"{safeName}_signed_{DateTime.Now:MMdd_HHmm}.ipa");

            using (var outZip = ZipFile.Open(outputPath, ZipArchiveMode.Create))
            {
                var files = Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories).ToList();
                for (int i = 0; i < files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(tempDir, files[i]).Replace('\\', '/');
                    outZip.CreateEntryFromFile(files[i], rel, CompressionLevel.Optimal);
                    if (i % 16 == 0) Report(onProgress, "正在打包…", 90 + i * 9 / Math.Max(1, files.Count));
                }
            }

            Report(onProgress, "签名完成", 100);
            var size = new FileInfo(outputPath).Length;
            return new SignOutcome
            {
                Ok = true,
                OutputPath = outputPath,
                Message = $"签名完成：{Path.GetFileName(outputPath)}（{AppInfo.FormatSize(size)}）"
            };
        }
        catch (OperationCanceledException)
        {
            return SignOutcome.Fail("已取消签名");
        }
        catch (IOException ex)
        {
            App.Log("IPA 签名失败（IO）: " + ex);
            return SignOutcome.Fail("读写出错：" + ex.Message, ex.ToString());
        }
        catch (Exception ex)
        {
            App.Log("IPA 签名失败: " + ex);
            return SignOutcome.Fail("签名失败：" + ex.Message, ex.ToString());
        }
        finally
        {
            if (tempDir != null)
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
                catch (Exception ex) { App.Log("清理签名临时目录失败（忽略）: " + ex.Message); }
            }
        }
    }

    // ---- 内部 ----

    private static void Report(ProgressHandler? handler, string phase, int percent)
    {
        try { handler?.Invoke(phase, Math.Clamp(percent, 0, 100)); }
        catch { /* UI 回调异常不能影响签名 */ }
    }

    /// <summary>嵌套二进制的标识：外层 .app 用主 Bundle ID，框架 / 插件用「主 ID + 相对路径」。</summary>
    private static string BinaryIdentifier(string appDir, string path, string mainBundleId)
    {
        var rel = Path.GetRelativePath(appDir, path).Replace('\\', '/');
        if (rel.Contains('/'))
        {
            var clean = rel.Replace('/', '.').Replace(' ', '-');
            if (clean.Length > 120) clean = clean[..120];
            return mainBundleId + "." + clean;
        }
        return mainBundleId;
    }

    /// <summary>重建 _CodeSignature/CodeResources：每个资源一个 SHA-256（hash2）。</summary>
    private static byte[] BuildCodeResources(string appDir, string executable)
    {
        var files = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var path in Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(appDir, path).Replace('\\', '/');

            if (rel.StartsWith("_CodeSignature/", StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.StartsWith("SC_Info/", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(rel, "embedded.mobileprovision", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(rel, executable, StringComparison.OrdinalIgnoreCase)) continue;

            byte[] hash;
            using (var fs = File.OpenRead(path))
                hash = SHA256.HashData(fs);

            files[rel] = new Dictionary<string, object?> { ["hash2"] = hash };
        }

        var root = new Dictionary<string, object?>
        {
            ["files2"] = files
        };
        return PlistWriter.ToXml(root);
    }

    private static Dictionary<string, object?>? ParsePlist(byte[] bytes)
    {
        if (BinaryPlist.LooksBinary(bytes))
            return BinaryPlist.Parse(bytes) as Dictionary<string, object?>;
        return PlistXml.ParseRoot(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', '\0'))
               as Dictionary<string, object?>;
    }

    private static string SafeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
        return sb.Length == 0 ? "App" : sb.ToString();
    }

    private static string Sanitize(string name) => SafeName(name.Trim());

    private static string UniquePath(string dir, string fileName)
    {
        var path = Path.Combine(dir, fileName);
        if (!File.Exists(path)) return path;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static string? SafeJoin(string root, string entryName)
    {
        try
        {
            var name = entryName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains("..")) return null;
            var dest = Path.GetFullPath(Path.Combine(root, name));
            return dest.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? dest : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SafeDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception ex) { App.Log($"删除 {Path.GetFileName(path)} 失败（忽略）: " + ex.Message); }
    }
}
