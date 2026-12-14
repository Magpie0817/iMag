using System;
using System.Text;

namespace iMag.Helpers;

/// <summary>
/// 关键信息掩码：序列号 / IMEI / MAC 地址统一走这里，保证各处露出的是同一套规则。
///
/// 掩码保留头尾、只糊中间，既不影响核对机型/批次（前 4 位），
/// 又能让截图里的人无法直接拿去做保修查询或克隆（中间与尾部是随机段）。
/// 长度不变，掩码后占位宽度与原文一致，表格不会跳格。
/// </summary>
public static class SensitiveMask
{
    private const char Dot = '•';

    /// <summary>按字段类型掩码：MAC 分段、纯数字（IMEI/MEID）、字母数字（序列号）。</summary>
    public static string Mask(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value ?? "";

        var text = value.Trim();
        if (text.Length == 0) return text;

        // MAC：d0:cc:f8:e3:60:f0 → d0:cc:••:••:60:f0（保留前两段 + 后两段）
        if (text.Contains(':'))
        {
            var parts = text.Split(':');
            if (parts.Length >= 4)
            {
                var sb = new StringBuilder(text.Length);
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i > 0) sb.Append(':');
                    if (i < 2 || i >= parts.Length - 2) sb.Append(parts[i]);
                    else sb.Append(new string(Dot, Math.Max(2, parts[i].Length)));
                }
                return sb.ToString();
            }
        }

        // 太短就没法「保留头尾」，整体糊掉
        if (text.Length <= 6) return new string(Dot, text.Length);

        // 序列号 / IMEI：保留前 4 后 4
        const int keep = 4;
        int middle = text.Length - keep * 2;
        return string.Concat(text.AsSpan(0, keep), new string(Dot, middle), text.AsSpan(text.Length - keep));
    }

    /// <summary>这些字段属于关键信息，截图防护与手动开关都按这张表判断。</summary>
    public static bool IsSensitive(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var name = label.Trim();

        return name.Contains("序列号", StringComparison.Ordinal)
            || name.Contains("IMEI", StringComparison.OrdinalIgnoreCase)
            || name.Contains("MEID", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ECID", StringComparison.OrdinalIgnoreCase)
            || name.Contains("UDID", StringComparison.OrdinalIgnoreCase)
            || name.Contains("地址", StringComparison.Ordinal)
            || name.Contains("串号", StringComparison.Ordinal);
    }
}
