using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 公告：启动时从服务器拉取，返回「本客户端语言 + 版本」可见、且用户还没读过的公告。
/// 已读记录在 AppSettings.AnnouncementSeen（逗号分隔 id，最多记 200 个防止无限膨胀）。
/// </summary>
public static class AnnouncementsService
{
    public sealed class Item
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
    }

    public static async Task<List<Item>> FetchUnreadAsync()
    {
        var result = new List<Item>();
        try
        {
            var s = AppSettings.Instance;
            if (!s.PrivacyAccepted) return result;
            if (!OnlineGate.Allowed) return result;
            var baseUrl = (s.ApiBaseUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(baseUrl)) return result;

            string lang = L.Current;
            string version = global::iMag.BuildVersion.Version ?? "";
            var url = $"{baseUrl.TrimEnd('/')}/api/announcements?lang={Uri.EscapeDataString(lang)}&version={Uri.EscapeDataString(version)}";

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(url);

            var seen = new HashSet<int>();
            foreach (var part in s.AnnouncementSeen.Split(','))
                if (int.TryParse(part.Trim(), out var id) && id > 0) seen.Add(id);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                int id = el.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var v) ? v : 0;
                if (id <= 0 || seen.Contains(id)) continue;
                result.Add(new Item
                {
                    Id = id,
                    Title = el.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                    Body = el.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                });
            }
        }
        catch (Exception ex)
        {
            App.Log("公告拉取失败（忽略）: " + ex.Message);
        }
        return result;
    }

    /// <summary>把已读 id 记进设置，保留最近的 200 条。</summary>
    public static void MarkRead(int id)
    {
        try
        {
            var s = AppSettings.Instance;
            var seen = new HashSet<int>();
            foreach (var part in s.AnnouncementSeen.Split(','))
                if (int.TryParse(part.Trim(), out var v) && v > 0) seen.Add(v);
            seen.Add(id);
            var list = new List<int>(seen);
            list.Sort();
            if (list.Count > 200) list.RemoveRange(0, list.Count - 200);
            s.AnnouncementSeen = string.Join(",", list);
        }
        catch
        {
            // 记录失败只是下次再弹一次，无影响
        }
    }
}
