using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.Storage;
using iMag.Services.Signing;

namespace iMag.Services.Store;

/// <summary>登录结果。失败原因只写进日志，界面上给中性说法。</summary>
public enum AppStoreLoginStatus
{
    Success,
    NeedTwoFactor,
    Failed,
}

public sealed class AppStoreLoginResult
{
    public AppStoreLoginStatus Status { get; init; } = AppStoreLoginStatus.Failed;

    /// <summary>给用户看的一句话（不含 Apple 原文）。</summary>
    public string Message { get; init; } = "";

    /// <summary>排查用的原始信息，只在开发者模式里显示。</summary>
    public string Detail { get; init; } = "";

    /// <summary>验证码发到了哪台设备（脱敏后的描述）。</summary>
    public string TwoFactorHint { get; init; } = "";
}

/// <summary>
/// 一次 App Store 会话。
///
/// 只存「能代表用户下单的东西」：Storefront、GS Token（= passwordToken）、DSID。
/// **不存密码**，也不存两步验证的信任令牌 —— 后者要长期有效就得落盘成长期凭证，
/// 一旦泄漏等于账号被别人拿走，代价远大于省一次验证码。
/// </summary>
public sealed class AppStoreSession
{
    public string AppleId { get; set; } = "";
    public string DsPersonId { get; set; } = "";
    public string StoreFront { get; set; } = "";
    public string GsToken { get; set; } = "";
    public string AccountCountry { get; set; } = "";
    public long SavedAt { get; set; }

    public bool IsValid =>
        (GsToken.Length > 0 || DsPersonId.Length > 0) && StoreFront.Length > 0;

    /// <summary>会话多久算过期。Apple 侧一般在几小时后失效，这里按 2 小时保守处理。</summary>
    public bool IsFresh =>
        IsValid && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - SavedAt < 2 * 3600;

    public string DisplayAccount => AppleId;
}

/// <summary>
/// App Store 账号登录。
///
/// 端点用 <c>auth.itunes.apple.com/auth/v1/native/fast</c>（iTunes / Apple TV 现在走的就是这条）：
/// 一次 POST 一份**表单**，里面带 appleId / 明文密码 / guid / why=signIn / attempt / rmp。
/// 需要两步验证时 Apple 回 failureType = -5000 并推送验证码，第二次把密码后面接上验证码
/// （attempt=2）再 POST 一次，就换回 passwordToken 与 dsPersonId。
///
/// 请求体必须是表单编码：同一批参数用 plist 发过去，Apple 只回一个空的 HTTP 400。
///
/// 为什么废弃了旧的 MZFinance.woa/wa/authenticate：那个端点现在对非 iTunes 客户端
/// 直接回一张 HTML 错误页（日志里 XmlException "'hr' start tag ... does not match 'body'"），
/// 解析必然失败，再往下调也没有意义。
///
/// 为什么在本机做：anisette（设备指纹）来自 Apple 官方 CoreADI 运行时，本来就在本机；
/// 密码只在内存里存活几秒，连自己的服务器都不发。
/// </summary>
public sealed class AppStoreAuthService
{
    /// <summary>
    /// ★ 结尾那个斜杠不能省：不带斜杠 Apple 会回 301，HttpClient 跟随重定向时会把
    /// POST 改成 GET、并把请求体一起丢掉，服务端只能回一个空的 406
    /// （真机日志里那两行 `fail=empty:HTTP 406 len=0` 就是这么来的）。
    /// </summary>
    private const string AuthenticateUrl =
        "https://auth.itunes.apple.com/auth/v1/native/fast/";

    private const string SessionKey = "AppStoreSession";

    /// <summary>拿不到 storefront 时的兜底：中国区。</summary>
    private const string DefaultStoreFront = "143465-19,29";

    private readonly IAnisetteProvider _anisette = new AppleAdiAnisetteProvider();
    private readonly CookieContainer _cookies = new();

    private string _clientId = NewGuid();
    private string _appleId = "";

    public AppStoreSession Session { get; private set; } = new();

    public bool HasSession => Session.IsFresh;

