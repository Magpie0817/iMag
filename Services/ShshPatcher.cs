using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace iMag.Services;

/// <summary>一次 SHSH 修补的结果。</summary>
public sealed class ShshPatchResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";

    /// <summary>输入是二进制 plist（bplist00）。</summary>
    public bool Binary { get; set; }

    /// <summary>删掉了 BasebandFirmware 键。</summary>
    public bool RemovedBaseband { get; set; }

    /// <summary>文件里带 APTicket（VFJFQ... 的 data）。</summary>
    public bool HasTicket { get; set; }

    /// <summary>缺少 APTicket，需要连着 32 位设备用 tsschecker 在线补票。</summary>
    public bool NeedTicket { get; set; }

    /// <summary>本次用在线补票把 APTicket 补齐了。</summary>
    public bool TicketFilled { get; set; }

    /// <summary>输出文件路径（没有改动时不写文件，为空）。</summary>
    public string OutputPath { get; set; } = "";
}

/// <summary>
/// 修补爱思 SHSH（照搬 32 位降级工具 bat 的本地部分）：
///   sed 删掉 &lt;key&gt;BasebandFirmware&lt;/key&gt; 到对应 &lt;/dict&gt; 的整段；
///   plutil 转成标准 XML plist；
///   检查 APTicket（VFJFQ... 的 &lt;data&gt;）在不在 —— 不在时 bat 会用 tsschecker 在线补票，本工具暂不处理。
/// 纯本地文件操作，不依赖设备连接。
/// </summary>
public static class ShshPatcher
{
    private const string PlistHeader =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n";

    private static readonly Regex TicketPattern =
        new(@"VFJFQ[^<]*</data>", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>XML plist 文本里是否存在 APTicket。</summary>
    public static bool HasTicket(string xml)
        => !string.IsNullOrEmpty(xml) && TicketPattern.IsMatch(xml);

    /// <summary>bat 补票分支里 sed 掉的组件键（只保留核心的 Blob）。</summary>
    private static readonly HashSet<string> DropAfterTicket = new(StringComparer.Ordinal)
    {
        "AppleLogo", "BatteryCharging", "BatteryCharging0", "BatteryCharging1", "BatteryFull",
        "BatteryLow0", "BatteryLow1", "BatteryPlugin", "DeviceTree", "RecoveryMode", "iBoot",
        "iBEC", "KernelCache", "BBTicket", "BasebandFirmware", "RestoreSBL1-Blob", "SBL1-Blob",
        "RestoreRamDisk",
    };

    /// <summary>
    /// 修补 SHSH。<paramref name="freshTicketSuffix"/> 不为空且文件缺 APTicket 时，
    /// 按 bat 的合并逻辑做在线补票（删掉多余组件键，把 CERT 后缀补到前两个 Blob 上）。
    /// </summary>
    public static ShshPatchResult Patch(string inputPath, string? freshTicketSuffix = null)
    {
        var result = new ShshPatchResult();

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(inputPath);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Shsh", "读取失败: " + ex.Message);
            result.Message = "读取文件失败";
            return result;
        }

        // 统一转成 XML 文本再处理
        string xmlIn;
        if (BinaryPlist.LooksBinary(bytes))
        {
            result.Binary = true;
            if (BinaryPlist.Parse(bytes) is not Dictionary<string, object?> parsed)
            {
                result.Message = "不是有效的 SHSH 文件";
                return result;
            }
            xmlIn = BuildPlistXml(parsed);
        }
        else
        {
            xmlIn = DecodeText(bytes);
            if (xmlIn == null)
            {
                result.Message = "不是有效的 SHSH 文件";
                return result;
            }
        }

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            using var sr = new StringReader(xmlIn);
            using var xr = XmlReader.Create(sr, settings);
            doc = XDocument.Load(xr);
        }
        catch
        {
            result.Message = "不是有效的 SHSH 文件";
            return result;
        }

        var root = doc.Root;
        if (root == null || root.Name.LocalName != "plist" || root.Element("dict") == null)
        {
            result.Message = "不是有效的 SHSH 文件";
            return result;
        }

        // 删掉所有 dict 里的 BasebandFirmware 键及其值（bat：/<key>BasebandFirmware<\/key>/,/<\/dict>/d）
        foreach (var dict in root.Descendants("dict").ToList())
        {
            var keys = dict.Elements("key").Where(k => k.Value.Trim() == "BasebandFirmware").ToList();
            foreach (var key in keys)
            {
                var value = key.ElementsAfterSelf().FirstOrDefault();
                if (value == null || value.Name.LocalName == "key") continue;   // 没有值元素，不动
                value.Remove();
                key.Remove();
                result.RemovedBaseband = true;
            }
        }

