using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace iMag.Services;

/// <summary>
/// 服务器下发的「更新信息」。
/// </summary>
public sealed class UpdateInfo
{
    public string Version { get; set; } = "";
    public string Changelog { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public bool Mandatory { get; set; }
    public string ReleaseDate { get; set; } = "";
}

/// <summary>更新检查的结果状态。</summary>
public enum UpdateCheckStatus { UpdateAvailable, UpToDate, Error, Offline }

/// <summary>一次更新检查的完整结果（含状态、可用时的更新信息与错误信息）。</summary>
public sealed class UpdateCheckSummary
{
    public UpdateCheckStatus Status { get; init; }
    public UpdateInfo? Info { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 远程配置中枢：
///  - <see cref="SyncDeviceConfigAsync"/> 启动拉取服务器设备配置，合并进内置映射表（离线时回退本地缓存）。
///  - <see cref="CheckUpdateAsync"/> 检查是否有新版本。
/// 所有网络/解析异常都被吞掉，保证联网失败不影响主流程。
/// 服务器地址取自 AppSettings.ApiBaseUrl，留空则完全离线。
/// </summary>
public static class RemoteConfig
{
    private const string CacheFile = "device_config_cache.json";

    /// <summary>启动同步：先加载本地缓存（离线可用），再尝试联网拉取最新设备配置并合并。</summary>
    public static async Task SyncDeviceConfigAsync()
    {
        // 1) 本地缓存优先，保证断网也能用上一次的配置
        try { await LoadCacheAsync(); } catch { /* 忽略 */ }

        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return;
        // 封禁态：本地缓存照常加载（离线可用），但不发起任何网络请求
        if (!OnlineGate.Allowed) { App.Log("账号已封禁：跳过远程设备配置同步"); return; }

        // 2) 联网拉取并合并
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(baseUrl.TrimEnd('/') + "/api/devices");
            ApplyDeviceJson(json);
            await SaveCacheAsync(json);
        }
        catch (Exception ex)
        {
            App.Log("远程设备配置拉取失败（使用缓存/内置）: " + ex.Message);
        }
    }

    /// <summary>检查更新：返回完整结果（状态 + 可用时的更新信息 + 错误信息）。</summary>
    public static async Task<UpdateCheckSummary> CheckUpdateAsync(string currentVersion)
    {
        if (!OnlineGate.Allowed)
            return new UpdateCheckSummary { Status = UpdateCheckStatus.Offline, ErrorMessage = OnlineGate.BlockedMessage };
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new UpdateCheckSummary { Status = UpdateCheckStatus.Offline };

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            var url = $"{baseUrl.TrimEnd('/')}/api/update?current={Uri.EscapeDataString(currentVersion)}";
            var json = await client.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool update = root.TryGetProperty("update", out var up) && up.ValueKind == JsonValueKind.True;
            if (!update)
                return new UpdateCheckSummary { Status = UpdateCheckStatus.UpToDate };

            var info = new UpdateInfo
            {
                Version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "",
                Changelog = root.TryGetProperty("changelog", out var c) ? c.GetString() ?? "" : "",
                DownloadUrl = root.TryGetProperty("downloadUrl", out var d) ? d.GetString() ?? "" : "",
                Mandatory = root.TryGetProperty("mandatory", out var m) && m.ValueKind == JsonValueKind.True,
                ReleaseDate = root.TryGetProperty("releaseDate", out var rd) ? rd.GetString() ?? "" : ""
            };
            return new UpdateCheckSummary { Status = UpdateCheckStatus.UpdateAvailable, Info = info };
        }
        catch (Exception ex)
        {
            // 异常里带主机名与端口，只写日志，界面上只说结论
            App.Log("更新检查失败: " + ex.Message);
            return new UpdateCheckSummary { Status = UpdateCheckStatus.Error, ErrorMessage = null };
        }
    }

