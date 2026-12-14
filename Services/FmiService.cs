using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using iMag.Helpers;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace iMag.Services;

/// <summary>
/// 一条激活锁查询结果。
///
/// 状态只有三种：on（开启）、off（关闭）、unknown（没查出来）。
/// 失败时 <see cref="Error"/> 是**给界面看的通用文案**；服务端原文只进日志，
/// 开发人员模式才回显（由 <see cref="ErrText"/> 统一守门）。
/// </summary>
public sealed class FmiLookup
{
    public string Sn { get; init; } = "";
    public string Fmi { get; init; } = "unknown";
    public string StatusText { get; init; } = "未知";
    public string Model { get; init; } = "";
    public string Imei { get; init; } = "";
    public string Imei2 { get; init; } = "";
    public string Meid { get; init; } = "";
    public string Eid { get; init; } = "";
    public bool Cached { get; init; }
    public long CheckedAt { get; init; }
    public int AgeSeconds { get; init; }

    /// <summary>界面用文案：永远是通用说法，不含服务端实现。</summary>
    public string? Error { get; init; }

    /// <summary>服务端原文：只进日志与开发者工具，不进日常界面。</summary>
    public string? ErrorDetail { get; init; }

    public bool Failed => !string.IsNullOrEmpty(Error);

    /// <summary>
    /// 型号列：失败时改显示失败原因。开发人员模式下才用服务端原文，
    /// 普通模式一律是通用文案 —— 这一列在结果表里，等于半个日常界面。
    /// </summary>
    public string DetailText => Failed
        ? (AppSettings.Instance.DeveloperMode && !string.IsNullOrEmpty(ErrorDetail)
            ? ErrorDetail!
            : (Error ?? ""))
        : Model;

    public string SourceText => Failed ? "失败" : (Cached ? "缓存" : "已查询");

    public string TimeText => CheckedAt <= 0
        ? "—"
        : DateTimeOffset.FromUnixTimeSeconds(CheckedAt).ToLocalTime().ToString("MM-dd HH:mm");

    /// <summary>激活锁开启 = 有锁 = 红；关闭 = 绿；未知 = 灰。</summary>
    public Brush StatusBrush => new SolidColorBrush(Fmi switch
    {
        "on"  => Color.FromArgb(255, 209, 52, 56),
        "off" => Color.FromArgb(255, 16, 124, 16),
        _     => Color.FromArgb(255, 128, 128, 128),
    });
}

/// <summary>一次批量查询的返回。</summary>
public sealed class FmiBatch
{
    public List<FmiLookup> Items { get; } = new();

    /// <summary>界面用文案。</summary>
    public string? Error { get; set; }

    /// <summary>服务端原文：只给开发者工具显示，日常界面不要用。</summary>
    public string? ErrorDetail { get; set; }
    public int Used { get; set; }
    public int Limit { get; set; }
    public int CacheHours { get; set; }
}

/// <summary>
/// 激活锁查询的服务端中转。
///
/// 客户端不直连上游：上游按次计费且密钥不能落到客户端，缓存也只有在服务端才做得成
/// （同一台机器换台电脑查、点两次按钮，都应该复用同一条结果）。
/// 鉴权走账号令牌 —— 服务端要求 can_developer，非开发者即使拿到接口地址也调不通。
/// </summary>
public static class FmiService
{
    /// <summary>单次请求最多带几个：再多上游容易顶到 nginx / PHP 的超时。</summary>
    public const int ChunkSize = 8;

    /// <summary>页面上一次最多填多少个标识（防止误粘贴一整列几万行）。</summary>
    public const int MaxItems = 200;

    public static bool Configured =>
        !string.IsNullOrWhiteSpace((AppSettings.Instance.ApiBaseUrl ?? "").Trim());

