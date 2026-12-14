using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace iMag.Services;

/// <summary>
/// 缩略图缓存。
///
/// 为什么要缓存：设备上的照片动辄 3~8 MB，网格里一次显示几十张，光靠 AFC 现读会明显卡顿。
/// 这里把每张图压到 180px 的 PNG 存在本机缓存目录（几 KB），第二次进相册就是瞬开 ——
/// 这就是「像挂载了设备」而不是「先把照片全下载下来」的关键：
/// **原图永远留在手机上，本机只留缩略图**，导出 / 预览时才按需读原文件。
/// </summary>
public static class ThumbnailCache
{
    private const int TargetPx = 180;

    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "thumbs");

    /// <summary>缓存文件路径（同一台设备的同一个文件，大小/时间没变就一直命中）。</summary>
    public static string PathFor(string udid, DevicePhoto p)
    {
        var key = udid + "|" + p.Path + "|" + p.Size + "|" +
                  (p.Modified?.Ticks ?? 0).ToString();
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        var name = Convert.ToHexString(hash, 0, 10).ToLowerInvariant() + ".png";
        return Path.Combine(Root, name);
    }

    /// <summary>
    /// 原文件字节数记在缩略图旁边（同名 .size）。
    ///
    /// 为什么要它：列表阶段故意不逐文件问设备（几千次 AFC 往返），体积是读缩略图时
    /// 顺手从字节数拿到的。缓存命中时不再读原图，就没有「顺手」这个机会了 ——
    /// 卡片会一直停在「读取中…」。把体积落成一个小文本，命中缓存也能直接显示。
    /// </summary>
    private static string SizePathFor(string thumbPath) => Path.ChangeExtension(thumbPath, ".size");

    /// <summary>取缓存里记的原文件字节数；没有记录（旧缓存）返回 null。</summary>
    public static long? TryGetSourceSize(string udid, DevicePhoto p)
    {
        try
        {
            var meta = SizePathFor(PathFor(udid, p));
            if (!File.Exists(meta)) return null;
            return long.TryParse(File.ReadAllText(meta).Trim(), out var n) && n > 0 ? n : null;
        }
        catch { return null; }
    }

    private static void SaveSourceSize(string thumbPath, long bytes)
    {
        if (bytes <= 0) return;
        try { File.WriteAllText(SizePathFor(thumbPath), bytes.ToString()); }
        catch { /* 写不进去只是回退成「读一次原图」，不影响功能 */ }
    }

    /// <summary>只查缓存，不读设备（用于快速铺满网格）。</summary>
    public static BitmapImage? TryGet(string udid, DevicePhoto p)
    {
        try
        {
            var path = PathFor(udid, p);
            if (!File.Exists(path)) return null;
            return new BitmapImage(new Uri(path));
        }
        catch { return null; }
    }

    /// <summary>
    /// 用刚读到的原始字节生成缩略图并落盘。
    /// 解码失败（HEIC 没装 HEIF 扩展、文件损坏）返回 null，界面用占位图标兜底。
    /// </summary>
    public static async Task<BitmapImage?> CreateAsync(string udid, DevicePhoto p, byte[] bytes)
    {
        // 字节已经读到了，顺手把体积记下来（老的缓存文件也借此补上）
        SaveSourceSize(PathFor(udid, p), bytes.Length);

        var cached = TryGet(udid, p);
        if (cached != null) return cached;

        try
        {
            using var src = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(src))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            src.Seek(0);

            var image = await SaveThumbnailAsync(src, PathFor(udid, p));
            if (image == null)
            {
                DiagTracer.Trace("照片", $"缩略图编码失败 {p.Name}（{p.Extension}，源 {PhotoLibrary.FormatSize(bytes.Length)}）");
                App.Log($"缩略图解码失败 {p.Name}（{p.Extension}，{bytes.Length} 字节）");
            }
            return image;
        }
        catch (Exception ex)
        {
            // 这条必须落到 diag.log：解码失败和「读不到字节」在界面上长得一模一样（都是占位图），
            // 只有日志能区分是 AFC 没给出数据，还是 WIC 解不了这个格式。
            DiagTracer.Trace("照片", $"缩略图生成失败 {p.Name}: {ex.Message}");
            App.Log($"缩略图解码失败 {p.Name}（{p.Extension}，{bytes.Length} 字节，HResult=0x{ex.HResult:X8}）: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 视频封面。视频不是图片：BitmapDecoder 直接喂 mp4/mov 会失败，必须走媒体管线。
    /// ① 先要系统缩略图（最快，直接用 Shell 的解码器）；
    /// ② 拿不到再让 MediaClip 抽第 1 秒的一帧（对没有缩略图提供程序的容器有效）。
    /// 两条都失败（典型：没装 HEVC 扩展）返回 null，网格里显示视频占位图标而不是「读不出」。
    /// </summary>
    public static async Task<BitmapImage?> CreateVideoAsync(string udid, DevicePhoto p, string localPath)
    {
        var cached = TryGet(udid, p);
        if (cached != null) return cached;

        StorageFile file;
        try { file = await StorageFile.GetFileFromPathAsync(localPath); }
        catch (Exception ex)
        {
            App.Log($"视频封面：打不开本地缓存 {p.Name}: {ex.Message}");
            return null;
        }

        var dest = PathFor(udid, p);
        try { SaveSourceSize(dest, new FileInfo(localPath).Length); } catch { }

        try
        {
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.VideosView, 320, ThumbnailOptions.ResizeThumbnail);
            if (thumb != null && thumb.Size > 0)
            {
                var image = await SaveThumbnailAsync(thumb, dest);
                if (image != null)
                {
                    DiagTracer.Trace("照片",
                        $"视频封面（系统缩略图）{p.Name}：{PhotoLibrary.FormatSize((long)thumb.Size)} → 180px");
                    return image;
                }
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("照片", $"视频系统缩略图失败 {p.Name}: {ex.Message}");
        }

        try
        {
            // 抽帧要用 MediaComposition：MediaClip 本身没有 GetThumbnailAsync
            var clip = await MediaClip.CreateFromFileAsync(file);
            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            var at = composition.Duration > TimeSpan.FromSeconds(1.5)
                ? TimeSpan.FromSeconds(1)
                : TimeSpan.Zero;

            using var frame = await composition.GetThumbnailAsync(at, 320, 320, VideoFramePrecision.NearestFrame);
            if (frame != null && frame.Size > 0)
            {
                var image = await SaveThumbnailAsync(frame, dest);
                if (image != null)
                {
                    DiagTracer.Trace("照片",
                        $"视频封面（抽帧 {at.TotalSeconds:0.#}s）{p.Name}：{PhotoLibrary.FormatSize((long)frame.Size)} → 180px");
                    return image;
                }
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("照片", $"视频抽帧失败 {p.Name}: {ex.Message}");
            App.Log($"视频封面失败 {p.Name}（{p.Extension}）: {ex.Message}");
        }

        return null;
    }

    /// <summary>把任意图片流压成 180px 的 PNG 落盘并返回可绑定的图（失败 null）。</summary>
    private static async Task<BitmapImage?> SaveThumbnailAsync(IRandomAccessStream source, string destPath)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            try { source.Seek(0); } catch { }   // 有些缩略图流不可 seek，交给解码器从头读

            var decoder = await BitmapDecoder.CreateAsync(source);
            uint w = decoder.PixelWidth, h = decoder.PixelHeight;
            if (w == 0 || h == 0) return null;

            double scale = Math.Min(1.0, TargetPx / (double)Math.Max(Math.Min(w, h), 1));
            uint outW = (uint)Math.Max(1, Math.Round(w * scale));
            uint outH = (uint)Math.Max(1, Math.Round(h * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = outW,
                ScaledHeight = outH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            using var outStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();

            outStream.Seek(0);
            int size = (int)outStream.Size;
            if (size <= 0) return null;

            var buf = new byte[size];
            using (var reader = new DataReader(outStream))
            {
                await reader.LoadAsync((uint)size);
                reader.ReadBytes(buf);
                reader.DetachStream();
            }

            Directory.CreateDirectory(Root);
            await File.WriteAllBytesAsync(destPath, buf);

            // 解码链路的完整细节：原图尺寸 → 缩略尺寸、PNG 体积、耗时、缓存文件名。
            // 「缩略图糊/黑/出不来」时这一行就能判断是解码缩放的问题还是源数据的问题。
            DiagTracer.Trace("照片",
                $"缩略图：{w}×{h} → {outW}×{outH}，PNG {PhotoLibrary.FormatSize(size)}，" +
                $"{sw.ElapsedMilliseconds} ms → {Path.GetFileName(destPath)}");
            return new BitmapImage(new Uri(destPath));
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("照片", $"缩略图落盘失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>清掉所有缩略图缓存（设置页里的「清理缓存」用得上）。</summary>
    public static long Clear()
    {
        long freed = 0;
        try
        {
            if (!Directory.Exists(Root)) return 0;
            foreach (var f in Directory.EnumerateFiles(Root, "*.png"))
            {
                try { freed += new FileInfo(f).Length; File.Delete(f); } catch { }
                try { File.Delete(SizePathFor(f)); } catch { }
            }
        }
        catch { }
        return freed;
    }
}
