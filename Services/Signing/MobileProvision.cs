using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace iMag.Services.Signing;

/// <summary>
/// 解析 .mobileprovision（描述文件）。
///
/// 文件本身是一个 CMS/PKCS#7 SignedData（DER 编码），被签名的内容才是 plist。
/// 处理顺序：
///   ① 按 ASN.1 结构取出 encapContentInfo 里的 OCTET STRING（正确做法）；
///   ② 失败时直接在字节里找 &lt;?xml / bplist00（兼容被手工改过或裸 plist 的罕见情况）。
/// 这样即使某台机器上的描述文件格式怪一点，也还有兜底。
/// </summary>
public sealed class MobileProvision
{
    public string? Name { get; private set; }
    public string? AppIdName { get; private set; }
    public string? TeamName { get; private set; }
    public string? TeamId { get; private set; }

    /// <summary>形如 "ABCDE12345.com.foo.bar" 或 "ABCDE12345.*"。</summary>
    public string? AppIdentifier { get; private set; }

    public DateTimeOffset? Creation { get; private set; }
    public DateTimeOffset? Expiration { get; private set; }

    /// <summary>开发描述文件里的 get-task-allow（可调试）。</summary>
    public bool GetTaskAllow { get; private set; }

    /// <summary>企业证书的 ProvisionsAllDevices = true（不限制 UDID）。</summary>
    public bool ProvisionsAllDevices { get; private set; }

    /// <summary>描述文件里登记的 UDID 列表（企业 / App Store 描述文件为 null）。</summary>
    public IReadOnlyList<string> Devices { get; private set; } = Array.Empty<string>();

    public Dictionary<string, object?>? Entitlements { get; private set; }

    /// <summary>描述文件的签发证书（一般能看到 Apple iPhone Certification Authority 等）。</summary>
    public X509Certificate2Collection Certificates { get; private set; } = new();

    public byte[] Raw { get; private set; } = Array.Empty<byte>();

    // ---- 派生 ----

    public bool IsExpired => Expiration is { } e && e < DateTimeOffset.Now;

    public int DaysLeft => Expiration is { } e ? (int)Math.Floor((e - DateTimeOffset.Now).TotalDays) : 0;

    /// <summary>去掉 TeamID 前缀后的 App ID，星号保留（"com.foo.*" / "com.foo.bar"）。</summary>
    public string? BundleIdPattern
    {
        get
        {
            var id = AppIdentifier;
            if (string.IsNullOrEmpty(id)) return null;
            int dot = id.IndexOf('.');
            return dot > 0 ? id[(dot + 1)..] : id;
        }
    }

    public bool IsWildcard => BundleIdPattern?.Contains('*') == true;

    /// <summary>这个描述文件能不能签指定的 Bundle ID（支持前缀通配）。</summary>
    public bool AllowsBundleId(string bundleId) => PatternMatches(BundleIdPattern, bundleId);

