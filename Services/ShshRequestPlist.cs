using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Xml.Linq;

namespace iMag.Services;

/// <summary>
/// 只针对 SHSH/BuildManifest 实际用到的 XML plist 类型：
/// dict、array、data、string、integer、true、false、real、date。
/// </summary>
internal static class ShshRequestPlist
{
    public static IEnumerable<(string Key, XElement Value)> DictEntries(XElement dict)
    {
        List<XElement> children = dict.Elements().ToList();
        for (int i = 0; i < children.Count;)
        {
            if (children[i].Name.LocalName != "key")
            {
                i++;
                continue;
            }

            if (i + 1 >= children.Count)
            {
                yield break;
            }

            yield return (children[i].Value, children[i + 1]);
            i += 2;
        }
    }

    public static XElement? Find(XElement dict, string key)
    {
        foreach ((string entryKey, XElement value) in DictEntries(dict))
        {
            if (entryKey == key)
            {
                return value;
            }
        }

        return null;
    }

    public static byte[] ReadData(XElement value)
    {
        if (value.Name.LocalName != "data")
        {
            throw new InvalidDataException("期望 <data>，实际为 <" + value.Name.LocalName + ">");
        }

        return Convert.FromBase64String(value.Value);
    }

    public static string? ReadString(XElement? value)
    {
        return value?.Name.LocalName == "string" ? value.Value : null;
    }

    public static XElement NewData(byte[] bytes)
    {
        return new XElement("data", Convert.ToBase64String(bytes));
    }

    public static XElement NewString(string value)
    {
        return new XElement("string", value);
    }

    public static XElement NewDict(params (string Key, XElement Value)[] entries)
    {
        XElement dict = new("dict");
        foreach ((string key, XElement value) in entries)
        {
            dict.Add(new XElement("key", key));
            dict.Add(value);
        }

        return dict;
    }

    public static XElement RootDict(string xml)
    {
        XDocument document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        XElement? dict = document.Root?.Element("dict");
        if (dict is null)
        {
            throw new InvalidDataException("plist 中没有顶层 <dict>");
        }

        return dict;
    }

    /// <summary>
    /// 生成忽略字典字段顺序和 XML 空白差异的规范化字符串，用于验证两份 plist 内容一致。
    /// </summary>
    public static string Canonical(XElement value)
    {
        switch (value.Name.LocalName)
        {
            case "dict":
            {
                IEnumerable<string> entries = DictEntries(value)
                    .Select(entry =>
                        JsonSerializer.Serialize(entry.Key) + "=" + Canonical(entry.Value))
                    .OrderBy(entry => entry, StringComparer.Ordinal);
                return "dict{" + string.Join(",", entries) + "}";
            }
            case "array":
                return "array[" +
                       string.Join(",", value.Elements().Select(Canonical)) +
                       "]";
            case "data":
                return "data:" + Convert.ToBase64String(Convert.FromBase64String(value.Value));
            case "string":
                return "string:" + JsonSerializer.Serialize(value.Value);
            case "integer":
                return "integer:" + value.Value.Trim();
            case "real":
                return "real:" + value.Value.Trim();
            case "date":
                return "date:" + value.Value.Trim();
            case "true":
                return "true";
            case "false":
                return "false";
            default:
                return value.Name.LocalName + ":" + JsonSerializer.Serialize(value.Value);
        }
    }

    public static IReadOnlyList<string> DifferentTopLevelKeys(XElement left, XElement right)
    {
        Dictionary<string, XElement> leftEntries = DictEntries(left)
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        Dictionary<string, XElement> rightEntries = DictEntries(right)
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

        List<string> differences = new();
        foreach (string key in leftEntries.Keys
                     .Union(rightEntries.Keys, StringComparer.Ordinal)
                     .OrderBy(key => key, StringComparer.Ordinal))
        {
            if (!leftEntries.TryGetValue(key, out XElement? leftValue) ||
                !rightEntries.TryGetValue(key, out XElement? rightValue) ||
                Canonical(leftValue) != Canonical(rightValue))
            {
                differences.Add(key);
            }
        }

        return differences;
    }

    /// <summary>
    /// 按照 Cydia TSS 返回的 SHSH/plist 版式输出：
    /// 制表符缩进、字典键排序、UTF-8 声明。普通组件 Base64 每 60 字符换行，
    /// 顶层 APTicket 每 68 字符换行，与 Cydia/设备参考文件一致。
    /// </summary>
    public static string ToCydiaXml(XElement plist, bool trailingNewline = false)
    {
        XElement? rootValue = plist.Elements().FirstOrDefault();
        if (rootValue is null)
        {
            throw new InvalidDataException("plist 中没有值节点");
        }

        StringBuilder builder = new();
        builder.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        builder.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                       "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        builder.Append("<plist version=\"1.0\">\n");
        AppendValue(builder, rootValue, 0, null);
        builder.Append("</plist>");
        if (trailingNewline)
        {
            builder.Append('\n');
        }

        return builder.ToString();
    }

    private static void AppendValue(
        StringBuilder builder,
        XElement value,
        int depth,
        string? keyName)
    {
        string indent = new('\t', depth);
        switch (value.Name.LocalName)
        {
            case "dict":
                builder.Append(indent).Append("<dict>\n");
                foreach ((string key, XElement entryValue) in DictEntries(value)
                             .OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    builder.Append(indent)
                        .Append('\t')
                        .Append("<key>")
                        .Append(EscapeText(key))
                        .Append("</key>\n");
                    AppendValue(builder, entryValue, depth + 1, key);
                }

                builder.Append(indent).Append("</dict>\n");
                break;
            case "array":
                builder.Append(indent).Append("<array>\n");
                foreach (XElement item in value.Elements())
                {
                    AppendValue(builder, item, depth + 1, null);
                }

                builder.Append(indent).Append("</array>\n");
                break;
            case "data":
            {
                builder.Append(indent).Append("<data>\n");
                string base64 = Convert.ToBase64String(Convert.FromBase64String(value.Value));
                int width = keyName == "APTicket" ? 68 : 60;
                for (int offset = 0; offset < base64.Length; offset += width)
                {
                    builder.Append(indent)
                        .Append(base64, offset, Math.Min(width, base64.Length - offset))
                        .Append('\n');
                }

                builder.Append(indent).Append("</data>\n");
                break;
            }
            case "string":
                builder.Append(indent)
                    .Append("<string>")
                    .Append(EscapeText(value.Value))
                    .Append("</string>\n");
                break;
            case "integer":
            case "real":
            case "date":
                builder.Append(indent)
                    .Append('<').Append(value.Name.LocalName).Append('>')
                    .Append(EscapeText(value.Value.Trim()))
                    .Append("</").Append(value.Name.LocalName).Append(">\n");
                break;
            case "true":
                builder.Append(indent).Append("<true/>\n");
                break;
            case "false":
                builder.Append(indent).Append("<false/>\n");
                break;
            default:
                builder.Append(indent)
                    .Append(value.ToString(SaveOptions.DisableFormatting))
                    .Append('\n');
                break;
        }
    }

    private static string EscapeText(string value)
    {
        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}
