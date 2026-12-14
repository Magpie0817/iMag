using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 基带检查：把设备的 ProductType / iOS 版本 / 基带版本 与「自有服务器下发的基带对照表」比对，
/// 一致则判定「原系统」，不一致则「非原生系统」。
///
/// 数据源（单一权威 + 本地兜底）：
///   1) 服务器下发的基带对照（后台「基带管理」维护，最高优先级，也是唯一联网数据源）；
///   2) 离线兜底库（本地内置的少量已确证机型，仅在服务器无记录时启用）。
///
/// 已彻底移除 theapplewiki 在线抓取：原 theapplewiki 反爬会返回 403、站点结构易变、不稳定，
/// 不再作为后备，避免无谓的网络请求与误判。
///
/// 所有「从服务器 GET 到的原始数据」「候选匹配键」「最终匹配结果」都通过 DiagTracer 详细记录，
/// 可在「设置 → 开发人员选项 → 查看原始诊断输出」中逐条排查。
/// </summary>
public enum BasebandResult
{
    Original,      // 原系统：基带与官方记录一致
    NotOriginal,   // 非原生系统：基带与官方记录不符
    Unknown,       // 无法判定（服务器与离线兜底均无该机型记录）
    NoConnection,  // 无法联网获取服务器对照
    NoData         // 设备信息不全
}

public sealed record BasebandCheckResult
{
    public BasebandResult Result { get; init; }
    public string? ExpectedBaseband { get; init; }
    public string? ActualBaseband { get; init; }
    public string? DeviceModel { get; init; }
    public string? IosVersion { get; init; }
    public string? Build { get; init; }
    public string? MarketingName { get; init; }
    public string? Message { get; init; }

    /// <summary>
    /// 设备上存在 bbver 插件（会篡改基带版本号）。此时任何比对结论都不可信，
    /// Message 会被换成统一的异常提示，界面按「存在异常」展示。
    /// </summary>
    public bool BbverInterference { get; init; }

    /// <summary>处置说明（已改名 / 未改名），只在 <see cref="BbverInterference"/> 为真时有值。</summary>
    public string? Note { get; init; }
}