        string xmlOut = SerializePlist(root);
        result.HasTicket = HasTicket(xmlOut);

        if (!result.HasTicket && !string.IsNullOrWhiteSpace(freshTicketSuffix))
        {
            MergeFreshTicket(root, freshTicketSuffix!);
            xmlOut = SerializePlist(root);
            result.HasTicket = HasTicket(xmlOut);
            if (result.HasTicket) result.TicketFilled = true;
        }

        if (!result.HasTicket)
        {
            // bat 这一步会调用 tsschecker 从 Apple 重新取票再合并；这里需要调用方先拿到票据
            result.NeedTicket = true;
            result.Message = "SHSH 缺少 APTicket";
            return result;
        }

        if (!result.RemovedBaseband && !result.Binary)
        {
            result.Ok = true;
            result.Message = "SHSH 完整，不需要修补";
            return result;
        }

        try
        {
            var dir = Path.GetDirectoryName(inputPath) ?? "";
            var stem = Path.GetFileNameWithoutExtension(inputPath);
            var outPath = Path.Combine(dir, stem + "_已修补.shsh");
            File.WriteAllText(outPath, xmlOut, new UTF8Encoding(false));
            result.OutputPath = outPath;
            result.Ok = true;
            result.Message = "修补完成";
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Shsh", "写入失败: " + ex.Message);
            result.Message = "写入文件失败";
            result.Ok = false;
        }

        return result;
    }

    // ------------------------------------------------------------------ 在线补票合并

    /// <summary>
    /// 照搬 bat 的补票合并：
    ///   1) sed 掉 AppleLogo / BatteryCharging* / DeviceTree / RecoveryMode / iBoot / iBEC /
    ///      KernelCache / BBTicket / BasebandFirmware / RestoreSBL1-Blob / SBL1-Blob / RestoreRamDisk；
    ///   2) 把现取的 CERT 后缀（VFJFQ…）追加到前两个 &lt;key&gt;Blob&lt;/key&gt; 的 data 末尾。
    /// </summary>
    private static void MergeFreshTicket(XElement root, string suffix)
    {
        foreach (var dict in root.Descendants("dict").ToList())
        {
            foreach (var key in dict.Elements("key").ToList())
            {
                if (!DropAfterTicket.Contains(key.Value.Trim())) continue;
                var value = key.ElementsAfterSelf().FirstOrDefault();
                if (value == null || value.Name.LocalName == "key") continue;
                value.Remove();
                key.Remove();
            }
        }

        int fixedCount = 0;
        foreach (var key in root.Descendants("key").ToList())
        {
            if (fixedCount >= 2) break;
            if (key.Value.Trim() != "Blob") continue;
            var data = key.ElementsAfterSelf().FirstOrDefault();
            if (data == null || data.Name.LocalName != "data") continue;

            string content = Regex.Replace(data.Value, @"\s+", "");
            if (content.Contains("VFJFQ", StringComparison.Ordinal)) continue;   // 本来就完整
            data.Value = content + suffix;
            fixedCount++;
        }
    }

    // ------------------------------------------------------------------ 编码 / XML

    private static string? DecodeText(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            string s;
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                s = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                s = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            else
            {
                int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                s = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
            }
            return s.IndexOf("<plist", StringComparison.OrdinalIgnoreCase) >= 0 ? s : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SerializePlist(XElement root)
    {
        var sb = new StringBuilder();
        sb.Append(PlistHeader);
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = true,
            IndentChars = "\t",
            NewLineChars = "\n",
            Encoding = new UTF8Encoding(false),
        };
        using (var sw = new StringWriter(sb))
        using (var xw = XmlWriter.Create(sw, settings))
            root.Save(xw);
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 二进制 plist → XML

    private static string BuildPlistXml(object parsed)
    {
        var root = new XElement("plist", new XAttribute("version", "1.0"), ToXElement(parsed));
        return SerializePlist(root);
    }

    private static XElement ToXElement(object? v) => v switch
    {
        Dictionary<string, object?> d => new XElement("dict",
            d.SelectMany(kv => new[] { new XElement("key", kv.Key), ToXElement(kv.Value) })),
        List<object?> l => new XElement("array", l.Select(ToXElement)),
        bool b => new XElement(b ? "true" : "false"),
        long n => new XElement("integer", n),
        int i => new XElement("integer", i),
        double f => new XElement("real", f.ToString("R", CultureInfo.InvariantCulture)),
        byte[] data => new XElement("data", Convert.ToBase64String(data)),
        DateTime dt => new XElement("date",
            dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
        string s => new XElement("string", s),
        _ => new XElement("string", ""),
    };
}
