using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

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

/// <summary>
/// iBoot → iOS 版本 对照表（服务端 api/iboot.php）。
///
/// 两个方向：
///   · 上报：正常模式每次连上设备，把「机型 / iOS / Build / iBoot」记到服务器。
///     单台机器的数据没意义，但所有用户汇总起来就能覆盖各机型各版本；
///   · 反查：恢复 / DFU 模式读不到 iOS 版本，只有 SRTG（iBoot），按它查出
///     唯一的 iOS 版本，或一段版本区间。
///
/// 上报是尽力而为：未配置服务器、离线、接口报错都静默跳过，绝不影响连接主流程。
/// </summary>
public static class IbootMapService
{
    /// <summary>同一台设备、同一 iBoot + iOS 组合，12 小时内只上报一次（轮询会反复读到同样的值）。</summary>
    private static readonly TimeSpan ReportTtl = TimeSpan.FromHours(12);

    private static readonly Dictionary<string, DateTime> Reported = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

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

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() is { Length: > 0 } s ? s : null)
            : null;
}
