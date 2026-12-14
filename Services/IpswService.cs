using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>一条 IPSW 固件记录（下载地址一般指向 Apple CDN）。</summary>
public sealed class IpswFirmware
{
    public string Version { get; init; } = "";
    public string BuildId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Url { get; init; } = "";
    public long Size { get; init; }
    public bool Signed { get; init; }
    public bool IsBeta { get; init; }
    public string ReleaseDate { get; init; } = "";

    /// <summary>显示用大小：10.34 GB / 856 MB。</summary>
    public string SizeText
        => Size <= 0 ? "—"
         : Size >= 1024L * 1024 * 1024 ? (Size / 1024.0 / 1024 / 1024).ToString("0.00", CultureInfo.InvariantCulture) + " GB"
         : (Size / 1024.0 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    /// <summary>版本展示：beta 追加标记。</summary>
    public string VersionText => IsBeta ? Version + " beta" : Version;
}

/// <summary>
/// 固件列表：多源合并。
///
///   1) <b>ipsw.me</b>（主来源）—— 正式版齐全，beta 收录可能滞后。
///   2) <b>BetaHub</b>（betahub.cn）—— 中文站的 beta 更新较快，偶发 302/限流。
///   3) <b>m1sta.xyz</b> —— 老牌 beta 索引，blobsaver 也用它兜底。
///
/// 每个源独立 try/catch，任一失败都不影响其它源；结果按「版本 + build」去重。
/// </summary>
public static class IpswService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>不跟随重定向的客户端：BetaHub 关停时常返回 302，直接跳到 HTML 会解析失败。</summary>
    private static readonly HttpClient HttpNoRedirect = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    static IpswService()
    {
        foreach (var c in new[] { Http, HttpNoRedirect })
        {
            try { c.DefaultRequestHeaders.UserAgent.ParseAdd("iMag/1.0 (+https://imarth.local)"); } catch { }
            try { c.DefaultRequestHeaders.Accept.ParseAdd("application/json"); } catch { }
        }
    }

    /// <summary>拉取指定机型的固件列表（多源合并）。失败返回已拿到的部分，绝不抛异常。</summary>
    public static async Task<IReadOnlyList<IpswFirmware>> GetFirmwaresAsync(
        string? identifier, bool includeBetaSources = true, CancellationToken ct = default)
    {
        // 封禁态：固件列表属于在线功能，直接返回空（页面显示「在线功能已停用」）
        if (!OnlineGate.Allowed) return new List<IpswFirmware>();
        var list = await GetFromIpswMeAsync(identifier, ct).ConfigureAwait(false);
        int baseCount = list.Count;

        if (includeBetaSources)
        {
            var extra = await GetFromBetaSourcesAsync(identifier, ct).ConfigureAwait(false);
            foreach (var fw in extra)
            {
                if (!list.Any(x => x.Version == fw.Version && x.BuildId == fw.BuildId))
                    list.Add(fw);
            }
        }

        DiagTracer.Trace("IPSW",
            $"{identifier}: ipsw.me {baseCount} 条，合并后 {list.Count} 条（beta {list.Count(f => f.IsBeta)} 条）");

        return list
            .OrderByDescending(f => f.Signed)
            .ThenByDescending(f => ParseVersion(f.Version))
            .ThenBy(f => f.IsBeta)
            .ToList();
    }

    // ================= ipsw.me =================

