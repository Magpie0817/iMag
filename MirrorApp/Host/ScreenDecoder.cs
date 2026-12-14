using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace iMag.MirrorApp;

/// <summary>
/// 设备给的原始字节（现代 iOS 是 PNG，老系统是 TIFF）→ 可直接上屏的位图。
///
/// 用 WIC 解，DecodePixelWidth 让解码器直接按显示宽度出图：
/// 全尺寸解一张 1170×2532 的 BGRA 是 11 MB，按每秒十帧算光解码就把 GC 撑满了。
/// 位图 Freeze 之后可以跨线程，所以解码放在后台线程做，UI 只负责赋值。
/// </summary>
internal static class ScreenDecoder
{
    public static BitmapSource? Decode(byte[] raw, int maxWidth, out int sourceWidth, out int sourceHeight)
    {
        sourceWidth = 0;
        sourceHeight = 0;
        if (raw == null || raw.Length == 0) return null;

        try
        {
            // 第一遍只读文件头拿原始尺寸，不解像素
            using (var probeStream = new MemoryStream(raw, 0, raw.Length, false))
            {
                var probe = BitmapFrame.Create(probeStream,
                    BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                sourceWidth = probe.PixelWidth;
                sourceHeight = probe.PixelHeight;
            }

            if (sourceWidth <= 0 || sourceHeight <= 0) return null;

            var image = new BitmapImage();
            using (var stream = new MemoryStream(raw, 0, raw.Length, false))
            {
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                image.StreamSource = stream;
                if (maxWidth > 0 && sourceWidth > maxWidth)
                    image.DecodePixelWidth = maxWidth;
                image.EndInit();
            }

            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            // 单帧解不出来不算致命：设备解锁动画中会返回半张图，下一帧通常就好了
            HostLog.Write("解码失败：" + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>按魔数判断文件类型，用于决定保存时的扩展名。</summary>
    public static string ExtensionOf(byte[] raw)
    {
        if (raw == null || raw.Length < 4) return ".bin";
        if (raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47) return ".png";
        if (raw[0] == 0x49 && raw[1] == 0x49 && raw[2] == 0x2A && raw[3] == 0x00) return ".tif";
        if (raw[0] == 0x4D && raw[1] == 0x4D && raw[2] == 0x00 && raw[3] == 0x2A) return ".tif";
        if (raw[0] == 0xFF && raw[1] == 0xD8) return ".jpg";
        return ".bin";
    }
}
