using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services.Addons;

/// <summary>服务端的分发清单。字段名跟 JSON 对齐，别改大小写。</summary>
public sealed class MirrorAddonManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
}

/// <summary>
/// 实时屏幕的下载与启动。
///
/// 投屏要用到 libimobiledevice 的原生调用、USB 端口直通和越狱插件的 VNC 通道，
/// 这些不适合随主包一起分发，所以做成了一个独立的程序：
/// 主包只负责按需下载、校验、解压，然后把它拉起来。
///
/// 安装位置固定在 %LOCALAPPDATA%\iMag\Addons\Mirror，与主程序的日志同一个根目录，
/// 出问题时用户能自己找到。
/// </summary>
public static class MirrorAddon
{
    /// <summary>与隐私政策页同一个服务端（Server/php 那一套）。</summary>
    private const string ServerBase = "http://154.12.39.49:8090";
    private const string ManifestUrl = ServerBase + "/dl/mirror/manifest.json";
    private const string FileBase = ServerBase + "/dl/mirror/";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "iMag", "Addons", "Mirror");

    public static string ExePath => Path.Combine(Root, "iMag.Mirror.exe");

    /// <summary>一套完整程序必须有的文件。少一个都说明目录是残的。</summary>
    private static readonly string[] RequiredFiles =
    {
        "iMag.Mirror.exe",
        "iMobileDevice-net.dll",
        "imobiledevice.dll",
        "usbmuxd.dll",
        "plist.dll",
        "version.txt",
    };

    /// <summary>
    /// 装好且完整。只看 exe 在不在不够 —— 更新中断会留下一个只剩 exe 的空壳，
    /// 那种状态下拉起来必然报「找不到程序集」，不如当作没装、重下一遍。
    /// </summary>
    public static bool IsInstalled
    {
        get
        {
            foreach (string name in RequiredFiles)
                if (!File.Exists(Path.Combine(Root, name))) return false;
            return true;
        }
    }

    /// <summary>目录还在但内容不全，需要重新下载。</summary>
    public static bool IsDamaged => !IsInstalled && File.Exists(ExePath);

    /// <summary>已安装的版本号（没装或读不到就是空）。</summary>
    public static string InstalledVersion
    {
        get
        {
            try
            {
                string file = Path.Combine(Root, "version.txt");
                return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
            }
            catch { return ""; }
        }
    }

    /// <summary>
    /// 确保本机有一个可用的副本：没装就下载，装过但服务端有新版本就更新。
    ///
    /// 服务端连不上时，只要本地已经装过就照常放行 —— 投屏是本地能力，
    /// 不该因为服务器打不开就用不了。
    /// </summary>
    public static async Task EnsureInstalledAsync(
        IProgress<string>? status, IProgress<double>? progress, CancellationToken ct)
    {
        status?.Report("正在获取版本信息…");

        var manifest = await FetchManifestAsync(ct).ConfigureAwait(false);

        if (manifest == null)
        {
            if (IsInstalled)
            {
                App.Log("实时屏幕：取不到分发清单，使用本机已有的 " + InstalledVersion);
                return;
            }
            if (IsDamaged)
                throw new InvalidOperationException("本机的投屏程序不完整，需要联网重新下载一次。请检查网络后重试。");
            throw new InvalidOperationException("连不上服务器，暂时无法下载。请检查网络后重试。");
        }

        if (IsInstalled && string.Equals(InstalledVersion, manifest.Version, StringComparison.OrdinalIgnoreCase))
        {
            App.Log("实时屏幕：本机已是 " + manifest.Version + "，直接用");
            return;
        }

        if (IsDamaged)
            App.Log("实时屏幕：本机安装不完整，重新下载 " + manifest.Version);

        await DownloadAsync(manifest, status, progress, ct).ConfigureAwait(false);
    }

    private static async Task<MirrorAddonManifest?> FetchManifestAsync(CancellationToken ct)
    {
        try
        {
            // 清单只有几百字节，超时短一点：网络不通时用户马上就能看到「用本机版本继续」
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));

            string json = await Http.GetStringAsync(ManifestUrl, cts.Token).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<MirrorAddonManifest>(json);
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.File))
            {
                App.Log("实时屏幕：分发清单内容不完整");
                return null;
            }
            return manifest;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            App.Log("实时屏幕：取分发清单超时");
            return null;
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：取分发清单失败 " + ex.Message);
            return null;
        }
    }

    private static async Task DownloadAsync(
        MirrorAddonManifest manifest, IProgress<string>? status, IProgress<double>? progress, CancellationToken ct)
    {
        string url = FileBase + manifest.File;
        string temp = Path.Combine(Path.GetTempPath(), "iMagMirror-" + Guid.NewGuid().ToString("N") + ".zip");

        status?.Report("正在下载投屏程序…");
        App.Log($"实时屏幕：开始下载 {url}");

        try
        {
            long total = manifest.Size;
            long received = 0;

            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (total <= 0) total = response.Content.Headers.ContentLength ?? 0;

                using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;

                    if (total > 0)
                        progress?.Report(Math.Min(1.0, (double)received / total));
                }
            }

            // 清单里的 size 只是参考值，真正管用的是 sha256：服务器换过包、清单没跟着换时，
            // 大小会对不上，但内容本身是好的。先记一笔，别拿它当拦路虎。
            if (manifest.Size > 0 && received != manifest.Size)
                App.Log($"实时屏幕：清单写的 {manifest.Size:N0} 字节，实际收到 {received:N0} 字节，以 sha256 为准");

            if (!string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                status?.Report("正在校验…");
                string actual = await Task.Run(() => Sha256Of(temp), ct).ConfigureAwait(false);
                if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    App.Log($"实时屏幕：校验不通过，清单 {manifest.Sha256}，实际 {actual}");
                    throw new InvalidDataException("安装包和服务器上的清单对不上，可能刚更新过，请稍后再试一次");
                }
            }
            else if (manifest.Size > 0 && received != manifest.Size)
            {
                throw new InvalidDataException($"下载不完整（{received:N0} / {manifest.Size:N0} 字节）");
            }

            status?.Report("正在安装…");
            Install(manifest, temp);
            App.Log("实时屏幕：已安装 " + manifest.Version + " 到 " + Root);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    /// <summary>
    /// 先解压到旁边的临时目录，再把旧目录整个挪开、换上新的。
    ///
    /// 关键是**不能直接删旧目录**：程序还在跑时 exe 删不掉，而 Directory.Delete 是逐个文件删的，
    /// 删到一半抛异常，剩下一个只有 exe、没有任何 dll 的空壳 —— 下次点按钮就是
    /// 「找不到程序集 iMobileDevice-net」，看起来像文件丢了，其实是自己删的。
    /// 改目录名只动目录项，不碰里面的文件，要么整个成功要么整个失败。
    /// </summary>
    private static void Install(MirrorAddonManifest manifest, string zipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Root)!);

        string staging = Root + ".new";
        string previous = Root + ".old";

        TryDelete(staging);
        TryDelete(previous);       // 上一轮没删掉的残留，能删就删

        ZipFile.ExtractToDirectory(zipPath, staging);
        if (!File.Exists(Path.Combine(staging, "iMag.Mirror.exe")))
            throw new InvalidDataException("压缩包里没有主程序");

        File.WriteAllText(Path.Combine(staging, "version.txt"), manifest.Version);

        if (Directory.Exists(Root))
        {
            try
            {
                Directory.Move(Root, previous);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                TryDelete(staging);
                throw new InvalidOperationException("实时屏幕正在运行，请先关掉它的窗口再试。");
            }
        }

        Directory.Move(staging, Root);

        // 旧目录里可能还压着一份正在运行的 exe，删不掉就先留着，下次安装前会再试
        TryDelete(previous);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：清不掉 " + path + "，" + ex.Message);
        }
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>拉起投屏程序，把要看的设备告诉它。</summary>
    public static void Launch(string udid)
    {
        if (!IsInstalled)
            throw new InvalidOperationException("投屏程序的文件不完整，需要重新下载一次。");

        var psi = new ProcessStartInfo(ExePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Root,
        };
        psi.ArgumentList.Add("--udid");
        psi.ArgumentList.Add(udid ?? "");

        Process.Start(psi);
        App.Log("实时屏幕：已启动 " + ExePath + "（" + udid + "）");
    }
}
