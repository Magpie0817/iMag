using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace iMag.Services;

/// <summary>
/// 服务器按 iBoot 版本反查回来的 iOS 版本。
/// 只命中一个版本时 <see cref="Exact"/> 有值；命中多个（同一 iBoot 对应多个小版本）
/// 时给出一段区间，界面上显示成 "10.2.2-10.3.3"。
/// </summary>
public sealed class IbootGuess
{
    public bool Found { get; init; }
    public string? Exact { get; init; }
    public string? Min { get; init; }
    public string? Max { get; init; }
    public int Count { get; init; }

    /// <summary>可直接显示的文本；无法给出可信结果时为 null。</summary>
    public string? Display
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Exact)) return Exact!.Trim();
            if (!string.IsNullOrWhiteSpace(Min) && !string.IsNullOrWhiteSpace(Max) &&
                !string.Equals(Min, Max, StringComparison.OrdinalIgnoreCase))
                return Min!.Trim() + "-" + Max!.Trim();
            return null;
        }
    }
}

public enum IbootIosCheckOutcome
{
    Match,
    Mismatch,
    Unknown
}

/// <summary>正常模式 iOS 版本与恢复模式 iBoot 的静态对照结果。</summary>
public sealed class IbootIosCheckResult
{
    public IbootIosCheckOutcome Outcome { get; init; }
    public string Detail { get; init; } = "";
}

/// <summary>
/// iBoot → iOS 版本范围：以服务器 api/iboot.php 为准（只带 iBoot 和机型，不带序列号 / ECID）。
///
/// 恢复模式显示和原生系统检测都只在本次本地读到 iBoot 后联网查询对应范围；
/// 查不到、网络失败、数据过于发散都保持未知，不用本地历史数据或服务器结果补全缺失的 iBoot。
/// 正常模式每次连上设备时把「机型 / iOS / Build / iBoot」上报到服务器，供反查汇总。
/// 上报 / 查询都是尽力而为：未配置服务器、离线、接口报错都静默跳过，绝不影响连接主流程。
/// </summary>
public static class IbootMapService
{
    /// <summary>同一台设备、同一 iBoot + iOS 组合，12 小时内只上报一次（轮询会反复读到同样的值）。</summary>
    private static readonly TimeSpan ReportTtl = TimeSpan.FromHours(12);

    private static readonly Dictionary<string, DateTime> Reported = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>本地缓存文件名（LocalFolder 下）。</summary>
    private const string TableFileName = "iboot_map.json";

    /// <summary>静态对照表：正式版 iBoot → iOS 版本列表；_tablePre：只有 beta 的 iBoot → 原始版本文案。</summary>
    private static Dictionary<string, string[]> _table = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string[]> _tablePre = new(StringComparer.OrdinalIgnoreCase);
    private static bool _tableLoaded;
    private static DateTime _lastRefreshUtc = DateTime.MinValue;
    private static readonly object TableGate = new();

