using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// checkm8 组件包：只负责 imagpwn.exe（原生 checkm8 漏洞利用程序）。
/// imagxhci 驱动（sys/inf/cat/forcebind/安装脚本）已独立为插件，由 <see cref="PluginManager"/> 管理
/// （随包内置 + 联网自动更新 + 可卸载）。
///
/// 目录：{LocalAppData}/iMag/Pwn/{chip}/
/// 清单：{ApiBase}/dl/pwn/{chip}/manifest.json
/// </summary>
public static class PwnPackage
{
    /// <summary>跑一次 pwn 需要的文件（驱动由插件提供，不在其中）。</summary>
    public static readonly string[] Required =
    {
        "imagpwn.exe",
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    /// <summary>本地缓存根目录。</summary>
    public static string CacheRoot
    {
        get
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "Pwn");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string DirFor(string chip) => Path.Combine(CacheRoot, chip);

    public sealed class Manifest
    {
        public string Version { get; set; } = "";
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
    /// 确保 chip（"8950" / "8955"）的组件齐备；本地有就直接用，缺什么下什么。
    /// 静默：不弹任何对话框，进度只走 progress。
    /// </summary>
    public static async Task<Result> EnsureAsync(
        string chip, IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(chip))
            return new Result { Message = "不知道芯片型号" };

        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
            return new Result { Message = "还没有配置服务器地址" };

        var dir = DirFor(chip);
        Directory.CreateDirectory(dir);

        if (await VerifyLocalAsync(dir, ct).ConfigureAwait(false))
            return new Result { Ok = true, Dir = dir };

        progress?.Report("正在准备组件…");
        var url = $"{baseUrl}/dl/pwn/{Uri.EscapeDataString(chip)}/manifest.json";

        string? json;
        Manifest? manifest;
        try
        {
            json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
        }
        catch (HttpRequestException hex) when (hex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            DiagTracer.Trace("PwnPkg", $"清单 404：{chip}");
            return new Result { Message = "这个芯片暂时没有组件" };
        }
        catch (HttpRequestException hex)
        {
            DiagTracer.Trace("PwnPkg", $"清单请求失败 {chip} → {hex.Message}");
            return new Result { Message = "连不上服务器，检查网络后重试" };
        }
        catch (TaskCanceledException)
        {
            return new Result { Message = "请求超时，检查网络后重试" };
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("PwnPkg", $"清单解析失败 {chip} → {ex.Message}");
            return new Result { Message = "组件清单格式不对" };
        }

        if (manifest?.Files == null || manifest.Files.Count == 0)
            return new Result { Message = "组件清单是空的" };

        foreach (var name in Required)
        {
            if (!manifest.Files.Exists(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                return new Result { Message = "组件包缺少 " + name };
        }

        await File.WriteAllTextAsync(Path.Combine(dir, "manifest.json"), json!, ct).ConfigureAwait(false);

        foreach (var f in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            // 清单里还列着 imagxhci 驱动等文件，那是插件的事，这里只下必需文件
            if (!Required.Contains(f.Name, StringComparer.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(dir, f.Name);

            // 已经下过且哈希一致的跳过
            if (File.Exists(target) && new FileInfo(target).Length == f.Size &&
                string.Equals(await Sha256FileAsync(target, ct).ConfigureAwait(false),
                              f.Sha256, StringComparison.OrdinalIgnoreCase))
                continue;

            var fileUrl = $"{baseUrl}/dl/pwn/{Uri.EscapeDataString(chip)}/{Uri.EscapeDataString(f.Name)}";
            try
            {
                var bytes = await Http.GetByteArrayAsync(fileUrl, ct).ConfigureAwait(false);
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("PwnPkg", $"下载失败 {f.Name} → {ex.Message}");
                return new Result { Message = "组件下载失败，检查网络后重试" };
            }
        }

        if (!await VerifyLocalAsync(dir, ct).ConfigureAwait(false))
            return new Result { Message = "组件校验失败，请重试" };

        return new Result { Ok = true, Dir = dir };
    }

    /// <summary>本地是否已有一份完整且校验通过的组件（静默检查，不发网络请求）。</summary>
    public static async Task<bool> VerifyLocalAsync(string dir, CancellationToken ct)
    {
        try
        {
            foreach (var name in Required)
            {
                var p = Path.Combine(dir, name);
                if (!File.Exists(p) || new FileInfo(p).Length == 0) return false;
            }

            var mf = Path.Combine(dir, "manifest.json");
            if (!File.Exists(mf)) return true;   // 没有清单就只认文件齐全

            var json = await File.ReadAllTextAsync(mf, ct).ConfigureAwait(false);
            var m = JsonSerializer.Deserialize<Manifest>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            if (m?.Files == null) return true;

            foreach (var f in m.Files)
            {
                if (!Required.Contains(f.Name, StringComparer.OrdinalIgnoreCase)) continue;
                var p = Path.Combine(dir, f.Name);
                if (!File.Exists(p)) return false;
                if (!string.Equals(await Sha256FileAsync(p, ct).ConfigureAwait(false),
                                   f.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> Sha256FileAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
