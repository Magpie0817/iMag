using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 静默遥测：语言调查与工具使用统计。
///
/// 只在隐私政策已同意、账号未被封禁时上报；全部 fire-and-forget，
/// 失败绝不影响界面。上报内容不含任何硬件信息，只有：
///   - 语言调查：系统语言 + 界面语言 + 客户端版本 + Windows 版本
///   - 工具使用：工具 id
/// 身份只有安装级随机 id（X-Client-Anon），卸载重装即换新的。
/// </summary>
public static class TelemetryService
{
    private static bool _running;

    /// <summary>
    /// 语言上报：系统语言 / 界面语言 / 客户端版本 / Windows 版本。
    /// 同一组合只在「发生变化」时上报一次（切语言、升级版本都会再报一次）。
    /// </summary>
    public static async Task ReportLanguageAsync()
    {
        try
        {
            if (_running) return;
            _running = true;
            try
            {
                var s = AppSettings.Instance;
                if (!s.PrivacyAccepted) return;
                if (!OnlineGate.Allowed) return;
                var baseUrl = (s.ApiBaseUrl ?? "").Trim();
                if (string.IsNullOrWhiteSpace(baseUrl)) return;

                string sysLang = SafeLang(CultureInfo.InstalledUICulture.Name);
                string uiLang = SafeLang(L.Current);
                string version = SafeAscii(global::iMag.BuildVersion.Version);
                string os = GetOsDescription();

                string combo = $"{sysLang}|{uiLang}|{version}";
                if (combo == s.LastLangReport) return;   // 没变化不重复报

                var payload = JsonSerializer.Serialize(new
                {
                    sysLang,
                    uiLang,
                    appVersion = version,
                    os,
                });
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                ClientInfo.Apply(client);
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var resp = await client.PostAsync(baseUrl.TrimEnd('/') + "/api/langreport", content);
                if (resp.IsSuccessStatusCode)
                    s.LastLangReport = combo;              // 成功才记住，下次重试
            }
            finally { _running = false; }
        }
        catch (Exception ex)
        {
            App.Log("语言上报失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>工具使用上报：打开工具时调用一次，完全静默。</summary>
    public static async Task ReportToolAsync(string toolId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(toolId)) return;
            var s = AppSettings.Instance;
            if (!s.PrivacyAccepted) return;
            if (!OnlineGate.Allowed) return;
            var baseUrl = (s.ApiBaseUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(baseUrl)) return;

            var payload = JsonSerializer.Serialize(new { tool = toolId });
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            ClientInfo.Apply(client);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            await client.PostAsync(baseUrl.TrimEnd('/') + "/api/toolstats", content);
        }
        catch
        {
            // 统计失败不打扰用户，也不记日志刷屏
        }
    }

    private static string SafeLang(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var t = code.Trim();
        if (t.Length > 32) t = t[..32];
        foreach (char ch in t) if (ch > 127) return "";
        return t;
    }

    private static string SafeAscii(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return "unknown";
        var t = v.Trim();
        if (t.Length > 64) t = t[..64];
        foreach (char ch in t) if (ch > 127) return "unknown";
        return t;
    }

    private static string GetOsDescription()
    {
        try
        {
            // 与崩溃上报同一口径：Windows 主版本 + 内部版本号（如 10.0.26100）
            var os = Environment.OSVersion.Version;
            return $"Windows {os.Major}.{os.Minor}.{os.Build}";
        }
        catch { return ""; }
    }
}
