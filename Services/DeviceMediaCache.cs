using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 视频的本机缓存。
///
/// 图片可以只读一小段字节就出缩略图，视频不行：系统解码器和 MediaPlayerElement
/// 都要一个真实文件（还要能随机 seek）。所以视频按需落到这里，键里带 udid + 路径 + 大小 + 修改时间，
/// 同一个视频第二次打开就是本地播放。缓存有总量上限，超了按最久未用的先删。
/// </summary>
public static class DeviceMediaCache
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "media");

    private const long MaxCacheBytes = 3L * 1024 * 1024 * 1024;   // 3 GB

    public static string PathFor(string udid, DevicePhoto photo)
    {
        var key = udid + "|" + photo.Path + "|" + photo.Size + "|" + (photo.Modified?.Ticks ?? 0);
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        var ext = Path.GetExtension(photo.Name);
        if (string.IsNullOrEmpty(ext)) ext = ".mp4";
        return Path.Combine(Root, Convert.ToHexString(hash, 0, 12).ToLowerInvariant() + ext);
    }

    public static string? Find(string udid, DevicePhoto photo)
    {
        try
        {
            var path = PathFor(udid, photo);
            return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 确保视频在本机有完整副本，返回本地路径（失败 null）。
    /// 先写 <c>.part</c> 再改名：中途拔线留下的半截文件不会被当成缓存。
    /// </summary>
    public static async Task<string?> EnsureLocalAsync(string udid, DevicePhoto photo,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var target = PathFor(udid, photo);
        if (File.Exists(target) && new FileInfo(target).Length > 0)
        {
            try { File.SetLastAccessTimeUtc(target, DateTime.UtcNow); } catch { }
            DiagTracer.Trace("照片", $"视频缓存命中 {photo.Name}：{PhotoLibrary.FormatSize(new FileInfo(target).Length)}");
            return target;
        }

        Directory.CreateDirectory(Root);
        var temp = target + ".part";
        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        DiagTracer.Trace("照片", $"视频缓存开始 {photo.Name}：{photo.Path} → {target}");

        bool ok;
        try
        {
            ok = await Task.Run(() => PhotoLibrary.DownloadToFile(udid, photo.Path, temp, (done, total) =>
            {
                ct.ThrowIfCancellationRequested();
                if (total > 0) progress?.Report(Math.Min(1.0, done / (double)total));
            }), ct);
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(temp); } catch { }
            return null;
        }
        catch (Exception ex)
        {
            App.Log("视频缓存失败: " + ex.Message);
            try { File.Delete(temp); } catch { }
            return null;
        }

        if (!ok)
        {
            DiagTracer.Trace("照片", $"视频缓存失败 {photo.Name}：设备没有返回数据");
            try { File.Delete(temp); } catch { }
            return null;
        }

        try
        {
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
            DiagTracer.Trace("照片",
                $"视频缓存完成 {photo.Name}：{PhotoLibrary.FormatSize(new FileInfo(target).Length)}");
            Trim();
            return target;
        }
        catch (Exception ex)
        {
            App.Log("视频缓存落盘失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>超出上限时按「最久未访问」清理。</summary>
    public static void Trim(long maxBytes = MaxCacheBytes)
    {
        try
        {
            if (!Directory.Exists(Root)) return;

            var files = new DirectoryInfo(Root).GetFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.LastAccessTimeUtc)
                .ToList();

            long total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= maxBytes) break;
                try { total -= f.Length; f.Delete(); } catch { }
            }
        }
        catch (Exception ex) { App.Log("清理视频缓存失败（忽略）: " + ex.Message); }
    }

    public static long Clear()
    {
        long freed = 0;
        try
        {
            if (!Directory.Exists(Root)) return 0;
            foreach (var f in new DirectoryInfo(Root).GetFiles("*", SearchOption.TopDirectoryOnly))
            {
                try { freed += f.Length; f.Delete(); } catch { }
            }
        }
        catch { }
        return freed;
    }
}
