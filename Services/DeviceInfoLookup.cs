using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>服务器按序列号 / ECID 查回来的设备资料。</summary>
public sealed class RemoteDeviceInfo
{
    public bool Found { get; init; }
    public string? ProductType { get; init; }
    public string? ProductVersion { get; init; }
    public string? BuildVersion { get; init; }
    /// <summary>上次正常模式连接时读到的 iBoot 版本（老记录可能没有）。</summary>
    public string? FirmwareVersion { get; init; }
    public string? MarketingName { get; init; }
    public string? Serial { get; init; }
    public string? Ecid { get; init; }
    public string? LastSeen { get; init; }
}

/// <summary>
/// 用序列号 / ECID 向自建服务器查设备资料（api/deviceinfo.php）。
/// 恢复模式拿不到机型（PRODUCT），但能拿到 SRNM，这是最可靠的补全方式。
/// </summary>
public static class DeviceInfoLookup
{
    public static async Task<RemoteDeviceInfo?> LookupAsync(string? serial, string? ecid, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return null;
        try
        {
            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl)) return null;

            var s = (serial ?? "").Trim();
            var e = (ecid ?? "").Trim();
            if (s is "" or "—") s = "";
            if (e is "" or "—") e = "";
            if (s == "" && e == "") return null;

            var url = $"{baseUrl}/api/deviceinfo?serial={Uri.EscapeDataString(s)}&ecid={Uri.EscapeDataString(e)}";
            DiagTracer.Trace("Recovery", "查询设备资料: " + url);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var json = await client.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;

            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!r.TryGetProperty("found", out var f) || f.ValueKind != JsonValueKind.True) return null;

            return new RemoteDeviceInfo
            {
                Found = true,
                ProductType = Str(r, "productType"),
                ProductVersion = Str(r, "productVersion"),
                BuildVersion = Str(r, "buildVersion"),
                FirmwareVersion = Str(r, "firmwareVersion"),
                MarketingName = Str(r, "marketingName"),
                Serial = Str(r, "serial"),
                Ecid = Str(r, "ecid"),
                LastSeen = Str(r, "lastSeen")
            };
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Recovery", "查询设备资料失败（忽略）: " + ex.Message);
            return null;
        }
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() is { Length: > 0 } s ? s : null)
            : null;
}
