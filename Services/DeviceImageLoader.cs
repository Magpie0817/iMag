using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace iMag.Services;

/// <summary>
/// 设备渲染图（appledb.dev）的统一加载入口：落盘缓存 + 超时重试 + 失败冷却。
///
/// 为什么要有这一层：
///   · 图是 CDN 上的静态资源，同一机型一辈子不变，下过一次就该落盘 ——
///     之前每次生成分享图都重新走网络，首次 TLS 握手一超时就退回机身轮廓
///     （真机日志：「下载设备渲染图失败：HttpClient.Timeout 8 秒」）；
///   · 引导页、分享图、推荐图用的是同一个地址，各自写一份下载逻辑只会修一处漏两处；
///   · 断网时不要每次都干等超时：失败过的地址记 10 分钟内不再请求。
///
/// 线程要求：会创建 <see cref="BitmapImage"/>，必须在 UI 线程调用。
/// </summary>
public static class DeviceImageLoader
{
    /// <summary>超时：首次 TLS 握手 + 跨洋 CDN 经常超过 8 秒，原来那个 8 秒太紧。</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly HttpClient Http = CreateHttp();

    /// <summary>最多同时下 2 张：引导页 + 分享图并发时别互相抢带宽。</summary>
    private static readonly SemaphoreSlim Gate = new(2, 2);

    /// <summary>失败过的地址 → 冷却到什么时候（内存级，进程重启即清）。</summary>
    private static readonly Dictionary<string, DateTime> FailUntil = new(StringComparer.OrdinalIgnoreCase);

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = Timeout };
        try { ClientInfo.Apply(http); } catch { }
        return http;
    }

    /// <summary>取图片字节（先磁盘缓存，再网络）。失败返回 null。</summary>
    public static async Task<byte[]?> GetBytesAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        // 随包内置的渲染图（appledb 没有收录的老机型）：直接读应用包，不走网络也不进磁盘缓存
        if (url!.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase))
            return await ReadPackagedAsync(url).ConfigureAwait(false);

        if (TryReadCache(url!, out var cached)) return cached;

        lock (FailUntil)
        {
            if (FailUntil.TryGetValue(url!, out var until) && until > DateTime.UtcNow)
            {
                DiagTracer.Trace("图片", $"{url} 刚失败过，本次跳过网络请求");
                return null;
            }
        }

        var bytes = await DownloadAsync(url!, ct).ConfigureAwait(false);
        if (bytes == null)
        {
            lock (FailUntil) FailUntil[url!] = DateTime.UtcNow.AddMinutes(10);
            return null;
        }

        lock (FailUntil) FailUntil.Remove(url!);
        SaveCache(url!, bytes);
        return bytes;
    }

    /// <summary>下载并解码成位图。失败返回 null（调用方回退图标 / 机身轮廓）。UI 线程调用。</summary>
    public static async Task<BitmapImage?> GetAsync(string? url, CancellationToken ct = default)
    {
        var bytes = await GetBytesAsync(url, ct).ConfigureAwait(true);
        return bytes == null ? null : await DecodeAsync(bytes).ConfigureAwait(true);
    }

    /// <summary>读取随包内置的图片（ms-appx:///）。</summary>
    private static async Task<byte[]?> ReadPackagedAsync(string url)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(new Uri(url));
            var buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
            var bytes = new byte[buffer.Length];
            using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer))
                reader.ReadBytes(bytes);
            return bytes.Length > 8 && LooksLikeImage(bytes) ? bytes : null;
        }
        catch (Exception ex)
        {
            App.Log("读取内置设备图失败: " + ex.Message);
            return null;
        }
    }

    private static async Task<byte[]?> DownloadAsync(string url, CancellationToken ct)
    {
        try { await Gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }

        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (ct.IsCancellationRequested) return null;
                try
                {
                    var bytes = await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                    if (bytes.Length > 8 && LooksLikeImage(bytes)) return bytes;
                    App.Log($"设备图：{url} 返回的不是图片（{bytes.Length} 字节），放弃");
                    return null;
                }
                catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested)
                {
                    // 超时 / 连接被重置：换一次请求再试（第二次失败就走冷却）
                    DiagTracer.Trace("图片", $"下载 {url} 第 1 次失败，重试：{ex.Message}");
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    App.Log("设备图：下载失败（改用图标）: " + ex.Message);
                    return null;
                }
            }
            return null;
        }
        finally { Gate.Release(); }
    }

    /// <summary>PNG 或 JPEG 都算。</summary>
    public static bool LooksLikeImage(byte[] b)
        => (b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)   // PNG
        || (b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF);                  // JPEG

    /// <summary>
    /// 字节 → 位图。不要用 AsStreamForWrite 包一层再 using：
    /// 那个包装器释放时会把底层的 InMemoryRandomAccessStream 一起关掉，
    /// 后续 SetSourceAsync / Seek 就会抛 ObjectDisposedException（日志里的「对象已释放」）。
    /// </summary>
    public static async Task<BitmapImage?> DecodeAsync(byte[] bytes)
    {
        if (bytes.Length == 0) return null;

        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();   // 断开后释放 writer 不会连带关闭 stream
        }
        stream.Seek(0);

        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        return bmp;
    }

    // ---------------------------------------------------------------- 缓存

    /// <summary>设备图本地缓存目录。文件名用地址的哈希，避免机型名里的空格/斜杠变成非法文件名。</summary>
    private static string CacheDir
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "iMag", "devices");

    private static string CachePath(string url)
    {
        // FNV-1a 32 位：够短、稳定，不需要引 System.Security.Cryptography
        uint hash = 2166136261;
        foreach (char c in url) { hash ^= c; hash *= 16777619; }
        return Path.Combine(CacheDir, hash.ToString("x8") + ".img");
    }

    private static bool TryReadCache(string url, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        try
        {
            var path = CachePath(url);
            if (!File.Exists(path)) return false;
            var data = File.ReadAllBytes(path);
            if (data.Length <= 8 || !LooksLikeImage(data)) return false;
            bytes = data;
            return true;
        }
        catch { return false; }
    }

    private static void SaveCache(string url, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllBytes(CachePath(url), bytes);
        }
        catch (Exception ex) { App.Log("写设备图缓存失败（忽略）: " + ex.Message); }
    }
}