    private static string BaseUrl => (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');

    private static string Token =>
        AccountService.Instance.GetAccessToken(AccountProvider.Passport) ?? "";

    /// <summary>批量查询。失败时 <see cref="FmiBatch.Error"/> 有值，不抛异常（取消除外）。</summary>
    public static async Task<FmiBatch> QueryAsync(IReadOnlyList<string> sns, CancellationToken ct = default)
    {
        var batch = new FmiBatch();
        if (sns.Count == 0) return batch;

        var root = BaseUrl;
        if (root.Length == 0)
        {
            App.Log("激活锁查询：未配置服务器地址");
            batch.Error = "查询服务暂时不可用，请稍后重试。";
            return batch;
        }

        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["items"] = sns,
                ["token"] = Token,
            };

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            ClientInfo.Apply(client);
            var json = JsonSerializer.Serialize(payload);

            using var resp = await PostFmiAsync(client, root, json, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                App.Log($"激活锁查询失败：HTTP {(int)resp.StatusCode} {text}");
                batch.Error = FriendlyError((int)resp.StatusCode);
                batch.ErrorDetail = $"HTTP {(int)resp.StatusCode} {Clip(text)}";
                return batch;
            }

            if (!TryApplyJson(batch, text))
            {
                // 网关拦截页、PHP 提示、空响应都会走到这里。原文只留日志与开发者视图。
                App.Log($"激活锁查询返回非 JSON：HTTP {(int)resp.StatusCode} {Clip(text)}");
                batch.Error = "查询服务暂时不可用，请稍后重试。";
                batch.ErrorDetail = $"HTTP {(int)resp.StatusCode} 非 JSON：{Clip(text)}";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 异常里带主机名与端口，只进日志
            App.Log("激活锁查询异常: " + ex.Message);
            batch.Error = "查询服务连接失败，请稍后重试。";
            batch.ErrorDetail = ex.Message;
        }
        return batch;
    }

    /// <summary>
    /// 发查询请求。少数部署没启用 rewrite：`/api/fmi` 会直接 404，直连 `/api/fmi.php` 才通 ——
    /// 降价接口就是这么踩到的（客户端日志里那条「HTTP 404」），这里一次兜住。
    /// 每次都必须新建 StringContent：它发过一次就不能复用。
    /// </summary>
    private static async Task<HttpResponseMessage> PostFmiAsync(HttpClient client, string root,
                                                                string json, CancellationToken ct)
    {
        var resp = await client.PostAsync(root + "/api/fmi",
            new StringContent(json, Encoding.UTF8, "application/json"), ct);
        if ((int)resp.StatusCode != 404) return resp;

        App.Log("激活锁查询：/api/fmi 返回 404，改用 /api/fmi.php 重试");
        resp.Dispose();
        return await client.PostAsync(root + "/api/fmi.php",
            new StringContent(json, Encoding.UTF8, "application/json"), ct);
    }

    /// <summary>最近查过的记录（服务端缓存表，按查询时间倒序）。</summary>
    public static async Task<FmiBatch> HistoryAsync(int limit = 100, CancellationToken ct = default)
    {
        var batch = new FmiBatch();
        var root = BaseUrl;
        if (root.Length == 0)
        {
            App.Log("激活锁查询：未配置服务器地址");
            batch.Error = "查询服务暂时不可用，请稍后重试。";
            return batch;
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            ClientInfo.Apply(client);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{root}/api/fmi?limit={limit}");
            var token = Token;
            if (token.Length > 0)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await client.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                App.Log($"激活锁历史失败：HTTP {(int)resp.StatusCode} {text}");
                batch.Error = FriendlyError((int)resp.StatusCode);
                batch.ErrorDetail = $"HTTP {(int)resp.StatusCode} {Clip(text)}";
                return batch;
            }

            if (!TryApplyJson(batch, text))
            {
                App.Log($"激活锁历史返回非 JSON：HTTP {(int)resp.StatusCode} {Clip(text)}");
                batch.Error = "读取历史记录失败，请稍后重试。";
                batch.ErrorDetail = $"HTTP {(int)resp.StatusCode} 非 JSON：{Clip(text)}";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            App.Log("激活锁历史异常: " + ex.Message);
            batch.Error = "读取历史记录失败，请稍后重试。";
            batch.ErrorDetail = ex.Message;
        }
        return batch;
    }

