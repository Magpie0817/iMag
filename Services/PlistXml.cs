using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace iMag.Services;

/// <summary>
/// 把 libplist 导出的 XML 解析成托管字典。
/// 关键设计：原生侧只调用 lockdownd_get_value / plist_to_xml 拿到整棵树的 XML，
/// 之后所有键值读取都在托管代码里完成 —— 彻底避免“getter 与节点类型不匹配导致原生堆损坏”
/// （0xC0000374 / AccessViolationException）这一整类问题。
/// </summary>
public static class PlistXml
{
    public static Dictionary<string, object?>? ParseDict(string? xml)
    {
        return ParseRoot(xml) as Dictionary<string, object?>;
    }

    /// <summary>
    /// 解析整棵 plist XML。根节点既可能是 dict 也可能是 array
    /// （如 instproxy_browse 的返回值就是「dict 数组」），返回
    /// Dictionary&lt;string,object?&gt; 或 List&lt;object?&gt;，解析失败返回 null。
    /// </summary>
    public static object? ParseRoot(string? xml)
    {
        if (string.IsNullOrEmpty(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root == null) return null;
            // plist XML 根节点是 <plist>，其唯一子节点才是 dict/array
            var first = root.Name.LocalName == "dict" || root.Name.LocalName == "array"
                ? root
                : root.Elements().FirstOrDefault(e =>
                    e.Name.LocalName is "dict" or "array");
            if (first == null) return null;
            return first.Name.LocalName == "dict" ? ReadDict(first) : ReadArray(first);
        }
        catch
        {
            return null;
        }
    }

    private static List<object?> ReadArray(XElement array) => array.Elements().Select(ReadValue).ToList();

    /// <summary>
    /// 在字典树中按路径查找子字典：FindDict(d, "Diagnostics", "MobileGestalt")。
    /// </summary>
    public static Dictionary<string, object?>? FindDict(Dictionary<string, object?>? d, params string[] path)
    {
        var cur = d;
        foreach (var key in path)
        {
            if (cur == null) return null;
            cur = cur.TryGetValue(key, out var v) && v is Dictionary<string, object?> sub ? sub : null;
        }
        return cur;
    }

    public static string? S(this Dictionary<string, object?>? d, string key)
        => d != null && d.TryGetValue(key, out var v) && v is string s ? s : null;

    public static long? L(this Dictionary<string, object?>? d, string key)
    {
        if (d == null) return null;
        if (d.TryGetValue(key, out var v))
        {
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is double dd) return (long)dd;
            if (v is decimal m) return (long)m;
            if (v is bool b) return b ? 1 : 0;
            // 个别 iOS 版本把数值写成 <string>123456</string>
            if (v is string s && long.TryParse(s.Trim(), out var sl)) return sl;
        }
        return null;
    }

    public static bool? B(this Dictionary<string, object?>? d, string key)
        => d != null && d.TryGetValue(key, out var v) && v is bool b ? b : null;

    /// <summary>
    /// 解析「单个值」的 plist XML（如 &lt;plist&gt;&lt;string&gt;xxx&lt;/string&gt;&lt;/plist&gt;）。
    /// 用于 lockdownd_get_value 只取一个键时的返回（UntrustedHostBUID 等）。
    /// </summary>
    public static string? ParseString(string? xml)
    {
        if (string.IsNullOrEmpty(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml);
            var node = doc.Root?.Elements().FirstOrDefault();
            if (node == null)
            {
                var text = doc.Root?.Value;
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            if (node.Name.LocalName is "true" or "false") return node.Name.LocalName;
            var value = node.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, object?> ReadDict(XElement dict)
    {
        var result = new Dictionary<string, object?>();
        string? key = null;
        foreach (var el in dict.Elements())
        {
            var name = el.Name.LocalName;
            if (name == "key") { key = el.Value; continue; }
            if (key == null) continue;
            result[key] = ReadValue(el);
            key = null;
        }
        return result;
    }

    private static object? ReadValue(XElement el)
    {
        switch (el.Name.LocalName)
        {
            case "dict": return ReadDict(el);
            case "array": return el.Elements().Select(ReadValue).ToList();
            case "integer": return long.TryParse(el.Value.Trim(), out var l) ? l : (long?)null;
            case "real":
                return double.TryParse(el.Value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : (double?)null;
            case "true": return true;
            case "false": return false;
            default: return el.Value; // string / date / data / uid …
        }
    }
}