    /// <summary>本机是否具备登录条件（Apple ADI 运行时在不在）。</summary>
    public bool IsAvailable
    {
        get
        {
            try { return _anisette.IsAvailable; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Apple 是否仍在向第三方客户端签发 store 凭证（passwordToken）。
    ///
    /// 2026-08 起为 <c>false</c>：登录请求必须携带 <c>X-Apple-ActionSignature</c>
    /// （由 Apple 私有 CommerceKit / CoreFP 计算的 SAP 签名）。缺失时请求在
    /// **校验账号密码之前**就被拒绝，拒绝方式还不固定（403 / 204 / 301 / 302 / 404 轮换，
    /// 响应体为空）。
    ///
    /// 判断依据（本项目实测，2026-11-16）：
    ///   · 用**不存在的** Apple ID + 乱码密码，native 端点 404、legacy 端点 403/204；
    ///     与真实账号的响应一字不差 → 拒绝发生在凭证校验之前；
    ///   · 换 UA（Configurator 2.17/2.18/2.19、iTunes）、换 Content-Type
    ///     （x-apple-plist / x-www-form-urlencoded）、补 guid 12 位十六进制、
    ///     补 X-Apple-I-FD-Client-Info —— 400 会变 204，但仍然拿不到 plist。
    ///
    /// 唯一已知的绕过是 ipatool v2.4.0：用户态用 Unicorn 模拟执行 OS X 10.9 的
    /// CommerceKit/CoreFP 来算签名。代价极高，且 Apple 一提 sign-sap-version 就失效，
    /// 不适合放在客户端里做。
    ///
    /// 保留登录代码：Apple 若放开，把这个常量改回 true 即可恢复。
    /// </summary>
    public const bool ServiceSupported = false;

    /// <summary>给用户看的一句话（不含 Apple 原文、不解释服务端实现）。</summary>
    public const string UnsupportedMessage = "App Store 登录已停止支持，请直接在设备上的 App Store 登录。";

    public AppStoreAuthService()
    {
        try
        {
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(SessionKey, out var raw)
                && raw is string json && json.Length > 0)
            {
                var s = JsonSerializer.Deserialize<AppStoreSession>(json);
                if (s != null) Session = s;
            }
        }
        catch { }
    }

    // ---------------------------------------------------------------- 登录

    public async Task<AppStoreLoginResult> SignInAsync(string appleId, string password, CancellationToken ct)
    {
        appleId = (appleId ?? "").Trim();
        if (appleId.Length == 0 || string.IsNullOrEmpty(password))
            return Fail("请输入 Apple ID 和密码。");

        if (!ServiceSupported)
            return Fail(UnsupportedMessage);

        if (!IsAvailable)
            return Fail("本机缺少 Apple 登录运行时，无法登录。");

        _appleId = appleId;
        _clientId = NewGuid();
        PendingPassword = "";

        try
        {
            var headers = await _anisette.GetAsync(ct).ConfigureAwait(true);

            // 第一段：appleId + 明文密码 + why=signIn。
            // 需要两步验证时 Apple 会回 failureType=-5000，同时把验证码推到用户的其它设备。
            var reply = await PostWithFallbackAsync(headers, password, 1, "", ct).ConfigureAwait(true);
            App.Log("AppStore 登录(1): " + Summarize(reply));

            if (reply.NeedTwoFactor)
            {
                PendingPassword = password;
                return new AppStoreLoginResult
                {
                    Status = AppStoreLoginStatus.NeedTwoFactor,
                    Message = L.T("AppStoreAuthService.Message.9dac6cbd", "Apple 已向你的其它设备发送验证码。"),
                    TwoFactorHint = reply.CustomerMessage,
                    Detail = Summarize(reply),
                };
            }

            if (reply.Failure.Length > 0)
                return Fail(MapFailure(reply.Failure), Summarize(reply));

            if (reply.Success)
                return Accept(reply, appleId);

            return Fail("登录没有完成，请检查账号与密码。", Summarize(reply));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            App.Log("AppStore 登录失败: " + ex.Message);
            return Fail("登录没有完成，请检查网络后重试。", ex.Message);
        }
    }

    /// <summary>提交两步验证码，继续第二段。</summary>
    public async Task<AppStoreLoginResult> SubmitTwoFactorAsync(string code, CancellationToken ct)
    {
        code = (code ?? "").Trim();
        if (code.Length == 0) return Fail("请输入验证码。");

        string password = PendingPassword;
        if (password.Length == 0)
            return Fail("登录已超时，请重新输入密码。");

        try
        {
            var headers = await _anisette.GetAsync(ct).ConfigureAwait(true);

            // 第二段：密码后面直接接验证码，attempt=2。这是 Apple 自己在 iTunes 里的做法。
            var reply = await PostWithFallbackAsync(headers, password, 2, code, ct).ConfigureAwait(true);
            App.Log("AppStore 登录(2): " + Summarize(reply));

            if (reply.NeedTwoFactor)
            {
                return new AppStoreLoginResult
                {
                    Status = AppStoreLoginStatus.NeedTwoFactor,
                    Message = L.T("AppStoreAuthService.Message.1bed3f5f", "验证码不对或已失效，请重新输入。"),
                    TwoFactorHint = reply.CustomerMessage,
                    Detail = Summarize(reply),
                };
            }

            if (reply.Failure.Length > 0)
                return Fail(MapFailure(reply.Failure), Summarize(reply));

            if (reply.Success)
            {
                PendingPassword = "";
                return Accept(reply, _appleId);
            }

            return Fail("验证没有通过，请重新输入验证码。", Summarize(reply));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            App.Log("AppStore 两步验证失败: " + ex.Message);
            return Fail("验证没有完成，请稍后重试。", ex.Message);
        }
    }

    private AppStoreLoginResult Accept(AuthReply reply, string appleId)
    {
        PendingPassword = "";

        Session = new AppStoreSession
        {
            AppleId = reply.AccountName.Length > 0 ? reply.AccountName : appleId,
            DsPersonId = reply.DsPersonId,
            StoreFront = reply.StoreFront.Length > 0 ? reply.StoreFront : DefaultStoreFront,
            GsToken = reply.GsToken.Length > 0 ? reply.GsToken : reply.PasswordToken,
            AccountCountry = reply.AccountCountry,
            SavedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        SaveSession();
        App.Log($"AppStore 登录成功: storefront={Session.StoreFront} dsid={Session.DsPersonId} " +
                $"gs={(Session.GsToken.Length > 0 ? "yes" : "no")}");

        return new AppStoreLoginResult
        {
            Status = AppStoreLoginStatus.Success,
            Message = "已登录 " + Session.DisplayAccount,
        };
    }

    /// <summary>密码只在内存里跨两次请求保留（第二段要拿它接验证码）。提交完就清。</summary>
    private string PendingPassword = "";

    public void SignOut()
    {
        PendingPassword = "";
        Session = new AppStoreSession();
        try { ApplicationData.Current.LocalSettings.Values.Remove(SessionKey); } catch { }
    }

    private void SaveSession()
    {
        try
        {
            ApplicationData.Current.LocalSettings.Values[SessionKey] =
                JsonSerializer.Serialize(Session);
        }
        catch { }
    }

    // ---------------------------------------------------------------- 请求

    private HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = _cookies,
            // 不自动跟随：POST 跨 301/302 会被改成 GET 并丢请求体（见 PostAsync 里的说明）
            AllowAutoRedirect = false,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(40) };
        ClientInfo.Apply(http);
        return http;
    }

    /// <summary>这个端点不强制 anisette 时用的 UA（Apple Configurator，社区实测可登录）。</summary>
    private const string ConfiguratorUa =
        "Configurator/2.17 (Macintosh; OS X 10.12.6; 16G29) AppleWebKit/2603.3.8";

    /// <summary>
    /// 登录时必须带 `X-Apple-I-FD-Client-Info`。
    ///
    /// 少了这个头，Apple 的 auth 端点不会报错，而是回一个 **204 No Content** ——
    /// 没有响应体、没有失败码，客户端只能看到 `empty:HTTP 204 len=0`，
    /// 完全不知道哪里不对（真机日志里那条就是这个）。
    /// 值是一段 JSON：U=UA、L=语言、Z=时区、V=协议版本、F=FairPlay 指纹（可空）。
    /// </summary>
    private static string FdClientInfo(string userAgent, string locale, string timeZone)
    {
        string u = string.IsNullOrEmpty(userAgent) ? ConfiguratorUa : userAgent;
        string l = (string.IsNullOrEmpty(locale) ? "zh-CN" : locale).Replace('_', '-');
        string z = string.IsNullOrEmpty(timeZone) ? "GMT+0800" : timeZone;
        return "{\"U\":\"" + u.Replace("\"", "\\\"")
             + "\",\"L\":\"" + l.Replace("\"", "\\\"")
             + "\",\"Z\":\"" + z.Replace("\"", "\\\"")
             + "\",\"V\":\"1.1\",\"F\":\"\"}";
    }

    private static void ApplyAnisette(HttpRequestMessage req, AnisetteHeaders h, bool minimal = false)
    {
        void Add(string name, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            req.Headers.TryAddWithoutValidation(name, value);
        }

        // ★ 不再有「去掉 anisette 的最小头组合」这条分支。
        //   Apple 的边缘节点在没有 X-Apple-I-MD* 时不会校验账号，直接回
        //   403 Forbidden + 一张 HTML 错误页（真机日志：`fail=html:<html>...403 Forbidden`），
        //   等于白跑一次请求，还会让人误以为是账号问题。请求格式不对只能改请求体。

        Add("X-Apple-I-MD", h.OneTimePassword);
        Add("X-Apple-I-MD-M", h.MachineId);
        Add("X-Apple-I-MD-LU", h.LocalUserId);
        Add("X-Apple-I-MD-RINFO", h.RoutingInfo.Length > 0 ? h.RoutingInfo : "17106176");
        Add("X-Mme-Device-Id", h.DeviceId);
        Add("X-Apple-I-SRL-NO", h.SerialNumber);
        Add("X-Apple-I-Client-Time", h.ClientTime.Length > 0 ? h.ClientTime : DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        Add("X-Apple-I-TimeZone", h.TimeZone.Length > 0 ? h.TimeZone : "GMT+0800");
        Add("X-Apple-Locale", h.Locale.Length > 0 ? h.Locale : "zh_CN");
        Add("X-MMe-Client-Info", h.ClientInfo.Length > 0 ? h.ClientInfo : "<MacBookPro18,3> <Mac OS X;13.6;22G120> <com.apple.AuthKit/1 (com.apple.dt.Xcode/3594.4.19)>");
        Add("User-Agent", h.UserAgent);

        // 几个必备头：Apple 靠它们区分「客户端」与「网页」。
        // Accept 要同时声明 xml（它真正返回的就是 text/xml 的 plist）与 */*，
        // 只写 application/x-apple-plist 会在内容协商阶段就被回 406。
        Add("Accept", "text/xml, application/xml, */*");
        Add("X-Apple-I-Request-Context", "auth");
        Add("X-Apple-I-FD-Client-Info", FdClientInfo(h.UserAgent, h.Locale, h.TimeZone));
    }

    /// <summary>
    /// 认证请求体：**表单**（application/x-www-form-urlencoded）。
    ///
    /// ★ 这里必须是表单，不是 plist。这个端点按表单取参数，喂它一个 plist 会直接回
    ///   `HTTP 400` + 空响应体（真机日志：`HTTP 400 ct=text/xml len=0`），
    ///   从错误码完全看不出是格式问题 —— 参数名和 plist 版本一模一样，只是编码方式不同。
    /// </summary>
    private string BuildForm(string password, int attempt, string code)
    {
        string pw = code.Length > 0 ? password + code : password;

        var sb = new System.Text.StringBuilder();
        void Add(string k, string v)
        {
            if (sb.Length > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v ?? ""));
        }

        Add("appleId", _appleId);
        Add("attempt", attempt.ToString(CultureInfo.InvariantCulture));
        Add("createSession", "true");
        Add("guid", _clientId);
        Add("password", pw);
        Add("rmp", "0");
        Add("why", "signIn");
        return sb.ToString();
    }

    /// <summary>
    /// plist 版的同一份参数（备用编码）。attempt=1 是首次登录（password 就是密码），
    /// attempt=2 是两步验证（password = 密码 + 验证码）。
    /// </summary>
    private string BuildBody(string password, int attempt, string code)
    {
        string pw = code.Length > 0 ? password + code : password;

        return "<plist version=\"1.0\"><dict>" +
               "<key>appleId</key><string>" + Xml(_appleId) + "</string>" +
               "<key>attempt</key><string>" + attempt + "</string>" +
               "<key>createSession</key><string>true</string>" +
               "<key>guid</key><string>" + _clientId + "</string>" +
               "<key>password</key><string>" + Xml(pw) + "</string>" +
               "<key>rmp</key><string>0</string>" +
               "<key>why</key><string>signIn</string>" +
               "</dict></plist>";
    }

    /// <summary>
    /// 先用表单编码登录；被 HTTP 层直接拒掉（4xx / 5xx / 204 / HTML 错误页）时，
    /// 换成 plist 编码再发一次。4xx 是**请求格式**层面的拒绝，服务端还没校验密码，
    /// 重试不会增加账号被锁的风险。
    /// </summary>
    private async Task<AuthReply> PostWithFallbackAsync(AnisetteHeaders h, string password, int attempt,
                                                        string code, CancellationToken ct)
    {
        var reply = await PostAsync(h, BuildForm(password, attempt, code),
                                    "application/x-www-form-urlencoded", ct).ConfigureAwait(true);
        if (!NeedsFormatRetry(reply)) return reply;

        App.Log($"AppStore 登录：{reply.Failure}，改用 plist 编码重试");
        var retry = await PostAsync(h, BuildBody(password, attempt, code), "text/x-plist", ct).ConfigureAwait(true);
        App.Log("AppStore 登录(重试): " + Summarize(retry));
        return retry;
    }

    /// <summary>请求在 HTTP 层就被拒（还没走到校验账号密码那一步）。</summary>
    private static bool NeedsFormatRetry(AuthReply r)
        => r.Failure.StartsWith("empty:HTTP 4", StringComparison.Ordinal)
        || r.Failure.StartsWith("empty:HTTP 5", StringComparison.Ordinal)
        // 204 No Content：缺 X-Apple-I-FD-Client-Info 时 Apple 就这么回
        || r.Failure.StartsWith("empty:HTTP 204", StringComparison.Ordinal)
        || r.Failure.StartsWith("html:", StringComparison.Ordinal);

    private async Task<AuthReply> PostAsync(AnisetteHeaders h, string body, string contentType, CancellationToken ct)
    {
        using var http = CreateHttp();
        string uri = AuthenticateUrl;

        // 最多跟两次重定向，每次都保持 POST + 原请求体
        for (int hop = 0; hop < 3; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            ApplyAnisette(req, h);
            req.Content = new StringContent(body, Encoding.UTF8);
            req.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
                                       .ConfigureAwait(true);

            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 307 or 308 && resp.Headers.Location is { } loc)
            {
                uri = loc.IsAbsoluteUri ? loc.ToString() : new Uri(new Uri(uri), loc).ToString();
                App.Log($"AppStore 登录：端点要求重定向（{code}）→ {uri}，按 POST 重发");
                continue;
            }

            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            if (code >= 400 || code == 204 || text.Length == 0)
                App.Log($"AppStore 登录：HTTP {code} " +
                        $"ct={resp.Content.Headers.ContentType?.MediaType ?? "-"} len={text.Length} " +
                        $"server={First(resp.Headers.TryGetValues("Server", out var sv) ? sv : Array.Empty<string>())} " +
                        $"body={contentType}");
            return Parse(text, resp);
        }

        return new AuthReply { Failure = "redirect-loop" };
    }

