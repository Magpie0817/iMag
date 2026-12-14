using System;
using System.Globalization;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 从图片文件头里取「拍摄时间」（EXIF DateTimeOriginal）。
///
/// 只做一件事、只认少数格式，因为它的用途是**兜底**：设备上的 st_mtime 拿不到时，
/// 照片的真实拍摄时间仍然能显示，而不是一律「时间未知」。
///
/// 支持 JPEG（APP1/Exif）与 TIFF/DNG（TIFF 头），HEIF/HEIC 的 EXIF 在 meta 盒里、
/// 要顺着 iloc 取片段，代价远大于收益 —— 这类文件继续用系统时间。
/// 所有解析都做边界检查并 try/catch：这里抛异常会打断整批照片的补全。
/// </summary>
internal static class ExifDate
{
    public static DateTime? Read(byte[] data)
    {
        if (data == null || data.Length < 12) return null;
        try
        {
            if (data[0] == 0xFF && data[1] == 0xD8) return FromJpeg(data);
            if (IsTiff(data, 0)) return FromTiff(data, 0);
            // HEIC / HEIF：ftyp 盒里的 brand 是 heic/heix/mif1…
            if (data.Length > 12 && data[4] == 'f' && data[5] == 't' && data[6] == 'y' && data[7] == 'p')
                return null;
        }
        catch { }
        return null;
    }

    // ---------------------------------------------------------------- JPEG

    private static DateTime? FromJpeg(byte[] data)
    {
        int pos = 2;
        while (pos + 4 < data.Length)
        {
            if (data[pos] != 0xFF) { pos++; continue; }

            byte marker = data[pos + 1];
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { pos += 2; continue; }
            if (marker == 0xD9 || marker == 0xDA) break;      // 图像数据开始，后面没有 EXIF 了

            int len = (data[pos + 2] << 8) | data[pos + 3];
            if (len < 2 || pos + 2 + len > data.Length) break;

            if (marker == 0xE1 && len >= 8 &&
                data[pos + 4] == 'E' && data[pos + 5] == 'x' && data[pos + 6] == 'i' &&
                data[pos + 7] == 'f' && data[pos + 8] == 0 && data[pos + 9] == 0)
            {
                return FromTiff(data, pos + 10);
            }
            pos += 2 + len;
        }
        return null;
    }

    // ---------------------------------------------------------------- TIFF / EXIF

    private static bool IsTiff(byte[] d, int at)
        => at + 8 <= d.Length &&
           ((d[at] == 'I' && d[at + 1] == 'I' && d[at + 2] == 42 && d[at + 3] == 0) ||
            (d[at] == 'M' && d[at + 1] == 'M' && d[at + 2] == 0 && d[at + 3] == 42));

    private static DateTime? FromTiff(byte[] d, int at)
    {
        if (!IsTiff(d, at)) return null;
        bool little = d[at] == 'I';
        uint ifd = ReadU32(d, at + 4, little);
        if (ifd == 0 || at + ifd + 2 > d.Length) return null;

        DateTime? fallback = null;      // DateTime（0x0132）
        uint exifIfd = 0;

        int p = at + (int)ifd;
        int count = ReadU16(d, p, little);
        for (int i = 0; i < count; i++)
        {
            int e = p + 2 + i * 12;
            if (e + 12 > d.Length) break;

            int tag = ReadU16(d, e, little);
            int type = ReadU16(d, e + 2, little);
            uint n = ReadU32(d, e + 4, little);

            if (tag == 0x8769) exifIfd = ReadU32(d, e + 8, little);
            else if (tag == 0x0132 && type == 2) fallback = ParseStamp(ReadAscii(d, at, e, n, little));
        }

        if (exifIfd != 0 && at + exifIfd + 2 <= d.Length)
        {
            int q = at + (int)exifIfd;
            int exifCount = ReadU16(d, q, little);
            for (int i = 0; i < exifCount; i++)
            {
                int e = q + 2 + i * 12;
                if (e + 12 > d.Length) break;

                int tag = ReadU16(d, e, little);
                int type = ReadU16(d, e + 2, little);
                uint n = ReadU32(d, e + 4, little);
                if (tag != 0x9003 || type != 2) continue;

                var stamp = ParseStamp(ReadAscii(d, at, e, n, little));
                if (stamp.HasValue) return stamp;
            }
        }

        return fallback;
    }

    /// <summary>ASCII 值：count ≤ 4 时直接内联在条目的值字段里，否则在文件别处。</summary>
    private static string ReadAscii(byte[] d, int tiffBase, int entry, uint count, bool little)
    {
        if (count == 0 || count > 64) return "";
        uint offset = ReadU32(d, entry + 8, little);
        int start = count <= 4 ? entry + 8 : tiffBase + (int)offset;
        if (start < 0 || start + (int)count > d.Length) return "";
        return Encoding.ASCII.GetString(d, start, (int)count).TrimEnd('\0', ' ');
    }

    private static DateTime? ParseStamp(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        // 标准写法 "2024:05:01 18:30:00"；少数机器用 "-" 或 "." 分隔
        s = s.Trim();
        string norm = s.Length >= 19
            ? s.Substring(0, 4) + "-" + s.Substring(5, 2) + "-" + s.Substring(8, 2) + " " + s.Substring(11, 8)
            : s;
        if (DateTime.TryParse(norm, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) &&
            dt.Year >= 1990 && dt.Year <= 2100)
            return dt;
        return null;
    }

    private static int ReadU16(byte[] d, int at, bool little)
    {
        if (at < 0 || at + 2 > d.Length) return 0;
        return little ? d[at] | (d[at + 1] << 8) : (d[at] << 8) | d[at + 1];
    }

    private static uint ReadU32(byte[] d, int at, bool little)
    {
        if (at < 0 || at + 4 > d.Length) return 0;
        return little
            ? (uint)(d[at] | (d[at + 1] << 8) | (d[at + 2] << 16) | (d[at + 3] << 24))
            : (uint)((d[at] << 24) | (d[at + 1] << 16) | (d[at + 2] << 8) | d[at + 3]);
    }
}
