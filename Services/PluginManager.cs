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

/// <summary>一个已安装插件的展示信息。</summary>
public sealed class PluginInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";       // 内置 / 服务器
    public string Description { get; init; } = "";
    public string Dir { get; init; } = "";
    public long SizeBytes { get; init; }
    public DateTime InstalledAt { get; init; }
}

/// <summary>
/// 插件管理。目前只有一个插件：imagxhci（xHCI 控制器接管驱动）。
///
/// 三重来源：
///   1) 随包内置（Tools/imagxhci）→ 首次运行自动铺到插件目录，无网也能装驱动；
///   2) 服务器最新版（{ApiBaseUrl}/dl/pwn/{chip}/manifest.json）→ 联网时自动更新；
///   3) 卸载后再用 PwnDFU：重新从服务器下载（离线则退回内置包）。
/// 插件目录：%LOCALAPPDATA%\iMag\Plugins\{id}\，元数据在 plugin.json。
/// </summary>
public static class PluginManager
{
    public const string ImagXhciId = "imagxhci";
    public const string DefaultChip = "8950";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    /// <summary>imagxhci 插件的全部文件（脚本按所在目录找同目录的驱动与 forcebind）。</summary>
    public static readonly string[] ImagXhciFiles =
    {
        "imagxhci.sys", "imagxhci.inf", "imagxhci.cat", "forcebind.exe",
        "install-driver.app.ps1", "restore-usbxhci.ps1",
    };

    private const string MetaFile = "plugin.json";
    private const string MarkerFile = ".provisioned";

    public static string BundledDir => Path.Combine(AppContext.BaseDirectory, "Tools", "imagxhci");

    public static string RootDir
    {
        get
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "Plugins");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string DirFor(string id) => Path.Combine(RootDir, id);

