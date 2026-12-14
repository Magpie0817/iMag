using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace iMag.Services.Signing;

/// <summary>
/// 把字典树写回 XML plist。
///
/// 签名时要改 Info.plist（Bundle ID / 显示名 / 版本）并把描述文件里的 Entitlements
/// 编成 blob —— 两者都需要「写」plist。原来工程的 <see cref="BinaryPlist"/> 只负责读，
/// 这里补上写：**一律写成 XML**（iOS 对 XML / 二进制的 Info.plist 一视同仁），
/// 省掉二进制 plist 的编码器，也便于出问题时人眼直接看。
/// </summary>
public static class PlistWriter
{
    /// <summary>序列化成带 XML 声明与 DOCTYPE 的完整 plist 字节（UTF-8，无 BOM）。</summary>
    public static byte[] ToXml(object? value)
    {
        var sb = new StringBuilder(2048);
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" ");
        sb.Append("\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n");
        Write(sb, value, 0);
        sb.Append("</plist>\n");
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    public static string ToXmlText(object? value)
        => new UTF8Encoding(false).GetString(ToXml(value));

    private static void Write(StringBuilder sb, object? value, int depth)
    {
        var pad = new string('\t', depth);
        switch (value)
        {
            case null:
                sb.Append(pad).Append("<string></string>\n");
                return;

            case string s:
                sb.Append(pad).Append("<string>").Append(Escape(s)).Append("</string>\n");
                return;

            case bool b:
                sb.Append(pad).Append(b ? "<true/>\n" : "<false/>\n");
                return;

            case byte[] data:
                sb.Append(pad).Append("<data>").Append(Convert.ToBase64String(data)).Append("</data>\n");
                return;

            case DateTime dt:
                sb.Append(pad).Append("<date>")
                  .Append(dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
                  .Append("</date>\n");
                return;

            case DateTimeOffset dto:
                sb.Append(pad).Append("<date>")
                  .Append(dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
                  .Append("</date>\n");
                return;

            case double d:
                sb.Append(pad).Append("<real>")
                  .Append(d.ToString("R", CultureInfo.InvariantCulture)).Append("</real>\n");
                return;

            case float f:
                sb.Append(pad).Append("<real>")
                  .Append(f.ToString("R", CultureInfo.InvariantCulture)).Append("</real>\n");
                return;

            case byte or sbyte or short or ushort or int or uint or long or ulong:
                sb.Append(pad).Append("<integer>")
                  .Append(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture))
                  .Append("</integer>\n");
                return;

            case IDictionary<string, object?> dict:
                sb.Append(pad).Append("<dict>\n");
                foreach (var kv in dict)
                {
                    sb.Append(pad).Append('\t').Append("<key>").Append(Escape(kv.Key)).Append("</key>\n");
                    Write(sb, kv.Value, depth + 1);
                }
                sb.Append(pad).Append("</dict>\n");
                return;

            case IDictionary legacyDict:
                sb.Append(pad).Append("<dict>\n");
                foreach (DictionaryEntry entry in legacyDict)
                {
                    sb.Append(pad).Append('\t').Append("<key>")
                      .Append(Escape(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""))
                      .Append("</key>\n");
                    Write(sb, entry.Value, depth + 1);
                }
                sb.Append(pad).Append("</dict>\n");
                return;

            case IEnumerable list:
                sb.Append(pad).Append("<array>\n");
                foreach (var item in list) Write(sb, item, depth + 1);
                sb.Append(pad).Append("</array>\n");
                return;

            default:
                // 兜底：当成字符串，总比抛异常把整个签名流程打断好
                sb.Append(pad).Append("<string>").Append(Escape(value.ToString() ?? "")).Append("</string>\n");
                return;
        }
    }

    private static string Escape(string s)
    {
        if (s.IndexOfAny(new[] { '&', '<', '>', '"', '\'' }) < 0) return s;
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