public static class BasebandChecker
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

    // 离线兜底库：仅收录已确证的数据，避免误判。key 与服务器同一套：
    //   ProductType|iOS版本|构建号（最精确） / ProductType|iOS版本 / ProductType|主版本号 / ProductType
    // 仅在服务器对照无匹配时启用，作为最后一道本地保障。
    private static readonly Dictionary<string, string> Fallback =
        BasebandFallbackData.Entries.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    // 服务器下发的基带对照（后台维护，优先级高于离线兜底库）。
    // key = "ProductType|iOS版本[|构建号]"，如 "iPhone4,1|9.3.2|13F69"、"iPhone15,2|15.4"、"iPhone15,2|17"。
    private static readonly Dictionary<string, string> ServerBasebands = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>把服务器下发的基带对照合并进来（覆盖 / 新增）。key 形如 "ProductType|iOS版本[|构建号]"。</summary>
    public static void SetServerBasebands(IReadOnlyDictionary<string, string> items)
    {
        if (items == null) return;
        lock (ServerBasebands)
            foreach (var kv in items) ServerBasebands[kv.Key] = kv.Value;
    }

    /// <summary>
    /// 在对照表里为某设备挑最匹配的条目。
    /// 匹配优先级（由精确到宽松）：
    ///   完整版本+构建号 → 完整版本 → 主.次+构建号 → 主.次 → 主版本号 → 仅机型。
    /// 例：设备 iOS=9.3.2 / Build=13F69 时，优先命中 "pt|9.3.2|13F69"，其次 "pt|9.3.2"，
    /// 最后 "pt"。构建号用于区分同一版本的不同固件（5.0.1 的 9A405 / 9A406 基带不同）。
    /// </summary>
    private static string? MatchBaseband(
        IReadOnlyDictionary<string, string> map,
        string pt,
        string ios,
        string? build,
        out List<string> candidates,
        out string? hitKey)
    {
        var segs = ios.Split('.');
        var majorMinor = segs.Length >= 2 ? segs[0] + "." + segs[1] : ios;
        var sameVersion = string.Equals(majorMinor, ios, StringComparison.OrdinalIgnoreCase);
        var hasBuild = !string.IsNullOrWhiteSpace(build);
        var buildText = hasBuild ? build!.Trim() : "";

        var cands = new List<string>(6);
        if (hasBuild) cands.Add(pt + "|" + ios + "|" + buildText);
        cands.Add(pt + "|" + ios);
        if (hasBuild && !sameVersion) cands.Add(pt + "|" + majorMinor + "|" + buildText);
        if (!sameVersion) cands.Add(pt + "|" + majorMinor);
        cands.Add(pt + "|" + segs[0]);
        cands.Add(pt);
        candidates = cands;

        string? hit = null;
        string? val = null;
        void Probe(string key)
        {
            if (hit != null) return;
            if (map.TryGetValue(key, out var v)) { hit = key; val = v; }
        }

        if (hasBuild) Probe(pt + "|" + ios + "|" + buildText);
        Probe(pt + "|" + ios);

        // 该版本只录了构建级条目（没有版本级）：说明必须靠构建号区分。
        // 设备没报构建号、或报的固件不在表里时，不能拿更宽的「5.0」「5」去猜 —— 直接判无法判定，
        // 否则 5.0.1（9A405/9A406，基带 1.0.13/1.0.14）会被 5.0 的 1.0.11 误判成非原生。
        if (hit == null &&
            map.Keys.Any(k => k.StartsWith(pt + "|" + ios + "|", StringComparison.OrdinalIgnoreCase)))
        {
            hitKey = null;
            return null;
        }

        if (hasBuild && !sameVersion) Probe(pt + "|" + majorMinor + "|" + buildText);
        if (!sameVersion) Probe(pt + "|" + majorMinor);
        Probe(pt + "|" + segs[0]);
        Probe(pt);

        hitKey = hit;
        return val;
    }

    static BasebandChecker()
    {
        try { Client.DefaultRequestHeaders.UserAgent.ParseAdd("iMag/1.0 (+baseband check)"); }
        catch { /* 忽略 UA 设置失败 */ }
    }

    public static async Task<BasebandCheckResult> CheckAsync(DeviceDetails d)
    {
        var core = await CheckCoreAsync(d);

        // bbver 插件会篡改设备报告的基带版本号：它还在加载时，比对结论不能用来判断原装与否。
        // 这里只取已完成的扫描结论（最多等几秒），不额外发起 SSH。
        // 等待放到线程池：手动检查是在 UI 线程上 await 的，直接 Sleep 会卡住界面。
        var bbver = await Task.Run(() => BbverGuard.TryGetOrWait(d.Udid, 5000));
        if (bbver is not { Found: true }) return core;

        DiagTracer.Trace("Baseband",
            $"命中 bbver 插件（通道={bbver.Channel} 改名={bbver.Renamed} 失败={bbver.Failed} " +
            $"路径=[{string.Join("、", bbver.Paths)}]）→ 改判存在异常");
        return core with
        {
            BbverInterference = true,
            Message = BbverGuard.WarningText,
            Note = BbverGuard.ActionText(bbver),
        };
    }

    private static async Task<BasebandCheckResult> CheckCoreAsync(DeviceDetails d)
    {
        if (d == null ||
            string.IsNullOrWhiteSpace(d.ProductType) ||
            string.IsNullOrWhiteSpace(d.ProductVersion) ||
            string.IsNullOrWhiteSpace(d.BasebandVersion))
        {
            return new BasebandCheckResult { Result = BasebandResult.NoData,
                Message = L.T("BasebandChecker.Message.76bf9941", "设备信息不完整，无法执行基带检查。") };
        }

        int major = ParseMajor(d.ProductVersion!);
        DiagTracer.Trace("Baseband",
            $"CheckAsync 开始 → ProductType={d.ProductType} iOS={d.ProductVersion} (major={major}) " +
            $"Build={d.BuildVersion} Baseband={d.BasebandVersion} DeviceClass={d.DeviceClass}");

        // 0) 从自有服务器拉取最新基带对照（/api/baseband 读取 php/basebands.json）——唯一联网数据源。
        var (serverOk, serverErr) = await FetchServerBasebandsAsync();
        if (!serverOk)
            DiagTracer.Trace("Baseband", $"[注意] 无法从服务器获取基带对照：{serverErr}（将仅依赖离线兜底库）");

        // 1) 服务器下发（唯一权威数据源，优先级最高）——详细记录匹配过程。
        string? serverExpected = null;
        List<string> candidateKeys;
        string? serverHitKey;
        lock (ServerBasebands)
            serverExpected = MatchBaseband(ServerBasebands, d.ProductType!, d.ProductVersion!, d.BuildVersion,
                out candidateKeys, out serverHitKey);

        if (!string.IsNullOrWhiteSpace(serverExpected))
        {
            var r = NormalizeBb(serverExpected) == NormalizeBb(d.BasebandVersion!)
                ? BasebandResult.Original : BasebandResult.NotOriginal;
            DiagTracer.Trace("Baseband",
                $"服务器匹配命中 → 尝试键=[{string.Join(", ", candidateKeys)}] 命中键={serverHitKey} " +
                $"期望基带={serverExpected} 实际基带={d.BasebandVersion} 判定={(r == BasebandResult.Original ? "原系统" : "非原生")}");
            return new BasebandCheckResult
            {
                Result = r,
                ExpectedBaseband = serverExpected,
                ActualBaseband = d.BasebandVersion,
                DeviceModel = d.ProductType,
                IosVersion = d.ProductVersion,
                Build = d.BuildVersion,
                MarketingName = d.MarketingName,
                Message = r == BasebandResult.Original
                    ? "基带版本与历史记录一致，判定为原系统。"
                    : "基带版本与历史记录不符，非原生系统。"
            };
        }

        // 未命中：列出已尝试的键与服务器现有键，便于核对型号/版本是否填错（如把 iPhone14,6 错填成 iPhone15,4）。
        string allKeys;
        lock (ServerBasebands) allKeys = string.Join(", ", ServerBasebands.Keys);
        DiagTracer.Trace("Baseband",
            $"服务器未匹配 → 尝试键=[{string.Join(", ", candidateKeys)}] 均不命中；服务器现有键=[{allKeys}]" +
            $"（本机为 {d.ProductType} iOS {d.ProductVersion}，请核对型号/版本是否填错）");

        // 2) 服务器无匹配 → 离线兜底库（本地内置，无网络依赖）
        var fb = LookupFallback(d);
        if (fb != null) return fb;

        // 3) 服务器与离线兜底均无记录
        if (!serverOk)
        {
            DiagTracer.Trace("Baseband",
                $"判定 NoConnection：无法从Internet获取基带对照（{serverErr}），且本地库无 {d.ProductType} 记录");
            return new BasebandCheckResult
            {
                Result = BasebandResult.NoConnection,
                DeviceModel = d.ProductType, IosVersion = d.ProductVersion, Build = d.BuildVersion,
                ActualBaseband = d.BasebandVersion, MarketingName = d.MarketingName,
                Message = "无法从Internet获取基带数据，请稍后重试。"
            };
        }
        DiagTracer.Trace("Baseband",
            $"判定 Unknown：服务器无 {d.ProductType} iOS {d.ProductVersion} 的基带记录，离线兜底也无，需补充该机型的基带记录");
        return new BasebandCheckResult
        {
            Result = BasebandResult.Unknown,
            DeviceModel = d.ProductType, IosVersion = d.ProductVersion, Build = d.BuildVersion,
            ActualBaseband = d.BasebandVersion, MarketingName = d.MarketingName,
            Message = $"缺少 {d.ProductType} {d.ProductVersion} 的基带对照，无法校验。"
        };
    }

    // ------------------------------------------------------------------
    // 数据源 0：自有服务器基带对照（/api/baseband 读取 php/basebands.json）
    // ------------------------------------------------------------------

    /// <summary>
    /// 从自有服务器拉取基带对照表（GET /api/baseband），合并进 <see cref="ServerBasebands"/>（覆盖 / 新增）。
    /// 这是基带检查的唯一联网数据源。返回 (是否成功, 失败原因) 供上层区分「无记录」与「连不上服务器」。
    /// 无服务器地址 / 网络异常 / 文件为空 时均不抛异常，交由上层兜底。
    /// </summary>
    private static async Task<(bool Ok, string? Error)> FetchServerBasebandsAsync()
    {
        if (!OnlineGate.Allowed) return (false, OnlineGate.BlockedMessage);
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "未配置服务器地址（ApiBaseUrl 为空）");

        try
        {
            var url = baseUrl.TrimEnd('/') + "/api/baseband";
            DiagTracer.Trace("Baseband", $"拉取服务器基带对照: {url}");
            var json = await Client.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("basebands", out var bbEl) ||
                bbEl.ValueKind != JsonValueKind.Object)
            {
                DiagTracer.Trace("Baseband", "服务器基带对照响应无 basebands 对象（文件可能为空）");
                return (true, null);
            }
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in bbEl.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    var v = p.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) dict[p.Name] = v!;
                }
            }
            // 详细记录从服务器 GET 到的原始数据（key=value 列表），便于核对录入内容。
            var entries = string.Join(", ", dict.Select(kv => $"{kv.Key}={kv.Value}"));
            DiagTracer.Trace("Baseband", $"服务器基带对照解析完成，共 {dict.Count} 条：{entries}");
            SetServerBasebands(dict);
            return (true, null);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Baseband", "拉取服务器基带对照失败: " + ex.Message);
            return (false, ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // 本地离线兜底（无网络）
    // ------------------------------------------------------------------

    private static BasebandCheckResult? LookupFallback(DeviceDetails d)
    {
        var expected = MatchBaseband(Fallback, d.ProductType!, d.ProductVersion!, d.BuildVersion,
            out var candidateKeys, out var hitKey);
        if (expected != null)
        {
            DiagTracer.Trace("Baseband",
                $"命中离线兜底库 → 命中键={hitKey} 尝试键=[{string.Join(", ", candidateKeys)}] " +
                $"期望={expected} 实际={d.BasebandVersion}");
            string normExpected = NormalizeBb(expected);
            string normActual = NormalizeBb(d.BasebandVersion!);
            var r = normExpected == normActual ? BasebandResult.Original : BasebandResult.NotOriginal;
            return new BasebandCheckResult
            {
                Result = r,
                ExpectedBaseband = expected,
                ActualBaseband = d.BasebandVersion,
                DeviceModel = d.ProductType,
                IosVersion = d.ProductVersion,
                Build = d.BuildVersion,
                MarketingName = d.MarketingName,
                Message = "(离线兜底数据) " + (r == BasebandResult.Original
                    ? "基带版本与内置记录一致，判定为原系统。"
                    : "基带版本与内置记录不符，可能是非原生系统。")
            };
        }
        DiagTracer.Trace("Baseband",
            $"离线兜底库无匹配 → 尝试键=[{string.Join(", ", candidateKeys)}]；内置库现有 {Fallback.Count} 条");
        return null;
    }

    private static int ParseMajor(string version)
    {
        var part = version.Split('.')[0];
        return int.TryParse(part, out var m) ? m : 0;
    }

    /// <summary>
    /// 归一化基带版本：去空白、转小写，并把每个以 “.” 分隔的段做「去前导零」，
    /// 使 “7.00.00” 与 “7.0.0” 视为相等，提升匹配率。
    /// </summary>
    private static string NormalizeBb(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Trim().ToLowerInvariant());
        sb.Replace(" ", "").Replace("\u00a0", "");
        var segments = sb.ToString().Split('.');
        for (int i = 0; i < segments.Length; i++)
        {
            var seg = segments[i].TrimStart('0');
            segments[i] = seg.Length == 0 ? "0" : seg;
        }
        return string.Join(".", segments);
    }
}
