using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace iMag.Services.Store;

/// <summary>
/// 从 App Store 买（或取已购）并下载一个 ipa。
///
/// 关键认知：下载回来的包**仍然是 FairPlay 加密的**，我们不解密、也不重签名。
/// 它能跑，是因为安装时会把这台设备的授权凭据（SINF）一起交给 installd，
/// 由设备上的 fairplayd 用「同一个 Apple ID 的授权」解密 —— 这正是正版安装的机制，
/// 也是爱思助手那类工具不需要签名的原因。
/// </summary>
public sealed class AppStorePurchaseService
{
    private const string BuyUrl = "https://buy.itunes.apple.com/WebObjects/MZBuy.woa/wa/buyProduct";
    private const string BuyUrlSecure = "https://p25-buy.itunes.apple.com/WebObjects/MZBuy.woa/wa/buyProduct";

    /// <summary>下单并下载。返回的字节流是加密包，配上 Sinf/Metadata 才能装。</summary>
    public async Task<AppStorePackage> PurchaseAsync(
        AppStoreSession session, long appId, string bundleId,
        IProgress<string>? progress, CancellationToken ct)
    {
        if (!session.IsValid) throw new AppStoreException("登录状态已失效，请重新登录。");

        progress?.Report("正在向 App Store 请求授权…");
        var reply = await BuyAsync(session, appId, ct).ConfigureAwait(true);

        if (reply.Failure.Length > 0)
        {
            App.Log($"AppStore 下单失败: {reply.Failure} {reply.CustomerMessage}");
            throw new AppStoreException(MapFailure(reply.Failure));
        }

        if (reply.DownloadUrl.Length == 0)
        {
            App.Log("AppStore 下单没有返回下载地址: " + reply.Raw);
            throw new AppStoreException("没有拿到下载地址，请稍后重试。");
        }

        progress?.Report("正在下载…");
        byte[] bytes = await DownloadAsync(reply.DownloadUrl, ct).ConfigureAwait(true);

        App.Log($"AppStore 下载完成: {appId} {bytes.Length / 1024 / 1024} MB sinfs={reply.Sinfs.Count}");

        return new AppStorePackage
        {
            AppId = appId,
            BundleId = bundleId,
            Bytes = bytes,
            Sinf = reply.Sinfs.Count > 0 ? reply.Sinfs[0] : Array.Empty<byte>(),
            Metadata = reply.Metadata,
            Name = reply.Name,
        };
    }

    // ---------------------------------------------------------------- 下单

    private async Task<BuyReply> BuyAsync(AppStoreSession session, long appId, CancellationToken ct)
    {
        string body =
            "<plist version=\"1.0\"><dict>" +
            "<key>appExtVrsId</key><string>0</string>" +
            "<key>buyWithoutAuthorization</key><true/>" +
            "<key>hasAskedToSuppressJSDialog</key><string>yes</string>" +
            "<key>isInAppPurchase</key><false/>" +
            "<key>mt</key><string>8</string>" +
            "<key>pricingParameters</key><string>STDQ</string>" +
            "<key>productType</key><string>C</string>" +
            "<key>salableAdamId</key><string>" + appId + "</string>" +
            "</dict></plist>";

        // 先走 buy.itunes（全球通用），失败再试 p25 分片
        var reply = await PostBuyAsync(BuyUrl, session, body, ct).ConfigureAwait(true);
        if (reply.Failure.Length > 0 || reply.DownloadUrl.Length == 0)
        {
            App.Log($"AppStore buy.itunes 未成功({reply.Failure})，改试 p25");
            var second = await PostBuyAsync(BuyUrlSecure, session, body, ct).ConfigureAwait(true);
            if (second.DownloadUrl.Length > 0 || second.Failure.Length == 0) reply = second;
        }
        return reply;
    }

    private async Task<BuyReply> PostBuyAsync(string url, AppStoreSession session, string body, CancellationToken ct)
    {
        using var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = true,
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        ClientInfo.Apply(http);

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        if (session.StoreFront.Length > 0)
            req.Headers.TryAddWithoutValidation("X-Apple-Store-Front", session.StoreFront);
        if (session.DsPersonId.Length > 0)
            req.Headers.TryAddWithoutValidation("X-Dsid", session.DsPersonId);
        if (session.GsToken.Length > 0)
            req.Headers.TryAddWithoutValidation("X-Apple-GS-Token", session.GsToken);
        req.Headers.TryAddWithoutValidation("User-Agent", "iTunes/12.12 (Windows; Microsoft Windows 10 x64)");
        req.Headers.TryAddWithoutValidation("Accept", "application/x-apple-plist");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");

        // Apple 认这两个 Cookie 胜过头部，两个都给（GS Token 为空时不带，避免发一个空 Cookie）
        string cookie = $"X-Apple-Store-Front={session.StoreFront}";
        if (session.GsToken.Length > 0) cookie = "X-Apple-GS-Token=" + session.GsToken + "; " + cookie;
        req.Headers.TryAddWithoutValidation("Cookie", cookie);

        req.Content = new StringContent(body, Encoding.UTF8, "application/x-apple-plist");

        try
        {
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(true);
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            return ParseBuy(text);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            App.Log("AppStore 下单请求异常: " + ex.Message);
            return new BuyReply { Failure = "network:" + ex.Message };
        }
    }

