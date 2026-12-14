using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 服务器下发的 ramdisk 引导包。
///
/// 设计前提：**只允许注入我们自己认证过的包**，所以客户端不提供任何选择
/// （不选 IPSW、不选开机图、不改参数），只做三件事：下载 → 校验 → 引导。
///
/// 服务器目录结构（静态文件，放在 Server/php/dl/rd/ 下）：
///   {ApiBase}/dl/rd/{机型}/manifest.json
///   {ApiBase}/dl/rd/{机型}/iBSS
///   {ApiBase}/dl/rd/{机型}/iBEC
///   {ApiBase}/dl/rd/{机型}/devicetree
///   {ApiBase}/dl/rd/{机型}/kernelcache
///   {ApiBase}/dl/rd/{机型}/ramdisk.dmg
///
/// manifest.json：
///   {
///     "ok": true,
///     "device": "iPod4,1",
///     "version": "6.1.6",
///     "build": "10B500",
///     "note": "A4 平台 SSH ramdisk",
///     "files": [
///       { "name": "iBSS", "size": 67832, "sha256": "..." },
///       ...
///     ]
///   }
///
/// 每个文件都按 sha256 校验，任何一个对不上就整包作废 —— 这是"只注入认证包"的落地点。
/// </summary>
public static class RamdiskPackage
{
    /// <summary>BootAsync 需要的最小文件名集合。</summary>
    public static readonly string[] Required = { "iBSS", "iBEC", "devicetree", "kernelcache", "ramdisk.dmg" };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>本地缓存根目录。</summary>
    public static string CacheRoot
    {
        get
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "Ramdisk");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string DirFor(string identifier) => Path.Combine(CacheRoot, identifier);

    public sealed class Manifest
    {
        public string Device { get; set; } = "";
        public string Version { get; set; } = "";
        public string Build { get; set; } = "";
        public string Note { get; set; } = "";
        public List<FileEntry> Files { get; set; } = new();
    }

    public sealed class FileEntry
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Dir { get; init; } = "";
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// 确保本地有一份完整且校验通过的包；缺失就下载。<br/>
    /// 已存在且校验通过时直接返回，不重复下载。
    /// </summary>
    public static async Task<Result> EnsureAsync(
        string identifier, IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return new Result { Message = "没有选中设备" };

        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
            return new Result { Message = "还没有配置服务器地址" };

        var dir = DirFor(identifier);
        Directory.CreateDirectory(dir);

        var manifest = await TryLoadLocalManifestAsync(dir, ct).ConfigureAwait(false);

        // 本地有清单且文件齐全 → 直接用
        if (manifest != null && await VerifyAsync(dir, manifest, quiet: true, ct).ConfigureAwait(false))
        {
            progress?.Report("本地已有校验通过的引导包");
            return new Result { Ok = true, Dir = dir, Message = Describe(manifest) };
        }

        // 下载清单
        progress?.Report("正在获取引导包清单…");
        DiagTracer.Trace("RdPkg", $"取包：{identifier}");
        var url = $"{baseUrl}/dl/rd/{Uri.EscapeDataString(identifier)}/manifest.json";
        string? json = null;
        try
        {
            json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
        }
        catch (System.Net.Http.HttpRequestException hex) when (hex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            DiagTracer.Trace("RdPkg", $"清单 404：{PathOf(url)}");
            return new Result { Message = $"服务器上没有 {identifier} 的引导包" };
        }
        catch (System.Net.Http.HttpRequestException hex)
        {
            // 连不上 / 超时 / TLS 失败都走这里。原文只进日志，界面给可操作的结论。
            DiagTracer.Trace("RdPkg", $"清单请求失败 {PathOf(url)} → {hex.Message}");
            return new Result { Message = "连不上服务器，检查网络后重试" };
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            return new Result { Message = "请求超时，检查网络后重试" };
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("RdPkg", $"清单解析失败 {PathOf(url)} → {ex.Message}");
            return new Result { Message = "引导包清单格式不对" };
        }

        if (manifest?.Files == null || manifest.Files.Count == 0)
            return new Result { Message = "引导包清单是空的" };

        foreach (var name in Required)
        {
            if (!manifest.Files.Exists(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                return new Result { Message = $"引导包缺少 {name}" };
        }

        await File.WriteAllTextAsync(Path.Combine(dir, "manifest.json"), json!, ct).ConfigureAwait(false);

        // 逐文件下载
        int done = 0;
        foreach (var f in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            progress?.Report($"正在下载 {f.Name}（{done}/{manifest.Files.Count}）");

            var target = Path.Combine(dir, f.Name);
            var fileUrl = $"{baseUrl}/dl/rd/{Uri.EscapeDataString(identifier)}/{Uri.EscapeDataString(f.Name)}";

            try
            {
                await using var src = await Http.GetStreamAsync(fileUrl, ct).ConfigureAwait(false);
                await using var dst = File.Create(target);

                // 边下边报进度：大文件（ramdisk 30MB）不给反馈的话界面会像卡死
                var buffer = new byte[81920];
                long got = 0, lastReport = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    got += n;
                    if (got - lastReport >= 4 * 1024 * 1024)
                    {
                        lastReport = got;
                        progress?.Report(f.Name + "  " + FormatSize(got)
                            + (f.Size > 0 ? " / " + FormatSize(f.Size) : ""));
                    }
                }
                progress?.Report(f.Name + "  已完成 " + FormatSize(got));
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("RdPkg", $"{f.Name} 下载失败: {ex.Message}");
                return new Result { Message = $"下载 {f.Name} 失败" };
            }
        }

        // 全量校验
        progress?.Report("正在校验引导包…");
        if (!await VerifyAsync(dir, manifest, quiet: false, ct).ConfigureAwait(false))
            return new Result { Message = "引导包校验失败（文件不完整或被改动）" };

        return new Result { Ok = true, Dir = dir, Message = Describe(manifest) };
    }

    private static async Task<Manifest?> TryLoadLocalManifestAsync(string dir, CancellationToken ct)
    {
        var path = Path.Combine(dir, "manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
        }
        catch { return null; }
    }

    /// <summary>按 sha256 逐个校验；任何一个不符就返回 false。</summary>
    private static async Task<bool> VerifyAsync(
        string dir, Manifest manifest, bool quiet, CancellationToken ct)
    {
        foreach (var f in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();

            var path = Path.Combine(dir, f.Name);
            if (!File.Exists(path)) return false;

            var info = new FileInfo(path);
            if (f.Size > 0 && info.Length != f.Size)
            {
                if (!quiet) DiagTracer.Trace("RdPkg", $"{f.Name} 大小不符：{info.Length} != {f.Size}");
                return false;
            }

            if (string.IsNullOrWhiteSpace(f.Sha256)) continue;

            await using var fs = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            if (!string.Equals(hex, f.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            {
                if (!quiet) DiagTracer.Trace("RdPkg", $"{f.Name} 哈希不符");
                return false;
            }
        }
        return true;
    }

    /// <summary>日志里只留路径，避免把服务器地址写进任何可被截图/转发的地方。</summary>
    private static string PathOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath : "(地址已省略)";

    private static string FormatSize(long bytes)
        => bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024 / 1024:0.0} GB"
         : bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.0} MB"
         : $"{bytes / 1024.0:0} KB";

    private static string Describe(Manifest m)
        => string.IsNullOrEmpty(m.Version) ? "引导包已就绪" : $"引导包已就绪（iOS {m.Version} {m.Build}）";
}
