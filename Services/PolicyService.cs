using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iMag.Services;

/// <summary>政策正文里的一段：h = 小标题，p = 段落，l = 列表项。</summary>
public sealed class PolicyBlock
{
    public string Kind { get; init; } = "p";
    public string Text { get; init; } = "";
}

/// <summary>一份政策文档（隐私政策 / 用户协议），结构与服务器 api/policy 返回的 JSON 一致。</summary>
public sealed class PolicyDoc
{
    public string Doc { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>政策版本，用日期串（如 2026-11-07），可直接按字符串比较新旧。</summary>
    public string Version { get; init; } = "";
    public string Updated { get; init; } = "";
    public IReadOnlyList<PolicyBlock> Blocks { get; init; } = Array.Empty<PolicyBlock>();
}

/// <summary>
/// 政策在线更新：GitHub 仓库放正文 → 我们自己的服务器转发（国内直连 GitHub 不稳）→ 客户端拉取。
///
///  · <see cref="SyncAllAsync"/> 启动时跑一次（通常在 <see cref="PolicyConsent"/> 的闸门里），
///    拿到比内置版本新的正文就缓存起来；
///  · <see cref="Privacy"/> / <see cref="Terms"/> 是内存里的最新副本，供阅读弹窗直接渲染；
///  · 缓存落在 %LOCALAPPDATA%\iMag\policy_*.json，断网时照样能打开上次同步到的版本。
/// </summary>
public static class PolicyService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private static readonly object Gate = new();
    private static PolicyDoc? _privacy;
    private static PolicyDoc? _terms;
    private static bool _cacheLoaded;

    /// <summary>内存里最新的隐私政策（没同步过则为 null）。</summary>
    public static PolicyDoc? Privacy { get { lock (Gate) return _privacy; } }

    /// <summary>内存里最新的用户协议（没同步过则为 null）。</summary>
    public static PolicyDoc? Terms { get { lock (Gate) return _terms; } }

    /// <summary>ISO 日期串比较：a 比 b 新返回 true。</summary>
    public static bool IsNewer(string a, string b)
        => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.CompareOrdinal(a, b) > 0;

    /// <summary>
    /// 把《隐私政策》和《用户协议》都同步一次（先读缓存，再要服务器）。
    /// 同意政策之前绝不联网；任一文档拉取失败都只是保留原内容。异常全部吞掉。
    /// </summary>
    public static async Task SyncAllAsync()
    {
        await EnsureCacheLoadedAsync();
        if (!AppSettings.Instance.PrivacyAccepted) return;
        if (!OnlineGate.Allowed) return;

        var privacy = await FetchAsync("privacy");
        if (privacy != null) SaveToMemory(privacy);

        var terms = await FetchAsync("terms");
        if (terms != null) SaveToMemory(terms);

        App.Log($"政策同步完成：隐私 {Privacy?.Version ?? "（未取到）"} / 协议 {Terms?.Version ?? "（未取到）"}");
    }

    /// <summary>读政策正文（首次调用时把磁盘缓存也带上；内存里没有就补一次网络请求）。</summary>
    public static async Task<PolicyDoc?> GetDocumentAsync(string doc)
    {
        await EnsureCacheLoadedAsync();
        bool wantTerms = string.Equals(doc, "terms", StringComparison.OrdinalIgnoreCase);

        var current = wantTerms ? Terms : Privacy;
        if (current == null && AppSettings.Instance.PrivacyAccepted)
        {
            var fetched = await FetchAsync(wantTerms ? "terms" : "privacy");
            if (fetched != null) SaveToMemory(fetched);
            current = wantTerms ? Terms : Privacy;
        }
        return current;
    }

    /// <summary>向服务器要一份政策。失败 / 没配服务器返回 null。</summary>
    public static async Task<PolicyDoc?> FetchAsync(string doc, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return null;
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;

        try
        {
            var url = $"{baseUrl.TrimEnd('/')}/api/policy?doc={Uri.EscapeDataString(doc)}";
            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            var parsed = Parse(json, doc);
            if (parsed != null) SaveRaw(doc, json);
            return parsed;
        }
        catch (Exception ex)
        {
            App.Log($"政策拉取失败（{doc}，用本地内置版本）: " + ex.Message);
            return null;
        }
    }