    /// <summary>
    /// 解析 Apple 的 plist 应答。
    /// 字段名在几代协议里换过，所以每个都按「有就取，没有就空」处理，不做非空断言。
    /// </summary>
    private static AuthReply Parse(string text, HttpResponseMessage resp)
    {
        var reply = new AuthReply();

        // 头部就带着会话信息，比 body 更可靠
        if (resp.Headers.TryGetValues("X-Set-Apple-Store-Front", out var sf))
            reply.StoreFront = First(sf);
        if (resp.Headers.TryGetValues("X-Apple-GS-Token", out var gs))
            reply.GsToken = First(gs);
        if (resp.Headers.TryGetValues("X-Apple-ID-Account-Country", out var ac))
            reply.AccountCountry = First(ac);

        string head = text.TrimStart();

        // ★ 前端网关有时会拿一张 HTML 错误页当响应（旧端点的常态、新端点被风控时也会）。
        //   直接喂给 XDocument 只会得到 "'hr' start tag ... does not match 'body'"，
        //   那种信息对排查毫无用处，这里单独识别出来。
        if (head.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase))
        {
            reply.Failure = "html:" + FirstLine(text);
            return reply;
        }

        if (head.StartsWith('{'))
        {
            // 少数情况下会回 JSON
            try
            {
                using var doc = JsonDocument.Parse(text);
                var r = doc.RootElement;
                reply.DsPersonId = GetStr(r, "dsid");
                reply.AccountName = GetStr(r, "accountName");
                reply.PasswordToken = GetStr(r, "passwordToken");
                reply.CustomerMessage = GetStr(r, "customerMessage");
                reply.StoreFront = GetStr(r, "storefront").Length > 0 ? GetStr(r, "storefront") : reply.StoreFront;
                if (r.TryGetProperty("ec", out var ec) && ec.ValueKind == JsonValueKind.Number && ec.GetInt32() != 0)
                    reply.Failure = "ec=" + ec.GetInt32();
                if (r.TryGetProperty("failureType", out var ft))
                    reply.Failure = ft.ValueKind == JsonValueKind.Number ? ft.GetInt32().ToString() : (ft.GetString() ?? "");
                reply.NeedTwoFactor = IsTwoFactor(reply.Failure, reply.CustomerMessage);
                reply.Success = !reply.NeedTwoFactor && reply.Failure.Length == 0
                                && (reply.PasswordToken.Length > 0 || reply.DsPersonId.Length > 0);
                return reply;
            }
            catch { }
        }

