using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;

namespace iMag.Services;

/// <summary>应用商店里的一条结果。字段全部来自 Apple 的公开目录接口。</summary>
public sealed class StoreApp : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private string _installedVersion = "";

    public long TrackId { get; init; }
    public string Name { get; init; } = "";
    public string Seller { get; init; } = "";
    public string BundleId { get; init; } = "";
    public string Version { get; init; } = "";
    public string Category { get; init; } = "";
    public string PriceText { get; init; } = "";
    public bool IsFree { get; init; }
    public double Rating { get; init; }
    public int RatingCount { get; init; }
    public long SizeBytes { get; init; }
    public string MinimumOs { get; init; } = "";
    public string Description { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string IconUrl { get; init; } = "";
    public IReadOnlyList<string> Screenshots { get; init; } = Array.Empty<string>();

    /// <summary>本机已安装的版本；空串表示没装。由页面在展示前填。</summary>
    public string InstalledVersion
    {
        get => _installedVersion;
        set
        {
            if (_installedVersion == value) return;
            _installedVersion = value ?? "";
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ActionText)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ActionHint)));
        }
    }

    /// <summary>「本机 3.2.1」这类辅助说明；没装则为空。</summary>
    public string ActionHint => InstalledVersion.Length > 0 ? "本机 " + InstalledVersion : "";

    public string StoreUrl => TrackId > 0 ? $"https://apps.apple.com/cn/app/id{TrackId}" : "";

    public string ActionText
    {
        get
        {
            if (InstalledVersion.Length > 0)
                return string.Equals(InstalledVersion, Version, StringComparison.OrdinalIgnoreCase)
                    ? "已安装" : "更新";
            return IsFree ? "获取" : (PriceText.Length > 0 ? PriceText : "获取");
        }
    }

    public string SizeText => SizeBytes > 0 ? FormatSize(SizeBytes) : "";

    public string RatingText => Rating > 0 ? Rating.ToString("0.0", CultureInfo.InvariantCulture) : "—";

    public string RatingCountText => RatingCount > 0 ? FormatCount(RatingCount) : "";

    /// <summary>「★ 4.6 · 12.3 万 · 88 MB」这一行。</summary>
    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (Rating > 0) parts.Add("★ " + RatingText);
            if (RatingCount > 0) parts.Add(RatingCountText + " 个评分");
            if (SizeBytes > 0) parts.Add(SizeText);
            return string.Join("，", parts);
        }
    }

    /// <summary>副标题：开发者 · 类别，App Store 列表里的那一行灰字。</summary>
    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (Seller.Length > 0) parts.Add(Seller);
            if (Category.Length > 0) parts.Add(Category);
            return string.Join("，", parts);
        }
    }

    private BitmapImage? _icon;

    /// <summary>图标：绑定发生在 UI 线程，这里延迟创建（一张图只建一次）。</summary>
    public BitmapImage? Icon
    {
        get
        {
            if (_icon != null || IconUrl.Length == 0) return _icon;
            try
            {
                _icon = new BitmapImage
                {
                    UriSource = new Uri(IconUrl, UriKind.Absolute),
                    DecodePixelWidth = 180
                };
            }
            catch { }
            return _icon;
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "";
        double mb = bytes / 1024.0 / 1024.0;
        return mb >= 1024
            ? (mb / 1024).ToString("0.00", CultureInfo.InvariantCulture) + " GB"
            : (mb >= 100 ? mb.ToString("0", CultureInfo.InvariantCulture)
                         : mb.ToString("0.0", CultureInfo.InvariantCulture)) + " MB";
    }

    private static string FormatCount(int n)
    {
        if (n >= 10000) return (n / 10000.0).ToString("0.#", CultureInfo.InvariantCulture) + " 万";
        return n.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>商店请求失败：消息是给用户看的中性说法，具体原因只进日志。</summary>
public sealed class StoreException : Exception
{
    public StoreException(string message) : base(message) { }
}

/// <summary>今日降价 / 限免的一项。价格由服务器按天比对得出。</summary>
public sealed class StoreDeal
{
    public long TrackId { get; init; }
    public string Name { get; init; } = "";
    public string Artist { get; init; } = "";
    public string IconUrl { get; init; } = "";
    public double Price { get; init; }
    public double PrevPrice { get; init; }
    /// <summary>free = 限免，drop = 降价。</summary>
    public string Kind { get; init; } = "drop";

    public bool IsFree => Kind == "free" || Price <= 0;

    public string PriceText => IsFree ? "免费" : "¥" + Price.ToString("0.00", CultureInfo.InvariantCulture);

    public string PrevPriceText => "¥" + PrevPrice.ToString("0.00", CultureInfo.InvariantCulture);

    public string StoreUrl => TrackId > 0 ? $"https://apps.apple.com/cn/app/id{TrackId}" : "";

    private BitmapImage? _icon;

    public BitmapImage? Icon
    {
        get
        {
            if (_icon != null || IconUrl.Length == 0) return _icon;
            try
            {
                _icon = new BitmapImage
                {
                    UriSource = new Uri(IconUrl, UriKind.Absolute),
                    DecodePixelWidth = 160,
                };
            }
            catch { }
            return _icon;
        }
    }
}

/// <summary>
/// App Store 目录查询：搜索 / 榜单 / 详情。
///
/// 走 Apple 的公开目录接口（itunes.apple.com），无需密钥，但有三条硬限制：
///   ① 约 20 次/分钟；超限时不报错，而是**返回空结果** —— 所以空结果不能当真，必须缓存；
///   ② Content-Type 是 text/javascript，不能按 JSON 类型强解，只能读文本再解析；
///   ③ 图标默认 100x100，把 URL 里的 100x100bb 换成 600x600bb 才是能看的尺寸。
/// 同一查询 30 分钟内复用，榜单整页只发两次请求（RSS 取 id + lookup 取详情）。
/// </summary>
public sealed class StoreService
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly Dictionary<string, (DateTime At, object Value)> _cache = new();
    private readonly object _gate = new();

    public StoreService()
    {
        try
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*");
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "iMag/1.0");
        }
        catch { }
    }

    private bool TryGet<T>(string key, out T value)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < Ttl && hit.Value is T typed)
            {
                value = typed;
                return true;
            }
        }
        value = default!;
        return false;
    }

    private void Put(string key, object value)
    {
        lock (_gate) _cache[key] = (DateTime.UtcNow, value);
    }

    // ---------------------------------------------------------------- 搜索

    public async Task<IReadOnlyList<StoreApp>> SearchAsync(string term, CancellationToken ct)
    {
        term = (term ?? "").Trim();
        if (term.Length == 0) return Array.Empty<StoreApp>();

        string key = "search:" + term.ToLowerInvariant();
        if (TryGet<IReadOnlyList<StoreApp>>(key, out var hit)) return hit;

        var url = "https://itunes.apple.com/search?term=" + Uri.EscapeDataString(term) +
                  "&country=cn&entity=software&limit=30";
        var list = await FetchAppsAsync(url, ct);
        Put(key, list);
        return list;
    }

    // ---------------------------------------------------------------- 榜单

    public async Task<IReadOnlyList<StoreApp>> ChartAsync(bool free, CancellationToken ct)
    {
        string key = free ? "chart:free" : "chart:paid";
        if (TryGet<IReadOnlyList<StoreApp>>(key, out var hit)) return hit;

        string feed = free ? "topfreeapplications" : "toppaidapplications";
        string rss = $"https://itunes.apple.com/cn/rss/{feed}/limit=25/json";

        var ids = new List<long>();
        try
        {
            string json = await GetTextAsync(rss, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("feed", out var feedEl) &&
                feedEl.TryGetProperty("entry", out var entries))
            {
                // 只有一条时 Apple 返回对象而不是数组
                if (entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in entries.EnumerateArray()) AddId(e, ids);
                }
                else if (entries.ValueKind == JsonValueKind.Object)
                {
                    AddId(entries, ids);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (StoreException) { throw; }
        catch (Exception ex)
        {
            App.Log("商店榜单解析失败: " + ex.Message);
        }

        if (ids.Count == 0) return Array.Empty<StoreApp>();

        var list = await LookupAsync(ids, ct);
        Put(key, list);
        return list;
    }

    private static void AddId(JsonElement entry, List<long> ids)
    {
        try
        {
            if (!entry.TryGetProperty("id", out var idEl)) return;
            if (!idEl.TryGetProperty("attributes", out var attrs)) return;
            if (!attrs.TryGetProperty("im:id", out var v)) return;
            if (long.TryParse(v.GetString(), out long id)) ids.Add(id);
        }
        catch { }
    }

    // ---------------------------------------------------------------- 详情

    public async Task<IReadOnlyList<StoreApp>> LookupAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var arr = ids.Where(i => i > 0).Distinct().Take(50).ToArray();
        if (arr.Length == 0) return Array.Empty<StoreApp>();

        string key = "lookup:" + string.Join(",", arr);
        if (TryGet<IReadOnlyList<StoreApp>>(key, out var hit)) return hit;

        var url = "https://itunes.apple.com/lookup?country=cn&id=" + string.Join(",", arr);
        var list = await FetchAppsAsync(url, ct);
        Put(key, list);
        return list;
    }

    // ---------------------------------------------------------------- 今日降价 / 限免

    /// <summary>
    /// 今日降价与限免。价格历史在服务器上按天存了快照，客户端只取结论，
    /// 不再各自请求 Apple（那会撞上每分钟 20 次的静默限流）。
    /// </summary>
    public async Task<IReadOnlyList<StoreDeal>> DealsAsync(CancellationToken ct)
    {
        if (TryGet<IReadOnlyList<StoreDeal>>("deals", out var hit)) return hit;

        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) return Array.Empty<StoreDeal>();

        var result = new List<StoreDeal>();
        try
        {
            // 服务端第一次请求当天榜单时要现抓两页（2~4 秒），单独给一个宽松点的超时
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            ClientInfo.Apply(http);

            // 接口按「无扩展名」约定调用，靠服务端 rewrite 补 .php。
            // 少数部署没带那条 rewrite（Apache 没启用 mod_rewrite / 只上传了 php 文件），
            // 这时 /api/store 会 404 —— 再用 .php 直连一次，省得功能整段消失。
            using var resp = await GetDealsAsync(http, baseUrl, ct);
            string text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                App.Log($"商店降价接口失败：HTTP {(int)resp.StatusCode}");
                return result;
            }

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var el in arr.EnumerateArray())
            {
                long id = GetLong(el, "appId");
                string name = GetString(el, "name");
                if (id <= 0 || name.Length == 0) continue;

                result.Add(new StoreDeal
                {
                    TrackId = id,
                    Name = name,
                    Artist = GetString(el, "artist"),
                    IconUrl = GetString(el, "icon"),
                    Price = GetDouble(el, "price"),
                    PrevPrice = GetDouble(el, "prevPrice"),
                    Kind = GetString(el, "kind"),
                });

                // 服务端会一次给出上百条，但这一栏是横向卡片且没有虚拟化：
                // 全量塞进可视树会一次性解码上百张图标，滚动就顿。留前 80 个足够翻。
                if (result.Count >= 80) break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            App.Log("读取今日降价失败: " + ex.Message);
            return result;
        }

        Put("deals", result);
        return result;
    }

    /// <summary>
    /// 取降价接口。先走 <c>/api/store</c>（服务端 rewrite 补 .php），
    /// 404 时再直连 <c>/api/store.php</c> —— 有些部署没启用 rewrite，
    /// 不带这个兜底整个栏目会静默消失。
    /// </summary>
    private static async Task<HttpResponseMessage> GetDealsAsync(
        HttpClient http, string baseUrl, CancellationToken ct)
    {
        var resp = await http.GetAsync(baseUrl + "/api/store?action=deals", ct);
        if (resp.StatusCode != System.Net.HttpStatusCode.NotFound) return resp;

        resp.Dispose();
        return await http.GetAsync(baseUrl + "/api/store.php?action=deals", ct);
    }

    // ---------------------------------------------------------------- 发送

    private async Task<IReadOnlyList<StoreApp>> FetchAppsAsync(string url, CancellationToken ct)
    {
        if (!OnlineGate.Allowed) throw new StoreException(OnlineGate.BlockedMessage);

        string json = await GetTextAsync(url, ct);
        var result = new List<StoreApp>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var el in results.EnumerateArray())
            {
                var app = Parse(el);
                if (app != null) result.Add(app);
            }
        }
        catch (JsonException ex)
        {
            App.Log("商店响应不是有效 JSON: " + ex.Message);
            return result;
        }
        return result;
    }

    private async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            string text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                App.Log($"商店请求失败：HTTP {(int)resp.StatusCode} {url}");
                // 429 与「静默空结果」都是限流，换一句话提示用户稍等
                throw new StoreException((int)resp.StatusCode == 429
                    ? "请求过于频繁，请稍后再试。"
                    : "应用商店暂时无法访问，请稍后重试。");
            }
            return text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient 超时也抛这个类型：调用方取消才算取消，其余一律按超时提示
            throw new StoreException("应用商店响应超时，请稍后重试。");
        }
        catch (OperationCanceledException) { throw; }
        catch (StoreException) { throw; }
        catch (HttpRequestException ex)
        {
            App.Log("商店网络请求失败: " + ex.Message);
            throw new StoreException("无法连接应用商店，请检查网络后重试。");
        }
    }

    private static StoreApp? Parse(JsonElement el)
    {
        try
        {
            long id = GetLong(el, "trackId");
            string name = GetString(el, "trackName");
            if (id <= 0 || name.Length == 0) return null;

            var shots = new List<string>();
            if (el.TryGetProperty("screenshotUrls", out var sc) && sc.ValueKind == JsonValueKind.Array)
                foreach (var s in sc.EnumerateArray())
                {
                    var v = s.GetString();
                    if (!string.IsNullOrEmpty(v)) shots.Add(v);
                }

            string icon = GetString(el, "artworkUrl512");
            if (icon.Length == 0) icon = Upsize(GetString(el, "artworkUrl100"));
            icon = Upsize(icon);

            double price = GetDouble(el, "price");

            return new StoreApp
            {
                TrackId = id,
                Name = name,
                Seller = GetString(el, "sellerName"),
                BundleId = GetString(el, "bundleId"),
                Version = GetString(el, "version"),
                Category = GetString(el, "primaryGenreName"),
                PriceText = GetString(el, "formattedPrice"),
                IsFree = price <= 0,
                Rating = GetDouble(el, "averageUserRating"),
                RatingCount = (int)GetLong(el, "userRatingCount"),
                SizeBytes = GetLong(el, "fileSizeBytes"),
                MinimumOs = GetString(el, "minimumOsVersion"),
                Description = GetString(el, "description"),
                ReleaseNotes = GetString(el, "releaseNotes"),
                IconUrl = icon,
                Screenshots = shots,
            };
        }
        catch { return null; }
    }

    /// <summary>100x100bb → 600x600bb。Apple 不保证这个约定，取不到就算了。</summary>
    private static string Upsize(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        if (url.Contains("100x100bb")) return url.Replace("100x100bb", "600x600bb");
        return url;
    }

    private static string GetString(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.ToString(),
            _ => "",
        };
    }

    private static long GetLong(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long s)) return s;
        return 0;
    }

    private static double GetDouble(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)) return s;
        return 0;
    }
}