    /// <summary>App ID 通配匹配：pattern 形如 "com.foo.*" / "com.foo.bar" / "*"。</summary>
    public static bool PatternMatches(string? pattern, string? bundleId)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(bundleId)) return false;
        if (pattern == "*") return true;
        if (!pattern.Contains('*')) return string.Equals(pattern, bundleId, StringComparison.OrdinalIgnoreCase);

        // "com.foo.*"：星号前那段必须是完整前缀
        var prefix = pattern[..pattern.IndexOf('*')];
        return bundleId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
               && bundleId.Length > prefix.Length;
    }

    /// <summary>
    /// 在描述文件允许的范围内给一个可用的 Bundle ID：
    /// 通配前缀 + 原包名的最后一段（"com.foo.*" + "com.bar.baz" → "com.foo.baz"）。
    /// </summary>
    public static string SuggestBundleId(string? pattern, string bundleId, string? teamId)
    {
        var last = (bundleId ?? "").Split('.').LastOrDefault();
        if (string.IsNullOrWhiteSpace(last)) last = "app";

        if (!string.IsNullOrEmpty(pattern) && pattern.EndsWith(".*", StringComparison.Ordinal))
            return pattern[..^1] + last;              // 保留结尾的点

        if (!string.IsNullOrEmpty(pattern) && pattern.Contains('*'))
        {
            var prefix = pattern[..pattern.IndexOf('*')];
            return prefix + last;
        }

        // 没有通配：只能换到 App ID 前缀下的新名字
        var team = !string.IsNullOrEmpty(teamId) ? teamId : "com.yourteam";
        return pattern is { Length: > 0 } ? pattern : team + "." + last;
    }

    public bool ContainsDevice(string? udid)
    {
        if (ProvisionsAllDevices) return true;
        if (Devices.Count == 0) return false;           // 没登记设备（App Store 描述文件）
        if (string.IsNullOrEmpty(udid)) return false;
        return Devices.Any(d => string.Equals(d, udid, StringComparison.OrdinalIgnoreCase));
    }

    public string KindText
    {
        get
        {
            if (ProvisionsAllDevices) return "企业内部分发";
            if (Devices.Count > 0) return GetTaskAllow ? "开发（含设备白名单）" : "Ad Hoc";
            return "App Store";
        }
    }

    public string ExpiryText
    {
        get
        {
            if (Expiration is not { } e) return "有效期未知";
            var local = e.ToLocalTime().ToString("yyyy-MM-dd");
            return IsExpired
                ? $"{local} 已过期"
                : $"{local}（剩 {DaysLeft} 天）";
        }
    }

    // ---- 解析 ----

    public static MobileProvision? TryParse(byte[] raw)
    {
        if (raw == null || raw.Length < 32) return null;

        var content = ExtractCmsContent(raw) ?? ExtractByScan(raw);
        if (content == null || content.Length == 0) return null;

        Dictionary<string, object?>? root;
        try
        {
            if (BinaryPlist.LooksBinary(content))
                root = BinaryPlist.Parse(content) as Dictionary<string, object?>;
            else
                root = PlistXml.ParseRoot(Encoding.UTF8.GetString(content)) as Dictionary<string, object?>;
        }
        catch
        {
            return null;
        }
        if (root == null) return null;

        var p = new MobileProvision
        {
            Raw = raw,
            Name = root.S("Name"),
            AppIdName = root.S("AppIDName"),
            TeamName = root.S("TeamName"),
            TeamId = root.S("TeamIdentifier"),
            Entitlements = PlistXml.FindDict(root, "Entitlements"),
            ProvisionsAllDevices = root.B("ProvisionsAllDevices") == true,
            GetTaskAllow = PlistXml.FindDict(root, "Entitlements")?.B("get-task-allow") == true,
        };

        // ApplicationIdentifier 在 Entitlements 里（有些描述文件的根节点也有一份）
        var appId = p.Entitlements?.S("application-identifier") ?? root.S("AppIdentifier");
        if (string.IsNullOrEmpty(appId)
            && root.TryGetValue("ApplicationIdentifierPrefix", out var aip)
            && aip is List<object?> prefixes && prefixes.Count > 0 && prefixes[0] is string prefix)
            appId = prefix + ".*";        // 老格式把前缀单列，这里拼一个通配值出来
        p.AppIdentifier = appId;

        if (root.TryGetValue("TeamIdentifier", out var ti) && ti is List<object?> til && til.Count > 0)
            p.TeamId = til[0] as string;
        else if (p.TeamId == null)
            p.TeamId = root.S("TeamIdentifier");

        if (root.TryGetValue("CreationDate", out var cdv)) p.Creation = AsDate(cdv);
        if (root.TryGetValue("ExpirationDate", out var edv)) p.Expiration = AsDate(edv);

        if (root.TryGetValue("ProvisionedDevices", out var dev) && dev is List<object?> list)
            p.Devices = list.OfType<string>().ToList();

        p.Certificates = ExtractCertificates(raw);

        // 连 App ID 都读不出来 → 不是有效描述文件
        if (string.IsNullOrEmpty(p.AppIdentifier) && string.IsNullOrEmpty(p.Name)) return null;
        return p;
    }

    private static DateTimeOffset? AsDate(object? v) => v switch
    {
        DateTime d => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)),
        DateTimeOffset dto => dto,
        string s when DateTimeOffset.TryParse(s, out var parsed) => parsed,
        _ => null
    };

    /// <summary>按 CMS 结构取被签名的内容（plist）。</summary>
    private static byte[]? ExtractCmsContent(byte[] raw)
    {
        try
        {
            var outer = new AsnReader(raw, AsnEncodingRules.DER).ReadSequence();
            var oid = outer.ReadObjectIdentifier();
            if (oid != "1.2.840.113549.1.7.2") return null;      // 不是 signedData

            // [0] EXPLICIT SignedData
            var wrapper = outer.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            var signedData = wrapper.ReadSequence();
            signedData.ReadInteger();                            // version
            signedData.ReadSetOf();                              // digestAlgorithms

            var encap = signedData.ReadSequence();               // encapContentInfo
            encap.ReadObjectIdentifier();                        // eContentType = data
            if (!encap.HasData) return null;

            // [0] EXPLICIT OCTET STRING
            var octets = encap.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            return octets.ReadOctetString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>兜底：在原始字节里找 plist 的头尾。</summary>
    private static byte[]? ExtractByScan(byte[] raw)
    {
        // 二进制 plist
        int bin = IndexOf(raw, Encoding.ASCII.GetBytes("bplist00"), 0);
        if (bin >= 0) return raw[bin..];

        // XML plist
        int start = IndexOf(raw, Encoding.ASCII.GetBytes("<?xml"), 0);
        if (start < 0) return null;
        var tail = Encoding.ASCII.GetBytes("</plist>");
        int end = IndexOf(raw, tail, start);
        if (end < 0) return null;
        end += tail.Length;
        return raw[start..end];
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int from)
    {
        for (int i = Math.Max(0, from); i + needle.Length <= haystack.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }

    /// <summary>描述文件里的证书链（用于展示签发者，不参与签名）。</summary>
    private static X509Certificate2Collection ExtractCertificates(byte[] raw)
    {
        var result = new X509Certificate2Collection();
        try
        {
            var outer = new AsnReader(raw, AsnEncodingRules.DER).ReadSequence();
            if (outer.ReadObjectIdentifier() != "1.2.840.113549.1.7.2") return result;

            var wrapper = outer.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            var signedData = wrapper.ReadSequence();
            signedData.ReadInteger();
            signedData.ReadSetOf();
            var encap = signedData.ReadSequence();
            encap.ReadObjectIdentifier();
            if (encap.HasData)
                encap.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)).ReadOctetString();

            if (!signedData.HasData) return result;

            // certificates [0] IMPLICIT SET OF Certificate
            var tag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
            if (signedData.PeekTag() != tag) return result;

            var certs = signedData.ReadSetOf(tag);
            while (certs.HasData)
                result.Add(new X509Certificate2(certs.ReadEncodedValue().ToArray()));
        }
        catch
        {
            // 证书只是展示用，读不到就算了
        }
        return result;
    }

    // ---- 生成 Entitlements ----

    /// <summary>
    /// 按目标 Bundle ID 生成签名用的 Entitlements 字典。
    ///
    /// 描述文件里的 application-identifier / keychain-access-groups 都带原始 App ID，
    /// 一旦改了 Bundle ID 就必须同步改写，否则 installd 校验不一致会直接拒绝安装
    /// （表现是「无法安装，请稍后再试」）。
    /// </summary>
    public Dictionary<string, object?> BuildEntitlements(string bundleId, string? teamId)
    {
        var src = Entitlements ?? new Dictionary<string, object?>();
        var result = new Dictionary<string, object?>(src, StringComparer.Ordinal);

        var team = string.IsNullOrEmpty(teamId) ? (TeamId ?? "") : teamId;

        if (!string.IsNullOrEmpty(team) && !string.IsNullOrEmpty(bundleId))
            result["application-identifier"] = team + "." + bundleId;

        if (!string.IsNullOrEmpty(team))
            result["com.apple.developer.team-identifier"] = team;

        // keychain-access-groups 的第一项必须等于 application-identifier
        if (result.TryGetValue("keychain-access-groups", out var kag) && kag is List<object?> groups
            && !string.IsNullOrEmpty(team) && !string.IsNullOrEmpty(bundleId))
        {
            var list = new List<object?>();
            var appId = team + "." + bundleId;
            list.Add(appId);
            foreach (var g in groups)
                if (g is string s && !string.Equals(s, appId, StringComparison.Ordinal))
                    list.Add(s);
            result["keychain-access-groups"] = list;
        }

        return result;
    }

    public byte[] BuildEntitlementsBlob(string bundleId, string? teamId)
        => PlistWriter.ToXml(BuildEntitlements(bundleId, teamId));
}