    /// <summary>
    /// 解析服务端返回。<b>只有确认是 JSON 才解析</b>：网关拦截页、PHP 提示、空响应
    /// 都会让 JsonDocument 直接抛异常，而那条例外消息既不该出现在界面上，
    /// 也不该把整次查询说成「网络断了」。返回 false，由调用方给通用文案。
    /// </summary>
    private static bool TryApplyJson(FmiBatch batch, string? text)
    {
        var t = (text ?? "").Trim().TrimStart('\uFEFF');
        if (t.Length == 0 || (t[0] != '{' && t[0] != '[')) return false;

        // 首字符对了也可能是半截 JSON（响应被截断 / 缓冲区刷到一半），
        // 照样会抛 JsonException，所以这一层也一起兜住。
        JsonDocument doc;
        try { doc = JsonDocument.Parse(t); }
        catch (JsonException) { return false; }

        using (doc)
        {
            var root = doc.RootElement;

            if (root.TryGetProperty("cacheHours", out var ch) && ch.TryGetInt32(out var hours))
                batch.CacheHours = hours;

            if (root.TryGetProperty("quota", out var quota) && quota.ValueKind == JsonValueKind.Object)
            {
                if (quota.TryGetProperty("used", out var u) && u.TryGetInt32(out var used)) batch.Used = used;
                if (quota.TryGetProperty("limit", out var l) && l.TryGetInt32(out var lim)) batch.Limit = lim;
            }

            if (!root.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return true;

            foreach (var el in arr.EnumerateArray())
            {
                var err = RawError(el);

                batch.Items.Add(new FmiLookup
                {
                    Sn = Str(el, "sn"),
                    Fmi = Str(el, "fmi", "unknown"),
                    StatusText = Str(el, "statusText", "未知"),
                    Model = Str(el, "model"),
                    Imei = Str(el, "imei"),
                    Imei2 = Str(el, "imei2"),
                    Meid = Str(el, "meid"),
                    Eid = Str(el, "eid"),
                    Cached = el.TryGetProperty("cached", out var c) && c.ValueKind == JsonValueKind.True,
                    CheckedAt = el.TryGetProperty("checkedAt", out var t2) && t2.TryGetInt64(out var ts) ? ts : 0,
                    AgeSeconds = el.TryGetProperty("ageSeconds", out var a) && a.TryGetInt32(out var age) ? age : 0,
                    // 原文只进日志；界面拿通用文案（开发者工具读 ErrorDetail）
                    Error = err == null ? null : ErrText.LogOnly(err, "查询失败，请稍后重试。"),
                    ErrorDetail = err,
                });
            }
        }
        return true;
    }

    /// <summary>服务端返回的行级原因原文；没有 error 字段返回 null（成功条目不能被标成失败）。</summary>
    private static string? RawError(JsonElement el)
    {
        if (!el.TryGetProperty("error", out var e) || e.ValueKind != JsonValueKind.String) return null;
        var raw = e.GetString();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    /// <summary>服务端响应只留前 200 字，避免整页 HTML 灌进日志与开发者视图。</summary>
    private static string Clip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var t = text.Trim();
        return t.Length <= 200 ? t : t[..200] + "…";
    }

    private static string Str(JsonElement el, string name, string fallback = "")
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return fallback;
        var s = v.GetString();
        return string.IsNullOrWhiteSpace(s) ? fallback : s;
    }

    private static string FriendlyError(int status) => status switch
    {
        401 => "登录已失效，请重新登录。",
        403 => "该功能仅对开发者开放。",
        400 => "提交的内容不正确，请检查标识格式。",
        429 => "查询过于频繁，请稍后再试。",
        _   => "查询服务暂时不可用，请稍后重试。",
    };
}