    /// <summary>把 iBoot 版本归一成 "iBoot-1.2.3" 的形式；认不出返回空串。</summary>
    public static string NormalizeIboot(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        int idx = s.IndexOf("iBoot", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";

        var tail = s[(idx + 5)..].TrimStart('-', '_', ' ');
        var sb = new StringBuilder();
        foreach (char c in tail)
        {
            if (char.IsLetterOrDigit(c) || c == '.') sb.Append(c);
            else break;
        }
        var v = sb.ToString().TrimEnd('.');
        return v.Length < 2 ? "" : "iBoot-" + v;
    }

    // ---------------------------------------------------------------- 静态对照表（本地）

    private static string TableCachePath
    {
        get
        {
            try { return Path.Combine(ApplicationData.Current.LocalFolder.Path, TableFileName); }
            catch { return ""; }
        }
    }

    /// <summary>
    /// 读本地缓存的静态对照表。只在启动 / 首次反查时调用，纯本地文件操作，不联网。
    /// 缓存不存在或损坏时静默跳过（表保持为空）。
    /// </summary>
    public static void LoadCache()
    {
        lock (TableGate)
        {
            if (_tableLoaded) return;
            _tableLoaded = true;
            try
            {
                var path = TableCachePath;
                if (path.Length == 0 || !File.Exists(path)) return;
                ParseTable(File.ReadAllText(path, Encoding.UTF8), out var map, out var pre);
                if (map.Count > 0 || pre.Count > 0)
                {
                    _table = map;
                    _tablePre = pre;
                    DiagTracer.Trace("Iboot", $"本地对照表已载入：{map.Count} 个正式版 / {pre.Count} 个测试版");
                }
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Iboot", "读取本地对照表失败（忽略）: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 启动时调用（联网刷新）：从服务器下载最新的 dl/iboot_map.json 并写入本地缓存。
    /// 失败静默（继续用旧缓存，下次启动再试）。
    /// </summary>
    public static async Task RefreshAsync()
    {
        try
        {
            LoadCache();
            if (!OnlineGate.Allowed) return;
            if (DateTime.UtcNow - _lastRefreshUtc < TimeSpan.FromMinutes(10)) return;
            _lastRefreshUtc = DateTime.UtcNow;

            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            if (baseUrl.Length == 0) return;

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(baseUrl + "/dl/iboot_map.json").ConfigureAwait(false);
            ParseTable(json, out var map, out var pre);
            if (map.Count == 0) return;

            lock (TableGate)
            {
                _table = map;
                _tablePre = pre;
                _tableLoaded = true;
            }
            try
            {
                var path = TableCachePath;
                if (path.Length > 0)
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(path, json, Encoding.UTF8).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Iboot", "保存本地对照表失败（忽略）: " + ex.Message);
            }
            DiagTracer.Trace("Iboot", $"对照表已更新：{map.Count} 个正式版 / {pre.Count} 个测试版");
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Iboot", "对照表下载失败（忽略）: " + ex.Message);
        }
    }

    private static void ParseTable(string json, out Dictionary<string, string[]> map,
                                   out Dictionary<string, string[]> pre)
    {
        map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        pre = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        ReadSection(root, "map", map);
        ReadSection(root, "pre", pre);
    }

    private static void ReadSection(JsonElement root, string name, Dictionary<string, string[]> dest)
    {
        if (!root.TryGetProperty(name, out var sec) || sec.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in sec.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
            var list = new List<string>();
            foreach (var e in prop.Value.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s && !list.Contains(s))
                    list.Add(s);
            }
            if (list.Count > 0) dest[prop.Name] = list.ToArray();
        }
    }

    /// <summary>
    /// 用本地静态对照表按 iBoot 反查 iOS 版本：命中一个给确切版本，命中多个给区间（如 15.6-15.8.8），
    /// 只有测试版的 iBoot 给原始 beta 文案。没命中返回 null（调用方可继续查服务器上报接口）。
    /// </summary>
    public static IbootGuess? LookupLocal(string? iboot)
    {
        var normalized = NormalizeIboot(iboot);
        if (normalized.Length == 0) return null;

        LoadCache();
        string[]? versions;
        lock (TableGate)
        {
            if (!_table.TryGetValue(normalized, out versions) &&
                !_tablePre.TryGetValue(normalized, out versions))
                return null;
        }
        if (versions == null || versions.Length == 0) return null;

        var sorted = versions.OrderBy(v => v, Comparer<string>.Create(CompareIos)).ToList();
        var guess = new IbootGuess
        {
            Found = true,
            Exact = sorted.Count == 1 ? sorted[0] : null,
            Min = sorted[0],
            Max = sorted[sorted.Count - 1],
            Count = sorted.Count
        };
        DiagTracer.Trace("Iboot", $"本地对照表 {normalized} → {guess.Display ?? "无结果"}（{sorted.Count} 个版本）");
        return guess;
    }

    /// <summary>
    /// 校验正常模式读到的 iOS 版本与恢复模式读到的 iBoot 是否对应。
    /// 只使用已加载的 iBoot→iOS 对照表，不在这里联网；对照表未收录或只有 beta 条目时返回 Unknown，
    /// 不把它误判成“非原生”。
    /// </summary>
    public static IbootIosCheckResult CheckIosVersion(string? iboot, string? iosVersion)
    {
        var normalized = NormalizeIboot(iboot);
        if (normalized.Length == 0)
            return new IbootIosCheckResult { Outcome = IbootIosCheckOutcome.Unknown, Detail = "iBoot 版本无法识别" };

        var ios = (iosVersion ?? "").Trim();
        if (ios.Length == 0)
            return new IbootIosCheckResult { Outcome = IbootIosCheckOutcome.Unknown, Detail = "正常模式没有读到 iOS 版本" };

        LoadCache();
        string[]? versions;
        string[]? pre;
        lock (TableGate)
        {
            _table.TryGetValue(normalized, out versions);
            _tablePre.TryGetValue(normalized, out pre);
        }

        if (versions is { Length: > 0 })
        {
            bool match = versions.Any(v => string.Equals((v ?? "").Trim(), ios, StringComparison.OrdinalIgnoreCase));
            if (match)
                return new IbootIosCheckResult
                {
                    Outcome = IbootIosCheckOutcome.Match,
                    Detail = "对照表匹配"
                };

            var expected = string.Join(" / ", versions.Take(8));
            if (versions.Length > 8) expected += " ...";
            return new IbootIosCheckResult
            {
                Outcome = IbootIosCheckOutcome.Mismatch,
                Detail = "对照表记录该 iBoot 对应：" + expected
            };
        }

        if (pre is { Length: > 0 })
        {
            // 测试版条目通常不是正常模式 ProductVersion 的形式（如 "17.0 beta 2"），
            // 无法仅凭正式版本号精确判定，宁可保持 Unknown。
            if (pre.Any(v => string.Equals((v ?? "").Trim(), ios, StringComparison.OrdinalIgnoreCase)))
                return new IbootIosCheckResult
                {
                    Outcome = IbootIosCheckOutcome.Match,
                    Detail = "对照表匹配（测试版条目）"
                };
            return new IbootIosCheckResult
            {
                Outcome = IbootIosCheckOutcome.Unknown,
                Detail = "该 iBoot 只出现在测试版对照表中，无法与正常 iOS 版本精确比对"
            };
        }

        return new IbootIosCheckResult
        {
            Outcome = IbootIosCheckOutcome.Unknown,
            Detail = "当前 iBoot 对照表未收录该 iBoot"
        };
    }

    /// <summary>iOS 版本号比较：先比点分数字前缀（17.0 beta 2 按 17.0 比），再按字符串兜底。</summary>
    private static int CompareIos(string a, string b)
    {
        var na = ParseVersionPrefix(a);
        var nb = ParseVersionPrefix(b);
        int n = Math.Max(na.Length, nb.Length);
        for (int i = 0; i < n; i++)
        {
            int x = i < na.Length ? na[i] : 0;
            int y = i < nb.Length ? nb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static int[] ParseVersionPrefix(string s)
    {
        var list = new List<int>();
        var sb = new StringBuilder();
        foreach (char c in (s ?? "").Trim())
        {
            if (char.IsDigit(c))
            {
                sb.Append(c);
            }
            else if (c == '.' && sb.Length > 0)
            {
                if (int.TryParse(sb.ToString(), out var v)) list.Add(v);
                sb.Clear();
            }
            else
            {
                break;
            }
        }
        if (sb.Length > 0 && int.TryParse(sb.ToString(), out var last)) list.Add(last);
        return list.ToArray();
    }

    /// <summary>
    /// 正常模式连接成功后调用：把本次的 iBoot 与 iOS 版本上报给服务器。
    /// 不等待结果，失败静默（对照表只是锦上添花，不能拖慢连接）。
    /// </summary>
    public static void Report(DeviceDetails? d)
    {
        try
        {
            if (d == null || !OnlineGate.Allowed) return;

            var iboot = NormalizeIboot(d.FirmwareVersion);
            var ios = (d.ProductVersion ?? "").Trim();
            if (iboot.Length == 0 || ios.Length == 0) return;

            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            if (baseUrl.Length == 0) return;

            var key = (d.Udid ?? d.SerialNumber ?? "") + "|" + iboot + "|" + ios;
            lock (Gate)
            {
                if (Reported.TryGetValue(key, out var at) && DateTime.UtcNow - at < ReportTtl) return;
                if (Reported.Count > 64) Reported.Clear();
                Reported[key] = DateTime.UtcNow;
            }

            var payload = new
            {
                productType = d.ProductType ?? "",
                ios,
                build = d.BuildVersion ?? "",
                iboot
            };
            _ = SendAsync(baseUrl, payload);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Iboot", "上报准备失败（忽略）: " + ex.Message);
        }
    }

    private static async Task SendAsync(string baseUrl, object payload)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            ClientInfo.Apply(client);
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var resp = await client.PostAsync(baseUrl + "/api/iboot", content).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                DiagTracer.Trace("Iboot", $"上报失败：HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Iboot", "上报失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>
    /// 恢复 / DFU 模式下按 iBoot 反查 iOS 版本。$productType 可空：
    /// 有就先按机型查（更准），该机型没数据时服务端自动放宽到全表。
    /// 查不到、网络失败、数据过于发散都返回 null。
    /// </summary>
    public static async Task<IbootGuess?> LookupAsync(string? iboot, string? productType,
                                                      CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return null;
        try
        {
            var normalized = NormalizeIboot(iboot);
            if (normalized.Length == 0) return null;

            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            if (baseUrl.Length == 0) return null;

            var url = $"{baseUrl}/api/iboot?iboot={Uri.EscapeDataString(normalized)}";
            var pt = (productType ?? "").Trim();
            if (pt.Length > 0) url += "&product=" + Uri.EscapeDataString(pt);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!r.TryGetProperty("found", out var f) || f.ValueKind != JsonValueKind.True) return null;

            int count = r.TryGetProperty("count", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
            var guess = new IbootGuess
            {
                Found = true,
                Exact = Str(r, "exact"),
                Min = Str(r, "min"),
                Max = Str(r, "max"),
                Count = count
            };

            // 版本太发散（多半是脏数据或跨度极大）：不给结论，宁可显示「—」
            if (count > 12) return new IbootGuess { Found = true, Count = count };

            DiagTracer.Trace("Iboot", $"反查 {normalized} → {guess.Display ?? "无结果"}（{count} 个版本）");
            return guess;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Iboot", "反查失败（忽略）: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 用服务器返回的 iBoot→iOS 范围校验正常模式的 iOS 版本。
    /// 返回 null 表示服务器结果不足以比对（没查到、范围过大或缺起止版本），不能当作“不匹配”。
    /// </summary>
    public static bool? IsIosInGuessRange(IbootGuess? guess, string? iosVersion)
    {
        if (guess == null || !guess.Found) return null;
        var ios = (iosVersion ?? "").Trim();
        if (ios.Length == 0) return null;

        if (!string.IsNullOrWhiteSpace(guess.Exact))
            return CompareIos(ios, guess.Exact) == 0;

        if (guess.Count > 12 ||
            string.IsNullOrWhiteSpace(guess.Min) ||
            string.IsNullOrWhiteSpace(guess.Max))
            return null;

        return CompareIos(ios, guess.Min) >= 0 && CompareIos(ios, guess.Max) <= 0;
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() is { Length: > 0 } s ? s : null)
            : null;
}
