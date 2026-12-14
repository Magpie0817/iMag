using System;

namespace iMag.Services;

/// <summary>
/// 硬盘容量文案：把磁盘原始字节数归一到最近的标称容量（127.9 GB → 128 GB）。
///
/// 设备信息页、验机报告、验机比对必须用同一口径：三处各写一份的话，
/// 同一台机器会出现「128 GB」和「127.9 GB」两种值，比对时还会被判成异常。
/// </summary>
public static class CapacityText
{
    // 标称容量档位：8/16/32/64/128/256/512/1T/2T（厂商口径）
    private static readonly long[] StandardGb = { 8, 16, 32, 64, 128, 256, 512, 1024, 2048 };

    public static string Format(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value <= 0) return "—";
        double gb = bytes.Value / 1_000_000_000.0;
        long best = StandardGb[0];
        double bestDiff = double.MaxValue;
        foreach (var s in StandardGb)
        {
            double diff = Math.Abs(gb - s);
            if (diff < bestDiff) { bestDiff = diff; best = s; }
        }
        return best >= 1024 ? $"{best / 1024.0:0.#} TB" : $"{best} GB";
    }

    /// <summary>从字符串形式的原始字节数取标称容量（服务器基线里存的就是字节数）。</summary>
    public static string? FormatFromRaw(string? rawBytes)
    {
        if (string.IsNullOrWhiteSpace(rawBytes) || !long.TryParse(rawBytes.Trim(), out var bytes)) return null;
        var text = Format(bytes);
        return text == "—" ? null : text;
    }
}