    /// <summary>
    /// 取【指定版本】的更新日志（不是最新的那版）。
    /// 例如当前程序是 26.11.05(200)，就只问服务器要 200 这个构建的日志。
    /// 服务器有记录但内容为空时返回 (true, "") —— 调用方显示「暂无」；
    /// 没联网 / 请求失败返回 (false, "")。
    /// </summary>
    public static async Task<(bool Ok, string Changelog)> GetChangelogAsync(string version, CancellationToken ct = default)
    {
        if (!OnlineGate.Allowed) return (false, "");
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return (false, "");

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            ClientInfo.Apply(client);
            var url = $"{baseUrl.TrimEnd('/')}/api/changelog?version={Uri.EscapeDataString(version ?? "")}";
            var json = await client.GetStringAsync(url, ct).ConfigureAwait(true);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                return (false, "");

            var text = root.TryGetProperty("changelog", out var c) ? c.GetString() ?? "" : "";
            return (true, text.Trim());
        }
        catch (Exception ex)
        {
            App.Log("获取更新日志失败: " + ex.Message);
            return (false, "");
        }
    }

    private static void ApplyDeviceJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        var images = new Dictionary<string, (string Key, string Color, bool Img)>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, (string Name, string Cpu)>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in imgs.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                var key = p.Value.TryGetProperty("key", out var k) ? k.GetString() ?? p.Name : p.Name;
                var color = p.Value.TryGetProperty("color", out var col) ? col.GetString() ?? "Blue" : "Blue";
                var img = p.Value.TryGetProperty("img", out var im) && im.ValueKind == JsonValueKind.True;
                images[p.Name] = (key, color, img);
            }
        }
        if (root.TryGetProperty("models", out var mods) && mods.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in mods.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                var name = p.Value.TryGetProperty("name", out var n) ? n.GetString() ?? p.Name : p.Name;
                var cpu = p.Value.TryGetProperty("cpu", out var cpuEl) ? cpuEl.GetString() ?? "—" : "—";
                models[p.Name] = (name, cpu);
            }
        }

        DeviceImageMap.MergeImages(images);
        DeviceModelMap.MergeModels(models);

        // 服务器下发的基带对照（供基带检查优先使用）
        if (root.TryGetProperty("basebands", out var bbs) && bbs.ValueKind == JsonValueKind.Object)
        {
            var basebands = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in bbs.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var v = p.Value.GetString();
                if (!string.IsNullOrWhiteSpace(v)) basebands[p.Name] = v!;
            }
            BasebandChecker.SetServerBasebands(basebands);
        }

        // 服务器下发的插件本体位置：越狱设备连上后按这份清单去改名（bbver 会篡改基带版本号）。
        // 两种写法都认：{ "bbver": { "paths": [...] } } 和 { "pluginPaths": [...] }。
        var pluginPaths = new List<string>();
        if (root.TryGetProperty("bbver", out var bbver) && bbver.ValueKind == JsonValueKind.Object &&
            bbver.TryGetProperty("paths", out var bbPaths) && bbPaths.ValueKind == JsonValueKind.Array)
            CollectStrings(bbPaths, pluginPaths);
        if (root.TryGetProperty("pluginPaths", out var pp) && pp.ValueKind == JsonValueKind.Array)
            CollectStrings(pp, pluginPaths);
        BbverGuard.SetServerPaths(pluginPaths);
    }

    private static void CollectStrings(JsonElement array, List<string> target)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var value = item.GetString();
            if (!string.IsNullOrWhiteSpace(value)) target.Add(value!);
        }
    }

    private static async Task LoadCacheAsync()
    {
        try
        {
            var folder = ApplicationData.Current.LocalFolder;
            var file = await folder.GetFileAsync(CacheFile);
            var json = await FileIO.ReadTextAsync(file);
            ApplyDeviceJson(json);
        }
        catch (FileNotFoundException) { /* 无缓存 */ }
        catch (Exception ex) { App.Log("读取设备配置缓存失败: " + ex.Message); }
    }

    private static async Task SaveCacheAsync(string json)
    {
        try
        {
            var folder = ApplicationData.Current.LocalFolder;
            var file = await folder.CreateFileAsync(CacheFile, CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteTextAsync(file, json);
        }
        catch (Exception ex) { App.Log("写入设备配置缓存失败: " + ex.Message); }
    }
}
