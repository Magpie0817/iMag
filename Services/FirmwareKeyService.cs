using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 固件组件解密密钥（iBSS/iBEC/ramdisk/设备树/内核/applelogo 的 IV+Key）。
///
/// 32 位老设备的密钥是公开数据，但唯一权威来源 theapplewiki / theiphonewiki
/// 有 Cloudflare JS 挑战，客户端直连拿不到，所以走自建服务器中转：
///   客户端 → /api/fwkeys → 服务器 Playwright 抓 wiki → 落库永久缓存
/// 只有组件真的带 KBAG（加密）时才需要调用；iOS 10 的 32 位固件本身不加密。
/// </summary>
public static class FirmwareKeyService
{
    /// <summary>组件 → (IV, Key)。</summary>
    public sealed class ComponentKeys
    {
        public string Iv { get; init; } = "";
        public string Key { get; init; } = "";
    }

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        ClientInfo.Apply(c);
        return c;
    }

    /// <summary>
    /// 取一台设备某个构建的全部组件密钥。
    /// 失败返回 null；调用方只在组件加密时才依赖它。
    /// </summary>
    public static async Task<Dictionary<string, ComponentKeys>?> GetAsync(
        string identifier, string buildId, string version, CancellationToken ct)
    {
        try
        {
            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(baseUrl)) return null;

            var url = $"{baseUrl.TrimEnd('/')}/api/fwkeys" +
                      $"?device={Uri.EscapeDataString(identifier)}" +
                      $"&buildid={Uri.EscapeDataString(buildId)}" +
                      (string.IsNullOrWhiteSpace(version) ? "" : $"&version={Uri.EscapeDataString(version)}");

            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            var parsed = ParseJson(json);
            if (parsed != null && parsed.Count > 0) return parsed;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "密钥中转失败: " + ex.Message);
        }
        return null;
    }

    /// <summary>解析 fwkeys 接口 JSON：{"ok":true,"keys":{"iBSS":{"iv":"..","key":".."},...}}</summary>
    private static Dictionary<string, ComponentKeys>? ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("keys", out var obj) || obj.ValueKind != JsonValueKind.Object)
            return null;
        var result = new Dictionary<string, ComponentKeys>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            string? iv = prop.Value.TryGetProperty("iv", out var i) ? i.GetString() : null;
            string? key = prop.Value.TryGetProperty("key", out var k) ? k.GetString() : null;
            if (LooksLikeHex(iv, 32) && LooksLikeHex(key, 64))
                result[prop.Name] = new ComponentKeys { Iv = iv!, Key = key! };
        }
        return result;
    }

    /// <summary>校验 iv/key 的格式（32 位十六进制 / 64 位）。</summary>
    public static bool LooksLikeHex(string? v, int expected)
        => v != null && v.Length == expected && Regex.IsMatch(v, "^[0-9a-fA-F]+$");
}