    private static async Task<List<IpswFirmware>> GetFromIpswMeAsync(string? identifier, CancellationToken ct)
    {
        var list = new List<IpswFirmware>();
        if (string.IsNullOrWhiteSpace(identifier)) return list;

        try
        {
            var url = $"https://api.ipsw.me/v4/device/{Uri.EscapeDataString(identifier.Trim())}?type=ipsw";
            DiagTracer.Trace("IPSW", "GET " + url);

            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("firmwares", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var fw in arr.EnumerateArray())
            {
                try
                {
                    var version = Str(fw, "version");
                    var build = Str(fw, "buildid");
                    var link = Str(fw, "url");
                    if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(link)) continue;

                    var size = Long(fw, "filesize");
                    bool signed = fw.TryGetProperty("signed", out var sg) && sg.ValueKind == JsonValueKind.True;

                    list.Add(new IpswFirmware
                    {
                        Version = version,
                        BuildId = build,
                        FileName = FileNameFrom(link, identifier!, version, build),
                        Url = link,
                        Size = size,
                        Signed = signed,
                        IsBeta = LookLikeBeta(fw, version, build),
                        ReleaseDate = Str(fw, "releasedate")
                    });
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("IPSW", "ipsw.me 拉取失败: " + ex.Message);
        }

        return list;
    }

    // ================= BetaHub + m1sta =================

    private static async Task<List<IpswFirmware>> GetFromBetaSourcesAsync(string? identifier, CancellationToken ct)
    {
        var list = new List<IpswFirmware>();
        if (string.IsNullOrWhiteSpace(identifier)) return list;

        var id = Uri.EscapeDataString(identifier.Trim());

        // BetaHub：type=2 只取 beta
        list.AddRange(await TryFetchJsonArrayAsync(
            $"https://www.betahub.cn/api/apple/firmwares/{id}?type=2",
            identifier!, "BetaHub", HttpNoRedirect, ct).ConfigureAwait(false));

        // m1sta：老的 beta 索引（blobsaver 的兜底源）
        list.AddRange(await TryFetchJsonArrayAsync(
            $"https://api.m1sta.xyz/betas/{id}",
            identifier!, "m1sta", Http, ct).ConfigureAwait(false));

        return list;
    }

    /// <summary>抓一个 JSON（对象或数组），按通用字段名解析成固件；失败静默返回空。</summary>
    private static async Task<List<IpswFirmware>> TryFetchJsonArrayAsync(
        string url, string identifier, string tag, HttpClient client, CancellationToken ct)
    {
        var list = new List<IpswFirmware>();
        try
        {
            DiagTracer.Trace("IPSW", $"GET({tag}) {url}");

            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct)
                                         .ConfigureAwait(false);

            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect)
            {
                DiagTracer.Trace("IPSW", $"{tag} 返回 {(int)resp.StatusCode}（已跳转/关停），跳过该源");
                return list;
            }
            if (!resp.IsSuccessStatusCode)
            {
                DiagTracer.Trace("IPSW", $"{tag} 返回 {(int)resp.StatusCode}，跳过该源");
                return list;
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json) || json.TrimStart().StartsWith("<", StringComparison.Ordinal))
            {
                DiagTracer.Trace("IPSW", $"{tag} 返回的不是 JSON，跳过该源");
                return list;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 有些源把数组包在 data / firmwares / betas 里
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "data", "firmwares", "betas", "items", "result" })
                {
                    if (root.TryGetProperty(key, out var inner) && inner.ValueKind == JsonValueKind.Array)
                    {
                        root = inner;
                        break;
                    }
                }
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                    AddGenericItem(list, el, identifier);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                AddGenericItem(list, root, identifier);
            }

            DiagTracer.Trace("IPSW", $"{tag} 解析到 {list.Count} 条 beta 固件");
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("IPSW", $"{tag} 拉取失败（忽略）: {ex.Message}");
        }
        return list;
    }

    /// <summary>不同源的字段名各不相同，这里做通用兼容。</summary>
    private static void AddGenericItem(List<IpswFirmware> list, JsonElement el, string identifier)
    {
        try
        {
            if (el.ValueKind != JsonValueKind.Object) return;

            var version = FirstStr(el, "version", "versionId", "displayVersion", "name");
            var build = FirstStr(el, "build", "buildid", "build_id", "buildId");
            var link = FirstStr(el, "url", "downloadUrl", "download_url", "link", "file");
            var name = FirstStr(el, "filename", "fileName", "file_name");

            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(link)) return;
            if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;

            var signedVal = FirstBool(el, "signed", "isSigned", "signing");
            // BetaHub 用 signing: 1 / -1
            bool signed = signedVal ?? (FirstLong(el, "signing") != -1);

            var size = FirstLong(el, "size", "filesize", "fileSize", "file_size");

            var fileName = !string.IsNullOrWhiteSpace(name)
                ? (name.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase) ? name : name + ".ipsw")
                : FileNameFrom(link, identifier, version, build);

            list.Add(new IpswFirmware
            {
                Version = version,
                BuildId = build,
                FileName = fileName,
                Url = link,
                Size = size,
                Signed = signed,
                IsBeta = true,          // 这两个源本身就是 beta 源
                ReleaseDate = FirstStr(el, "created_at", "releasedate", "releaseDate", "date")
            });
        }
        catch { }
    }

    // ================= 工具 =================

    /// <summary>
    /// beta 判定：
    /// 1) 显式的 "beta": true；
    /// 2) 版本号里带 beta / alpha；
    /// 3) build 号以**小写字母结尾**（正式版是 20A362 这种纯大写+数字，beta 是 20A5312g）。
    /// </summary>
    private static bool LookLikeBeta(JsonElement el, string version, string build)
    {
        try
        {
            if (el.TryGetProperty("beta", out var bt) && bt.ValueKind == JsonValueKind.True) return true;
        }
        catch { }

        if (version.Contains("beta", StringComparison.OrdinalIgnoreCase) ||
            version.Contains("alpha", StringComparison.OrdinalIgnoreCase)) return true;

        if (!string.IsNullOrEmpty(build))
        {
            var last = build[^1];
            if (last >= 'a' && last <= 'z') return true;
        }
        return false;
    }

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static long Long(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;

    private static string FirstStr(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            var v = Str(el, n);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }
        return "";
    }

    private static long FirstLong(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            var v = Long(el, n);
            if (v > 0) return v;
        }
        return 0;
    }

    private static bool? FirstBool(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i > 0;
            if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b)) return b;
        }
        return null;
    }

    /// <summary>从 Apple 的下载地址取文件名：iPhone14,6_27.2_24B119_Restore.ipsw。</summary>
    private static string FileNameFrom(string url, string identifier, string version, string build)
    {
        try
        {
            var name = url.Split('?')[0].TrimEnd('/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0 && slash < name.Length - 1)
            {
                var file = name[(slash + 1)..];
                if (file.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase)) return file;
            }
        }
        catch { }
        return $"{identifier}_{version}_{build}_Restore.ipsw";
    }

    private static Version ParseVersion(string s)
    {
        try
        {
            var core = new string(s.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()).Trim('.');
            return Version.TryParse(core, out var v) ? v : new Version(0, 0);
        }
        catch { return new Version(0, 0); }
    }
}