    // ---- 解析 / 缓存 ----

    private static PolicyDoc? Parse(string json, string fallbackDoc)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False) return null;

            var blocks = new List<PolicyBlock>();
            if (root.TryGetProperty("blocks", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in arr.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object) continue;
                    // 服务端统一用 k / t 两个短键，省一点传输体积
                    var kind = b.TryGetProperty("k", out var ke) ? ke.GetString() ?? "p" : "p";
                    var text = b.TryGetProperty("t", out var te) ? te.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    blocks.Add(new PolicyBlock { Kind = kind, Text = text });
                }
            }
            if (blocks.Count == 0) return null;

            var doc = new PolicyDoc
            {
                Doc = Str(root, "doc", fallbackDoc),
                Title = Str(root, "title", ""),
                Version = Str(root, "version", ""),
                Updated = Str(root, "updated", Str(root, "version", "")),
                Blocks = blocks
            };
            if (string.IsNullOrWhiteSpace(doc.Version)) return null;
            if (string.IsNullOrWhiteSpace(doc.Title)) return null;
            return doc;
        }
        catch (Exception ex)
        {
            App.Log("政策 JSON 解析失败: " + ex.Message);
            return null;
        }
    }

    private static string Str(JsonElement root, string name, string fallback)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static void SaveToMemory(PolicyDoc doc)
    {
        lock (Gate)
        {
            if (string.Equals(doc.Doc, "terms", StringComparison.OrdinalIgnoreCase)) _terms = doc;
            else _privacy = doc;
        }
    }

    private static string CachePath(string doc)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag");
        return Path.Combine(dir, "policy_" + doc + ".json");
    }

    private static void SaveRaw(string doc, string json)
    {
        try
        {
            var path = CachePath(doc);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }
        catch (Exception ex) { App.Log("政策缓存写入失败（忽略）: " + ex.Message); }
    }

    /// <summary>把磁盘上缓存的政策正文读进内存（只读一次；可安全重复调用）。</summary>
    public static async Task EnsureCacheLoadedAsync()
    {
        lock (Gate) { if (_cacheLoaded) return; }

        foreach (var doc in new[] { "privacy", "terms" })
        {
            try
            {
                var path = CachePath(doc);
                if (!File.Exists(path)) continue;
                var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                var parsed = Parse(json, doc);
                if (parsed != null) SaveToMemory(parsed);
            }
            catch (Exception ex) { App.Log($"政策缓存读取失败（{doc}）: " + ex.Message); }
        }

        lock (Gate) { _cacheLoaded = true; }
    }

    // ---- 渲染 ----

    /// <summary>把一份政策文档渲染成可滚动阅读的正文（与内置正文同一套排版）。</summary>
    public static ScrollViewer BuildScroll(PolicyDoc doc, double maxHeight = 460)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 640 };

        panel.Children.Add(new TextBlock
        {
            Text = doc.Title,
            FontSize = 24,
            FontWeight = FontWeights.Bold
        });
        panel.Children.Add(new TextBlock
        {
            Text = "最后更新：" + (string.IsNullOrWhiteSpace(doc.Updated) ? doc.Version : doc.Updated),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        });

        foreach (var block in doc.Blocks)
        {
            switch (block.Kind)
            {
                case "h":
                    panel.Children.Add(new TextBlock
                    {
                        Text = block.Text,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 16,
                        Margin = new Thickness(0, 14, 0, 2),
                        TextWrapping = TextWrapping.Wrap
                    });
                    break;
                case "l":
                    panel.Children.Add(new TextBlock
                    {
                        Text = "• " + block.Text,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 14,
                        Margin = new Thickness(16, 0, 0, 0)
                    });
                    break;
                default:
                    panel.Children.Add(new TextBlock
                    {
                        Text = block.Text,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 14
                    });
                    break;
            }
        }

        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = maxHeight
        };
    }
}