    private sealed class PluginMeta
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Author { get; set; } = "";
        public string Version { get; set; } = "";
        public string Source { get; set; } = "";
        public string Description { get; set; } = "";
        public long InstalledTicks { get; set; }
    }

    private static PluginMeta? ReadMeta(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<PluginMeta>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return null; }
    }

    private static PluginMeta? ReadBundledMeta() => ReadMeta(Path.Combine(BundledDir, MetaFile));

    // ------------------------------------------------------------------ 查询

    /// <summary>已安装的 imagxhci 是否完整（文件齐全 + plugin.json 存在）。</summary>
    public static PluginInfo? GetInstalled(string id)
    {
        try
        {
            var dir = DirFor(id);
            if (!Directory.Exists(dir)) return null;
            if (string.Equals(id, ImagXhciId, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var f in ImagXhciFiles)
                    if (!File.Exists(Path.Combine(dir, f))) return null;
            }

            var meta = ReadMeta(Path.Combine(dir, MetaFile));
            if (meta == null) return null;

            long size = 0;
            try { foreach (var fi in new DirectoryInfo(dir).GetFiles()) size += fi.Length; } catch { }

            return new PluginInfo
            {
                Id = string.IsNullOrWhiteSpace(meta.Id) ? id : meta.Id,
                Name = string.IsNullOrWhiteSpace(meta.Name) ? id : meta.Name,
                Author = meta.Author ?? "",
                Version = meta.Version ?? "",
                Source = meta.Source ?? "",
                Description = meta.Description ?? "",
                Dir = dir,
                SizeBytes = size,
                InstalledAt = meta.InstalledTicks > 0
                    ? new DateTime(meta.InstalledTicks, DateTimeKind.Utc).ToLocalTime()
                    : DateTime.Now,
            };
        }
        catch { return null; }
    }

    /// <summary>当前已安装的插件列表。</summary>
    public static List<PluginInfo> Installed()
    {
        var list = new List<PluginInfo>();
        var p = GetInstalled(ImagXhciId);
        if (p != null) list.Add(p);
        return list;
    }

    // ------------------------------------------------------------------ 内置 / 卸载 / 首次铺装

    /// <summary>把随包内置的 imagxhci 铺到插件目录（来源=内置）。</summary>
    public static bool InstallFromBundle()
    {
        try
        {
            var src = BundledDir;
            if (!Directory.Exists(src)) return false;
            foreach (var f in ImagXhciFiles)
                if (!File.Exists(Path.Combine(src, f))) return false;

            var dst = DirFor(ImagXhciId);
            Directory.CreateDirectory(dst);
            foreach (var f in ImagXhciFiles)
                File.Copy(Path.Combine(src, f), Path.Combine(dst, f), overwrite: true);

            var meta = ReadBundledMeta() ?? new PluginMeta { Id = ImagXhciId, Author = "iMag", Version = "" };
            meta.Id = ImagXhciId;
            meta.Name = string.IsNullOrWhiteSpace(meta.Name) ? ImagXhciId : meta.Name;
            meta.Source = "内置";
            meta.InstalledTicks = DateTime.UtcNow.Ticks;
            File.WriteAllText(Path.Combine(dst, MetaFile),
                JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "内置安装失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>卸载插件（删掉插件目录）。</summary>
    public static bool Uninstall(string id)
    {
        try
        {
            var dir = DirFor(id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            return !Directory.Exists(dir);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "卸载失败: " + ex.Message);
            return false;
        }
    }

    private static string MarkerPath => Path.Combine(RootDir, MarkerFile);
    private static bool IsProvisioned => File.Exists(MarkerPath);
    private static void MarkProvisioned()
    {
        try { File.WriteAllText(MarkerPath, DateTime.Now.ToString("o")); } catch { }
    }

    /// <summary>
    /// 启动时调用（联网前已过隐私闸门）：
    ///   - 首次运行：铺一份内置包并写标记（之后即使卸载也不会再自动铺，等 PwnDFU 重新下载）；
    ///   - 已安装：静默检查服务器版本，有新版自动下载更新（来源改为服务器）。
    /// </summary>
    public static async Task AutoProvisionAsync(CancellationToken ct = default)
    {
        try
        {
            if (GetInstalled(ImagXhciId) == null && !IsProvisioned)
            {
                if (InstallFromBundle()) MarkProvisioned();
            }

            if (GetInstalled(ImagXhciId) != null)
                await TryUpdateFromServerAsync(DefaultChip, null, ct).ConfigureAwait(false);
        }
        catch { }
    }

    // ------------------------------------------------------------------ 服务器下载 / 更新

    private sealed class ServerManifest
    {
        public string Version { get; set; } = "";
        public List<ServerFile> Files { get; set; } = new();
    }

    private sealed class ServerFile
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
    }

    private static string? BaseUrl
    {
        get
        {
            var b = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            return b.Length == 0 ? null : b;
        }
    }

    private static async Task<ServerManifest?> FetchServerManifestAsync(string chip, CancellationToken ct)
    {
        var baseUrl = BaseUrl;
        if (baseUrl == null) return null;
        try
        {
            var url = $"{baseUrl}/dl/pwn/{Uri.EscapeDataString(chip)}/manifest.json";
            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            var m = JsonSerializer.Deserialize<ServerManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (m?.Files == null || m.Files.Count == 0) return null;
            foreach (var need in ImagXhciFiles)
            {
                if (!m.Files.Exists(f => string.Equals(f.Name, need, StringComparison.OrdinalIgnoreCase)))
                    return null;
            }
            return m;
        }
        catch
        {
            return null;   // 离线 / 404 / 超时：调用方退回内置包
        }
    }

    private static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static async Task<bool> DownloadFromServerAsync(
        string chip, ServerManifest m, IProgress<string>? progress, CancellationToken ct)
    {
        var baseUrl = BaseUrl;
        if (baseUrl == null) return false;

        var dst = DirFor(ImagXhciId);
        var tmp = dst + ".tmp";
        try
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);

            foreach (var name in ImagXhciFiles)
            {
                ct.ThrowIfCancellationRequested();
                var f = m.Files.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (f == null) return false;

                progress?.Report("正在下载 " + name + "…");
                var url = $"{baseUrl}/dl/pwn/{Uri.EscapeDataString(chip)}/{Uri.EscapeDataString(f.Name)}";
                var bytes = await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                if (f.Size > 0 && bytes.Length != f.Size) return false;
                if (!string.IsNullOrWhiteSpace(f.Sha256) &&
                    !string.Equals(Sha256Hex(bytes), f.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
                await File.WriteAllBytesAsync(Path.Combine(tmp, name), bytes, ct).ConfigureAwait(false);
            }

            // 成功：写元数据再整体替换旧目录
            var meta = ReadBundledMeta() ?? ReadMeta(Path.Combine(dst, MetaFile))
                       ?? new PluginMeta { Id = ImagXhciId, Author = "iMag", Version = "" };
            meta.Id = ImagXhciId;
            meta.Name = string.IsNullOrWhiteSpace(meta.Name) ? ImagXhciId : meta.Name;
            meta.Version = m.Version ?? "";
            meta.Source = "服务器";
            meta.InstalledTicks = DateTime.UtcNow.Ticks;
            File.WriteAllText(Path.Combine(tmp, MetaFile),
                JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

            if (Directory.Exists(dst)) Directory.Delete(dst, true);
            Directory.Move(tmp, dst);
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "服务器下载失败: " + ex.Message);
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            return false;
        }
    }

    /// <summary>已安装时检查服务器版本；版本不同就静默更新（来源改为服务器）。返回是否更新了。</summary>
    public static async Task<bool> TryUpdateFromServerAsync(
        string chip, IProgress<string>? progress, CancellationToken ct = default)
    {
        var cur = GetInstalled(ImagXhciId);
        if (cur == null) return false;

        var m = await FetchServerManifestAsync(chip, ct).ConfigureAwait(false);
        if (m == null) return false;
        if (string.Equals(cur.Version, m.Version, StringComparison.OrdinalIgnoreCase)) return false;

        progress?.Report("正在更新 imagxhci…");
        return await DownloadFromServerAsync(chip, m, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 确保 imagxhci 可用（PwnDFU 装驱动前调用）：
    ///   已安装 → 顺手尝试在线更新（失败不影响）；
    ///   未安装 → 先试服务器下载（卸载后「重新到 pwntool 下载」），离线则退回内置包。
    /// </summary>
    public static async Task<(bool Ok, string Message)> EnsureImagXhciAsync(
        string chip, IProgress<string>? progress, CancellationToken ct = default)
    {
        var cur = GetInstalled(ImagXhciId);
        if (cur != null)
        {
            try { await TryUpdateFromServerAsync(chip, progress, ct).ConfigureAwait(false); } catch { }
            return (true, "");
        }

        var m = await FetchServerManifestAsync(chip, ct).ConfigureAwait(false);
        if (m != null && await DownloadFromServerAsync(chip, m, progress, ct).ConfigureAwait(false))
            return (true, "");

        if (InstallFromBundle())
            return (true, "");

        return (false, "没有可用的 imagxhci 组件");
    }
}