        if (!head.StartsWith('<'))
        {
            reply.Failure = "empty:HTTP " + (int)resp.StatusCode + " len=" + text.Length;
            return reply;
        }

        try
        {
            var doc = XDocument.Parse(text);
            var dict = doc.Root?.Element("dict");
            if (dict == null) return reply;

            var map = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            string? key = null;
            foreach (var el in dict.Elements())
            {
                if (el.Name == "key") key = el.Value;
                else if (key != null)
                {
                    map[key] = el;
                    key = null;
                }
            }

            reply.DsPersonId = Str(map, "dsPersonId");
            reply.PasswordToken = Str(map, "passwordToken");
            reply.StoreFront = Str(map, "storefront").Length > 0 ? Str(map, "storefront") : reply.StoreFront;
            reply.CustomerMessage = Str(map, "customerMessage");
            reply.Failure = Str(map, "failureType");

            // accountInfo 里才有真正登录成功的账号
            if (map.TryGetValue("accountInfo", out var ai))
            {
                var inner = ai.Element("dict");
                if (inner != null)
                {
                    var sub = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
                    string? k2 = null;
                    foreach (var el in inner.Elements())
                    {
                        if (el.Name == "key") k2 = el.Value;
                        else if (k2 != null) { sub[k2] = el; k2 = null; }
                    }
                    reply.AccountName = Str(sub, "appleId");
                    if (reply.DsPersonId.Length == 0) reply.DsPersonId = Str(sub, "dsid");
                }
            }

            reply.NeedTwoFactor = IsTwoFactor(reply.Failure, reply.CustomerMessage);
            reply.Success = !reply.NeedTwoFactor && reply.Failure.Length == 0
                            && (reply.PasswordToken.Length > 0 || reply.DsPersonId.Length > 0);
            return reply;
        }
        catch (Exception ex)
        {
            reply.Failure = "parse:" + ex.Message;
            return reply;
        }
    }

    /// <summary>-5000 是 Apple 的「需要两步验证」，验证码已经推送到其它设备。</summary>
    private static bool IsTwoFactor(string failure, string message)
    {
        if (failure.Trim() == "-5000") return true;
        if (message.Contains("verification", StringComparison.OrdinalIgnoreCase)
            || message.Contains("验证码", StringComparison.Ordinal)
            || message.Contains("two-factor", StringComparison.OrdinalIgnoreCase)
            || message.Contains("two step", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string FirstLine(string text)
    {
        var line = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return line.Length > 160 ? line.Substring(0, 160) : line;
    }

    private static string First(IEnumerable<string> v)
    {
        foreach (var s in v) return s;
        return "";
    }

    private static string Str(Dictionary<string, XElement> map, string key)
        => map.TryGetValue(key, out var el) ? el.Value.Trim() : "";

    private static string GetStr(JsonElement r, string key)
        => r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    /// <summary>
    /// iTunes 客户端的 guid 是 **12 位大写十六进制**（机器标识），不是 36 位带横线的 GUID。
    /// 发 36 位那种，auth/v1/native/fast 会在解析阶段直接回一个空的 HTTP 400 —— 
    /// 请求体"看起来"没错，所以很容易误判成密码或端点问题。
    /// </summary>
    private static string NewGuid()
    {
        var b = Guid.NewGuid().ToByteArray();
        return Convert.ToHexString(b, 0, 6);   // 6 字节 = 12 个十六进制字符
    }

    private static string Xml(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string Summarize(AuthReply r) =>
        $"fail={r.Failure} tfa={r.NeedTwoFactor} dsid={r.DsPersonId} sf={r.StoreFront} " +
        $"gs={(r.GsToken.Length > 0 ? "yes" : "no")} pt={(r.PasswordToken.Length > 0 ? "yes" : "no")} " +
        $"msg={r.CustomerMessage}";

    private static AppStoreLoginResult Fail(string message, string detail = "") => new()
    {
        Status = AppStoreLoginStatus.Failed,
        Message = message,
        Detail = detail,
    };

    private static string MapFailure(string failure)
    {
        string f = failure.ToLowerInvariant();
        if (f == "-5000" || f.Contains("verification") || f.Contains("2fa"))
            return "需要两步验证。";
        if (f.Contains("invalid-credentials") || f.Contains("badpassword") || f.Contains("password"))
            return "账号或密码不正确。多次失败会锁定账号，请确认后再试。";
        if (f.Contains("locked") || f.Contains("disabled"))
            return "这个 Apple ID 已被锁定或停用，需要先在 Apple 官网解锁。";
        if (f.Contains("storefront"))
            return "这个账号当前地区不支持该操作。";
        if (f.StartsWith("html:") || f.StartsWith("empty:"))
            return "Apple 的登录服务暂时不可用，请稍后重试。";
        if (f.StartsWith("parse:"))
            return "Apple 的回应无法解析，请稍后重试。";
        return "登录没有完成，请稍后重试。";
    }

    /// <summary>Apple 的应答。字段全是「有就用，没有就空」，不做非空断言。</summary>
    private sealed class AuthReply
    {
        public string DsPersonId { get; set; } = "";
        public string PasswordToken { get; set; } = "";
        public string StoreFront { get; set; } = "";
        public string GsToken { get; set; } = "";
        public string AccountCountry { get; set; } = "";
        public string AccountName { get; set; } = "";
        public string CustomerMessage { get; set; } = "";
        public string Failure { get; set; } = "";
        public bool NeedTwoFactor { get; set; }
        public bool Success { get; set; }
    }
}