    private static BuyReply ParseBuy(string text)
    {
        var reply = new BuyReply { Raw = text.Length > 600 ? text.Substring(0, 600) : text };
        try
        {
            var doc = XDocument.Parse(text);
            var dict = doc.Root?.Element("dict");
            if (dict == null) return reply;

            string? key = null;
            foreach (var el in dict.Elements())
            {
                if (el.Name == "key") { key = el.Value; continue; }
                if (key == null) continue;

                switch (key)
                {
                    case "downloadURL":
                        reply.DownloadUrl = el.Value.Trim();
                        break;
                    case "failureType":
                        reply.Failure = el.Value.Trim();
                        break;
                    case "customerMessage":
                        reply.CustomerMessage = el.Value.Trim();
                        break;
                    case "itemName":
                        reply.Name = el.Value.Trim();
                        break;
                    case "metadata":
                        if (el.Name == "data" && el.Value.Trim().Length > 0)
                        {
                            try { reply.Metadata = Convert.FromBase64String(el.Value.Trim()); }
                            catch { }
                        }
                        break;
                    case "sinfs":
                        foreach (var inner in el.Elements("dict"))
                        {
                            string? k2 = null;
                            foreach (var f in inner.Elements())
                            {
                                if (f.Name == "key") { k2 = f.Value; continue; }
                                if (k2 == "sinf" && f.Name == "data")
                                {
                                    try { reply.Sinfs.Add(Convert.FromBase64String(f.Value.Trim())); }
                                    catch { }
                                }
                                k2 = null;
                            }
                        }
                        break;
                }
                key = null;
            }
        }
        catch (Exception ex)
        {
            reply.Failure = "parse:" + ex.Message;
        }
        return reply;
    }

    // ---------------------------------------------------------------- 下载

    private static async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "iTunes/12.12 (Windows; Microsoft Windows 10 x64)");

        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(true);
        resp.EnsureSuccessStatusCode();

        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(true);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct).ConfigureAwait(true);
        return ms.ToArray();
    }

    private static string MapFailure(string failure)
    {
        string f = failure.ToLowerInvariant();
        if (f.Contains("login") || f.Contains("session") || f.Contains("authoriz"))
            return "登录状态已失效，请重新登录。";
        if (f.Contains("password") || f.Contains("payment"))
            return "这个账号需要先在 App Store 确认付款方式。";
        if (f.Contains("not available") || f.Contains("unavailable") || f.Contains("country"))
            return "当前账号所在地区没有这个应用。";
        if (f.Contains("already") || f.Contains("owned"))
            return "这个应用已经在账号的已购列表里，重新获取即可。";
        if (f.StartsWith("network:"))
            return "网络连接失败，请稍后重试。";
        return "获取失败，请稍后重试。";
    }

    private sealed class BuyReply
    {
        public string DownloadUrl { get; set; } = "";
        public string Failure { get; set; } = "";
        public string CustomerMessage { get; set; } = "";
        public string Name { get; set; } = "";
        public string Raw { get; set; } = "";
        public byte[] Metadata { get; set; } = Array.Empty<byte>();
        public List<byte[]> Sinfs { get; } = new();
    }
}

/// <summary>下载好的加密包 + 安装时要一并交给设备的授权信息。</summary>
public sealed class AppStorePackage
{
    public long AppId { get; init; }
    public string BundleId { get; init; } = "";
    public string Name { get; init; } = "";
    public byte[] Bytes { get; init; } = Array.Empty<byte>();
    public byte[] Sinf { get; init; } = Array.Empty<byte>();
    public byte[] Metadata { get; init; } = Array.Empty<byte>();
}

/// <summary>商店操作失败：Message 是给用户看的中性说法。</summary>
public sealed class AppStoreException : Exception
{
    public AppStoreException(string message) : base(message) { }
}
