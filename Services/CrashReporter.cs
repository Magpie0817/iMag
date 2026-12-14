using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Storage;

namespace iMag.Services;

/// <summary>一次崩溃的上报内容（序列化后用于本地队列与服务器上传）。</summary>
public sealed class CrashReport
{
    public string? Version { get; set; }
    public string? AppVersion { get; set; }
    public string Timestamp { get; set; } = "";
    public string? Kind { get; set; }
    public string Detail { get; set; } = "";
    public string? OS { get; set; }
}

/// <summary>
/// 崩溃日志上报：
///  - 任意崩溃处理器（UI / AppDomain / Task / 原生 / 初始化 / 启动）收集到的文本，先落地到
///    LocalFolder 的 crashes/ 队列（保证离线不丢），再立即尝试上传到服务器 /api/crash；
///  - 崩溃瞬间可能没网 / 进程即将退出导致上传失败，故 <see cref="FlushPendingAsync"/> 在
///    下次启动时补传所有未成功上传的崩溃日志（上传成功即删除本地文件）。
/// 所有异常被吞，保证上报失败绝不拖累主流程。
/// </summary>
public static class CrashReporter
{
    private const string QueueDir = "crashes";
    private const int DetailLimit = 8000;   // 单条崩溃详情上限，避免无限膨胀

    /// <summary>
    /// 统一的 JSON 选项。
    /// ★ 必须用小驼峰（camelCase）：服务端 crash.php 读的是 detail / appVersion / kind / os，
    ///   而 JsonSerializer 默认按属性名原样输出（Detail / AppVersion…），字段名对不上 →
    ///   服务端判定 detail 为空 → 直接返回 400「bad_payload」。这就是"崩溃日志传不上去"的原因。
    /// PropertyNameCaseInsensitive 让旧版 PascalCase 的本地队列文件仍能反序列化。
    /// </summary>
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>记录一次崩溃：写本地队列并立即尝试上传（best-effort，不阻塞调用方）。</summary>
    public static async Task ReportAsync(string detail, string? kind = null)
    {
        var report = Build(detail, kind);

        // 1) 落地本地队列（离线可补传）
        try
        {
            var folder = ApplicationData.Current.LocalFolder;
            var dir = await folder.CreateFolderAsync(QueueDir, CreationCollisionOption.OpenIfExists);
            var name = "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-ffff") + "-" +
                       Guid.NewGuid().ToString("N").Substring(0, 8) + ".json";
            var file = await dir.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteTextAsync(file, JsonSerializer.Serialize(report, JsonOpts));
        }
        catch (Exception ex)
        {
            App.Log("崩溃已记录但本地队列写入失败（将只依赖内存中的即时上传）: " + ex.Message);
        }

        // 2) 立即尝试上传
        await TryUploadAsync(report);
    }

    /// <summary>启动时补传上次遗留的崩溃日志（离线 / 崩溃瞬间未上传成功的）。</summary>
    public static async Task FlushPendingAsync()
    {
        try
        {
            var folder = ApplicationData.Current.LocalFolder;
            var dir = await folder.CreateFolderAsync(QueueDir, CreationCollisionOption.OpenIfExists);
            var files = await dir.GetFilesAsync();
            foreach (var f in files)
            {
                try
                {
                    var json = await FileIO.ReadTextAsync(f);
                    var report = JsonSerializer.Deserialize<CrashReport>(json, JsonOpts);
                    if (report == null) { await f.DeleteAsync(); continue; }
                    bool ok = await TryUploadAsync(report);
                    if (ok) await f.DeleteAsync();
                }
                catch (Exception ex)
                {
                    App.Log("补传崩溃日志跳过（下次再试）: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("读取崩溃队列失败（忽略）: " + ex.Message);
        }
    }

    private static CrashReport Build(string detail, string? kind)
    {
        var trimmed = string.IsNullOrEmpty(detail) ? ""
            : (detail.Length > DetailLimit ? detail.Substring(0, DetailLimit) + "\n…(已截断)" : detail);
        return new CrashReport
        {
            Version = "1",
            AppVersion = BuildVersion.Version,
            Timestamp = DateTime.Now.ToString("o"),
            Kind = kind,
            Detail = trimmed,
            OS = Environment.OSVersion.VersionString + (Environment.Is64BitOperatingSystem ? " (x64)" : " (x86)"),
        };
    }

    private static async Task<bool> TryUploadAsync(CrashReport report)
    {
        // 封禁态不上传（日志仍留在本地队列，解封后启动会补传）
        if (!OnlineGate.Allowed) return false;
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return false;   // 离线：留待下次启动补传

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            ClientInfo.Apply(client);
            var payload = JsonSerializer.Serialize(report, JsonOpts);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var resp = await client.PostAsync(baseUrl.TrimEnd('/') + "/api/crash", content);
            if (resp.IsSuccessStatusCode)
                return true;
            App.Log("崩溃日志上传返回非成功状态: " + (int)resp.StatusCode);
            return false;
        }
        catch (Exception ex)
        {
            App.Log("崩溃日志上传失败（将留待下次启动补传）: " + ex.Message);
            return false;
        }
    }
}
